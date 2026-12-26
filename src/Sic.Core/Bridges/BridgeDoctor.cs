using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Sic.Core.Teams;

namespace Sic.Core.Bridges;

/// <summary>What <c>sic doctor</c> found. <paramref name="Failed"/> names each check that did not pass, and why.</summary>
public sealed record DoctorReport(bool Ok, string Product, int BridgeProtocol, int TeamProtocol, string Platform, uint? Uid, string? Sqlite, bool Messages, bool Native, IReadOnlyList<string> Failed);

/// <summary>
/// <c>sic doctor</c>: whether this <c>sic</c>, as it was published, does here what a bridge needs of it. It opens SQLite and asks it
/// something with a parameter, since its library is unpacked at the start and can be missing or another system's; it writes and reads each of
/// the bridge's messages, since trimming takes out what it finds unused; and on Linux it looks at itself through the system's own structures.
/// It touches no file of SicTerm's.
/// </summary>
public static class BridgeDoctor
{
    /// <summary>Runs the checks and prints them, as JSON with <c>--json</c>; 0 when all passed.</summary>
    public static async Task<int> RunAsync(string[] arguments, TextWriter output, TextWriter error, string product)
    {
        if (arguments.Any(argument => argument != "--json")) { await error.WriteLineAsync("sic: doctor takes --json alone.").ConfigureAwait(false); return 2; }
        var report = Check(product);
        if (arguments.Length > 0) await output.WriteLineAsync(Encoding.UTF8.GetString(BridgeProtocol.Serialize(report))).ConfigureAwait(false);
        else
        {
            await output.WriteLineAsync($"sic {report.Product} on {report.Platform}, bridge protocol {report.BridgeProtocol}, team protocol {report.TeamProtocol}").ConfigureAwait(false);
            await output.WriteLineAsync(report.Ok ? "SQLite " + report.Sqlite + ", messages and system calls work." : string.Join('\n', report.Failed)).ConfigureAwait(false);
        }
        return report.Ok ? 0 : 1;
    }

    public static DoctorReport Check(string product)
    {
        var failed = new List<string>();
        T? Try<T>(string what, Func<T> check)
        {
            try { return check(); }
            // Whatever a check throws is its result: a library that is not there, a type that was trimmed away.
            catch (Exception exception) { failed.Add(what + ": " + (exception.InnerException ?? exception).Message); return default; }
        }
        var sqlite = Try("SQLite", Sqlite);
        var messages = Try("Messages", Messages);
        var (uid, native) = Try("System", () => OperatingSystem.IsLinux() ? (LinuxNative.UserId, LinuxNative.Fits() ? true : throw new InvalidOperationException("this system's structures are not the ones sic was built for.")) : ((uint?)null, true));
        return new(failed.Count == 0, product, BridgeProtocol.Version, TeamProtocol.Version, OperatingSystem.IsLinux() ? "linux-" + Architecture() : "win-" + Architecture(), uid, sqlite, messages, native, failed);
    }

    private static string Architecture() => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    private static string Sqlite()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE probe (id INTEGER PRIMARY KEY, text TEXT NOT NULL); INSERT INTO probe VALUES (7, $text); SELECT text || ' ' || sqlite_version() FROM probe WHERE id = $id;";
        command.Parameters.AddWithValue("$text", "SicTerm");
        command.Parameters.AddWithValue("$id", 7);
        return command.ExecuteScalar() is string answer && answer.StartsWith("SicTerm ", StringComparison.Ordinal) ? answer[8..] : throw new InvalidOperationException("the query gave another answer.");
    }

    private static bool Messages()
    {
        const string id = "0123456789abcdef0123456789abcdef", instance = "0123456789abcdef0123", secret = id + id;
        var descriptor = new LaunchDescriptor("/home/me", "/bin/bash", new Dictionary<string, string> { ["LANG"] = "C.UTF-8" }, ["/home/me/bin"], new("wsl:Ubuntu:p1", id), false);
        Same(new BridgeHello(id, instance, "0.0.0", TeamProtocol.Version, BridgeProtocol.Window, BridgeProtocol.MaxStreams) { Required = BridgeProtocol.Features });
        Same(new BridgeReady(id, "0.0.0", TeamProtocol.Version, 1000, "/run/user/1000/sicterm/" + instance + "/c.sock", BridgeProtocol.Features));
        Same(new BridgeOpen(BridgeKind.Redeem, 1000, 42));
        Same(new BridgeOpen(BridgeKind.Stat, Path: "/home/me"));
        Same(new BridgeReasonMessage(BridgeReason.Busy, "Busy."));
        Same(new BridgeStat(BridgeStat.Folder, "/home/me"));
        Same(new LaunchRequest(id, instance, secret));
        Same(new LaunchAnswer(descriptor, secret));
        Same(new LaunchAnswer(Refused: LaunchRegistry.RefusedText));
        Same(new LaunchResult(42));
        Same(new SupervisorMessage(SupervisorMessage.Exited, id, id, secret, 42, 0, true));
        return true;

        static void Same<T>(T message) where T : class
        {
            var bytes = BridgeProtocol.Serialize(message);
            if (bytes.Length < 10 || !BridgeProtocol.Serialize(BridgeProtocol.Deserialize<T>(bytes)).AsSpan().SequenceEqual(bytes)) throw new InvalidOperationException("a " + typeof(T).Name + " did not come back as it was written.");
        }
    }
}
