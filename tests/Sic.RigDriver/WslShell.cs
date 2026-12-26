using System.Diagnostics;
using System.Text;

namespace Sic.RigDriver;

/// <summary>
/// The driver's own way into the distribution, apart from SicTerm's, so that it looks for itself and can still clean up when SicTerm is gone.
/// A script goes to <c>/bin/sh</c> on standard input, never in a command line; its arguments are folders and ids alone.
/// </summary>
internal sealed class WslShell(string distribution)
{
    public async Task<string> RunAsync(string script, TimeSpan limit, CancellationToken stop, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var argument in (string[])["-d", distribution, "--exec", "/bin/sh", "-s", "--", .. arguments]) start.ArgumentList.Add(argument);
        start.Environment["WSL_UTF8"] = "1";
        start.Environment.Remove("WSLENV");
        using var process = Process.Start(start) ?? throw new IOException("wsl.exe did not start.");
        using var late = CancellationTokenSource.CreateLinkedTokenSource(stop);
        late.CancelAfter(limit);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(late.Token);
            var error = process.StandardError.ReadToEndAsync(late.Token);
            // Read whole before any of it runs, and with nothing to read for what it runs: that would take the rest of the script.
            await process.StandardInput.WriteAsync(("{\n" + script + "\n} </dev/null\n").ReplaceLineEndings("\n").AsMemory(), late.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            var said = await output.ConfigureAwait(false);
            var wrong = (await error.ConfigureAwait(false)).Trim();
            await process.WaitForExitAsync(late.Token).ConfigureAwait(false);
            return process.ExitCode == 0 ? said.Trim() : throw new InvalidOperationException("A script in " + distribution + " failed (exit code " + process.ExitCode + ")" + (wrong.Length > 0 ? ": " + wrong : "."));
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException(distribution + " did not answer within " + limit.TotalSeconds + " seconds."); }
        finally { if (!process.HasExited) process.Kill(); }
    }
}
