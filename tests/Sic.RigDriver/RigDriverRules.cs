using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sic.Rig;

namespace Sic.RigDriver;

/// <summary>
/// The driver's own rules, kept apart from its program so the tests compile them too (tests\Sic.Core.Tests links this file): the
/// scratch folder, the scrubbed environment, and how a wait_comms step counts Team Comms lines.
/// </summary>
internal static class RigDriverRules
{
    /// <summary>
    /// A fresh run folder under <paramref name="root"/>, with data, workspace and temp in it (data and temp alone when
    /// <paramref name="withWorkspace"/> is false: the run's panes open in a shared workspace instead). The root, or the nearest of its
    /// ancestors that exists, up to the drive's root, is checked for a junction, link or other reparse point before anything is
    /// created; the folders are checked again once they exist. Refused, too, when the run folder already exists. The run folder
    /// and its folders are made through handles (<see cref="RigWorkspace.CreateRunFolder"/>), and <paramref name="id"/> is the run
    /// folder's file id, read from the very handle that made it: teardown removes that folder and no other.
    /// </summary>
    public static string CreateScratch(string root, bool withWorkspace = true) => CreateScratch(root, withWorkspace, out _);

    /// <summary>Why a send_input step's <c>until_working</c> cannot run; null when it can or is left out. A null given for it is refused: it is not left out.</summary>
    public static string? CheckUntilWorking(JsonObject step)
    {
        if (!step.TryGetPropertyValue("until_working", out var until)) return null;
        return until?.GetValueKind() switch
        {
            JsonValueKind.False => null,
            JsonValueKind.True when step["enter"]?.GetValueKind() == JsonValueKind.True => null,
            JsonValueKind.True => "until_working needs enter.",
            _ => "until_working is true or false."
        };
    }

