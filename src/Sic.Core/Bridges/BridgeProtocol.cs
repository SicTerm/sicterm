using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

/// <summary>What a frame carries; the values are the wire's.</summary>
public enum BridgeFrameType : byte { Hello = 1, Ready = 2, Open = 3, Data = 4, Fin = 5, Reset = 6, Window = 7, Ping = 8, Pong = 9, GoAway = 10 }

/// <summary>Which end of a bridge this is. Windows opens the odd streams, Linux the even ones.</summary>
public enum BridgeSide { Windows, Linux }

/// <summary>One frame. The payload is the reader's own buffer, good until the next frame is read.</summary>
public readonly record struct BridgeFrame(BridgeFrameType Type, uint StreamId, ReadOnlyMemory<byte> Payload);

/// <summary>A frame's header, checked (<see cref="BridgeProtocol.ParseHeader"/>).</summary>
public readonly record struct BridgeHeader(BridgeFrameType Type, uint StreamId, int Length);

/// <summary>The far end sent what the protocol does not allow. The connection cannot go on: where the next frame starts is no longer known.</summary>
public sealed class BridgeProtocolException(string message) : IOException(message);

/// <summary>A bridge that will not be used: the far end refused, or is another version, another user's or another connection's.</summary>
public sealed class BridgeRefusedException(string reason, string message) : IOException(message)
{
    /// <summary>One of <see cref="BridgeReason"/>, or the far end's own word.</summary>
    public string Reason { get; } = reason;
}

/// <summary>Why a stream was reset or a connection is ending.</summary>
public static class BridgeReason
{
    public const string ProtocolError = "protocol_error";
    public const string Busy = "busy";
    public const string Cancelled = "cancelled";
    public const string Closed = "closed";
    public const string GoingAway = "going_away";
    public const string Unsupported = "unsupported";
    public const string Disconnected = "disconnected";
    public const string Incompatible = "incompatible";
    /// <summary>Another bridge of the same SicTerm holds the distribution's socket.</summary>
    public const string InstanceBusy = "instance_busy";
    /// <summary>No folder for the socket is private to the user, or its path is too long.</summary>
    public const string UnsafeSocket = "unsafe_socket";
}

/// <summary>What a stream is for: the <c>kind</c> of its OPEN, and, for those Linux opens, the first line of a local socket connection.</summary>
public static class BridgeKind
{
    public const string Team = "team";
    public const string Redeem = "redeem";
    public const string Supervisor = "supervisor";
    public const string Stat = "stat";
    /// <summary>Which agents the host has (<see cref="Agents.LinuxAgentProbe"/>).</summary>
    public const string Probe = "probe";
    /// <summary>What an agent's history there holds that the catalog does not, and what the catalog holds that it does not.</summary>
    public const string HistoryScan = "history-scan";
    /// <summary>One conversation there: whether it can be resumed, its end, or which one a start began.</summary>
    public const string TranscriptRead = "transcript-read";
    /// <summary>Whether conversations are gone from an agent's history there, asked right before SicTerm forgets them.</summary>
    public const string RemovalVerify = "removal-verify";
    /// <summary>What an agent's own files there, or its own usage command, say of a session's context window, of its plan, or of a light terminal it can be told of (<see cref="UsageRequests"/>).</summary>
    public const string UsageRead = "usage-read";
    /// <summary>What a status line in a pane there says of its agent's plan and context.</summary>
    public const string StatusLine = "statusline";
    /// <summary>A search of SicTerm's catalog, a conversation of it or the plans' limits, asked by a <c>sic</c> there.</summary>
    public const string Catalog = "catalog";
    /// <summary>One thing done or read there for a sub-agent of a pane of this SicTerm's: its folder, its brief, its worktree, its transcript, or whether its sandbox holds (<see cref="HostWork"/>).</summary>
    public const string Host = "host";

    /// <summary>The only side that may open a stream of <paramref name="kind"/>; null for a kind this build does not know.</summary>
    public static BridgeSide? Opener(string kind) => kind switch
    {
        Team or Redeem or Supervisor or StatusLine or Catalog => BridgeSide.Linux,
        Stat or Probe or HistoryScan or TranscriptRead or RemovalVerify or Host or UsageRead => BridgeSide.Windows,
        _ => null
    };
}

/// <summary>Windows' first frame. It names no host: that is the transport's to know.</summary>
public sealed record BridgeHello(string Generation, string Instance, string Product, int TeamProtocol, int Window, int MaxStreams)
{
    /// <summary>What the far end must be able to do, beyond version 1; it refuses a word it does not know.</summary>
    public IReadOnlyList<string>? Required { get; init; }
}

