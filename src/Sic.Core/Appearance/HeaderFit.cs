namespace Sic.Core.Appearance;

/// <summary>What a pane's header would show, each part's width in DIPs, 0 for a part there is nothing of.</summary>
public sealed record HeaderParts
{
    /// <summary>What is always there: the padding, the agent's icon, the status mark and Close, with the gaps between them.</summary>
    public double Fixed { get; init; }
    /// <summary>The gap before each part shown beside those.</summary>
    public double Gap { get; init; } = 6;
    public double Title { get; init; }
    /// <summary>The folder button, Find, Pin and Split, whose place the menu button takes.</summary>
    public double Tools { get; init; }
    public double Menu { get; init; }
    /// <summary>What the pane is doing in words, and whether they are urgent: it waits, failed, or reports an error.</summary>
    public double State { get; init; }
    public bool StateUrgent { get; init; }
    public double Model { get; init; }
    public double Mode { get; init; }
    public double Context { get; init; }
    /// <summary>How often the session was compacted; 0 while it was not, or that is not known.</summary>
    public double Compactions { get; init; }
    public double Host { get; init; }
    public double Role { get; init; }
    /// <summary>What a sub-agent's label says beside its name that is a state and not its role, such as having no lead.</summary>
    public double TeamState { get; init; }
    /// <summary>What a sub-agent waits for the user about.</summary>
    public double Waiting { get; init; }
    public double Control { get; init; }
    public double ControlShort { get; init; }
    public double Chip { get; init; }
    public double ChipShort { get; init; }
    public double Direct { get; init; }
    public double DirectShort { get; init; }
    public double Link { get; init; }
    /// <summary>The mark that stands for urgent words no other mark does, an action's error or a sub-agent's state in its team; 0 when there are none.</summary>
    public double Alert { get; init; }
}

/// <summary>What a pane's header shows at its width (<see cref="HeaderFit"/>); a width is the most that part may take.</summary>
public sealed record HeaderShown
{
    public bool Path { get; init; }
    public bool Tools { get; init; } = true;
    public bool Model { get; init; } = true;
    public bool Mode { get; init; } = true;
    public bool Context { get; init; } = true;
    public bool Compactions { get; init; } = true;
    public bool Host { get; init; } = true;
    public bool Role { get; init; } = true;
    public bool Link { get; init; } = true;
    public bool Chip { get; init; } = true;
    public bool ChipWhole { get; init; } = true;
    public bool Direct { get; init; } = true;
    public bool DirectWhole { get; init; } = true;
    public bool ControlWhole { get; init; } = true;
    /// <summary>What the title may take, and the words of the state, of the team's state and of the wait; 0 leaves those words out.</summary>
    public double Title { get; init; }
    public double State { get; init; }
    public double TeamState { get; init; }
    public double Waiting { get; init; }
    /// <summary>Whether urgent words are cut or left out, and their mark is shown for them.</summary>
    public bool Alert { get; init; }
}

/// <summary>
/// One rule for what every pane's header shows at its width, whatever the pane is. As it narrows it gives up, in this order: the
/// folder, the buttons the menu also has, the model, the permission mode, the context, the compactions, the role, words for a
/// state that wants nobody, the host; then the words of Direct, of the lead's chip and of Take over, which keep their icons, and the first two
/// wholly. The title, the marks of an urgent state, Take over or Hand back, the menu and Close are never given up: under that the
/// urgent words and then the title are cut short, and words with no mark of their own have <see cref="HeaderParts.Alert"/> beside them.
/// </summary>
public static class HeaderFit
{
    /// <summary>The room the title keeps while anything else can give way.</summary>
    public const double TitleRoom = 96;
    /// <summary>The least it is cut to, about four letters.</summary>
    public const double TitleLeast = 32;
    /// <summary>The least room words are shown in, which "Needs you" has whole; in less they are a fragment that says nothing, and the mark speaks for them.</summary>
    public const double WordsLeast = 56;
    /// <summary>The least the title keeps beside such words, about eight letters.</summary>
    public const double TitleBesideWords = 56;
    /// <summary>The least room the folder is shown in.</summary>
    public const double PathLeast = 72;