    /// <inheritdoc cref="CreateScratch(string, bool)"/>
    public static string CreateScratch(string root, bool withWorkspace, out ulong id)
    {
        string[] names = withWorkspace ? ["data", "workspace", "temp"] : ["data", "temp"];
        if (RigRules.FindReparsePoint(root) is { } reparse) throw new InvalidOperationException("The scratch root is at or under a junction or link: " + reparse);
        var run = Path.Combine(Path.GetFullPath(root), "run-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant());
        id = RigWorkspace.CreateRunFolder(run, names);
        // Checked again now they exist: nothing may have put a junction in their way between the first check and the creation.
        foreach (var name in names)
            if (RigRules.FindReparsePoint(Path.Combine(run, name)) is { } after) throw new InvalidOperationException("The run folder is at or under a junction or link: " + after);
        return run;
    }

    /// <summary>
    /// Whether the run's scratch folder, and the shared workspace's contents, stay after the run for a look: always with
    /// <c>--keep-scratch</c>, and with <c>--keep-scratch-on-failure</c> after a run whose <paramref name="status"/> is not PASS.
    /// </summary>
    public static bool KeepsScratch(bool keep, bool keepOnFailure, string status) =>
        keep || (keepOnFailure && !string.Equals(status, RigRules.Pass, StringComparison.Ordinal));

    // ---- the shared workspace (--workspace) ----

    /// <summary>
    /// Why the driver refuses <paramref name="given"/> as its <c>--workspace</c>, or null, with <paramref name="workspace"/> its
    /// resolved form: <see cref="RigRules.CheckRigWorkspace"/> with this machine's folders and every folder of the run kept apart
    /// (the scratch root, the app's folder and the repository), then <see cref="CheckWorkspaceOwnership"/>. The folder need not
    /// exist yet: <see cref="PrepareWorkspace"/> makes it. Refused, too, when the repository is unknown or does not hold
    /// SuperIntelligentChat.slnx: a workspace that is cleared is never allowed without the repository kept apart from it.
    /// </summary>
    public static string? CheckWorkspace(string given, string scratchRoot, string app, string? repository, string localAppData, string userProfile, IEnumerable<string?> tempRoots, out string workspace)
    {
        workspace = "";
        if (repository is null || !File.Exists(Path.Combine(repository, "SuperIntelligentChat.slnx")))
            return "The repository the driver was built in could not be found (no SuperIntelligentChat.slnx above the driver), so it cannot be kept out of a workspace that is cleared.";
        (string, string?)[] apart = [("--scratch-root", scratchRoot), ("--app's folder", Path.GetDirectoryName(app)), ("the repository", repository)];
        if (RigRules.CheckRigWorkspace(given, localAppData, userProfile, [.. tempRoots, Path.Combine(localAppData, "Temp")], apart, requireMarker: false, out workspace) is { } refused) return refused;
        if (CheckRunFile(workspace, "--app", app) is { } appRefused) return appRefused;
        return CheckWorkspaceOwnership(workspace);
    }

    /// <summary>
    /// Why <paramref name="file"/>, a file the run reads or writes (--app, --scenario, --result), is refused beside
    /// <paramref name="workspace"/>, or null: the file itself, or any folder above it, a junction or link (a symbolic link outside
    /// the workspace could name a file inside it); or its folder, resolved, in the workspace. Checked before the workspace is taken.
    /// </summary>
    public static string? CheckRunFile(string workspace, string name, string? file)
    {
        if (file is null) return null;
        if (RigRules.FindReparsePoint(file) is { } reparse) return name + " (" + file + ") is, or lies under, a junction or link (" + reparse + "), which could lead into the workspace.";
        try
        {
            if (RigRules.IsInsideResolved(workspace, Path.GetDirectoryName(Path.GetFullPath(file)) ?? file, name + "'s folder")) return name + " must lie outside --workspace, which is cleared.";
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return exception.Message; }
        return null;
    }

    /// <summary>
    /// Removes the run folder <paramref name="run"/> through handles (<see cref="RigWorkspace.RemoveRunFolder"/>: reached without
    /// following a junction or link, refused unless its file id is <paramref name="id"/>, the one taken when the run made it), retried
    /// while something still holds a file in it. <paramref name="kept"/>, a name in it, is left (<paramref name="removeKept"/> false)
    /// or removed last, only once the run folder itself is open for deletion. Done once that much is gone (a run folder already
    /// gone counts); KeptTouched once the kept entry's removal began, so whatever is left of it is no longer whole.
    /// </summary>
    public static async Task<(bool Done, bool KeptTouched, string? Problem)> RemoveRunFolderAsync(string run, ulong id, string? kept = null, bool removeKept = true, int attempts = 40)
    {
        var touched = false;
        string? problem = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (!Directory.Exists(run)) return (true, touched, null);
            // Written through as the removal goes, so a removal that stops partway still says whether the kept entry was begun.
            var keptTouched = false;
            try
            {
                RigWorkspace.RemoveRunFolder(run, id, kept, removeKept, out keptTouched);
                return (true, touched | keptTouched, null);
            }
            catch (InvalidOperationException exception) { return (false, touched | keptTouched, exception.Message); }   // refused: never tried again
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { touched |= keptTouched; problem = exception.Message; }
            if (attempt < attempts - 1) await Task.Delay(250);
        }
        return (false, touched, problem);
    }

    /// <summary>
    /// Why the driver may not take <paramref name="workspace"/> as its own, or null when it may: it does not exist yet, it is an
    /// empty folder, or it holds <see cref="RigRules.WorkspaceMarker"/> as a plain file. A folder that holds anything else and no
    /// marker is someone else's, and is never touched.
    /// </summary>
    public static string? CheckWorkspaceOwnership(string workspace)
    {
        try
        {
            if (File.Exists(workspace)) return "The workspace (" + workspace + ") is a file, not a folder.";
            if (!Directory.Exists(workspace)) return null;
            if (!Directory.EnumerateFileSystemEntries(workspace, "*", Shallow).Any()) return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return "The workspace (" + workspace + ") cannot be looked at: " + exception.Message; }
        return RigRules.CheckWorkspaceMarker(workspace) is null ? null
            : "The workspace (" + workspace + ") holds files but no " + RigRules.WorkspaceMarker + ", so the rig did not make it; nothing in it was touched. Name an empty or new folder.";
    }

