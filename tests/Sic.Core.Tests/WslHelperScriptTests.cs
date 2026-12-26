using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Sic.Core.Hosts;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>For a test that needs Git for Windows' shell. Skipped, and said to be, on a PC without it.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GitShellFactAttribute : FactAttribute
{
    internal static string? Bin { get; } = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\Programs" }
        .Select(folder => folder + @"\Git\usr\bin").FirstOrDefault(bin => File.Exists(bin + @"\dash.exe") && File.Exists(bin + @"\perl.exe"));

    public GitShellFactAttribute() { if (Bin is null) Skip = "Git for Windows' shell is not on this PC."; }
}

/// <summary>
/// The installer's scripts themselves, run by the shell Git for Windows brings, in folders of this PC's: real files, links and sockets.
/// Three things that system has not are stood in for: permissions, which a test sets for a path and which otherwise are what the scripts'
/// mask gives, with the group and the access list; the account files, which are missing unless a test writes them; and <c>flock</c>, which says that a mark is held when the test has it so. No distribution is asked for anything. The tests
/// are in several classes because each script runs dozens of programs, and classes run side by side.
/// </summary>
public abstract class WslHelperScriptRig : IDisposable
{
    protected const string Mine = "0123456789abcdef0123", Other = "aaaaaaaaaaaaaaaaaaaa", Version = "0.9.80";
    /// <summary>What the program unpacks as it starts, as .NET lays it out: a folder for the build, and its one library.</summary>
    protected const string Library = "extract/sic/liJZYNH824lF/libe_sqlite3.so";
    protected const string Program = "#!/bin/sh\nmkdir -p \"$DOTNET_BUNDLE_EXTRACT_BASE_DIR/sic/liJZYNH824lF\" && echo library >\"$DOTNET_BUNDLE_EXTRACT_BASE_DIR/sic/liJZYNH824lF/libe_sqlite3.so\" || exit 1\n[ \"$1\" = --version ] && echo \"sic 0.9.80\" || echo '{}'\n";
    protected static readonly string Digest = Sum(Program);
    private readonly string _folder = Directory.CreateTempSubdirectory("sic-sh-").FullName;

