using System.Buffers;
using System.Text;
using Sic.Core.Agents;

namespace Sic.Core.Terminals;

/// <summary>What <see cref="TerminalOscScanner"/> saw in the pseudoconsole's output stream.</summary>
public enum TerminalOscEventKind
{
    /// <summary><c>ESC ] 7501 ; ? ST</c> (or BEL): a program asking whether the terminal speaks OSC 7501.</summary>
    ProgramStatusQuery,
    /// <summary><c>ESC ] 7501 ; body ST</c> (or BEL): a Program Status Protocol report, its raw body within <see cref="ProgramStatus.BodyLimit"/>.</summary>
    ProgramStatusReport,
    /// <summary><c>ESC ] 10 ; … ST</c> or 11 (or BEL), a program setting or asking for the terminal's text or background color, and 110 or 111, taking its own back: the number, ';' and the body, for <see cref="TerminalColors"/>.</summary>
    Colors,
    /// <summary><c>ESC ] 0 ; title</c> or <c>ESC ] 2 ; title</c> (terminated by BEL or ST): the window title, decoded as UTF-8 and capped at <see cref="TerminalOscScanner.TitleLimit"/> characters.</summary>
    TitleChanged,
    /// <summary>A standalone BEL (<c>0x07</c>) outside any escape or string sequence.</summary>
    Bell
}

/// <summary>One event found by <see cref="TerminalOscScanner"/> in a pseudoconsole output stream.</summary>
/// <param name="Kind">The kind of event.</param>
/// <param name="Value">The report body for <see cref="TerminalOscEventKind.ProgramStatusReport"/>, the title for <see cref="TerminalOscEventKind.TitleChanged"/>, or empty otherwise.</param>
public readonly record struct TerminalOscEvent(TerminalOscEventKind Kind, string Value = "")
{
    /// <summary>A Program Status Protocol capability query (<c>ESC ] 7501 ; ? ST</c>).</summary>
    public static TerminalOscEvent ProgramStatusQuery { get; } = new(TerminalOscEventKind.ProgramStatusQuery, "");

    /// <summary>A standalone terminal bell (<c>0x07</c>).</summary>
    public static TerminalOscEvent Bell { get; } = new(TerminalOscEventKind.Bell, "");

    /// <summary>A Program Status Protocol report with its raw body.</summary>
    public static TerminalOscEvent ProgramStatusReport(string body) => new(TerminalOscEventKind.ProgramStatusReport, body);

    /// <summary>A window title change from OSC 0 or OSC 2.</summary>
    public static TerminalOscEvent TitleChanged(string title) => new(TerminalOscEventKind.TitleChanged, title);
}

/// <summary>
/// Passive streaming scanner over a pseudoconsole's UTF-8 output for OSC 7501 (<see cref="ProgramStatus"/>), OSC 0/2 window
/// titles, OSC 10/11 colors and standalone BELs, so the host can update tab state, ring chimes and answer queries immediately even while
/// a background tab's WebView2 timers are throttled, or its page has not loaded: a program soon stops waiting for an answer, and one that
/// comes later is taken for typed text.
/// <para>
/// The scanner never removes or alters bytes in the stream. Sequences may cross
/// arbitrary chunk boundaries, including multi-byte UTF-8 glyphs in titles. Over-limit OSC 7501 bodies (&gt;
/// <see cref="ProgramStatus.BodyLimit"/> bytes) are dropped cleanly, titles longer than <see cref="TitleLimit"/> characters are
/// truncated without unbounded buffering, and malformed or aborted sequences (<c>CAN</c>, <c>SUB</c>, or a stray <c>ESC</c>)
/// recover cleanly. One instance per output stream; not thread-safe.
/// </para>
/// </summary>
public sealed class TerminalOscScanner
{
    /// <summary>The most UTF-16 characters kept for a window title, matching the terminal page's cap.</summary>
    public const int TitleLimit = 200;

    /// <summary>The most bytes accepted for an OSC 7501 body.</summary>
    public const int ProgramStatusLimit = ProgramStatus.BodyLimit;

    /// <summary>The reply the host writes to the pseudoconsole when a program queries OSC 7501 (<c>ESC ] 7501 ; ? ST</c>).</summary>
    public const string ProgramStatusQueryResponse = "\u001b]7501;?\u001b\\";

