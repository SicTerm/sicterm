using System.Runtime.InteropServices;

namespace Sic.Core.Bridges;

/// <summary>What <see cref="VersionHold.Take"/> asks of the system.</summary>
public interface IVersionMark
{
    /// <summary>Opens the mark, which may not be a link. <c>Absent</c> only when there is certainly none.</summary>
    (SafeHandle? Mark, bool Absent) Open(string path);
    /// <summary>Holds it with whoever else does; false when another holds it alone, or it cannot be held.</summary>
    bool TryShare(SafeHandle mark);
    /// <summary>Whether the mark that was opened is the one that is there now.</summary>
    bool IsAt(SafeHandle mark, string path);
    bool Exists(string path);
}

/// <summary>
/// A bridge's or a pane's hold on the installed version it runs from, for as long as it runs: an installer that would mend or remove the
/// version holds its mark alone, and cannot while anyone has this. The other way round it is refused, and nothing may be started then: the
/// files are being changed. A copy without a mark, which no installer put there, needs no hold and is not refused.
/// </summary>
public sealed class VersionHold : IDisposable
{
    public const string MarkName = ".sicterm-owned";
    public const string Refusal = "The Linux helper is being repaired or removed.";

    private readonly SafeHandle? _mark;

    private VersionHold(SafeHandle? mark, bool refused) => (_mark, IsRefused) = (mark, refused);

    public bool IsRefused { get; }

    /// <summary>Whether there is a mark, and it is held.</summary>
    public bool IsHeld => _mark is not null;

    /// <param name="program">The path this process was started from.</param>
    public static VersionHold Take(string? program, IVersionMark system)
    {
        if (program is null || program.LastIndexOf('/') is var end && end < 0) return new(null, refused: false);
        var path = program[..end] + "/" + MarkName;
        var (mark, absent) = system.Open(path);
        // No mark, and no program any more either: the version was taken out as this started.
        if (mark is null) return new(null, refused: !absent || !system.Exists(program));
        // Held, but no longer the one that is there: taken out between the two.
        if (system.TryShare(mark) && system.IsAt(mark, path)) return new(mark, refused: false);
        mark.Dispose();
        return new(null, refused: true);
    }

    public void Dispose() => _mark?.Dispose();
}
