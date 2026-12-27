using System.Buffers;

namespace Sic.Core.Terminals;

/// <summary>
/// Counts in a program's output what may have changed how a paste goes in, or whether the program shows a screen of its own: bracketed pastes (DECSET 2004)
/// and the alternate screen (47, 1047, 1049) set or reset, one by one or with a reset of the terminal, soft (DECSTR) or full (RIS).
/// <para>
/// It is there to say that nothing changed, so it takes too much for a change rather than too little. Whatever xterm reads as one is counted: a sequence
/// begun with ESC [ or with the one character U+009B, with control characters or DEL in between, inside another string, or cut anywhere by a read. Some that
/// xterm drops as broken are counted too, and so is one that sets what is set already. One instance per output stream; not thread-safe.
/// </para>
/// </summary>
public sealed class PasteModeScanner
{
    private const byte Escape = 0x1B, Can = 0x18, Sub = 0x1A;
    // U+009B in UTF-8. No other character's bytes have these two in a row.
    private const byte Lead = 0xC2, Csi = 0x9B;

    private static readonly SearchValues<byte> Starts = SearchValues.Create([Escape, Lead]);

    private enum State { Ground, Escape, EscapeIntermediate, Csi }

    private State _state;
    private bool _lead, _private, _soft, _pasteMode;
    private int _number;

    /// <summary>How many there have been.</summary>
    public long Changes { get; private set; }

    public void Scan(ReadOnlySpan<byte> output)
    {
        for (var index = 0; index < output.Length; index++)
        {
            if (_state == State.Ground && !_lead)
            {
                var start = output[index..].IndexOfAny(Starts);
                if (start < 0) return;
                index += start;
            }
            Take(output[index]);
        }
    }

    private void Take(byte value)
    {
        var lead = _lead;
        _lead = value == Lead;
        if (lead && value == Csi) { Begin(); return; }
        if (value == Escape) { _state = State.Escape; return; }
        if (value is Can or Sub) { _state = State.Ground; return; }
        // Other control characters are carried out in the middle of a sequence, which goes on after them, and DEL is passed over. So are the bytes past
        // ASCII here: they end a sequence for xterm, unless they are no character at all, which its decoder leaves out.
        if (value is < 0x20 or >= 0x7F) return;
        switch (_state)
        {
            case State.Escape:
                if (value == (byte)'[') { Begin(); return; }
                if (value == (byte)'c') Changes++;
                _state = value < 0x30 ? State.EscapeIntermediate : State.Ground;
                break;
            case State.EscapeIntermediate:
                if (value >= 0x30) _state = State.Ground;
                break;
            case State.Csi:
                // No mode looked for has more digits; past them the number only stays too large.
                if (value is >= (byte)'0' and <= (byte)'9') { if (_number < 100_000) _number = _number * 10 + (value - '0'); return; }
                _pasteMode |= _number is 2004 or 47 or 1047 or 1049;
                _number = 0;
                _private |= value == (byte)'?';
                _soft |= value == (byte)'!';
                if (value < 0x40) return;
                if (value is (byte)'h' or (byte)'l' && _private && _pasteMode || value == (byte)'p' && _soft) Changes++;
                _state = State.Ground;
                break;
        }
    }

    private void Begin()
    {
        _state = State.Csi;
        _private = _soft = _pasteMode = false;
        _number = 0;
    }
}
