using System.Reflection;
using System.Text;
using Sic.Core.Teams;

// sic: see Sic.Core.Teams.SicCommands. UTF-8 both ways, without a byte-order mark, since an MCP client reads JSON lines.
var utf8 = new UTF8Encoding(false);
Console.InputEncoding = utf8;
Console.OutputEncoding = utf8;
var version = typeof(SicCommands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; stop.Cancel(); };
try { return await SicCommands.RunAsync(args, SicContext.FromEnvironment(Console.In, Console.Out, Console.Error), version, stop.Token); }
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
