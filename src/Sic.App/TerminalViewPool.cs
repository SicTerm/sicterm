using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>
/// One terminal view made ahead of need (December 13, 2026): its browser and page are loaded in a collapsed corner of the
/// window, so a new tab or a split starts its program at once rather than after the page's few hundred milliseconds. Made a
/// moment after launch, taken by the next new session, and made again shortly after. It is made with the terminal settings of
/// its moment (the font and its size, the opacity, the background and its contrast, the theme), which the page opens with: any change to them lets
/// it go, and one that no longer matches is never handed out. Anything else, a card pane or no spare ready, makes a view as
/// before. Off for the verification run, except where it is tested.
/// </summary>
internal sealed class TerminalViewPool
{
    /// <summary>What a spare is made with; one taken must match the settings of the moment.</summary>
    internal sealed record Key(string FontFamily, int FontSize, int BackgroundOpacity, string Theme, bool Light, double Contrast);

    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(1.5), RefillDelay = TimeSpan.FromMilliseconds(500);

    private readonly Grid _host = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Func<Key> _key;
    private readonly Func<Key, TerminalView> _make;
    private readonly DispatcherQueueTimer _timer;
    private TerminalView? _spare;
    private Key? _spareKey;
    private bool _closed;

    internal TerminalViewPool(Panel parent, DispatcherQueue queue, Func<Key> key, Func<Key, TerminalView> make)
    {
        _key = key;
        _make = make;
        parent.Children.Add(_host);
        _timer = queue.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) => Fill();
    }

    /// <summary>Whether a spare is kept. Turning it on makes one after <see cref="FirstDelay"/>; off lets the one there go.</summary>
    internal bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value || _closed) return;
            _enabled = value;
            if (value) Schedule(FirstDelay); else Release();
        }
    }
    private bool _enabled;

    /// <summary>The spare as it stands, ready or not; for verification.</summary>
    internal TerminalView? Spare => _spare;

    /// <summary>
    /// The spare, when one is ready and made with the settings of the moment; null otherwise, and the caller makes a view. A
    /// spare taken is replaced after <see cref="RefillDelay"/>. One of the other background than <paramref name="light"/> asks for
    /// stays for the next: an agent whose light theme cannot be set starts in a dark terminal while the rest are light.
    /// </summary>
    internal TerminalView? Take(bool light)
    {
        if (_spare is not { } view || !view.Ready.IsCompletedSuccessfully) return null;
        // Its page may have gone with its browser since it was ready.
        if (view.ViewFailure is not null || _spareKey != _key()) { Invalidate(); return null; }
        if (view.Light != light) return null;
        _spare = null;
        _host.Children.Remove(view);
        Schedule(RefillDelay);
        return view;
    }

    /// <summary>The terminal settings or the theme changed: the spare goes, and another is made once the changes stop.</summary>
    internal void Invalidate()
    {
        Release();
        if (_enabled && !_closed) Schedule(FirstDelay);
    }

    /// <summary>The window is closing: the spare goes and none is made again.</summary>
    internal void Close()
    {
        _closed = true;
        _timer.Stop();
        Release();
    }

    private void Schedule(TimeSpan delay)
    {
        _timer.Stop();
        _timer.Interval = delay;
        _timer.Start();
    }

    private void Fill()
    {
        if (!_enabled || _closed || _spare is not null) return;
        var key = _key();
        TerminalView view;
        try { view = _make(key); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("terminal pool: no spare: " + exception.Message); return; }
        _spare = view;
        _spareKey = key;
        _host.Children.Add(view);
        _ = WatchAsync(view);
    }

    // A spare whose page fails is let go and not made again until something asks (a change, a take): the failure would repeat.
    private async Task WatchAsync(TerminalView view)
    {
        try { await view.Ready; }
        catch (Exception exception)
        {
            if (ReferenceEquals(_spare, view)) { _spare = null; _host.Children.Remove(view); }
            if (exception is not OperationCanceledException) Diagnostics.Log("terminal pool: the spare's page failed: " + exception.Message);
            try { await view.DisposeAsync(); } catch (Exception disposal) when (disposal is not OutOfMemoryException) { }
        }
    }

    private void Release()
    {
        _timer.Stop();
        if (_spare is not { } view) return;
        _spare = null;
        _spareKey = null;
        _host.Children.Remove(view);
        _ = DisposeQuietlyAsync(view);
    }

    private static async Task DisposeQuietlyAsync(TerminalView view)
    {
        try { await view.DisposeAsync(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("terminal pool: the spare did not close: " + exception.Message); }
    }
}
