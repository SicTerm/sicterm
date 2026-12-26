using System.Diagnostics;
using Sic.Core.Bridges;
using Sic.Core.Hosts;

namespace Sic.App;

/// <summary>
/// A bridge in a WSL distribution: <c>sic bridge</c> under a <c>wsl.exe</c> whose standard input and output carry the connection. Its
/// standard error is read the whole time, and the end of it kept with every secret taken out. Closing it closes its input, which ends
/// the bridge; a <c>wsl.exe</c> that is still there two seconds later is ended, itself alone.
/// </summary>
internal sealed class WslBridgeTransport : IBridgeTransport
{
    private static readonly TimeSpan Goodbye = TimeSpan.FromSeconds(2);
    private readonly Process _process;
    private readonly BridgeDiagnostics _said = new();
    private readonly Task _draining;
    private readonly Lazy<Task> _disposal;

    private WslBridgeTransport(Process process)
    {
        _process = process;
        (Input, Output) = (process.StandardOutput.BaseStream, process.StandardInput.BaseStream);
        _draining = _said.DrainAsync(process.StandardError.BaseStream);
        Completion = ExitAsync();
        _disposal = new(DisposeOnceAsync);
    }

    /// <summary>Starts the helper as <paramref name="installation"/> has it. The caller has made sure that it may, and that the helper is whole.</summary>
    internal static WslBridgeTransport Start(WslInstallation installation)
    {
        var (arguments, environment) = WslLaunch.Bridge(installation, Environment.GetEnvironmentVariable(WslEnvironment.Variable));
        // wsl.exe's own complaints as UTF-8, as the bridge's are, or no secret in them would be known for one.
        return new(WslCommands.Start(arguments, new Dictionary<string, string?>(environment) { ["WSL_UTF8"] = "1" }));
    }

    public Stream Input { get; }
    public Stream Output { get; }
    public string Diagnostics => _said.ToString();
    public Task<int?> Completion { get; }

    private async Task<int?> ExitAsync()
    {
        await _process.WaitForExitAsync().ConfigureAwait(false);
        return _process.ExitCode;
    }

    public ValueTask DisposeAsync() => new(_disposal.Value);

    private async Task DisposeOnceAsync()
    {
        // Off the caller's thread: closing the input writes out what is left in it, which a bridge that reads nothing would hold up.
        var closing = Task.Run(() =>
        {
            try { _process.StandardInput.Close(); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
        try { await Task.WhenAll(closing, Completion).WaitAsync(Goodbye).ConfigureAwait(false); }
        catch (TimeoutException) { WslCommands.Stop(_process); }
        try { await Task.WhenAll(Completion, _draining).WaitAsync(Goodbye).ConfigureAwait(false); }
        catch (TimeoutException) { }
        _process.Dispose();
    }
}
