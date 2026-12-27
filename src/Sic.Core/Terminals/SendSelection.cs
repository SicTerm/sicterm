using System.Text;

namespace Sic.Core.Terminals;

/// <summary>A pane as Insert selection into sees it.</summary>
/// <param name="Agent">What it runs, with its distribution when it runs in one.</param>
/// <param name="Running">Its agent runs: not starting, and not on its way out.</param>
/// <param name="Blocked">Its agent waits for the user's answer or permission.</param>
/// <param name="LeadControlled">A sub-agent its lead directs: text put in its prompt would take it over.</param>
public sealed record SendPane(string Id, string Title, string Agent, bool Shell = false, bool Running = true, bool Blocked = false, bool LeadControlled = false);

/// <summary>A tab, with its panes in their order.</summary>
public sealed record SendTab(string Name, IReadOnlyList<SendPane> Panes);

/// <summary>A workspace, with its tabs in the strip's order.</summary>
/// <param name="Where">What tells it from another of its name (<see cref="Workspaces.Where"/>); null when none has it.</param>
public sealed record SendWorkspace(string Name, IReadOnlyList<SendTab> Tabs, string? Where = null);

/// <summary>A pane in the menu.</summary>
/// <param name="Off">Why it is greyed, in a word or two; null when it can be chosen.</param>
public sealed record SendTarget(string PaneId, string Label, string? Off = null);

/// <summary>The panes of another workspace.</summary>
public sealed record SendWorkspaceTargets(string Name, IReadOnlyList<SendTarget> Targets);

/// <summary>What Insert selection into lists.</summary>
public sealed record SendMenu(IReadOnlyList<SendTarget> ThisTab, IReadOnlyList<SendTarget> OtherTabs, IReadOnlyList<SendWorkspaceTargets> OtherWorkspaces)
{
    public bool IsEmpty => ThisTab.Count == 0 && OtherTabs.Count == 0 && OtherWorkspaces.Count == 0;
}

/// <summary>Insert selection into: which panes text picked in a terminal can go to, what goes there, and why something does not. It is never sent, only put in the prompt.</summary>
public static class SendSelection
{
    /// <summary>
    /// The most that goes in, in UTF-8 bytes. What the page sends back of a paste is dropped unseen past 1 MiB of JSON (TerminalView), and
    /// JSON takes at most six bytes for one of these, so nothing within this limit can be.
    /// </summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>What is on a greyed pane that waits for the user.</summary>
    public const string NeedsYou = "Needs you";

    /// <summary>The one line of a menu with nothing to choose.</summary>
    public const string NoTargets = "No other running agent panes";

    /// <summary>
    /// The panes offered for text picked in the pane <paramref name="sourceId"/>: those of its tab, then of its workspace's other tabs, then of
    /// each other workspace that has any. A pane that waits for the user is greyed; one that cannot take text at all is left out.
    /// </summary>
    public static SendMenu Menu(string sourceId, IReadOnlyList<SendWorkspace> workspaces)
    {
        List<Placed> here = [], beside = [];
        List<SendWorkspaceTargets> elsewhere = [];
        foreach (var workspace in workspaces)
        {
            var ofSource = workspace.Tabs.Any(tab => Holds(tab, sourceId));
            List<Placed> others = [];
            foreach (var tab in workspace.Tabs)
                (Holds(tab, sourceId) ? here : ofSource ? beside : others).AddRange(tab.Panes.Where(pane => IsListed(sourceId, pane)).Select(pane => new Placed(pane, tab.Name)));
            if (others.Count > 0) elsewhere.Add(new(workspace.Where is { } where ? workspace.Name + " (" + where + ")" : workspace.Name, Labelled(others)));
        }
        // The two are in one list, so a label stands for one pane of both.
        var labelled = Labelled([.. here, .. beside]);
        return new(labelled[..here.Count], labelled[here.Count..], elsewhere);
    }

    private readonly record struct Placed(SendPane Pane, string Tab);

    private static bool Holds(SendTab tab, string id) => tab.Panes.Any(pane => pane.Id == id);