    private const byte BellByte = 0x07;
    private const byte CanByte = 0x18;
    private const byte SubByte = 0x1A;
    private const byte EscapeByte = 0x1B;

    private static readonly SearchValues<byte> GroundStops = SearchValues.Create([BellByte, EscapeByte]);
    private static readonly SearchValues<byte> OscStops = SearchValues.Create([BellByte, CanByte, SubByte, EscapeByte]);
    private static readonly SearchValues<byte> StringStops = SearchValues.Create([CanByte, SubByte, EscapeByte]);

    private enum State
    {
        /// <summary>Plain output outside escape and string sequences.</summary>
        Ground,
        /// <summary>ESC seen; waiting for the introducer byte.</summary>
        Escape,
        /// <summary>ESC followed by one or more intermediate bytes (<c>0x20..0x2F</c>), waiting for its final byte.</summary>
        EscapeIntermediate,
        /// <summary>Inside a CSI sequence (<c>ESC [</c>), waiting for its final byte (<c>0x40..0x7E</c>).</summary>
        Csi,
        /// <summary>Inside an ignored string sequence (DCS <c>ESC P</c>, APC <c>ESC _</c>, PM <c>ESC ^</c>, SOS <c>ESC X</c>).</summary>
        IgnoreString,
        /// <summary>ESC seen inside an ignored string sequence; a backslash completes ST, anything else restarts Escape.</summary>
        IgnoreStringEscape,
        /// <summary>Inside an OSC numeric code (<c>ESC ] digits</c>) before ';'.</summary>
        OscCode,
        /// <summary>Inside the body of an OSC 7501, 10, 11, 110 or 111.</summary>
        Osc7501,
        /// <summary>Inside an OSC 0 or OSC 2 window title.</summary>
        OscTitle,
        /// <summary>Inside any other OSC (or an over-limit/malformed OSC), skipping until BEL or ST.</summary>
        OscIgnore,
        /// <summary>ESC seen inside an OSC; a backslash completes ST and emits the pending OSC, anything else aborts and restarts Escape.</summary>
        OscEscape
    }

    private enum OscKind { None, ProgramStatus, Color, Title }

    private State _state = State.Ground;
    private OscKind _oscKind = OscKind.None;
    private int _oscCode;
    private bool _hasOscCode;
    private bool _oscCodeOverflow;

    private byte[] _statusBuffer = [];
    private int _statusLength;

    private Decoder? _titleDecoder;
    // Extra headroom (4 chars) guarantees Decoder.Convert always has room for a surrogate pair or fallback without throwing when _titleLength < TitleLimit.
    private char[]? _titleChars;
    private int _titleLength;

    /// <summary>True when no escape or string sequence is currently in progress.</summary>
    public bool Idle => _state == State.Ground;

    /// <summary>Resets all parser state, discarding any partial sequence.</summary>
    public void Reset()
    {
        AbortOsc();
        _state = State.Ground;
    }

