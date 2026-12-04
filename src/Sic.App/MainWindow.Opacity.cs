using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Appearance;
using Sic.Core.Terminals;

namespace Sic.App;

/// <summary>
/// Settings → Style's transparency (December 3, 2026; docs/decisions/window-transparency.md). The chrome decides whether
/// anything is see-through and what shows there: solid, nothing is; frosted, the desktop blurred; clear, the desktop as it
/// is. Under a frosted or clear chrome, Terminal opacity sets the terminals' background, their text solid, and Bar and panel
/// opacity the rail, the strip, the status bar and the panel. Window opacity, which faded the whole window with its text
/// as a layered window (November 12, 2026), was dropped for these two; a saved one is folded into them on load
/// (AppPreferences.FoldWindowOpacity).
/// </summary>
internal sealed partial class MainWindow
{
    private TextBlock? _terminalOpacityValue, _barOpacityValue;
    private Slider? _terminalOpacitySlider, _barOpacitySlider;
    /// <summary>Settings → Style's two opacity rows, shown only under a frosted or clear chrome.</summary>
    private readonly List<FrameworkElement> _opacityRows = [];

    /// <summary>
    /// Settings → Terminal opacity or Ctrl+Shift+wheel, saved and applied at once: the running terminals' background at that
    /// share, their text solid, and the page of a pane not running at the same share (Theme.PaneFill). Nothing is layered: the
    /// page paints its background see-through over a clear browser
    /// backing (TerminalView.BackingKeys), and the window's backdrop shows there. Saved under the solid chrome too, for when
    /// the chrome changes.
    /// </summary>
    internal void SetTerminalOpacity(int percent)
    {
        percent = TerminalOpacity.Clamp(percent);
        if (_preferences.TerminalOpacity != percent)
        {
            _preferences.TerminalOpacity = percent;
            SavePreferences();
        }
        if (_terminalOpacityValue is not null) _terminalOpacityValue.Text = percent + "%";
        if (_terminalOpacitySlider is { } slider && (int)Math.Round(slider.Value) != percent) slider.Value = percent;
        _theme.TerminalOpacity = percent;
        _theme.PaintPaneFill();
        ApplyTerminalOpacity();
        TraceSeeThrough("terminal opacity changed");
    }

    /// <summary>Ctrl+Shift+wheel over a terminal: a step more or less solid. Under the solid chrome a brief notice says why nothing changes.</summary>
    private void StepTerminalOpacity(int steps)
    {
        if (!ChromeStyle.SeeThrough(_preferences.Chrome))
        {
            NotifyBriefly("Terminal opacity", "The terminals are see-through with the Frosted or Clear chrome, under Settings → Style.");
            return;
        }
        SetTerminalOpacity(_preferences.TerminalOpacity + steps * TerminalOpacity.Step);
    }

    /// <summary>The terminals at the share the chrome gives them (TerminalOpacity.Effective): after the slider, the wheel or a change of chrome.</summary>
    private void ApplyTerminalOpacity()
    {
        var percent = TerminalOpacity.Effective(_preferences.Chrome, _preferences.TerminalOpacity);
        foreach (var pane in AllPanes.ToArray())
        {
            if (pane.Terminal is not { } terminal) continue;
            _ = ApplyBackgroundOpacity(terminal, percent);
        }

        // Called from the slider's and the wheel's handlers, so a terminal that fails is logged and the rest still take the change.
        static async Task ApplyBackgroundOpacity(TerminalView terminal, int percent)
        {
            try { await terminal.ApplyBackgroundOpacityAsync(percent); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("terminal opacity: " + exception.Message); }
        }
    }

    /// <summary>Settings → Bar and panel opacity, saved and applied at once, as the slider moves: the theme's part-clear surfaces painted again at that share.</summary>
    internal void SetBarOpacity(int percent)
    {
        percent = BarOpacity.Clamp(percent);
        if (_preferences.BarOpacity != percent)
        {
            _preferences.BarOpacity = percent;
            SavePreferences();
        }
        if (_barOpacityValue is not null) _barOpacityValue.Text = percent + "%";
        if (_barOpacitySlider is { } slider && (int)Math.Round(slider.Value) != percent) slider.Value = percent;
        if (_theme.BarOpacity == percent) return;
        _theme.BarOpacity = percent;
        if (!_theme.Frosted) return;
        _theme.Apply(_theme.Definition);
        ApplyThemeChrome();
        PaintTabs();
        RefreshWorkspaceChip();
    }

    /// <summary>The two opacity rows are there only while the chrome lets anything show through.</summary>
    private void ShowOpacityRows()
    {
        var visibility = ChromeStyle.SeeThrough(_preferences.Chrome) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var row in _opacityRows) row.Visibility = visibility;
    }

    private NumberBox? _fontSizeBox;
    private bool _fontStepping;

    /// <summary>
    /// Ctrl+wheel over a terminal: the font a point larger or smaller in every terminal, saved as Settings → Font size is. A
    /// wheel spun fast sends steps faster than the terminals refit, so the steps that come meanwhile only move the size, and
    /// the terminals take the latest once the refit in hand is done.
    /// </summary>
    private async Task StepFontSizeAsync(int steps)
    {
        var size = Math.Clamp(_preferences.FontSize + steps, TerminalOptions.MinFontSize, TerminalOptions.MaxFontSize);
        if (size == _preferences.FontSize) return;
        _preferences.FontSize = size;
        SavePreferences();
        if (_fontSizeBox is { } box && (int)box.Value != size) box.Value = size;
        if (_fontStepping) return;
        _fontStepping = true;
        try
        {
            int applied;
            do
            {
                applied = _preferences.FontSize;
                await ApplyAppearanceToAllAsync();
            }
            while (applied != _preferences.FontSize);
        }
        finally { _fontStepping = false; }
    }
}
