using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Sic.Core.Sessions.Runtime;

namespace Sic.App;

/// <summary>A view of a pane's session over its terminal, drawn opaque from edge to edge. Covered, it hides its own controls from a screen reader; the host sees to the rest.</summary>
internal interface IPaneAppSurface : IPaneLayer
{
    FrameworkElement Element { get; }

    /// <summary>What takes the keyboard when the surface has it.</summary>
    UIElement? KeyboardStop { get; }

    Task FocusInputAsync();
}

/// <summary>What of a pane shows its session: its terminal or an app view of it, or the page of a pane that has no terminal.</summary>
internal interface IPaneViewHost
{
    /// <summary>The view the session has: a terminal for as long as there is no app view for it.</summary>
    ViewMode Mode { get; }

    /// <summary>The terminal, whether it is seen or lies under an app view; null while the page shows.</summary>
    TerminalView? Terminal { get; }

    /// <summary>Whether the page of a pane that is not running shows.</summary>
    bool IsPreview { get; }

    /// <summary>Whether what would take the keyboard has joined the window.</summary>
    bool InputLoaded { get; }

    /// <summary>Shows <paramref name="terminal"/> in place of the page, or of the terminal before it.</summary>
    void MountTerminal(TerminalView terminal);

    /// <summary>Shows <paramref name="page"/> in place of the terminal, or of the page before it.</summary>
    void ShowPreview(ScrollViewer page);

    /// <summary>Shows the session so from now on. Nothing of the session changes, nor of the terminal's size or its page.</summary>
    void Show(ViewMode mode);

    /// <summary>What takes the keyboard when the pane has it; null when there is nothing, or it has yet to load.</summary>
    UIElement? KeyboardStop { get; }

    Task FocusInputAsync();

    /// <summary>Holds the terminal's refit, or lets it fit again, under an app view too (<see cref="TerminalView.HoldFit"/>).</summary>
    void HoldFit(bool held);
}

