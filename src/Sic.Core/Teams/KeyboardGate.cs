namespace Sic.Core.Teams;

/// <summary>A pane of a tab, as it stands when the keyboard is about to go to one of them.</summary>
/// <param name="LeadId">The pane id of the lead whose sub-agent it is; null for any other pane.</param>
/// <param name="LastActive">The greater, the later it was focused.</param>
/// <param name="Chosen">The user gave it the keyboard, no other pane of the tab has been focused since, and it was not started again since, but by the user in that pane.</param>
public readonly record struct KeyboardPane(string Id, string? LeadId, long LastActive, bool Chosen);

/// <summary>
/// Which pane of a tab may have the keyboard. A key typed in a sub-agent takes it over from its lead, so only the user gives one the
/// keyboard (<see cref="KeyboardPane.Chosen"/>); SicTerm, whatever it does, gives it to the sub-agent's lead in the tab, else to the pane
/// focused last that is no sub-agent. A tab of sub-agents alone holds it, where no key reaches a program.
/// </summary>
public static class KeyboardGate
{
    /// <summary>The pane that has the keyboard when it is meant for <paramref name="wanted"/>, and whether that pane only holds it.</summary>
    public static (string Pane, bool Hold) For(IReadOnlyCollection<KeyboardPane> tab, string wanted)
    {
        var asked = tab.First(pane => pane.Id == wanted);
        if (asked.LeadId is null || asked.Chosen) return (wanted, false);
        return Instead(tab, asked) is { } other ? (other, false) : (wanted, true);
    }

    /// <summary>The pane the keyboard goes on to as <paramref name="leaving"/> goes, and whether it only holds it; null when it is the tab's last.</summary>
    public static (string Pane, bool Hold)? After(IReadOnlyCollection<KeyboardPane> tab, string leaving)
    {
        var gone = tab.First(pane => pane.Id == leaving);
        var rest = tab.Where(pane => pane.Id != leaving).ToList();
        if (rest.Count == 0) return null;
        return gone.LeadId is not null && Instead(rest, gone) is { } other ? (other, false) : For(rest, rest.MaxBy(pane => pane.LastActive).Id);
    }

    private static string? Instead(IReadOnlyCollection<KeyboardPane> tab, KeyboardPane child)
    {
        var others = tab.Where(pane => pane.LeadId is null).ToList();
        if (others.Count == 0) return null;
        return others.Any(pane => pane.Id == child.LeadId) ? child.LeadId : others.MaxBy(pane => pane.LastActive).Id;
    }
}