/// <summary>Linux' answer to HELLO.</summary>
public sealed record BridgeReady(string Generation, string Product, int TeamProtocol, uint Uid, string Socket, IReadOnlyList<string> Features);

/// <summary>
/// Opens a stream. <paramref name="Uid"/> and <paramref name="Pid"/> are the local connection's peer as Linux' kernel gives them to the
/// bridge; <paramref name="Path"/> is a stat's.
/// </summary>
/// <param name="Above">For a <see cref="BridgeKind.StatusLine"/>, the processes that peer runs under, the nearest first, as the bridge read them from the kernel.</param>
/// <param name="Agent">The nearest of them that is not a shell.</param>
public sealed record BridgeOpen(string Kind, uint? Uid = null, int? Pid = null, string? Path = null, IReadOnlyList<int>? Above = null, int? Agent = null);

/// <summary>Why a stream was reset or the connection ends: a word of <see cref="BridgeReason"/>, and a sentence when there is one.</summary>
public sealed record BridgeReasonMessage(string Reason, string? Message = null);

/// <summary>The answer to a <see cref="BridgeKind.Stat"/> stream: what is at the path, and where its links lead.</summary>
public sealed record BridgeStat(string Found, string? Resolved = null)
{
    public const string Folder = "folder", File = "file", Missing = "missing", Unavailable = "unavailable";
}

/// <summary>
/// Version 1 of the bridge between SicTerm and <c>sic bridge</c> on another host: many byte streams, with flow control, over one pair of
/// pipes. Windows writes eight bytes naming the version and Linux echoes them; then each side writes frames, a header of twelve bytes
/// (payload length, stream, type, flags, two reserved bytes; little-endian) and up to 64 KiB. Stream 0 is the connection's own. This
/// class is the wire alone; <see cref="BridgeMux"/> is the connection.
/// </summary>
public static class BridgeProtocol
{
    public const int Version = 1;
    public const int HeaderSize = 12;
    public const int MaxPayload = 65_536;
    /// <summary>The most a control frame's JSON may take.</summary>
    public const int MaxControlJson = 16 * 1024;
    /// <summary>The most a RESET's or GOAWAY's JSON may take.</summary>
    public const int MaxReason = 1024;
    public const int MaxStreams = 64;
    /// <summary>What a stream may have on its way in one direction: the credit it starts with, and the most it ever has.</summary>
    public const int Window = 256 * 1024;
    /// <summary>How much an application reads before the sender is given it back.</summary>
    public const int WindowReturn = 64 * 1024;
    public const int MaxQueued = 16 * 1024 * 1024;
    public const int MaxControlQueue = 128 * 1024;
    public const int WindowSize = 4, PingSize = 12, PongSize = 28;

    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>What a Linux bridge of this build does, and what Windows needs of it.</summary>
    public static readonly IReadOnlyList<string> Features = ["team", "run", "clock", "stat", "agents", "catalog", "statusline", "host", "usage"];

    /// <summary><c>SICB</c>, the major and the minor version, and two reserved bytes.</summary>
    public static ReadOnlySpan<byte> Preface => [0x53, 0x49, 0x43, 0x42, Version, 0, 0, 0];