    /// <summary>
    /// Scans <paramref name="chunk"/> without modifying it and appends every completed event to <paramref name="events"/> in order.
    /// </summary>
    public void Scan(ReadOnlySpan<byte> chunk, ICollection<TerminalOscEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var index = 0;
        while (index < chunk.Length)
        {
            switch (_state)
            {
                case State.Ground:
                {
                    var rest = chunk[index..];
                    var hit = rest.IndexOfAny(GroundStops);
                    if (hit < 0) return;
                    index += hit;
                    if (chunk[index++] == EscapeByte) _state = State.Escape;
                    else events.Add(TerminalOscEvent.Bell);
                    break;
                }
                case State.Escape:
                {
                    var value = chunk[index++];
                    if (value == EscapeByte) break;
                    if (value is CanByte or SubByte) { _state = State.Ground; break; }
                    if (value == (byte)']') { BeginOsc(); break; }
                    if (value == (byte)'[') { _state = State.Csi; break; }
                    if (value is (byte)'P' or (byte)'_' or (byte)'^' or (byte)'X') { _state = State.IgnoreString; break; }
                    if (value is >= 0x20 and <= 0x2F) { _state = State.EscapeIntermediate; break; }
                    _state = State.Ground;
                    break;
                }
                case State.EscapeIntermediate:
                {
                    var value = chunk[index++];
                    if (value == EscapeByte) { _state = State.Escape; break; }
                    if (value is CanByte or SubByte) { _state = State.Ground; break; }
                    if (value is >= 0x20 and <= 0x2F) break;
                    if (value is >= 0x30 and <= 0x7E) { _state = State.Ground; break; }
                    // Any other C0 byte is ignored inside the sequence; high bytes abort back to ground.
                    if (value >= 0x7F) _state = State.Ground;
                    break;
                }
                case State.Csi:
                {
                    var value = chunk[index++];
                    if (value == EscapeByte) { _state = State.Escape; break; }
                    if (value is CanByte or SubByte) { _state = State.Ground; break; }
                    if (value is >= 0x20 and <= 0x3F) break;
                    if (value is >= 0x40 and <= 0x7E) { _state = State.Ground; break; }
                    // C0 controls (including BEL) inside CSI do not fire standalone bells; high bytes abort a broken CSI.
                    if (value >= 0x7F) _state = State.Ground;
                    break;
                }
                case State.IgnoreString:
                {
                    var rest = chunk[index..];
                    var stop = rest.IndexOfAny(StringStops);
                    if (stop < 0) return;
                    index += stop;
                    var value = chunk[index++];
                    if (value == EscapeByte) _state = State.IgnoreStringEscape;
                    else _state = State.Ground;
                    break;
                }
                case State.IgnoreStringEscape:
                    if (chunk[index] == (byte)'\\') { index++; _state = State.Ground; }
                    else _state = State.Escape;
                    break;
                case State.OscCode:
                {
                    var value = chunk[index++];
                    if (value is >= (byte)'0' and <= (byte)'9')
                    {
                        _hasOscCode = true;
                        if (!_oscCodeOverflow)
                        {
                            if (_oscCode > 99_999) _oscCodeOverflow = true;
                            else _oscCode = _oscCode * 10 + (value - '0');
                        }
                        break;
                    }
                    if (value == (byte)';')
                    {
                        if (IsColor || _hasOscCode && !_oscCodeOverflow && _oscCode == 7501)
                        {
                            _oscKind = IsColor ? OscKind.Color : OscKind.ProgramStatus;
                            _statusLength = 0;
                            _state = State.Osc7501;
                        }
                        else if (_hasOscCode && !_oscCodeOverflow && _oscCode is 0 or 2)
                        {
                            _oscKind = OscKind.Title;
                            _titleLength = 0;
                            _titleDecoder ??= Encoding.UTF8.GetDecoder();
                            _titleDecoder.Reset();
                            _titleChars ??= new char[TitleLimit + 4];
                            _state = State.OscTitle;
                        }
                        else
                        {
                            _oscKind = OscKind.None;
                            _state = State.OscIgnore;
                        }
                        break;
                    }
                    // A color is taken back with no body at all.
                    if (value is BellByte or EscapeByte) _oscKind = IsColor ? OscKind.Color : OscKind.None;
                    if (value == BellByte) { EmitOsc(events); _state = State.Ground; break; }
                    if (value == EscapeByte) { _state = State.OscEscape; break; }
                    if (value is CanByte or SubByte) { AbortOsc(); _state = State.Ground; break; }
                    _oscKind = OscKind.None;
                    _state = State.OscIgnore;
                    break;
                }
                case State.Osc7501:
                {
                    var rest = chunk[index..];
                    var stop = rest.IndexOfAny(OscStops);
                    var piece = stop < 0 ? rest : rest[..stop];
                    if (!AppendStatus(piece))
                    {
                        // Over the protocol limit: discard the body and skip until BEL or ST.
                        _oscKind = OscKind.None;
                        _statusLength = 0;
                        _state = State.OscIgnore;
                        if (stop < 0) return;
                        index += stop;
                        break;
                    }
                    if (stop < 0) return;
                    index += stop;
                    var value = chunk[index++];
                    if (value == BellByte) { EmitOsc(events); _state = State.Ground; }
                    else if (value == EscapeByte) _state = State.OscEscape;
                    else { AbortOsc(); _state = State.Ground; }
                    break;
                }
                case State.OscTitle:
                {
                    var rest = chunk[index..];
                    var stop = rest.IndexOfAny(OscStops);
                    var piece = stop < 0 ? rest : rest[..stop];
                    AppendTitle(piece);
                    if (stop < 0) return;
                    index += stop;
                    var value = chunk[index++];
                    if (value == BellByte) { EmitOsc(events); _state = State.Ground; }
                    else if (value == EscapeByte) _state = State.OscEscape;
                    else { AbortOsc(); _state = State.Ground; }
                    break;
                }
                case State.OscIgnore:
                {
                    var rest = chunk[index..];
                    var stop = rest.IndexOfAny(OscStops);
                    if (stop < 0) return;
                    index += stop;
                    var value = chunk[index++];
                    if (value == EscapeByte) _state = State.OscEscape;
                    else { AbortOsc(); _state = State.Ground; }
                    break;
                }
                case State.OscEscape:
                    if (chunk[index] == (byte)'\\')
                    {
                        index++;
                        EmitOsc(events);
                        _state = State.Ground;
                    }
                    else
                    {
                        // An unexpected ESC aborts the in-progress OSC and starts a new escape with the following byte.
                        AbortOsc();
                        _state = State.Escape;
                    }
                    break;
            }
        }
    }

