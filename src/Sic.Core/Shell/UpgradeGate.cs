using Sic.Core.Teams;

namespace Sic.Core.Shell;

/// <summary>How one run of an <see cref="UpgradeAction"/> ended.</summary>
public enum UpgradeOutcome
{
    Updated,
    /// <summary>Something else has its files open.</summary>
    InUse,
    Failed
}

public enum UpgradeActionState
{
    /// <summary>Not run yet; it runs by itself.</summary>
    Pending,
    Running,
    Updated,
    /// <summary>It did not run by itself, or did not succeed: a click finishes it.</summary>
    NeedsClick
}

/// <summary>Something an upgrade of SicTerm left behind that is brought up to date before the saved sessions start, since a session running keeps it from being.</summary>
/// <param name="Id">Which one, for the window that runs it.</param>
/// <param name="Name">It, as the interface names it.</param>
public sealed record UpgradeAction(string Id, string Name)
{
    public const string AgyPlugin = "agy-plugin";

    public UpgradeActionState State { get; init; }
    /// <summary>Its last run found its files open elsewhere.</summary>
    public bool InUse { get; init; }
    /// <summary>It may be turned off, which could not be read, so it is not run by itself.</summary>
    public bool Unsure { get; init; }

    public string ButtonText => "Update " + Name;
    public string UpdatedByItself => Name + " updated automatically.";
}

/// <summary>What a launch knows, for <see cref="UpgradeGate.Detect"/>.</summary>
/// <param name="Verification">A run that checks SicTerm (the smoke test and the like), which changes nothing outside its own folder.</param>
/// <param name="Isolated">A copy on a data folder of its own (<c>--data-dir</c>), whose plugin state is not the installed copy's to change.</param>
/// <param name="AllowAgentTeams">SicTeams is on.</param>
/// <param name="AgyPluginActionable">Antigravity is on, and SicTerm's command line is there to put in its plugin.</param>
/// <param name="AgyPlugin">The plugin as Antigravity has it now.</param>
/// <param name="AgyPluginEnablement">Whether Antigravity has it on, or that this could not be read.</param>
public sealed record UpgradeFacts(bool Verification, bool Isolated, bool AllowAgentTeams, bool AgyPluginActionable, AgyPluginState AgyPlugin, AgyPluginEnablement AgyPluginEnablement);

/// <summary>
/// The gate before Resume all on launch: what an upgrade left out of date is updated first, by itself, while no session of SicTerm's has it open. When all of it was,
/// the saved sessions start as on any launch. When something was not, they stay ready to resume, and what is left is a click; that click never
/// starts them either, since by then the window is in use. Kept on the window's thread.
/// </summary>
public sealed class UpgradeGate(IEnumerable<UpgradeAction> actions)
{
    public IReadOnlyList<UpgradeAction> Actions { get; private set; } = [.. actions];

    /// <summary>Something did not update by itself. It stays so for the run, also once a click has updated it.</summary>
    public bool Paused { get; private set; } = actions.Any(action => action.State == UpgradeActionState.NeedsClick);

    /// <summary>Whether Resume all on launch may start sessions: nothing is left, and nothing held it.</summary>
    public bool MayResume => !Paused && Actions.All(action => action.State == UpgradeActionState.Updated);

    /// <summary>What is left for a click.</summary>
    public IReadOnlyList<UpgradeAction> Left => [.. Actions.Where(action => action.State is UpgradeActionState.NeedsClick)];

    /// <summary>What updated by itself at this launch, as What's new says it.</summary>
    public IReadOnlyList<string> UpdatedByThemselves { get; private set; } = [];