    // Names in camel case, a field left out when it has no value, a repeated one refused, and no deeper than any message is.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowDuplicateProperties = false, MaxDepth = 8,
        NumberHandling = JsonNumberHandling.Strict, PropertyNameCaseInsensitive = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    /// <summary>A control message as its JSON; over <paramref name="limit"/> bytes it is refused here rather than by the far end.</summary>
    public static byte[] Serialize<T>(T message, int limit = MaxControlJson)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        return bytes.Length <= limit ? bytes : throw new ArgumentException("The message is longer than " + limit + " bytes.", nameof(message));
    }

    /// <exception cref="BridgeProtocolException">Not JSON, not the message's shape, or without one of its fields.</exception>
    public static T Deserialize<T>(ReadOnlySpan<byte> payload) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(payload, Json) ?? throw new BridgeProtocolException("A " + typeof(T).Name + " with nothing in it."); }
        // The exception's own words can hold what was sent.
        catch (JsonException) { throw new BridgeProtocolException("A " + typeof(T).Name + " that cannot be read."); }
    }

    /// <summary>A reason cut to what a RESET or GOAWAY may carry.</summary>
    internal static byte[] SerializeReason(string reason, string? message)
    {
        if (message is { Length: > 150 }) message = message[..150];
        return Serialize(new BridgeReasonMessage(reason, message), MaxReason);
    }

    public static void WriteHeader(Span<byte> destination, BridgeFrameType type, uint stream, int length)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)length);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], stream);
        destination[8] = (byte)type;
        destination[9] = destination[10] = destination[11] = 0;
    }

    public static byte[] Encode(BridgeFrameType type, uint stream, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[HeaderSize + payload.Length];
        WriteHeader(frame, type, stream, payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderSize));
        ParseHeader(frame);
        return frame;
    }

    /// <summary>Reads and checks a header, before anything is allocated for what follows it.</summary>
    /// <exception cref="BridgeProtocolException">A length, stream, type or flag version 1 does not have.</exception>
    public static BridgeHeader ParseHeader(ReadOnlySpan<byte> header)
    {
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var stream = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        var type = (BridgeFrameType)header[8];
        if (length > MaxPayload) throw new BridgeProtocolException("A frame of " + length + " bytes.");
        if (header[9] != 0) throw new BridgeProtocolException("A frame with flags.");
        if (header[10] != 0 || header[11] != 0) throw new BridgeProtocolException("A frame with its reserved bytes set.");
        var size = (int)length;
        var fits = type switch
        {
            BridgeFrameType.Hello or BridgeFrameType.Ready or BridgeFrameType.Open => size is > 0 and <= MaxControlJson,
            BridgeFrameType.Data => size > 0,
            BridgeFrameType.Fin => size == 0,
            BridgeFrameType.Reset or BridgeFrameType.GoAway => size is > 0 and <= MaxReason,
            BridgeFrameType.Window => size == WindowSize,
            BridgeFrameType.Ping => size == PingSize,
            BridgeFrameType.Pong => size == PongSize,
            _ => throw new BridgeProtocolException("A frame of unknown type " + header[8] + ".")
        };
        if (!fits) throw new BridgeProtocolException("A " + type + " frame of " + size + " bytes.");
        var connection = type is BridgeFrameType.Hello or BridgeFrameType.Ready or BridgeFrameType.Ping or BridgeFrameType.Pong or BridgeFrameType.GoAway;
        if (connection != (stream == 0)) throw new BridgeProtocolException("A " + type + " frame on stream " + stream + ".");
        return new(type, stream, size);
    }

    /// <summary>Whether <paramref name="side"/> opens the streams of this number.</summary>
    public static bool Opens(BridgeSide side, uint stream) => stream != 0 && (stream % 2 == 1) == (side == BridgeSide.Windows);

    /// <summary>A generation's name: 128 random bits, new for every physical connection.</summary>
    public static string NewGeneration() => TeamIds.NewToken();

    /// <summary>Whether <paramref name="text"/> is <paramref name="length"/> lowercase hexadecimal digits.</summary>
    internal static bool IsHex(string? text, int length) => text is not null && text.Length == length && text.All(char.IsAsciiHexDigitLower);

    /// <summary>
    /// Reads the eight bytes a connection starts with. The two ends must speak the same major version; a newer minor one adds only what
    /// an older end may ignore.
    /// </summary>
    public static async Task ReadPrefaceAsync(Stream stream, CancellationToken cancellationToken)
    {
        var preface = new byte[Preface.Length];
        if (await stream.ReadAtLeastAsync(preface, preface.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < preface.Length)
            throw new BridgeRefusedException(BridgeReason.Disconnected, "The bridge ended before it said its version.");
        if (!preface.AsSpan(0, 4).SequenceEqual(Preface[..4])) throw new BridgeRefusedException(BridgeReason.Incompatible, "What answered is not a SicTerm bridge.");
        if (preface[4] != Version) throw new BridgeRefusedException(BridgeReason.Incompatible, "The bridge speaks protocol " + preface[4] + "; this SicTerm speaks " + Version + ".");
        if (preface[6] != 0 || preface[7] != 0) throw new BridgeRefusedException(BridgeReason.Incompatible, "The bridge's version has its reserved bytes set.");
    }

    /// <exception cref="BridgeProtocolException">A field that cannot be what it says.</exception>
    public static void Check(BridgeHello hello)
    {
        if (!IsHex(hello.Generation, 32)) throw new BridgeProtocolException("A HELLO without a generation.");
        if (!UnixSocketPaths.IsInstance(hello.Instance)) throw new BridgeProtocolException("A HELLO without an instance.");
        if (hello.Product.Length is 0 or > 64) throw new BridgeProtocolException("A HELLO without a version.");
        if (hello.Window is < MaxPayload or > Window) throw new BridgeProtocolException("A HELLO with a window of " + hello.Window + ".");
        if (hello.MaxStreams is < 1 or > MaxStreams) throw new BridgeProtocolException("A HELLO with " + hello.MaxStreams + " streams.");
    }

    /// <summary>
    /// Whether Linux can serve <paramref name="hello"/>. The versions must match exactly: SicTerm installs the <c>sic</c> it came with, so
    /// any other is one to repair, not to make do with.
    /// </summary>
    public static BridgeRefusedException? Refusal(BridgeHello hello, string product)
    {
        if (hello.TeamProtocol != TeamProtocol.Version) return new(BridgeReason.Incompatible, "SicTerm speaks team protocol " + hello.TeamProtocol + "; this sic speaks " + TeamProtocol.Version + ".");
        if (hello.Product != product) return new(BridgeReason.Incompatible, "SicTerm is " + hello.Product + "; this sic is " + product + ".");
        return hello.Required?.FirstOrDefault(feature => !Features.Contains(feature)) is { } unknown ? new(BridgeReason.Unsupported, "This sic does not know the feature " + unknown + ".") : null;
    }

    /// <summary>Whether Windows can use the bridge that answered <paramref name="hello"/> with <paramref name="ready"/>, as the user <paramref name="uid"/> when that is known.</summary>
    public static BridgeRefusedException? Refusal(BridgeHello hello, BridgeReady ready, uint? uid)
    {
        if (ready.Generation != hello.Generation) return new(BridgeReason.Incompatible, "The bridge answered for another connection.");
        if (ready.Product != hello.Product) return new(BridgeReason.Incompatible, "The bridge is " + ready.Product + "; SicTerm is " + hello.Product + ".");
        if (ready.TeamProtocol != hello.TeamProtocol) return new(BridgeReason.Incompatible, "The bridge speaks team protocol " + ready.TeamProtocol + "; SicTerm speaks " + hello.TeamProtocol + ".");
        if (uid is { } expected && ready.Uid != expected) return new(BridgeReason.Incompatible, "The bridge runs as user " + ready.Uid + ", not as " + expected + ".");
        if (!UnixSocketPaths.IsSocketOf(ready.Socket, hello.Instance)) return new(BridgeReason.Incompatible, "The bridge's socket is not where it belongs.");
        return Features.FirstOrDefault(feature => !ready.Features.Contains(feature)) is { } missing ? new(BridgeReason.Incompatible, "The bridge does not have the feature " + missing + ".") : null;
    }

    /// <summary>Whether a stat may ask about <paramref name="path"/>: a full path as SicTerm keeps one, of a length Linux takes.</summary>
    public static bool IsStatPath(string? path) => path is not null && HostPath.NormalizePosix(path) == path && Encoding.UTF8.GetByteCount(path) < 4096;
}