    protected WslHelperScriptRig()
    {
        foreach (var name in new[] { "bin", "home", "run" }) Directory.CreateDirectory(Path.Combine(_folder, name));
        Write("bin/stat", """
            #!/bin/dash
            for path; do :; done
            case " $* " in *%a*) ;; *) exec /usr/bin/stat "$@" ;; esac
            [ -e "$path" ] || [ -L "$path" ] || exit 1
            mode=600; [ ! -d "$path" ] || mode=700; [ "${path##*/}" != sic ] || mode=755
            while read -r set at; do [ "$at" != "$path" ] || mode=$set; done <"$RIG/modes"
            gid=0; [ ! -e "$RIG/gid" ] || read -r gid <"$RIG/gid"
            case "$*" in *%g*) echo "$(/usr/bin/stat -c %u -- "$path") $mode $gid" ;; *%u*) echo "$(/usr/bin/stat -c %u -- "$path") $mode" ;; *) echo "$mode" ;; esac
            """);
        // What ls puts after a folder's mode: a + for an access list.
        Write("bin/ls", """
            #!/bin/dash
            [ "$1" = -ld ] && [ -e "$RIG/list" ] || exec /usr/bin/ls "$@"
            read -r mark <"$RIG/list"
            echo "drwxrwxr-x$mark 2 me me 4096 Jan  1 00:00 $3"
            """);
        Write("bin/chmod", "#!/bin/dash\necho \"$1 $3\" >>\"$RIG/modes\"\n");
        Write("bin/flock", "#!/bin/dash\n[ \"$1\" != -n ] || [ ! -e \"$RIG/held\" ]\n");
        // The step a test has the script die at, among those that change something, as if its distribution had been stopped.
        foreach (var name in new[] { "mv", "rm" }) Write("bin/" + name, "#!/bin/dash\nif [ -e \"$RIG/die\" ]; then read -r n <\"$RIG/die\"; echo $((n - 1)) >\"$RIG/die\"; [ \"$n\" != 0 ] || { kill -9 \"$PPID\"; exit 1; }; fi\nexec /usr/bin/" + name + " \"$@\"\n");
        Write("modes", "");
        // Its folders are named as that shell has them, and nothing of them is in a command line of Windows'.
        Write("run.sh", """
            PATH=/usr/bin:/bin
            RIG=$(cd "${0%/*}" && pwd) || exit 99
            HOME=$RIG/home XDG_RUNTIME_DIR=$RIG/run PATH=$RIG/bin:/usr/bin:/bin MSYS=winsymlinks:lnk
            export RIG HOME XDG_RUNTIME_DIR PATH MSYS
            script=$(cat "$RIG/script")
            [ "$1" != setup ] || { cd "$RIG" && exec dash -c "$script"; }
            exec dash -c "$script" sicterm "$(id -u)" "$HOME" "$@"
            """);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>Does the cases side by side, on threads of their own: each waits for one program after another, and would keep the pool's from the tests beside these.</summary>
    internal static void SideBySide(int cases, Action<int> work)
    {
        var next = -1;
        Task.WaitAll([.. Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() => { for (int at; (at = Interlocked.Increment(ref next)) < cases;) work(at); },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))]);
    }

    private static string Sum(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private void Write(string name, string text) => WriteAsIs(name, text.ReplaceLineEndings("\n"));
    protected void WriteAsIs(string name, string text) => File.WriteAllText(Path.Combine(_folder, name), text);

    protected (int Code, string[] Fields, string Error) Run(string script, string? input, params string[] arguments)
    {
        Write("script", script.Replace("/etc/passwd", "\"$RIG/passwd\"", StringComparison.Ordinal).Replace("/etc/group", "\"$RIG/group\"", StringComparison.Ordinal));
        var start = new ProcessStartInfo(GitShellFactAttribute.Bin + @"\dash.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[])[Path.Combine(_folder, "run.sh").Replace('\\', '/'), .. arguments]) start.ArgumentList.Add(argument);
        // The same whatever the tests were started from: Git's own shell has its programs on PATH and settings of its own, PowerShell has neither.
        start.Environment["PATH"] = Environment.SystemDirectory;
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("MSYS", StringComparison.OrdinalIgnoreCase) || name is "BASH_ENV" or "ENV" or "HOME" or "POSIXLY_CORRECT").ToArray()) start.Environment.Remove(name);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try { process.StandardInput.Write(input ?? ""); process.StandardInput.Close(); } catch (IOException) { }
        if (!process.WaitForExit(60_000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("The script did not end."); }
        return (process.ExitCode, output.GetAwaiter().GetResult().Split('\0')[..^1], error.GetAwaiter().GetResult().Trim());
    }

    /// <summary>Prepares the folders with the shell's own commands, from the rig's folder.</summary>
    protected void Setup(string commands) => Assert.Equal((0, ""), Run("set -e\nroot=home/.local/share/sicterm\n" + commands, null, "setup") is var done ? (done.Code, done.Error) : default);
    protected string Look(string commands) { Setup("{ " + commands + "\n} >said"); return File.ReadAllText(Path.Combine(_folder, "said")).Trim().ReplaceLineEndings(" "); }

    protected (int Code, string[] Fields, string Error) Check() => Run(WslHelperScripts.Check, null, Mine, Version, Digest);
    protected string Staged()
    {
        var staged = Run(WslHelperScripts.Stage, Program, Mine, Version, Digest, Program.Length.ToString());
        Assert.Equal((0, ""), (staged.Code, staged.Error));
        Assert.Equal("sic " + Version, staged.Fields[1]);
        return staged.Fields[0];
    }
    protected (int Code, string[] Fields, string Error) Commit(string stage, string instance = Mine) => Run(WslHelperScripts.Commit, null, instance, Version, Digest, stage);
    protected (int Code, string[] Fields, string Error) Remove(string instance = Mine) => Run(WslHelperScripts.Remove, null, instance);
    protected void Install() => Assert.Equal((0, "installed"), Commit(Staged()) is var done ? (done.Code, string.Concat(done.Fields)) : default);
}

public sealed class WslHelperInstalledTests : WslHelperScriptRig
{
    [GitShellFact]
    public void InstalledFoundAndRemoved_NothingIsLeft()
    {
        Assert.Equal(["absent", ""], Check().Fields);
        Install();
        Assert.Equal(["whole", Version], Check().Fields);
        Assert.Equal((0, "installed"), Commit("", Other) is var second ? (second.Code, string.Concat(second.Fields)) : default);
        Setup($"mkdir -p run/sicterm/{Mine} && cd run/sicterm/{Mine} && : >lock && perl -MIO::Socket::UNIX -e 'IO::Socket::UNIX->new(Local=>$_,Listen=>1) or die for @ARGV' c.sock r0123456789ab.sock");
        Assert.Equal(0, Remove().Code);
        Assert.Equal("0.9.80 " + Other, Look("cd $root; ls -d 0*; ls owners; ls ../../../../run"));
        Assert.Equal(0, Remove(Other).Code);
        Assert.Equal("", Look("ls -A home/.local/share; ls run"));
        Assert.Equal(0, Remove(Other).Code);
    }