/// <summary>
/// The pane's views in layers, one over the other at the full size of its body. The terminal stays where it is from the start of its program until the pane
/// has another or its page: under an app view it is covered, never collapsed, resized or taken out of the window, any of which stops its page or has the
/// program draw everything again (<see cref="PaneLayers"/>).
/// </summary>
internal sealed class PaneViewHost : IPaneViewHost
{
    private readonly PaneLayers _layers = new();
    // Over the terminal and out of sight by its opacity, not collapsed: a surface may have a page of its own.
    private readonly ContentControl _over = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
        IsTabStop = false, IsEnabled = false, IsHitTestVisible = false, Opacity = 0
    };
    private IPaneAppSurface? _app;

    /// <summary>The layers, for the pane's body.</summary>
    internal Grid Layers { get; } = new();

    /// <summary>The page of a pane that is not running; null while it has a terminal.</summary>
    internal ScrollViewer? Page { get; private set; }

    public ViewMode Mode => _layers.Mode;
    public TerminalView? Terminal { get; private set; }
    public bool IsPreview => Page is not null;

    /// <summary>Verification: how many terminals the pane has had.</summary>
    internal int Mounts { get; private set; }

    /// <summary>
    /// The room left free round the terminal alone, not round the app view over it. While that view lies over the find bar too, it is the bar's room, so that the
    /// terminal has the size and the place it had beside it.
    /// </summary>
    internal Thickness TerminalInset
    {
        get;
        set
        {
            field = value;
            if (Terminal is not null) Terminal.Margin = value;
        }
    }

    public bool InputLoaded => _layers.Top switch
    {
        PaneLayer.App => _app!.Element.IsLoaded,
        PaneLayer.Terminal => Terminal!.InputLoaded,
        _ => true
    };

    public UIElement? KeyboardStop => _layers.Top switch
    {
        PaneLayer.App => _app!.Element.IsLoaded ? _app.KeyboardStop : null,
        PaneLayer.Terminal => Terminal!.IsLoaded ? Terminal.FocusTarget : null,
        _ => FocusManager.FindFirstFocusableElement(Layers) as Control
    };

    public Task FocusInputAsync()
    {
        switch (_layers.Top)
        {
            case PaneLayer.App: return _app!.FocusInputAsync();
            case PaneLayer.Terminal: return Terminal!.FocusInputAsync();
            default:
                (KeyboardStop as Control)?.Focus(FocusState.Keyboard);
                return Task.CompletedTask;
        }
    }

    public void MountTerminal(TerminalView terminal)
    {
        if (ReferenceEquals(Terminal, terminal)) return;
        Clear();
        terminal.Margin = TerminalInset;
        Layers.Children.Insert(0, terminal);
        Terminal = terminal;
        Mounts++;
        _layers.Mount(terminal);
        ShowUppermost();
    }

    public void ShowPreview(ScrollViewer page)
    {
        Clear();
        Layers.Children.Insert(0, page);
        Page = page;
        _layers.Mount(null);
        ShowUppermost();
    }

    private void Clear()
    {
        if (Terminal is not null) Layers.Children.Remove(Terminal);
        if (Page is not null) Layers.Children.Remove(Page);
        Terminal = null;
        Page = null;
    }

    public void Show(ViewMode mode) => Rearrange(uncovered => _layers.Show(mode, uncovered));

    /// <summary>Has <paramref name="change"/> put another view uppermost, if it does, and the keyboard go along with it. Every change of the uppermost view over a terminal comes here.</summary>
    private void Rearrange(Action<Action> change)
    {
        // The keyboard goes along only when it is in the view that is covered: a header's name box or another pane keeps it.
        var keyboard = HasKeyboard();
        change(() =>
        {
            // An app view must be enabled before it can take the keyboard, and stay so until it has given it up.
            if (_layers.Top == PaneLayer.App) ShowUppermost();
            if (keyboard) _ = MoveKeyboardAsync();
            ShowUppermost();
        });
    }

    /// <summary>The keyboard is meant for a view that has yet to load: the pane gives it once that has (<see cref="SurfaceLoaded"/>), unless it has gone elsewhere by then.</summary>
    internal Action? KeyboardLate { get; set; }

    /// <summary>The app view has joined the window.</summary>
    internal event RoutedEventHandler? SurfaceLoaded;

    private void OnSurfaceLoaded(object sender, RoutedEventArgs args) => SurfaceLoaded?.Invoke(sender, args);

    private async Task MoveKeyboardAsync()
    {
        if (!InputLoaded) { KeyboardLate?.Invoke(); return; }
        try { await FocusInputAsync(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("pane view: the keyboard could not be moved: " + exception.Message); }
    }

    /// <summary>The app view there is for the session, null for none: an agent's pane has one from the first time it is to be shown so (SessionPane.AppMode.cs).</summary>
    internal void UseAppSurface(IPaneAppSurface? surface)
    {
        if (ReferenceEquals(_app, surface)) return;
        if (_app is { } gone)
        {
            // The terminal takes input, and the keyboard, while the view that had them is still in the window: it would fall to the next control.
            Rearrange(uncovered => _layers.Offer(null, uncovered));
            gone.Element.Loaded -= OnSurfaceLoaded;
            _app = null;
            Layers.Children.Remove(_over);
            _over.Content = null;
        }
        if (surface is not null)
        {
            _app = surface;
            surface.Element.Loaded += OnSurfaceLoaded;
            _over.Content = surface.Element;
            Layers.Children.Add(_over);
            // Shown at once when the session is to be shown so already.
            Rearrange(uncovered => _layers.Offer(surface, uncovered));
        }
        ShowUppermost();
    }

    /// <summary>Has the app view seen and enabled when it lies uppermost, and neither otherwise. The terminal under it is covered by <see cref="PaneLayers"/>.</summary>
    private void ShowUppermost()
    {
        var app = _layers.Top == PaneLayer.App;
        _over.Opacity = app ? 1 : 0;
        _over.IsHitTestVisible = _over.IsEnabled = app;
    }

    private bool HasKeyboard()
    {
        if (Layers.XamlRoot is not { } root) return false;
        for (var at = FocusManager.GetFocusedElement(root) as DependencyObject; at is not null; at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at))
            if (ReferenceEquals(at, Layers)) return true;
        return false;
    }

    public void HoldFit(bool held) => Terminal?.HoldFit(held);
}