    private static bool IsListed(string sourceId, SendPane pane) => pane.Id != sourceId && pane is { Shell: false, Running: true, LeadControlled: false };

    /// <summary>Each pane's name and agent; its tab as well where two would read the same, and a number where they still do.</summary>
    private static List<SendTarget> Labelled(IReadOnlyList<Placed> panes)
    {
        static string Plain(Placed placed) => placed.Pane.Title.Length == 0 || placed.Pane.Title == placed.Pane.Agent ? placed.Pane.Agent : placed.Pane.Title + " · " + placed.Pane.Agent;
        static HashSet<string> Repeated(IEnumerable<string> labels) => labels.GroupBy(label => label, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var twice = Repeated(panes.Select(Plain));
        var labels = panes.Select(placed => Plain(placed) is var label && twice.Contains(label) ? label + " (" + placed.Tab + ")" : label).ToList();
        var still = Repeated(labels);
        var taken = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        return [.. panes.Select((placed, index) =>
        {
            var label = labels[index];
            if (still.Contains(label)) label += " " + (taken[label] = taken.GetValueOrDefault(label) + 1);
            return new SendTarget(placed.Pane.Id, label, placed.Pane.Blocked ? NeedsYou : null);
        })];
    }

    /// <summary>Why nothing goes into <paramref name="pane"/> as things are now; null when it can. Asked again at the click and before the text goes in.</summary>
    /// <param name="pane">Null for a pane that is gone, or has another terminal than the one that was chosen.</param>
    /// <param name="asks">Whether its transcript shows a question of its agent's open, which not every agent reports; null when there is a transcript that could not be read for it.</param>
    public static string? Refusal(string sourceId, SendPane? pane, bool? asks = false) =>
        pane is null ? "The pane has closed or was started again."
        : pane.Id == sourceId || pane.Shell ? "The pane takes no selection."
        : !pane.Running ? pane.Agent + " is not running."
        : pane.LeadControlled ? "The sub-agent is under its lead's control."
        : pane.Blocked || asks == true ? pane.Agent + " waits for an answer."
        : asks is null ? "Whether " + pane.Agent + " waits for an answer could not be checked."
        : null;

    /// <summary>Why a prompt did not take the text: with no bracketed paste a line break in it would be an Enter, and a tab a key.</summary>
    public static string NoPaste(string agent) => agent + " takes no line breaks or tabs in its prompt now.";

    /// <summary>Why a program that is to show a screen of its own was given nothing.</summary>
    public static string NoPrompt(string agent) => agent + " shows no prompt now.";

    /// <summary>The program was given nothing: its terminal did not answer, or had stopped by the time the text was to be written.</summary>
    public const string NotTaken = "The pane's terminal did not take it.";

    /// <summary>The write broke off, so how much the program has is not known.</summary>
    public const string Unconfirmed = "The pane's terminal did not confirm it. Some of it may be in the prompt.";

    /// <summary>The title of the notice that says <paramref name="why"/>: that nothing went in is said only where that is known.</summary>
    public static string NoticeTitle(string why) => why == Unconfirmed ? "Selection insert not confirmed" : "Selection not inserted";

    /// <summary>
    /// The picked text as it goes into a prompt: without the control characters a paste loses (<see cref="ClipboardText.ForPaste"/>) and
    /// without the blank lines before and after it, and otherwise as it was, each line break a CR. Nothing is cut: empty or longer text is refused.
    /// </summary>
    public static (string Text, string? Refused) Prepare(string picked)
    {
        var lines = ClipboardText.ForPaste(picked).Split('\r');
        var first = Array.FindIndex(lines, line => !string.IsNullOrWhiteSpace(line));
        if (first < 0) return ("", "The selection has no text.");
        var last = Array.FindLastIndex(lines, line => !string.IsNullOrWhiteSpace(line));
        var text = string.Join('\r', lines[first..(last + 1)]);
        var bytes = Encoding.UTF8.GetByteCount(text);
        return bytes <= MaxBytes ? (text, null) : ("", $"The selection is {(bytes + 1023) / 1024:N0} KB. The limit is {MaxBytes / 1024} KB.");
    }
}