    [GitShellFact]
    public void AVersionThatHoldsMore_OrHasNoMark_StaysWhole()
    {
        Install();
        Setup($"echo notes >$root/{Version}/notes");
        Assert.Equal(31, Remove().Code);
        Assert.Equal("extract notes sic sic.sha256", Look("ls $root/" + Version));
        Setup($"rm $root/{Version}/notes $root/{Version}/.sicterm-owned");
        Assert.Equal(31, Remove().Code);
        Assert.Equal("extract sic sic.sha256", Look("ls $root/" + Version));
    }
}

public sealed class WslHelperRecordTests : WslHelperScriptRig
{
    [GitShellFact]
    public void Records_AreRead_AndRemoved_OnlyWhereNobodyElseCouldHavePutThem()
    {
        Install();
        Setup("mv $root/owners home/owners; ln -s \"$PWD/home/owners\" $root/owners");
        Assert.Equal(21, Check().Code);
        var linked = Remove();
        Assert.Equal(31, linked.Code);
        Assert.EndsWith("/owners", linked.Error);
        Assert.Equal(Version, Look("cat home/owners/" + Mine));
        Setup("rm $root/owners; mv home/owners $root/owners");
        // A record that cannot be read for sure may name the version, which stays.
        Setup($"ln -s \"$PWD/home/nowhere\" $root/owners/{Other}");
        var unsure = Remove();
        Assert.Equal(31, unsure.Code);
        Assert.EndsWith(Other, unsure.Error);
        Assert.Equal("sic", Look($"cd $root/{Version}; ls sic"));
        Setup($"rm $root/owners/{Other}");
        Assert.Equal(0, Remove().Code);
        Assert.Equal("", Look("ls -A home/.local/share"));
    }

    [GitShellFact]
    public void AVersionThatRuns_IsNeitherMendedNorRemoved()
    {
        Install();
        Setup($"echo damaged >>$root/{Version}/sic; touch held");
        var before = Look($"cat $root/{Version}/sic | sha256sum");
        Assert.Equal(27, Commit(Staged()).Code);
        Assert.Equal(27, Remove().Code);
        Assert.Equal(before, Look($"cat $root/{Version}/sic | sha256sum"));
    }
}

public sealed class WslHelperSocketTests : WslHelperScriptRig
{
    [GitShellFact]
    public void SocketsGo_OnlyFromAFolderThatHoldsNothingElse()
    {
        var at = "run/sicterm/" + Mine;
        void Refused(string setup, string named)
        {
            Setup($"rm -rf run home/elsewhere; mkdir -p {at} home/elsewhere; : >{at}/lock; perl -MIO::Socket::UNIX -e 'IO::Socket::UNIX->new(Local=>shift,Listen=>1) or die' {at}/c.sock; {setup}");
            var before = Look("find run home/elsewhere | sort");
            var refused = Remove();
            Assert.Equal(31, refused.Code);
            Assert.EndsWith(named, refused.Error);
            Assert.Equal(before, Look("find run home/elsewhere | sort"));
        }
        // By its name a socket, and a file.
        Refused($"echo precious >{at}/r0123456789ab.sock", Mine);
        Refused($"ln -s \"$PWD/home/elsewhere\" {at}/r0123456789ab.sock", Mine);
        Refused($"echo precious >{at}/notes", Mine);
        // A socket, by a name no launch has: not twelve digits, or not such digits as a launch's.
        foreach (var name in new[] { "rnotalaunchid", "r0123456789AB", "r0123456789a", "r0123456789abc", "r0123456789a_" })
            Refused($"perl -MIO::Socket::UNIX -e 'IO::Socket::UNIX->new(Local=>shift,Listen=>1) or die' {at}/{name}.sock", Mine);
        // A link where the folder is, or one it is in.
        Refused($"mv {at} home/elsewhere/real; ln -s \"$PWD/home/elsewhere/real\" {at}", Mine);
        Refused("mv run/sicterm home/elsewhere/real; ln -s \"$PWD/home/elsewhere/real\" run/sicterm", "/run/sicterm");
        Refused("echo \"770 $PWD/run/sicterm\" >modes", "/run/sicterm");
        Setup(": >modes");
        Setup("touch held");
        Assert.Equal(27, Remove().Code);
        Setup("rm held");
        Assert.Equal(0, Remove().Code);
    }
}

