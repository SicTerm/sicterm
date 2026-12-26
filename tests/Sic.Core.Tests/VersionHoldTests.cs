using Microsoft.Win32.SafeHandles;
using Sic.Core.Bridges;
using System.Runtime.InteropServices;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>Whether a bridge or a pane may start from the installed version it is in, with the system's answers given by the test.</summary>
public sealed class VersionHoldTests
{
    private const string Program = "/home/me/.local/share/sicterm/0.9.80/sic", Mark = "/home/me/.local/share/sicterm/0.9.80/.sicterm-owned";

    private sealed class Marks : IVersionMark
    {
        public bool Absent, Locked, Replaced, Gone;
        public bool Opens = true;
        public readonly List<string> Opened = [];
        public readonly SafeFileHandle Handle = new(IntPtr.Zero, ownsHandle: false);
        public (SafeHandle? Mark, bool Absent) Open(string path) { Opened.Add(path); return Absent || !Opens ? (null, Absent) : (Handle, false); }
        public bool TryShare(SafeHandle mark) => !Locked;
        public bool IsAt(SafeHandle mark, string path) => !Replaced && path == Mark;
        public bool Exists(string path) => !Gone;
    }

    [Fact]
    public void AnInstalledVersion_IsHeldForAsLongAsItRuns()
    {
        var marks = new Marks();
        var hold = VersionHold.Take(Program, marks);
        Assert.Equal((true, false), (hold.IsHeld, hold.IsRefused));
        Assert.Equal([Mark], marks.Opened);
        Assert.False(marks.Handle.IsClosed);
        hold.Dispose();
        Assert.True(marks.Handle.IsClosed);
    }

    [Fact]
    public void ACopyWithoutAMark_NeedsNoHold_AndIsNotRefused()
    {
        using var hold = VersionHold.Take("/tmp/publish/sic", new Marks { Absent = true });
        Assert.Equal((false, false), (hold.IsHeld, hold.IsRefused));
        using var unnamed = VersionHold.Take(null, new Marks());
        Assert.Equal((false, false), (unnamed.IsHeld, unnamed.IsRefused));
    }

    [Fact]
    public void AMarkThatIsHeldAlone_IsARepairOrARemoval_AndRefusesTheStart()
    {
        var marks = new Marks { Locked = true };
        using var hold = VersionHold.Take(Program, marks);
        Assert.Equal((false, true), (hold.IsHeld, hold.IsRefused));
        Assert.True(marks.Handle.IsClosed);
    }

    [Fact]
    public void AMarkThatCannotBeOpened_IsNotTakenForNone()
    {
        using var hold = VersionHold.Take(Program, new Marks { Opens = false });
        Assert.Equal((false, true), (hold.IsHeld, hold.IsRefused));
    }

    [Fact]
    public void AVersionTakenOutAsItStarts_IsRefused()
    {
        // Between the mark's opening and its lock.
        var marks = new Marks { Replaced = true };
        using var hold = VersionHold.Take(Program, marks);
        Assert.Equal((false, true), (hold.IsHeld, hold.IsRefused));
        Assert.True(marks.Handle.IsClosed);
        // Before the mark was looked for.
        using var late = VersionHold.Take(Program + " (deleted)", new Marks { Absent = true, Gone = true });
        Assert.Equal((false, true), (late.IsHeld, late.IsRefused));
    }
}
