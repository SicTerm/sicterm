using System.Diagnostics;
using Microsoft.Win32;
using Sic.Core.Hosts;

namespace Sic.App;

/// <summary>Runs Windows' own <c>wsl.exe</c>, without a window and with its input and output redirected. Nothing here decides whether it may (<see cref="WslHost"/>).</summary>
internal sealed class WslCommands : IWslCommands
{
    /// <summary>The one in System32, never another of that name on PATH.</summary>
    internal static string Program { get; } = Path.Combine(Environment.SystemDirectory, "wsl.exe");

    private const string Registrations = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    /// <summary>
    /// Whether this Windows user has a distribution registered. Without one <c>wsl.exe</c> is not started at all: on a PC that has never
    /// had WSL it is a stand-in that offers to install it.
    /// </summary>
    /// <exception cref="IOException">Windows' record of them could not be read, which says nothing of whether there are any.</exception>
    private static bool AnyRegistered()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Registrations);
            return root?.GetSubKeyNames().Any(name => { using var key = root.OpenSubKey(name); return key?.GetValue("DistributionName") is string { Length: > 0 }; }) == true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { throw new IOException("Windows' record of the WSL distributions could not be read: " + exception.Message, exception); }
    }

    /// <summary>A process of <c>wsl.exe</c> with exactly these arguments, its standard streams to be read and written as bytes.</summary>
    internal static Process Start(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment)
    {
        var start = new ProcessStartInfo(Program)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            // A folder of this PC's: wsl.exe looks for the one it is started in inside the distribution too.
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment) if (value is null) start.Environment.Remove(name); else start.Environment[name] = value;
        return Process.Start(start) ?? throw new IOException("wsl.exe did not start.");
    }

    public async Task<WslCommandResult> RunAsync(WslCommand command, CancellationToken cancellationToken)
    {
        if (!AnyRegistered()) throw new FileNotFoundException("WSL has no distributions on this PC.", Program);
        if (!File.Exists(Program)) throw new IOException("wsl.exe is missing from this PC.");
        // Its words come as UTF-16 then, which is what is read here (WslListing.Decode).
        var environment = new Dictionary<string, string?>(WslEnvironment.For(Environment.GetEnvironmentVariable(WslEnvironment.Variable), new Dictionary<string, string>())) { ["WSL_UTF8"] = null };
        using var process = Start(command.Arguments, environment);
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        late.CancelAfter(command.Timeout);
        // The reads of a process's pipes do not heed a token, so what waits for them does, and ending the process ends them.
        var output = ReadAsync(process.StandardOutput.BaseStream, command.Limit, keepEnd: false);
        var error = ReadAsync(process.StandardError.BaseStream, 64 * 1024, keepEnd: true);
        var input = WriteAsync(process, command.Input, late.Token);
        try
        {
            var written = await output.WaitAsync(late.Token).ConfigureAwait(false) ?? throw new InvalidDataException("wsl.exe wrote more than " + command.Limit + " bytes.");
            await process.WaitForExitAsync(late.Token).ConfigureAwait(false);
            await input.WaitAsync(late.Token).ConfigureAwait(false);
            var said = await error.WaitAsync(late.Token).ConfigureAwait(false);
            return new(process.ExitCode, written, WslListing.Decode(said));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new TimeoutException("wsl.exe did not finish within " + command.Timeout.TotalSeconds + " seconds."); }
        finally
        {
            Stop(process);
            // Whoever gave up on it is told once it is gone.
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { }
            Forget(output); Forget(error); Forget(input);
        }
    }

    /// <summary>Ends this one Windows process if it still runs. What it started in Linux is Linux's.</summary>
    internal static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static void Forget(Task task) => task.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>All of <paramref name="stream"/>; past <paramref name="limit"/> its end alone, or null.</summary>
    private static async Task<byte[]?> ReadAsync(Stream stream, int limit, bool keepEnd)
    {
        using var kept = new MemoryStream();
        var buffer = new byte[16 * 1024];
        try
        {
            while (await stream.ReadAsync(buffer).ConfigureAwait(false) is > 0 and var read)
            {
                kept.Write(buffer, 0, read);
                if (kept.Length <= limit) continue;
                if (!keepEnd) return null;
                // Whole characters of UTF-16, which wsl.exe itself writes.
                var end = kept.ToArray().AsSpan((int)(kept.Length - limit + 1) & ~1).ToArray();
                kept.SetLength(0);
                kept.Write(end);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        return kept.ToArray();
    }

    /// <summary>Gives the process its input and closes it. One that ends without reading it says why by its exit code.</summary>
    private static async Task WriteAsync(Process process, Func<Stream, CancellationToken, Task>? input, CancellationToken cancellationToken)
    {
        try
        {
            var stream = process.StandardInput.BaseStream;
            if (input is not null) { await input(stream, cancellationToken).ConfigureAwait(false); await stream.FlushAsync(cancellationToken).ConfigureAwait(false); }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        finally
        {
            try { process.StandardInput.Close(); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        }
    }
}