public sealed class WslHelperStagingTests : WslHelperScriptRig
{
    [GitShellFact]
    public void AStagingFolderAnHourOld_GoesOnlyWhenAllOfItIsSicTerms()
    {
        Install();
        Setup("""
            mkdir home/keep; echo mine >home/keep/file
            for n in marked unmark linked foreign planted emptyy; do mkdir $root/.staging-$n; done
            for n in marked linked foreign planted; do echo 'sicterm 0.9.79' >$root/.staging-$n/.sicterm-owned; mkdir $root/.staging-$n/extract; done
            echo notes >$root/.staging-unmark/notes
            ln -s "$PWD/home/keep" $root/.staging-linked/extract/link
            echo notes >$root/.staging-foreign/notes
            echo notes >$root/.staging-planted/extract/notes
            ln -s "$PWD/home/keep" $root/.staging-aalink
            touch -h -d '2 hours ago' $root/.staging-*
            """);
        // An installation leaves what it is not sure of, and goes on.
        Assert.Equal(0, Commit("").Code);
        Assert.Equal(".staging-aalink .staging-foreign .staging-linked .staging-planted .staging-unmark", Look("cd $root; ls -d .staging-*"));
        // A removal is not done while there is any of it, and touches none.
        var removed = Remove();
        Assert.Equal(31, removed.Code);
        Assert.Contains("/.staging-", removed.Error);
        Assert.Equal("mine notes notes", Look("cat home/keep/file $root/.staging-unmark/notes $root/.staging-foreign/notes"));
        Setup("rm -r $root/.staging-*");
        Assert.Equal(0, Remove().Code);
    }

    [GitShellFact]
    public void AVersionOthersCouldChange_IsNotUsed_UntilItIsMended()
    {
        Install();
        foreach (var place in new[] { "", "/extract", "/sic" })
        {
            Setup($"echo \"{(place == "/sic" ? 775 : 750)} $PWD/$root/{Version}{place}\" >modes");
            Assert.Equal("other", Check().Fields[0]);
        }
        Setup($"echo planted >$root/{Version}/{Library}; echo \"770 $PWD/$root/{Version}/extract\" >modes");
        var stage = Staged();
        // What a new folder of that name has.
        Setup("modes=$(grep -v /extract modes || :); printf '%s\\n' \"$modes\" >modes.new; mv modes.new modes");
        Setup($"echo damaged >>$root/{Version}/sic");
        Assert.Equal(0, Commit(stage).Code);
        Assert.Equal("whole", Check().Fields[0]);
        Assert.Equal("library", Look($"cat $root/{Version}/{Library}"));
    }

    [GitShellFact]
    public void AProgramThatUnpacksSomethingElse_IsNotInstalled()
    {
        var other = Program.Replace("exit 1\n", "exit 1\n: >\"$DOTNET_BUNDLE_EXTRACT_BASE_DIR/sic/liJZYNH824lF/other.so\"\n", StringComparison.Ordinal);
        var staged = Run(WslHelperScripts.Stage, other, Mine, Version, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(other))), other.Length.ToString());
        Assert.Equal(25, staged.Code);
        Assert.Equal("", Look("ls -A $root"));
    }
}

public sealed class WslHelperFolderTests : WslHelperScriptRig
{
    [GitShellFact]
    public void AFolderOpenToAGroup_OrALink_IsRefusedAtEveryStep()
    {
        Install();
        var stage = Staged();
        foreach (var place in new[] { "home", "home/.local", "home/.local/share", "home/.local/share/sicterm" })
            foreach (var mode in new[] { "770", "775", "757" })
            {
                if (mode != "775" && place != "home") continue;
                Setup($"echo \"{mode} $PWD/{place}\" >modes");
                foreach (var step in new[] { Check(), Commit(stage), Remove() })
                {
                    Assert.Equal(21, step.Code);
                    Assert.EndsWith(place, step.Error);
                }
                // Its own folder a new installation closes to others itself; the user's it leaves to the user.
                Assert.Equal(21, Run(WslHelperScripts.Stage, Program, Mine, Version, Digest, Program.Length.ToString()).Code);
            }
        Setup(": >modes; mv home/.local home/real; ln -s \"$PWD/home/real\" home/.local");
        foreach (var step in new[] { Check(), Commit(stage), Remove(), Run(WslHelperScripts.Stage, Program, Mine, Version, Digest, Program.Length.ToString()) }) Assert.Equal(21, step.Code);
        Setup("rm home/.local; mv home/real home/.local");
        Assert.Equal(["whole", Version], Check().Fields);
    }
}