/// <summary>Reads frames off a stream, one at a time, into one buffer that grows to the largest payload seen.</summary>
public sealed class BridgeFrameReader(Stream stream)
{
    private readonly byte[] _header = new byte[BridgeProtocol.HeaderSize];
    private byte[] _payload = [];

    /// <summary>The next header; null when the stream ended between two frames.</summary>
    /// <exception cref="EndOfStreamException">The stream ended inside the header.</exception>
    public async ValueTask<BridgeHeader?> ReadHeaderAsync(CancellationToken cancellationToken)
    {
        var read = await stream.ReadAtLeastAsync(_header, _header.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        return read == _header.Length ? BridgeProtocol.ParseHeader(_header) : throw new EndOfStreamException("The bridge ended partway through a frame.");
    }

    /// <summary>The payload <paramref name="header"/> announced.</summary>
    /// <exception cref="EndOfStreamException">The stream ended before all of it.</exception>
    public async ValueTask<BridgeFrame> ReadPayloadAsync(BridgeHeader header, CancellationToken cancellationToken)
    {
        if (_payload.Length < header.Length) _payload = new byte[Math.Min(BridgeProtocol.MaxPayload, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(header.Length, 1024)))];
        var payload = _payload.AsMemory(0, header.Length);
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new(header.Type, header.StreamId, payload);
    }

    /// <summary>The next frame; null when the stream ended between two.</summary>
    public async ValueTask<BridgeFrame?> ReadAsync(CancellationToken cancellationToken) =>
        await ReadHeaderAsync(cancellationToken).ConfigureAwait(false) is { } header ? await ReadPayloadAsync(header, cancellationToken).ConfigureAwait(false) : null;
}
