using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sic.Core.Agents;

namespace Sic.Core.Limits;

/// <summary>Grok's billing terms beyond the plan window. A spending cap, when present, is in cents.</summary>
public sealed record GrokPayAsYouGo(string Mode, long? UsedCents = null, long? LimitCents = null)
{
    // Only "unlimited" has been seen live. A team limit may still apply with "noPersonalLimit".
    [JsonIgnore]
    public bool ContinuesPastLimit => Mode == "unlimited" || (Mode == "limited" && UsedCents < LimitCents);

    [JsonIgnore]
    public string? Note => !ContinuesPastLimit ? null : Mode == "limited" ? "pay as you go (capped)" : "pay as you go";
}

/// <summary>Grok reads its own plan with its own login. SicTerm keeps only the window and billing terms.</summary>
public static class GrokUsage
{
    private const int MaxOutputBytes = 64 * 1024;
    public const string ReadingFile = "grok.json";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed record Report(string Status, string Plan, string Period, double UsedPercent, JsonElement ResetsAt,
        GrokPayAsYouGo PayAsYouGo, JsonElement PartialFailure);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    /// <summary>Grok 2.0.25 reports one window. Its usedPercent is a percentage and can exceed 100 with extra spend.</summary>
    public static LimitReading? Parse(string json, DateTimeOffset readAt)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            // Grok 2.0.25 lists "onDemandOnly" in its account usage schema. The CLI sample has partialFailure: null.
            // Reject every non-null value, even with status "ok".
            if (JsonSerializer.Deserialize<Report>(json, Options) is not { Status: "ok", PartialFailure.ValueKind: JsonValueKind.Null } report
                || string.IsNullOrWhiteSpace(report.Plan) || string.IsNullOrWhiteSpace(report.Period)
                || report.UsedPercent is not (>= 0 and <= 1000)
                || report.ResetsAt.ValueKind != JsonValueKind.String || !report.ResetsAt.TryGetDateTimeOffset(out var resets)
                || report.ResetsAt.GetString() is not { Length: >= 17 } stamp
                || !(stamp.EndsWith('Z') || stamp[^6] is '+' or '-')) return null;

            var length = report.Period == "weekly" ? UsageLimits.SevenDays : TimeSpan.Zero;
            var untilReset = resets - readAt;
            // An unknown period gives no upper bound on the time left.
            if (untilReset < -TimeSpan.FromDays(1) || (length > TimeSpan.Zero && untilReset > length + TimeSpan.FromDays(1))) return null;

            var billing = report.PayAsYouGo;
            var valid = billing switch
            {
                { Mode: "disabled", UsedCents: null or 0, LimitCents: null } => true,
                { Mode: "unlimited" or "noPersonalLimit", UsedCents: >= 0, LimitCents: null } => true,
                { Mode: "limited", UsedCents: >= 0, LimitCents: >= 0 } => true,
                _ => false
            };
            if (!valid) return null;
            return new LimitReading(null, new LimitWindow(report.UsedPercent, resets, length), readAt, PayAsYouGo: billing);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    internal static ProcessStartInfo StartInfo(AgentDefinition grok, string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            ArgumentList = { "usage", "--json" },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        foreach (var (name, value) in AgentLaunchBuilder.GrokVariables(AgentLaunchBuilder.HistoryVariable(grok), follower: false))
            start.Environment[name] = value;
        return start;
    }

    /// <summary>
    /// The shell route writes an error suggesting /usage to stderr and exits 1, as does an outdated service with its
    /// own message. Only a successful exit with a complete plan report counts. Never log the command's output.
    /// </summary>
    public static Task<LimitReading?> RunAsync(AgentDefinition grok, string executable, Action<string> log) =>
        RunAsync(() => StartInfo(grok, executable), Timeout, log);

    internal static async Task<LimitReading?> RunAsync(Func<ProcessStartInfo> command, TimeSpan timeLimit, Action<string> log)
    {
        LimitReading? Failed(string reason)
        {
            log("usage limits: Grok: " + reason);
            return null;
        }

        try
        {
            var start = command();
            if (!Path.IsPathFullyQualified(start.FileName) || !start.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return Failed("executable not found");
            using var process = Process.Start(start);
            if (process is null) return Failed("could not start usage command");
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(timeLimit);
            try
            {
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                // Read one byte beyond the cap so an oversized writer can be stopped without waiting for EOF.
                var bytes = new byte[MaxOutputBytes + 1];
                var output = process.StandardOutput.BaseStream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: timeout.Token);
                var count = await output.AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                if (count > MaxOutputBytes) return Failed("usage output exceeded 64 KB");
                await Task.WhenAll(process.WaitForExitAsync(timeout.Token), errors).WaitAsync(timeout.Token).ConfigureAwait(false);
                if (process.ExitCode != 0) return Failed("usage command exited " + process.ExitCode);
                var offset = bytes.AsSpan(0, count).StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
                return Parse(Encoding.UTF8.GetString(bytes, offset, count - offset), DateTimeOffset.UtcNow) ?? Failed("no complete plan reading");
            }
            catch (OperationCanceledException)
            {
                return Failed("usage command timed out");
            }
            finally
            {
                // A helper can keep the output pipe open after the command exits.
                if (timeout.IsCancellationRequested || !process.HasExited) ClaudeStatusLine.TryKillTree(() => process.Kill(entireProcessTree: true));
            }
        }
        catch (Exception exception) { return Failed(exception.GetType().Name); }
    }

    /// <summary>A kept reading can stand in for the next report only until its window resets.</summary>
    public static LimitReading? Read(string dataDirectory, DateTimeOffset now)
    {
        try
        {
            var reading = UsageLimits.Deserialize(File.ReadAllText(Path.Combine(ClaudeStatusLine.LimitsFolder(dataDirectory), ReadingFile)));
            return reading?.Long?.ResetsAt > now ? reading : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void Write(string dataDirectory, LimitReading reading) => ClaudeStatusLine.WriteReading(dataDirectory, ReadingFile, reading);
}
