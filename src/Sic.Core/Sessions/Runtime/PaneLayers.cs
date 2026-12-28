namespace Sic.Core.Sessions.Runtime;

/// <summary>What lies uppermost in a pane: the page of one that has no terminal, its terminal, or an app view over the terminal.</summary>
public enum PaneLayer { Page, Terminal, App }

/// <summary>
/// A view of a pane's session that stays where it is, at its full size and loaded, while another lies over it. Covered, it takes no press, no drop, no
/// key and no Tab, and a screen reader does not find it; what it shows goes on. It is never collapsed, taken out of the window or given another size for
/// that: a terminal's page would stop drawing, or have its program draw everything again.
/// </summary>
public interface IPaneLayer
{
    void Cover(bool covered);
}

/// <summary>
/// Which of a pane's views lies uppermost, the one that takes what the user does. A change of it moves nothing of the session: it covers one view and
/// uncovers the other, and no more. Used on the window's thread.
/// </summary>
public sealed class PaneLayers
{
    private IPaneLayer? _terminal, _app;

    /// <summary>The view asked for, also while there is no app view to show.</summary>
    public ViewMode Wanted { get; private set; }

    /// <summary>The view the pane's session has: a terminal for as long as there is no app view for it.</summary>
    public ViewMode Mode => Wanted == ViewMode.App && _app is not null ? ViewMode.App : ViewMode.Terminal;

    /// <summary>What lies uppermost. A pane without a terminal shows its page, whatever view it is to have.</summary>
    public PaneLayer Top => _terminal is null ? PaneLayer.Page : Mode == ViewMode.App ? PaneLayer.App : PaneLayer.Terminal;

    /// <summary>The pane has this terminal now; null for none.</summary>
    public void Mount(IPaneLayer? terminal) => Arrange(() => _terminal = terminal);

    /// <summary>There is this app view to show; null for none. It lies uppermost at once where one was wanted, and the terminal does again where it goes; one let go of is covered.</summary>
    /// <param name="uncovered">As for <see cref="Show"/>.</param>
    /// <returns>Whether another view lies uppermost now.</returns>
    public bool Offer(IPaneLayer? app, Action? uncovered = null)
    {
        var before = _app;
        var another = Arrange(() => _app = app, uncovered);
        if (!ReferenceEquals(before, app)) before?.Cover(true);
        return another;
    }

    /// <param name="uncovered">Run once the new uppermost view takes input and before the other one stops to, when it is another: the keyboard is moved then, and is never nowhere.</param>
    /// <returns>Whether another view lies uppermost now.</returns>
    public bool Show(ViewMode mode, Action? uncovered = null) => Arrange(() => Wanted = mode == ViewMode.App ? ViewMode.App : ViewMode.Terminal, uncovered);

    private bool Arrange(Action change, Action? uncovered = null)
    {
        var was = Top;
        change();
        var now = Top;
        if (now == PaneLayer.Terminal) _terminal?.Cover(false);
        if (now == PaneLayer.App) _app?.Cover(false);
        if (now != was) uncovered?.Invoke();
        if (now != PaneLayer.Terminal) _terminal?.Cover(true);
        if (now != PaneLayer.App) _app?.Cover(true);
        return now != was;
    }
}
