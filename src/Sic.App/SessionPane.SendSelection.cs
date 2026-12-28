using Microsoft.UI.Xaml.Controls;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>A pane offered for picked text, with the terminal and the run it had then: started again, it has others, and its agent is not the one that was chosen.</summary>
internal sealed record SendPlace(SessionPane Pane, TerminalView? Terminal, RunKey Run);

/// <summary>What Insert selection into lists as its menu opens, and the panes by their ids.</summary>
internal sealed record SendOffer(SendMenu Menu, IReadOnlyDictionary<string, SendPlace> Places);

/// <summary>The text picked in a pane's terminal, and the menu that puts it in another pane's prompt (MainWindow.SendSelection.cs).</summary>
internal sealed partial class SessionPane
{
    /// <summary>
    /// The program's last copy (OSC 52), when the user's own key, click or drag asked for it (<see cref="PickedText.OfProgram"/>); null when
    /// nobody asked for the last one, or it was refused or did not reach the clipboard.
    /// </summary>
    private ProgramCopy? _programCopy;

    /// <summary>The panes that text picked in this one can go to, as they are now.</summary>
    internal Func<SessionPane, SendOffer>? SendTargets { get; set; }

    /// <summary>A pane was chosen under Insert selection into, for the text picked as the menu opened. Raised once the menu has closed.</summary>
    internal event Action<SessionPane, SendPlace, Task<string>>? SendSelectionRequested;

    /// <summary>The program's copy while it is what the user picked; null otherwise.</summary>
    private string? FreshCopy(bool programCopied) => PickedText.Fresh(programCopied, _programCopy, UserInput.Count);

    /// <summary>Whether a right-click found picked text.</summary>
    private bool HasPicked(TerminalContextMenuRequest request) => request.HasSelection || FreshCopy(request.ProgramCopied) is not null;

    /// <summary>The text a right-click found picked: with its request, or, too long for that, the page's own copy of it as it was then.</summary>
    private async Task<string> PickedTextAsync(TerminalView terminal, TerminalContextMenuRequest request)
    {
        // Taken before anything is waited for: the program may copy again.
        var copy = FreshCopy(request.ProgramCopied);
        var selection = request.Selection ?? (request.Snapshot is { } kept ? await terminal.TakeSnapshotAsync(kept) : null);
        return PickedText.Of(request.HasSelection, selection, copy);
    }

    /// <summary>The text picked in the terminal now, with no right-click to tell of it (Consult); empty when there is none.</summary>
    internal async Task<string> PickedTextAsync()
    {
        if (Terminal is not { Ready.IsCompletedSuccessfully: true } terminal) return "";
        var (selection, copied) = await terminal.ReadPickedAsync();
        return PickedText.Of(selection.Length > 0, selection, ReferenceEquals(Terminal, terminal) ? FreshCopy(copied) : null);
    }

    /// <summary>Insert selection into, with the panes there are as the menu opens; greyed with nothing picked, as Copy is.</summary>
    private MenuFlyoutSubItem SendSelectionItem(bool picked, Action<SendPlace> choose)
    {
        var menu = new MenuFlyoutSubItem { Text = "Insert selection into", Icon = new FontIcon { Glyph = InsertGlyph, FontFamily = Theme.Icons }, IsEnabled = picked };
        var offer = SendTargets?.Invoke(this);
        void Add(IList<MenuFlyoutItemBase> items, IReadOnlyList<SendTarget> targets)
        {
            foreach (var target in targets)
            {
                var item = new MenuFlyoutItem { Text = target.Label, Tag = target.PaneId, IsEnabled = target.Off is null };
                // Beside the name: the tooltip of a greyed item is not shown.
                if (target.Off is { } why) item.KeyboardAcceleratorTextOverride = why;
                var place = offer!.Places[target.PaneId];
                item.Click += (_, _) => choose(place);
                items.Add(item);
            }
        }
        if (offer?.Menu is not { IsEmpty: false } panes)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = SendSelection.NoTargets, IsEnabled = false });
            return menu;
        }
        Add(menu.Items, panes.ThisTab);
        if (panes.ThisTab.Count > 0 && panes.OtherTabs.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        Add(menu.Items, panes.OtherTabs);
        if (menu.Items.Count > 0 && panes.OtherWorkspaces.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var workspace in panes.OtherWorkspaces)
        {
            var list = new MenuFlyoutSubItem { Text = workspace.Name };
            Add(list.Items, workspace.Targets);
            menu.Items.Add(list);
        }
        return menu;
    }

    private const string InsertGlyph = "\uE8AC";
}
