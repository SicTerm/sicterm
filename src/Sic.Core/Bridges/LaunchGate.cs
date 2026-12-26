namespace Sic.Core.Bridges;

/// <summary>What the shell's process says on its status pipe before it is the shell. The last two are followed by an errno, four bytes little-endian.</summary>
internal enum GateFrame : byte
{
    /// <summary>It is up, has closed off its descriptors, and waits to be released.</summary>
    Waiting = 1,
    /// <summary>The next thing it does is become the shell; the pipe closing after this, and only after this, is the shell running.</summary>
    Starting = 2,
    /// <summary>It could not become the shell.</summary>
    Failed = 3,
    /// <summary>It could not keep the shell from getting its pipes, so it does not go on.</summary>
    Unprotected = 4
}

internal enum GateState { Started, NotRun, Unprotected, NoTerminal, Broken, Unheard, Late }

/// <summary>How the start of a shell went; <paramref name="Error"/> is the errno, where there is one.</summary>
internal readonly record struct GateResult(GateState State, int Error = 0)
{
    /// <summary>What <c>sic run</c> exits with for a start that failed: a shell's own two codes when it is the shell that cannot run, else its own.</summary>
    public int ExitCode => State == GateState.NotRun ? Error == 2 ? LinuxRun.NotFound : LinuxRun.CannotRun : LinuxRun.BootstrapFailed;

    /// <param name="error">The errno's own words.</param>
    public string Describe(string shell, string error) => State switch
    {
        GateState.NotRun => shell + ": " + error,
        GateState.Unprotected => "The shell could not be closed off from its supervisor: " + error,
        GateState.NoTerminal => "The shell could not be given the terminal.",
        GateState.Unheard => "The shell's start could not be followed: " + error,
        GateState.Late => "The shell did not start within " + LaunchGate.Limit.TotalSeconds + " seconds.",
        _ => "The shell's process ended before it was the shell."
    };
}

/// <summary>The two pipes to a shell's process, as its supervisor has them.</summary>
internal interface IGatePipes
{
    /// <summary>
    /// Reads what the status pipe has, waiting up to <paramref name="wait"/>: the bytes read, 0 at its end and only there, else -1, with
    /// the errno in <paramref name="error"/> when it cannot be read and 0 there when nothing came.
    /// </summary>
    int Read(Span<byte> buffer, TimeSpan wait, out int error);

    /// <summary>Lets the process go on; false when it is not there to be told.</summary>
    bool Release();
}

/// <summary>
/// The supervisor's side of a shell's start. The process says each step before it takes it, so one that dies on the way is never taken for
/// a shell that runs, and all of it has one deadline by the monotonic clock.
/// </summary>
internal sealed class LaunchGate(IGatePipes pipes, TimeProvider? time = null)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly long _began = (time ?? TimeProvider.System).GetTimestamp();
    private GateResult? _failed;

    private TimeSpan Left => Limit - _time.GetElapsedTime(_began);

    /// <summary>Why nothing more is to be heard: the reading's own failure, or else that the process went.</summary>
    private GateResult Ended => _failed ?? new(GateState.Broken);

    /// <summary>Waits until the process is at the gate; null when it is, else why it is not.</summary>
    public GateResult? WaitReady() => Next() switch
    {
        (GateFrame.Waiting, _) => null,
        (GateFrame.Unprotected, var error) => new(GateState.Unprotected, error),
        _ => Ended
    };

    /// <summary>Lets it become the shell, and hears whether it has. Past the deadline it is not let go, nor taken for started.</summary>
    public GateResult Release()
    {
        if (Left <= TimeSpan.Zero) return new(GateState.Late);
        if (!pipes.Release()) return new(GateState.Broken);
        if (Next() is not (GateFrame.Starting, _)) return Ended;
        Span<byte> one = stackalloc byte[1];
        return Fill(one) switch
        {
            // The pipe closed with the process past every step of its own: it is the shell now.
            0 => new(Left > TimeSpan.Zero ? GateState.Started : GateState.Late),
            1 when one[0] == (byte)GateFrame.Failed && Error(out var error) => new(GateState.NotRun, error),
            _ => Ended
        };
    }

    /// <summary>The next frame; none, which is no frame's value, when there is none (<see cref="Ended"/>).</summary>
    private (GateFrame Frame, int Error) Next()
    {
        Span<byte> one = stackalloc byte[1];
        if (Fill(one) != 1) return default;
        var frame = (GateFrame)one[0];
        if (frame is not (GateFrame.Failed or GateFrame.Unprotected)) return (frame, 0);
        return Error(out var error) ? (frame, error) : default;
    }

    private bool Error(out int error)
    {
        Span<byte> bytes = stackalloc byte[4];
        var whole = Fill(bytes) == bytes.Length;
        error = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes);
        return whole;
    }

    /// <summary>Fills <paramref name="buffer"/>: its length, less at the pipe's end, or -1 past the deadline or when it cannot be read.</summary>
    private int Fill(Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            if (Left is var left && left <= TimeSpan.Zero) { _failed = new(GateState.Late); return -1; }
            var read = pipes.Read(buffer[total..], left, out var error);
            if (read == 0) return total;
            if (read > 0) total += read;
            else if (error != 0) { _failed = new(GateState.Unheard, error); return -1; }
        }
        return total;
    }

    /// <summary>A frame as the process writes it.</summary>
    public static byte[] Encode(GateFrame frame, int error = 0)
    {
        if (frame is not (GateFrame.Failed or GateFrame.Unprotected)) return [(byte)frame];
        var bytes = new byte[5];
        bytes[0] = (byte)frame;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), error);
        return bytes;
    }

    /// <summary>
    /// Has every descriptor but the terminal's three close when the process becomes the shell: all at once with
    /// <paramref name="closeRange"/>, or one at a time where the kernel cannot (before 5.11). 0 when that is so, else the errno. The status
    /// pipe, <paramref name="needed"/>, is set by itself in either case: were it left open, its closing would say nothing.
    /// </summary>
    /// <param name="closeOnExec">Sets one, giving 0 or the errno.</param>
    public static int Protect(Func<int> closeRange, Func<IEnumerable<int>> open, Func<int, int> closeOnExec, int needed)
    {
        const int notOpen = 9; // EBADF: closed since it was listed, as the list's own is.
        if (closeRange() != 0)
            foreach (var descriptor in open())
                if (descriptor > 2 && closeOnExec(descriptor) is not (0 or notOpen) and var error) return error;
        return closeOnExec(needed);
    }
}