    /// <summary>
    /// What this launch is to update: Antigravity's plugin when it is an older SicTerm's (<see cref="AgyPluginState.Outdated"/>) on the installed copy. One that is not
    /// there or is disabled is as the user left it, and one of another copy of SicTerm is that copy's: none is touched but by its button in Settings. Where it cannot be read whether it is disabled, it waits for a click from the start.
    /// </summary>
    public static IReadOnlyList<UpgradeAction> Detect(UpgradeFacts facts) =>
        facts is { Verification: false, Isolated: false, AllowAgentTeams: true, AgyPluginActionable: true, AgyPlugin: AgyPluginState.Outdated }
            ? facts.AgyPluginEnablement switch
            {
                AgyPluginEnablement.On => [new(UpgradeAction.AgyPlugin, "Antigravity plugin")],
                AgyPluginEnablement.Unknown => [new(UpgradeAction.AgyPlugin, "Antigravity plugin") { State = UpgradeActionState.NeedsClick, Unsure = true }],
                _ => []
            } : [];

    /// <summary>
    /// Runs what is pending, one after another, and returns <see cref="MayResume"/>. <paramref name="mayRun"/> is asked right before each: one with a session already started
    /// is left for a click, as is one that fails or throws.
    /// </summary>
    public async Task<bool> RunAsync(Func<UpgradeAction, bool> mayRun, Func<UpgradeAction, Task<UpgradeOutcome>> run)
    {
        foreach (var action in Actions.Where(action => action.State == UpgradeActionState.Pending).ToList())
        {
            var outcome = mayRun(action) ? await RunOneAsync(action, run) : Settle(action, UpgradeOutcome.InUse);
            if (outcome == UpgradeOutcome.Updated) UpdatedByThemselves = [.. UpdatedByThemselves, action.UpdatedByItself];
            else Paused = true;
        }
        return MayResume;
    }

    /// <summary>Runs one that needs a click, for that click; null when there is none by that id to run, as while it runs.</summary>
    public async Task<UpgradeOutcome?> ClickAsync(string id, Func<UpgradeAction, Task<UpgradeOutcome>> run) =>
        Left.FirstOrDefault(action => action.Id == id) is { } action ? await RunOneAsync(action, run) : null;

    /// <summary>It was updated elsewhere (its button in Settings): nothing is left of it here.</summary>
    public void UpdatedElsewhere(string id)
    {
        if (Left.FirstOrDefault(action => action.Id == id) is { } action) Settle(action, UpgradeOutcome.Updated);
    }

    private async Task<UpgradeOutcome> RunOneAsync(UpgradeAction action, Func<UpgradeAction, Task<UpgradeOutcome>> run)
    {
        Set(action with { State = UpgradeActionState.Running });
        UpgradeOutcome outcome;
        try { outcome = await run(action); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { outcome = UpgradeOutcome.Failed; }
        return Settle(action, outcome);
    }

    private UpgradeOutcome Settle(UpgradeAction action, UpgradeOutcome outcome)
    {
        Set(action with { State = outcome == UpgradeOutcome.Updated ? UpgradeActionState.Updated : UpgradeActionState.NeedsClick, InUse = outcome == UpgradeOutcome.InUse, Unsure = false });
        return outcome;
    }

    private void Set(UpgradeAction action) => Actions = [.. Actions.Select(other => other.Id == action.Id ? action : other)];

    // ---- What is said ----

    public static string LeftTitle(UpgradeAction action) => action.Name + " needs an update";

    /// <summary>Why it is left, what finishes it, and, where sessions would have started (<paramref name="resumeHeld"/>), that they did not.</summary>
    public static string LeftMessage(UpgradeAction action, bool resumeHeld) =>
        (action.InUse ? "It could not be updated automatically because an Antigravity session has it open. It can be updated once every open Antigravity session is closed."
            : action.Unsure ? "It was not updated automatically because Antigravity's settings could not be read, and it may be turned off there. Any open Antigravity session keeps it from being updated and is best closed first."
            : "It could not be updated automatically. Any open Antigravity session keeps it from being updated and is best closed first.")
        + (resumeHeld ? " Resume all on launch is paused, and the saved sessions are ready to resume." : "");

    public static string ClickedTitle(UpgradeAction action) => action.Name + " updated";

    public static string ClickedMessage(bool resumeHeld) =>
        resumeHeld ? "Automatic resume was paused for this launch. The saved sessions are ready to resume (F5)." : "New Antigravity sessions use it.";
}
