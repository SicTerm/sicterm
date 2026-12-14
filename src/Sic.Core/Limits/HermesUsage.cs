using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Sic.Core.Agents;

namespace Sic.Core.Limits;

/// <summary>
/// Hermes's own <c>hermes usage --provider &lt;provider&gt; --json</c> (docs/decisions/usage-limits.md), which Hermes fetches with
/// its own login so SIC sees no credential: the ChatGPT plan's windows for <see cref="ChatGptProvider"/>, and the Claude plan's
/// for <see cref="ClaudeProvider"/>, where Hermes reads Claude Code's own login and asks the same usage endpoint Claude Code's
/// status line reports from. Each ask is a request Hermes makes, about 3 seconds, so the window asks at most every few minutes.
/// </summary>
public static class HermesUsage
{
    /// <summary>Hermes's provider for the ChatGPT plan.</summary>
    public const string ChatGptProvider = "openai-codex";
    /// <summary>Hermes's provider for Claude: the Claude plan when Hermes has Claude Code's login, else an API key, which reports no windows.</summary>
    public const string ClaudeProvider = "anthropic";
    /// <summary>How long <c>hermes usage</c> may take: it starts Python and makes one request.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The windows in the command's document for <paramref name="provider"/>: the ChatGPT plan's are labelled "Session" and
    /// "Weekly", the Claude plan's "Current session" and "Current week"; each a <c>used_percent</c> and a <c>resets_at</c>, read as of
    /// its <c>fetched_at</c>. Any other window it reports (an "Opus week") is a pool of its own, named by its label, a week long when
    /// the label says week and five hours when it says session; one whose length the label does not tell is left out. Hermes
    /// reported the two plan-wide windows alone on December 13, 2026. Null for another provider, an unavailable account (an API key,
    /// no login), or anything else.
    /// </summary>
    public static LimitReading? Parse(string json, string provider)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "provider") != provider || !root.TryGetProperty("windows", out var windows)
                || windows.ValueKind != JsonValueKind.Array) return null;
            if (!DateTimeOffset.TryParse(Text(root, "fetched_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var fetched))
                return null;
            LimitWindow? shortWindow = null, longWindow = null;
            var extra = new List<QuotaPool>();
            foreach (var window in windows.EnumerateArray())
            {
                if (window.ValueKind != JsonValueKind.Object || !window.TryGetProperty("used_percent", out var used) || !used.TryGetDouble(out var percent)
                    || !DateTimeOffset.TryParse(Text(window, "resets_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var resets))
                    continue;
                switch (Text(window, "label"))
                {
                    case "Session" or "Current session": shortWindow ??= new LimitWindow(Math.Clamp(percent, 0, 100), resets, UsageLimits.FiveHours); break;
                    case "Weekly" or "Current week": longWindow ??= new LimitWindow(Math.Clamp(percent, 0, 100), resets, UsageLimits.SevenDays); break;
                    case { Length: > 0 } label:
                        var weekly = label.Contains("week", StringComparison.OrdinalIgnoreCase);
                        if (!weekly && !label.Contains("session", StringComparison.OrdinalIgnoreCase)) break;
                        var extraWindow = new LimitWindow(Math.Clamp(percent, 0, 100), resets, weekly ? UsageLimits.SevenDays : UsageLimits.FiveHours);
                        if (extra.All(pool => pool.Id != label)) extra.Add(new QuotaPool(label, label, weekly ? null : extraWindow, weekly ? extraWindow : null));
                        break;
                }
            }
            if (shortWindow is null && longWindow is null) return null;
            IReadOnlyList<QuotaPool>? pools = extra.Count == 0 ? null : [new QuotaPool("all", "All models", shortWindow, longWindow), .. extra];
            return new LimitReading(shortWindow, longWindow, fetched, pools);
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// Runs the command for <paramref name="provider"/> with the pane's own Hermes and history home, and reads its windows.
    /// A <c>.cmd</c> shim is run through cmd.exe. Null when it cannot run, fails, or takes longer than <see cref="Timeout"/>.
    /// </summary>
    public static LimitReading? Run(AgentDefinition hermes, string executable, string provider) => Run(hermes, executable, provider, Timeout);

    internal static ProcessStartInfo StartInfo(AgentDefinition hermes, string executable, string provider)
    {
        var shim = executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        // Hermes's installer puts hermes.exe beside hermes.cmd; the exe needs no cmd.exe between.
        if (shim && File.Exists(Path.ChangeExtension(executable, ".exe"))) { executable = Path.ChangeExtension(executable, ".exe"); shim = false; }
        // cmd.exe by its full path: a bare name is looked for in the current folder before Windows' own.
        var start = shim ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { ArgumentList = { "/d", "/c", executable } } : new ProcessStartInfo(executable);
        foreach (var argument in new[] { "usage", "--provider", provider, "--json" }) start.ArgumentList.Add(argument);
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.RedirectStandardInput = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        if (shim)
        {
            start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
            start.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        var home = AgentLaunchBuilder.HistoryVariable(hermes);
        start.Environment[home.Key] = home.Value;
        return start;
    }

    internal static LimitReading? Run(AgentDefinition hermes, string executable, string provider, TimeSpan timeout)
    {
        var start = StartInfo(hermes, executable, provider);
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout)) { TryKillTree(() => process.Kill(entireProcessTree: true)); return null; }
            return process.ExitCode == 0 ? Parse(output.Result, provider) : null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; }
    }

    internal static void TryKillTree(Action kill)
    {
        try { kill(); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }
}
