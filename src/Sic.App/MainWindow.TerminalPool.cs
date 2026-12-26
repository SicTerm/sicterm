namespace Sic.App;

internal sealed partial class MainWindow
{
    // One terminal view made ahead of the next new tab or split (TerminalViewPool); made with the window's content.
    private TerminalViewPool? _terminalPool;

    /// <summary>The terminal settings a spare view opens with now: one made with others is let go rather than handed out.</summary>
    private TerminalViewPool.Key SpareKey() => new(_preferences.FontFamily, _preferences.FontSize,
        Sic.Core.Appearance.TerminalOpacity.Effective(_preferences.Chrome, _preferences.TerminalOpacity), _preferences.Theme, LightTerminals, LightTerminals ? _theme.Needs.Text : 0);
}
