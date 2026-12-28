namespace Sic.Core.Sessions.Runtime;

/// <summary>How a pane shows its session. Which one it is says nothing of the session: a change of it starts, ends and moves nothing.</summary>
public enum ViewMode { Terminal, App }

/// <summary>Reads and settles a <see cref="ViewMode"/>: whatever is not known to be an app view is a terminal.</summary>
public static class ViewModes
{
    /// <summary>The view a saved word names, in any case; <see cref="ViewMode.Terminal"/> for none, and for one this SicTerm does not know, as a newer one may have saved.</summary>
    public static ViewMode Parse(string? saved) =>
        string.Equals(saved?.Trim(), nameof(ViewMode.App), StringComparison.OrdinalIgnoreCase) ? ViewMode.App : ViewMode.Terminal;

    /// <summary>The view a pane of <paramref name="tool"/> has when <paramref name="wanted"/> is asked for: a shell has no conversation to show, so it is always a terminal.</summary>
    /// <param name="tool">The tool the pane starts ("shell" for PowerShell or a distribution's shell); none is taken for a shell.</param>
    public static ViewMode Normalize(ViewMode wanted, string? tool) => wanted == ViewMode.App && !IsShell(tool) ? ViewMode.App : ViewMode.Terminal;

    /// <summary><see cref="Parse"/> and <see cref="Normalize(ViewMode, string?)"/> in one.</summary>
    public static ViewMode Normalize(string? saved, string? tool) => Normalize(Parse(saved), tool);

    // A pane's own word is "shell"; the setup guide lists it as "powershell".
    private static bool IsShell(string? tool) => string.IsNullOrWhiteSpace(tool)
        || tool.Trim() is var named && (named.Equals("shell", StringComparison.OrdinalIgnoreCase) || named.Equals("powershell", StringComparison.OrdinalIgnoreCase));
}
