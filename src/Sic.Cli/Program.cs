using System.Reflection;
using System.Text;
using Sic.Core.Bridges;
using Sic.Core.Limits;
using Sic.Core.Teams;

var version = typeof(SicCommands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";
// SicTerm's own on a Linux host, before the console is touched: the bridge's standard input and output are its connection's bytes, and
// a pane's terminal is its shell's. None reads sic's context, and each takes the signals it needs itself.
switch (args)
{
    case ["bridge"]: return await LinuxBridge.RunAsync(version);
    case ["run", .. var launch]: return await LinuxRun.RunAsync(launch);
    case [LinuxStatusLine.Command, .. var line]: return await LinuxStatusLine.RunAsync(line, Console.OpenStandardInput(), Console.OpenStandardOutput());
}

// sic: see Sic.Core.Teams.SicCommands. UTF-8 both ways, without a byte-order mark, since an MCP client reads JSON lines.
var utf8 = new UTF8Encoding(false);
Console.InputEncoding = utf8;
Console.OutputEncoding = utf8;
if (args is ["doctor", .. var options]) return await BridgeDoctor.RunAsync(options, Console.Out, Console.Error, version);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; stop.Cancel(); };
// What an agent's server answers counts as given once it is written, so there a client that is gone must show (StandardOutput).
var serves = args is ["mcp", ..];
try { return await SicCommands.RunAsync(args, SicContext.FromEnvironment(Console.In, serves ? StandardOutput.Open() : Console.Out, Console.Error), version, stop.Token); }
catch (IOException) when (serves) { return 1; }
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