    /// <param name="scale">The interface's text size, as a share of the usual one, which every room for text grows with.</param>
    public static HeaderShown Fit(double width, HeaderParts parts, double scale = 1)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var shown = Share(width, parts, scale);
        if (parts.Alert <= 0 || !(parts.StateUrgent && shown.State < parts.State) && shown.TeamState >= parts.TeamState) return shown;
        return Share(width, parts with { Fixed = parts.Fixed + parts.Alert + parts.Gap }, scale) with { Alert = true };
    }

    /// <summary>Whether the header's words report that something the user asked for failed, in a pane that goes on as before.</summary>
    public static bool IsError(string? words) =>
        words is not null && (words.StartsWith("Error: ", StringComparison.Ordinal) || words.StartsWith(FolderNotFound, StringComparison.Ordinal));

    public const string FolderNotFound = "Folder not found: ";

    private static HeaderShown Share(double width, HeaderParts parts, double scale)
    {
        double wordsLeast = WordsLeast * scale;
        var shown = new HeaderShown();
        var title = Math.Min(parts.Title, TitleRoom * scale);
        double Part(double size) => size > 0 ? size + parts.Gap : 0;
        // The urgent words at their least: they are cut before the title gives way, and are whole again below if there is room.
        double Words(double size) => size > 0 ? Math.Min(size, wordsLeast) + parts.Gap : 0;
        double Needed(HeaderShown now) => parts.Fixed + title
            + (now.Tools ? Part(parts.Tools) : Part(parts.Menu)) + (now.Model ? Part(parts.Model) : 0) + (now.Mode ? Part(parts.Mode) : 0)
            + (now.Context ? Part(parts.Context) : 0) + (now.Compactions ? Part(parts.Compactions) : 0) + (now.Host ? Part(parts.Host) : 0) + (now.Role ? Part(parts.Role) : 0) + (now.Link ? Part(parts.Link) : 0)
            + (now.State > 0 ? parts.StateUrgent ? Words(parts.State) : Part(parts.State) : 0) + Words(parts.TeamState) + Words(parts.Waiting)
            + Part(now.ControlWhole ? parts.Control : parts.ControlShort)
            + (now.Chip ? Part(now.ChipWhole ? parts.Chip : parts.ChipShort) : 0) + (now.Direct ? Part(now.DirectWhole ? parts.Direct : parts.DirectShort) : 0);
        shown = shown with { State = parts.State };
        Func<HeaderShown, HeaderShown>[] steps =
        [
            now => now with { Tools = false }, now => now with { Model = false }, now => now with { Mode = false }, now => now with { Context = false },
            now => now with { Compactions = false }, now => now with { Role = false }, now => parts.StateUrgent ? now : now with { State = 0 }, now => now with { Host = false },
            now => now with { DirectWhole = false }, now => now with { ChipWhole = false }, now => now with { Link = false }, now => now with { ControlWhole = false },
            now => now with { Direct = false }, now => now with { Chip = false }
        ];
        foreach (var step in steps)
        {
            if (Needed(shown) <= width) break;
            shown = step(shown);
        }
        // What is left goes to the urgent words, the wait first, then to the title, then to the folder.
        var spare = width - (Needed(shown) - Words(parts.Waiting) - Words(parts.TeamState) - (parts.StateUrgent ? Words(parts.State) : 0) - title);
        var least = Math.Min(parts.Title, TitleBesideWords * scale);
        double Take(double size)
        {
            if (size <= 0) return 0;
            var room = Math.Min(size, spare - least - parts.Gap);
            if (room < Math.Min(size, wordsLeast)) return 0;
            // Words that would push the title under its room are cut to their least first.
            if (spare - room - parts.Gap < title) room = Math.Max(Math.Min(size, wordsLeast), Math.Min(room, spare - parts.Gap - title));
            spare -= room + parts.Gap;
            return room;
        }
        var waiting = Take(parts.Waiting);
        var team = Take(parts.TeamState);
        var state = parts.StateUrgent ? Take(parts.State) : shown.State;
        var name = Math.Max(0, Math.Min(parts.Title, spare));
        return shown with { Waiting = waiting, TeamState = team, State = state, Title = name, Path = spare - name - parts.Gap >= PathLeast };
    }
}