public sealed class WslHelperMendingTests
{
    private sealed class Rig : WslHelperScriptRig
    {
        /// <summary>Has a mending stopped after so many of its changes, and says whether it was before its end.</summary>
        public bool CutAfter(int changes)
        {
            Install();
            Setup($"echo damaged >>$root/{Version}/sic");
            var stage = Staged();
            Setup($"cp -a $root/{stage} $root/.staging-again0; echo {changes} >die");
            var died = Commit(stage).Code != 0;
            Setup("/usr/bin/rm die");
            // Whatever it had got to, the path a pane starts is there, and it is SicTerm's still.
            Assert.Equal("sic", Look($"cd $root/{Version}; ls sic; grep -q 'sicterm {Version}' .sicterm-owned"));
            if (!died) return false;
            Assert.Equal((0, ""), Commit(".staging-again0") is var again ? (again.Code, again.Error) : default);
            Assert.Equal(["whole", Version], Check().Fields);
            return true;
        }
    }

    [GitShellFact]
    public void AMendingCutShortAnywhere_LeavesAProgramInItsPlace_AndIsDoneAgain()
    {
        var cut = new bool[8];
        WslHelperScriptRig.SideBySide(cut.Length, changes => { using var rig = new Rig(); cut[changes] = rig.CutAfter(changes); });
        // The program, its checksum, what was unpacked before, what is to be, and the record; after them it is done.
        Assert.Equal([true, true, true, true, true], cut[..5]);
        Assert.False(cut[^1]);
    }
}

public sealed class WslHelperPlantedTests
{
    private sealed class Rig : WslHelperScriptRig
    {
        /// <summary>Neither mended nor removed with this in it, and nothing of it touched.</summary>
        public void Holds(string planted)
        {
            Install();
            var stage = Staged();
            var at = $"\"$root/{Version}/{planted}\"";
            // A file that is in the way of the planted one's folder gives place to it.
            Setup($"echo damaged >>$root/{Version}/sic; d=$(dirname {at}); [ ! -f \"$d\" ] || rm \"$d\"; mkdir -p \"$d\"; echo precious >{at}");
            var before = Look($"cd $root/{Version}; find . | sort; cat sic | sha256sum");
            Assert.Equal((planted, 26), (planted, Commit(stage).Code));
            var removed = Remove();
            Assert.Equal((planted, 31), (planted, removed.Code));
            Assert.EndsWith("/" + Version, removed.Error);
            Assert.Equal(before, Look($"cd $root/{Version}; find . | sort; cat sic | sha256sum"));
            Assert.Equal("precious", Look("cat " + at));
        }

        /// <summary>One left as it was being unpacked, in a folder named for the process, is the program's own.</summary>
        public void Goes()
        {
            Install();
            Setup($"mkdir $root/{Version}/extract/sic/1a2f; : >$root/{Version}/extract/sic/1a2f/libe_sqlite3.so");
            Assert.Equal(0, Remove().Code);
            Assert.Equal("", Look("ls -A home/.local/share"));
        }
    }

    [GitShellFact]
    public void WhatTheProgramDidNotUnpack_StaysWhereItIs_AndSoDoesTheRest()
    {
        string?[] cases = [null, "extract/library.so", "extract/notes/file", "extract/sic/notes", "extract/sic/liJZYNH824lF/other.so", "extract/sic/liJZYNH824lF/deep/libe_sqlite3.so",
            "extract/sic/a b/libe_sqlite3.so", "extract/other/liJZYNH824lF/libe_sqlite3.so", "extract/sic/liJZYNH824lF/libe_sqlite3.so/file"];
        WslHelperScriptRig.SideBySide(cases.Length, at => { using var rig = new Rig(); if (cases[at] is { } planted) rig.Holds(planted); else rig.Goes(); });
    }
}