    private bool IsColor => _hasOscCode && !_oscCodeOverflow && _oscCode is 10 or 11 or 110 or 111;

    private void BeginOsc()
    {
        _oscKind = OscKind.None;
        _oscCode = 0;
        _hasOscCode = false;
        _oscCodeOverflow = false;
        _statusLength = 0;
        _titleLength = 0;
        _state = State.OscCode;
    }

    private void AbortOsc()
    {
        _oscKind = OscKind.None;
        _oscCode = 0;
        _hasOscCode = false;
        _oscCodeOverflow = false;
        _statusLength = 0;
        _titleLength = 0;
        _titleDecoder?.Reset();
    }

    private bool AppendStatus(ReadOnlySpan<byte> piece)
    {
        if (piece.IsEmpty) return true;
        if (_statusLength + piece.Length > ProgramStatusLimit) return false;
        if (_statusLength + piece.Length > _statusBuffer.Length)
            Array.Resize(ref _statusBuffer, Math.Min(ProgramStatusLimit, Math.Max(_statusLength + piece.Length, Math.Max(256, _statusBuffer.Length * 2))));
        piece.CopyTo(_statusBuffer.AsSpan(_statusLength));
        _statusLength += piece.Length;
        return true;
    }

    private void AppendTitle(ReadOnlySpan<byte> piece)
    {
        if (piece.IsEmpty || _titleLength >= TitleLimit) return;
        var decoder = _titleDecoder!;
        var chars = _titleChars!;
        var offset = 0;
        while (offset < piece.Length && _titleLength < TitleLimit)
        {
            decoder.Convert(piece[offset..], chars.AsSpan(_titleLength), flush: false, out var bytesUsed, out var charsUsed, out _);
            offset += bytesUsed;
            _titleLength += charsUsed;
            if (bytesUsed == 0 && charsUsed == 0) break;
        }
    }

    private void EmitOsc(ICollection<TerminalOscEvent> events)
    {
        switch (_oscKind)
        {
            case OscKind.ProgramStatus:
                if (_statusLength == 1 && _statusBuffer[0] == (byte)'?')
                {
                    events.Add(TerminalOscEvent.ProgramStatusQuery);
                }
                else if (_statusLength > 0)
                {
                    var body = Encoding.UTF8.GetString(_statusBuffer, 0, _statusLength);
                    if (body.Length is > 0 and <= ProgramStatusLimit)
                        events.Add(TerminalOscEvent.ProgramStatusReport(body));
                }
                break;
            case OscKind.Color:
                events.Add(new(TerminalOscEventKind.Colors, _oscCode + ";" + Encoding.UTF8.GetString(_statusBuffer, 0, _statusLength)));
                break;
            case OscKind.Title:
            {
                var chars = _titleChars!;
                if (_titleLength < TitleLimit)
                {
                    _titleDecoder!.Convert([], chars.AsSpan(_titleLength), flush: true, out _, out var flushed, out _);
                    _titleLength += flushed;
                }
                var length = Math.Min(_titleLength, TitleLimit);
                events.Add(TerminalOscEvent.TitleChanged(length == 0 ? "" : new string(chars, 0, length)));
                break;
            }
        }
        AbortOsc();
    }
}
