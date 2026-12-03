using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;

namespace Sic.App;

/// <summary>
/// Settings → Window opacity (November 12, 2026; docs/decisions/window-transparency.md): below 100 %, Windows blends
/// the whole window with what is behind it, the terminals and their text included, as a layered window. It is the one way a
/// terminal here can be seen through: WinUI's WebView2 paints a solid color where its page is clear, so a see-through terminal
/// background is not to be had. Unlike the frosted chrome it shows over Remote Desktop too. At 100 % the window is not layered.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The least solid the window goes, in percent; below this the terminals stop being readable over a busy desktop.</summary>
    internal const int WindowOpacityMin = 50;
    private TextBlock? _windowOpacityValue;

    internal static int ClampWindowOpacity(int percent) => Math.Clamp(percent, WindowOpacityMin, 100);

    /// <summary>Saved and applied at once, as the slider moves.</summary>
    internal void SetWindowOpacity(int percent)
    {
        percent = ClampWindowOpacity(percent);
        if (_preferences.WindowOpacity != percent)
        {
            _preferences.WindowOpacity = percent;
            SavePreferences();
        }
        ApplyWindowOpacity();
        if (_windowOpacityValue is not null) _windowOpacityValue.Text = percent + "%";
    }

    /// <summary>
    /// Puts the saved opacity on the window. Also called after the window changes presenter (full screen and back), which may
    /// rewrite the window's styles.
    /// </summary>
    private void ApplyWindowOpacity()
    {
        var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var style = GetWindowLongPtr(window, ExtendedStyle);
        var layered = (style & LayeredStyle) != 0;
        if (_preferences.WindowOpacity >= 100)
        {
            if (!layered) return;
            SetWindowLongPtr(window, ExtendedStyle, style & ~LayeredStyle);
            RedrawWindow(window, 0, 0, 0x0001 | 0x0004 | 0x0080 | 0x0400);
            return;
        }
        if (!layered) SetWindowLongPtr(window, ExtendedStyle, style | LayeredStyle);
        SetLayeredWindowAttributes(window, 0, (byte)Math.Round(255 * _preferences.WindowOpacity / 100.0), 2);
    }

    private TextBlock? _terminalOpacityValue;

    /// <summary>
    /// Settings → Terminal opacity (December 3, 2026; Sic.Core.Appearance.TerminalOpacity), saved and applied at once, as the
    /// slider moves: the running terminals' background at that share, their text solid. A pane not yet running stays solid:
    /// it is XAML over the window's solid base, which a see-through XAML surface cannot see past. Unlike
    /// window opacity nothing is layered: the page paints its background see-through over a clear browser backing
    /// (TerminalView.BackingKeys), and the window's backdrop shows there. A solid chrome has Mica for a backdrop, which is
    /// not see-through, so below 100 % it takes the clear backdrop and its own surfaces are painted solid over it.
    /// </summary>
    internal void SetTerminalOpacity(int percent)
    {
        percent = Sic.Core.Appearance.TerminalOpacity.Clamp(percent);
        if (_preferences.TerminalOpacity != percent)
        {
            _preferences.TerminalOpacity = percent;
            SavePreferences();
        }
        var backdrop = Sic.Core.Appearance.TerminalOpacity.Backdrop(_preferences.Chrome, percent);
        if (_backdrop.Style != backdrop)
        {
            _backdrop.Style = backdrop;
            ApplyThemeChrome();
        }
        if (_terminalOpacityValue is not null) _terminalOpacityValue.Text = percent + "%";
        foreach (var pane in AllPanes.ToArray())
        {
            if (pane.Terminal is not { } terminal) continue;
            _ = ApplyBackgroundOpacity(terminal, percent);
        }

        // Called from the slider's handler, so a terminal that fails is logged and the rest still take the change.
        static async Task ApplyBackgroundOpacity(TerminalView terminal, int percent)
        {
            try { await terminal.ApplyBackgroundOpacityAsync(percent); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("terminal opacity: " + exception.Message); }
        }
    }

    /// <summary>
    /// Writes the transparency of the window and of every terminal to sic.log: the chrome and the backdrop, whether Windows
    /// composes the window with its alpha, and for each terminal its backing (TerminalView.BackingKeys), the browser control's
    /// state, and the alphas its page paints. Logged on a tab change, a chrome change and the window's activation while the
    /// terminals are see-through, and on Ctrl+Shift+F12 always: a terminal reported solid can then be traced to the layer that is.
    /// </summary>
    internal async Task LogTransparencyAsync(string reason)
    {
        try
        {
            var selected = SelectedHost?.Panes.ToHashSet() ?? [];
            Diagnostics.Log($"transparency ({reason}): chrome {_preferences.Chrome}, terminal opacity {_preferences.TerminalOpacity}, window opacity {_preferences.WindowOpacity}, "
                + $"backdrop {_backdrop.Style}, clear drawn {_backdrop.ClearDrawn}, root {(_root.Background is null ? "clear" : ReferenceEquals(_root.Background, _theme.Base) ? "base" : "other")}, "
                + $"active {_windowActive}, full screen {_fullScreen}");
            foreach (var pane in AllPanes.ToArray())
            {
                var shown = selected.Contains(pane) ? "shown" : "hidden";
                if (pane.Terminal is not { } terminal) { Diagnostics.Log($"  {pane.Descriptor.AgentId} ({shown}): no terminal"); continue; }
                var page = "page not ready";
                if (terminal.Ready.IsCompletedSuccessfully)
                {
                    var (wanted, alpha, color, layers) = await terminal.ReadBackgroundAlphasAsync();
                    page = $"page wants {wanted:0.00}, paints {alpha:0.00} in {color}, layers over it {layers:0.00}";
                }
                Diagnostics.Log($"  {pane.Descriptor.AgentId} ({shown}): {terminal.BackingReport}; {page}");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("transparency log failed: " + exception.Message); }
    }

    private int _recomposeStep;

    /// <summary>
    /// Trial, Ctrl+Shift+F11: on a PC that draws the acrylic, the window was seen composed solid after the chrome changes, every
    /// layer of ours still see-through (sic.log), until a resize of the window. Each press tries the next of three ways to
    /// have Windows compose it again, lightest first, and logs which, so the first that brings the transparency back names the
    /// fix: the backdrop laid on again, the frame recalculated, then the window a pixel wider and back.
    /// </summary>
    internal async Task RecomposeAsync()
    {
        var step = _recomposeStep++ % 3 + 1;
        try
        {
            switch (step)
            {
                case 1: _backdrop.Reapply(); break;
                case 2: _backdrop.RecalculateFrame(); break;
                default:
                    if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: not Microsoft.UI.Windowing.OverlappedPresenterState.Restored })
                    {
                        Diagnostics.Log("recompose 3 (resize): skipped, the window is not restored");
                        return;
                    }
                    var size = AppWindow.Size;
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(size.Width + 1, size.Height));
                    await Task.Delay(150);
                    AppWindow.Resize(size);
                    break;
            }
            Diagnostics.Log("recompose " + step + " (" + (step switch { 1 => "backdrop laid on again", 2 => "frame recalculated", _ => "a pixel wider and back" }) + ")");
            await LogTransparencyAsync("after recompose " + step);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("recompose " + step + " failed: " + exception.Message); }
    }

    /// <summary>
    /// The automatic entries of <see cref="LogTransparencyAsync"/>: only while the terminals are see-through, so a solid setup
    /// logs nothing, and a moment later, so a tab just chosen has drawn.
    /// </summary>
    private void LogTransparencyIfSeeThrough(string reason)
    {
        if (!Sic.Core.Appearance.TerminalOpacity.SeeThrough(_preferences.TerminalOpacity)) return;
        _ = Later();
        async Task Later() { await Task.Delay(600); await LogTransparencyAsync(reason); }
    }

    /// <summary>What Windows has for the window: whether it is layered, and the alpha it is blended at (255 when it is not).</summary>
    internal (bool Layered, byte Alpha) ReadWindowOpacity()
    {
        var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if ((GetWindowLongPtr(window, ExtendedStyle) & LayeredStyle) == 0) return (false, 255);
        return GetLayeredWindowAttributes(window, out _, out var alpha, out var flags) && (flags & 2) != 0 ? (true, alpha) : (true, (byte)255);
    }

    private const int ExtendedStyle = -20;
    private const nint LayeredStyle = 0x80000;
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", ExactSpelling = true)] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLayeredWindowAttributes(nint window, out uint key, out byte alpha, out uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RedrawWindow(nint window, nint rectangle, nint region, uint flags);
}