    /// <summary>
    /// Makes <paramref name="workspace"/> ready for a run and returns the lease on it, held until the run's teardown is done
    /// (<see cref="RigWorkspace.Open"/>): made and marked when new, marked when empty, cleared (<see cref="RigWorkspace.Clear"/>)
    /// when it holds the marker. Anything else is refused with an <see cref="InvalidOperationException"/>, nothing in it touched.
    /// </summary>
    public static RigWorkspace PrepareWorkspace(string workspace)
    {
        var lease = RigWorkspace.Open(workspace);
        try { lease.Clear(); return lease; }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>One folder's entries, hidden and system ones included, never recursing.</summary>
    private static readonly EnumerationOptions Shallow = new() { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false, MatchType = MatchType.Simple };

    /// <summary>
    /// <paramref name="source"/> (the driver's environment), less every variable <see cref="RigRules.IsScrubbed"/> names (SIC_*,
    /// SICTERM_*, CLAUDE_* and the rest), with TEMP and TMP in the run's own temp folder.
    /// </summary>
    public static Dictionary<string, string> ScrubbedEnvironment(IDictionary source, string temp)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in source)
            if (entry.Key is string name && entry.Value is string value && name.Length > 0 && !name.StartsWith('=') && !RigRules.IsScrubbed(name)) environment[name] = value;
        environment["TEMP"] = temp;
        environment["TMP"] = temp;
        return environment;
    }

    /// <summary>
    /// A wait_comms step's count: the lines of <paramref name="kind"/> (holding <paramref name="contains"/>, if given) whose id is
    /// past <paramref name="consumed"/>, the last line an earlier step counted. When there are <paramref name="atLeast"/> of them,
    /// the id of the last one counted, which becomes the new cursor; null while there are fewer. A line is never counted twice.
    /// </summary>
    public static long? MatchComms(JsonArray? entries, long consumed, string kind, string? contains, int atLeast)
    {
        var matches = (entries ?? []).OfType<JsonObject>()
            .Where(entry => entry["id"] is JsonValue id && id.TryGetValue<long>(out var at) && at > consumed)
            .Where(entry => Str(entry, "kind") == kind && (contains is null || (Str(entry, "text") ?? "").Contains(contains, StringComparison.Ordinal)))
            .OrderBy(entry => entry["id"]!.GetValue<long>())
            .ToList();
        return matches.Count >= Math.Max(1, atLeast) ? matches[Math.Max(1, atLeast) - 1]["id"]!.GetValue<long>() : null;
    }

    /// <summary>
    /// Polls <paramref name="done"/> every <paramref name="poll"/> until it holds: true then; false once <paramref name="budget"/> runs
    /// out. Each poll gets a token bound by both the budget and <paramref name="stop"/> (the run's wall clock), so a call still out when
    /// either ends is cancelled rather than waited on, and a result that comes back after either has ended is not accepted. When
    /// <paramref name="stop"/> ends the wait, it throws <see cref="OperationCanceledException"/>: that is the whole run's timeout.
    /// </summary>
    public static async Task<bool> PollAsync(TimeSpan budget, TimeSpan poll, Func<CancellationToken, Task<bool>> done, CancellationToken stop)
    {
        using var due = CancellationTokenSource.CreateLinkedTokenSource(stop);
        due.CancelAfter(budget);
        var deadline = DateTime.UtcNow + budget;
        try
        {
            while (true)
            {
                var met = await done(due.Token).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                if (due.IsCancellationRequested || DateTime.UtcNow >= deadline) return false;
                if (met) return true;
                await Task.Delay(poll, due.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (due.IsCancellationRequested && !stop.IsCancellationRequested) { return false; }
    }

    private static string? Str(JsonObject entry, string name) => entry[name]?.GetValueKind() == JsonValueKind.String ? entry[name]!.GetValue<string>() : null;
}
