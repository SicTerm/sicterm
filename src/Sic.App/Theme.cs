using Sic.Core.Appearance;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Path = System.IO.Path;

namespace Sic.App;

/// <summary>
/// The active theme as live brushes. Every brush is mutated in place when the theme changes, so the whole
/// tree recolors without being rebuilt. Built-in controls that read WinUI accent resources are re-pointed
/// through <see cref="OverrideAccentResources"/> so they follow the theme too.
/// </summary>
internal sealed class Theme
{
    private readonly Dictionary<string, SolidColorBrush> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SolidColorBrush> _agentFills = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BitmapImage> _agentImages = new(StringComparer.OrdinalIgnoreCase);

    internal ThemeDefinition Definition { get; private set; }
    internal bool Light => Definition.Light;
    /// <summary>
    /// Settings → Chrome, frosted or clear: the rail and the panel are painted part-clear, so the window's backdrop, blurred
    /// or not there at all, shows through them (WindowBackdrop). Inks are still chosen against the solid colors, which the tinted blur comes close to.
    /// </summary>
    internal bool Frosted { get; set; }
    /// <summary>Settings → Bar and panel opacity (Sic.Core.Appearance.BarOpacity): how solid the frosted or clear rail, strip, status bar and panel are. Read by <see cref="Apply"/>.</summary>
    internal int BarOpacity { get; set; } = Sic.Core.Appearance.BarOpacity.Default;
    /// <summary>Settings → Terminal opacity (Sic.Core.Appearance.TerminalOpacity), for a pane that is not running (<see cref="PaneFill"/>). Read by <see cref="Apply"/>.</summary>
    internal int TerminalOpacity { get; set; } = Sic.Core.Appearance.TerminalOpacity.Max;
    internal SolidColorBrush Base { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Rail { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush RailText { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Panel { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>What an app view of a session is drawn on: the panel over the window's base, opaque under a frosted or clear chrome too, since the session's terminal lies under it.</summary>
    internal SolidColorBrush AppCanvas { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Layer { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Hover { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Pressed { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Stroke { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush StrokeStrong { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Text { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush TextSecondary { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush TextTertiary { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Accent { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush AccentText { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush AccentSoft { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush AccentHover { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush AccentPressed { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>Hand back in a sub-agent's pane header: its fill, at rest, under the pointer and pressed, and its words (<see cref="HandBackColors"/>).</summary>
    internal SolidColorBrush HandBack { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush HandBackHover { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush HandBackPressed { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush HandBackText { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>
    /// An accent for ink on the rail: of the family's two accents (the darker one its light theme uses, the lighter one its
    /// dark theme uses), whichever stands out more against the rail. Decided by the rail's color, not the theme's mode, since
    /// SIC light puts a dark rail beside light panels.
    /// </summary>
    internal SolidColorBrush RailAccent { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Success { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Warning { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>
    /// Success, Warning and Danger as a dot's fill on the strip and in the status bar: the theme's hue made vivid for a 6 px dot
    /// (<see cref="StateDots"/>), since the theme's own shades are chosen for text and borders. A pane header's dots are made
    /// the same way against the header's own surface (TabPaint.HeaderSuccess, HeaderWarning, HeaderDanger). See docs/decisions/state-dots.md;
    /// the danger dot is a tab whose agent reports that it waits for the user or has failed (docs/decisions/program-status.md).
    /// </summary>
    internal SolidColorBrush SuccessDot { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush WarningDot { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush DangerDot { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush StripRing { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush StripHollow { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>The marks on the strip's own color: the status bar's, and the workspace indicator's.</summary>
    internal Controls.StatusInks StripMarks { get; }
    /// <summary>
    /// The same states on the side panel, and its ring, its hollow circle and its selected row (<see cref="PanelColors"/>): made
    /// for the panel's own color, which in several light themes is white beside a dark strip.
    /// </summary>
    internal SolidColorBrush PanelSuccess { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush PanelWarning { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush PanelDanger { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush PanelAccent { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush PanelHollow { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush SelectedRow { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>The states as small text on the side panel, in Settings and in dialogs.</summary>
    internal SolidColorBrush SuccessInk { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush WarningInk { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush DangerInk { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>The status marks' brushes in the side panel; a tab and a pane's header have their own (<see cref="TabPaint"/>).</summary>
    internal Controls.StatusInks PanelMarks { get; }
    internal SolidColorBrush Danger { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Neutral { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>
    /// The status bar's ink and its usage-limit meters (<see cref="LimitColors"/>, docs/decisions/usage-limits.md): worked out from any
    /// theme, the ink lifted to 4.5:1 on the bar and each state's hue to 3:1, the track and the unknown meter the ink faded.
    /// </summary>
    internal SolidColorBrush BarInk { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush LimitOnPace { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush LimitAhead { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush LimitNear { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush LimitTrack { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush LimitUnknown { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush LimitDivider { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Terminal { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush Transparent { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>
    /// What a pane is painted on: the terminal's color, and nothing under a frosted or clear chrome, where the pane's header
    /// and its page are each part-clear over the window's backdrop and a solid color beneath them would close it off.
    /// </summary>
    internal SolidColorBrush PaneBase { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>
    /// The hairline along an edge of a bar (the status bar's top) and of the panel, where nothing else is painted under it:
    /// the stroke, and under a frosted or clear chrome the stroke as it looks on that surface, at the surface's own share.
    /// The stroke alone is nearly clear, and there it was a slit onto the desktop (December 4, 2026).
    /// </summary>
    internal SolidColorBrush BarEdge { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush PanelEdge { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>The page of a pane that is not running: the terminal's color, at Terminal opacity under a frosted or clear chrome, as a running terminal's background is.</summary>
    internal SolidColorBrush PaneFill { get; } = new(Microsoft.UI.Colors.Transparent);
    // The tab strip sits on the rail color, which in SIC light is dark under a light theme, so its ink is chosen against
    // that surface rather than taken from the theme's body text.
    internal SolidColorBrush StripText { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush StripTextSecondary { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush StripDisabled { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush StripHover { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush StripPressed { get; } = new(Microsoft.UI.Colors.Transparent);
    internal SolidColorBrush StripStroke { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>
    /// The selected tab's fill and the pane header's, so the active tab and its pane read as one surface rising out of the
    /// strip. Where the theme's header color sits too close to the strip to show that, it is moved away from the strip.
    /// </summary>
    internal SolidColorBrush SelectedTab { get; } = new(Microsoft.UI.Colors.Transparent);
    /// <summary>The opaque color behind the tab strip: the rail over the base (Mica themes approximate Mica with the base).</summary>
    internal Color StripSurface { get; private set; }
    /// <summary>The hairline round the active tab's rounded top, as Windows 11's Explorer draws its tabs: the strip's ink at a fifth, where the native card stroke is a tenth and vanishes on a dark strip.</summary>
    internal Color ActiveTabEdge { get; private set; }
    /// <summary>How solid the inks take the strip, the selected tab and the pane headers to be, 0 to 1: 1 under the solid chrome.</summary>
    internal double InkShare { get; private set; } = 1;
    /// <summary>The contrast the theme's text and marks reach (<see cref="ContrastNeeds"/>).</summary>
    internal ContrastNeeds Needs { get; private set; } = ContrastNeeds.Usual;
    /// <summary>True when the strip is dark, which selects the bright shade of each tab color preset.</summary>
    internal bool StripDark { get; private set; }
    internal FontFamily Display { get; private set; } = new("Segoe UI Variable Display");
    /// <summary>
    /// The faces SicTerm ships in Assets\fonts: Sora, the SicTerm themes' display face and the wordmark's "Sic", and Azeret Mono,
    /// the wordmark's "Term" and the Super-Intelligent-Chat Terminal line. Both are variable fonts, so any weight comes from the
    /// one file; a theme that names either as its display font gets the shipped file, not an installed font that may be missing.
    /// </summary>
    internal static FontFamily Sora { get; } = new("ms-appx:///Assets/fonts/Sora.ttf#Sora, Segoe UI Variable Display");
    internal static FontFamily AzeretMono { get; } = new("ms-appx:///Assets/fonts/AzeretMono.ttf#Azeret Mono, Cascadia Mono, Consolas");
    internal static FontFamily Body { get; } = new("Segoe UI Variable Text");
    internal static FontFamily Mono { get; } = new("Cascadia Mono, Consolas");
    internal static FontFamily Icons { get; } = new("Segoe Fluent Icons");

    internal Theme(ThemeDefinition definition)
    {
        Definition = definition;
        StripMarks = new(StripRing, WarningDot, DangerDot, StripHollow);
        PanelMarks = new(PanelAccent, PanelWarning, PanelDanger, PanelHollow);
        Apply(definition);
    }

    /// <summary><see cref="PaneFill"/> at the Terminal opacity now set: with the theme, and as the slider or the wheel moves it.</summary>
    internal void PaintPaneFill() => PaneFill.Color = Frosted ? WithAlpha(Terminal.Color, Sic.Core.Appearance.TerminalOpacity.Alpha(TerminalOpacity)) : Terminal.Color;

    internal void Apply(ThemeDefinition definition)
    {
        Needs = ContrastNeeds.Of(definition);
        Definition = definition;
        var accent = definition.Accent;
        var accentSoft = definition.AccentSoft;
        if (definition.SystemAccent && TryReadSystemAccent(definition.Light, out var system))
        {
            accent = system;
            accentSoft = system + (definition.Light ? "26" : "33");
        }
        Base.Color = Parse(definition.Base); Rail.Color = Parse(definition.Rail); RailText.Color = Parse(definition.RailText);
        Panel.Color = Parse(definition.Panel); Layer.Color = Parse(definition.Layer);
        Hover.Color = Parse(definition.Hover); Pressed.Color = Parse(definition.Pressed);
        Stroke.Color = Parse(definition.Stroke); StrokeStrong.Color = Parse(definition.StrokeStrong);
        // The palette's inks, deepened or lightened only where the side panel or the window's base would leave them hard to read.
        // Under a frosted or clear chrome they are to read over a dark and a light desktop alike, at the share now set or the usual
        // one, whichever is more solid: a less solid choice is the user's own, and no ink follows it down.
        InkShare = Frosted ? Sic.Core.Appearance.BarOpacity.RailAlpha(Math.Max(BarOpacity, Sic.Core.Appearance.BarOpacity.Default)) : 1;
        var panelColors = PanelColors.For(definition, accent, Frosted ? Sic.Core.Appearance.BarOpacity.PanelAlpha(Math.Max(BarOpacity, Sic.Core.Appearance.BarOpacity.Default)) : 1);
        PanelSurfaces = panelColors.Surfaces;
        Text.Color = Parse(panelColors.Text); TextSecondary.Color = Parse(panelColors.Secondary); TextTertiary.Color = Parse(panelColors.Tertiary);
        PanelSuccess.Color = Parse(panelColors.Success); PanelWarning.Color = Parse(panelColors.Warning); PanelDanger.Color = Parse(panelColors.Danger);
        PanelAccent.Color = Parse(panelColors.Accent); PanelHollow.Color = Parse(panelColors.Hollow); SelectedRow.Color = Parse(panelColors.Selected);
        SuccessInk.Color = Parse(panelColors.SuccessInk); WarningInk.Color = Parse(panelColors.WarningInk); DangerInk.Color = Parse(panelColors.DangerInk);
        Accent.Color = Parse(accent); AccentText.Color = Parse(definition.AccentText); AccentSoft.Color = Parse(accentSoft);
        AccentHover.Color = Blend(Accent.Color, definition.Light ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, 0.1);
        AccentPressed.Color = Blend(Accent.Color, definition.Light ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black, 0.2);
        var handBack = HandBackColors.For(accent, definition.AccentText, ContrastNeeds.Of(definition));
        HandBack.Color = Parse(handBack.Fill); HandBackHover.Color = Parse(handBack.Hover); HandBackPressed.Color = Parse(handBack.Pressed); HandBackText.Color = Parse(handBack.Ink);
        Success.Color = Parse(definition.Success); Warning.Color = Parse(definition.Warning);
        Danger.Color = Parse(definition.Danger); Neutral.Color = Parse(definition.Neutral);
        Terminal.Color = Parse(definition.Terminal.Background);
        PaneBase.Color = Frosted ? Microsoft.UI.Colors.Transparent : Terminal.Color;
        PaintPaneFill();
        foreach (var (id, brush) in _agents) brush.Color = Parse(definition.AgentHue(id));
        foreach (var (id, brush) in _agentFills) brush.Color = Parse(definition.AgentFill(id));
        StripSurface = Over(Rail.Color, Base.Color);
        StripDark = Luminance(StripSurface) < 0.4;
        BarEdge.Color = Stroke.Color; PanelEdge.Color = Stroke.Color;
        // Before the panel is made part-clear.
        AppCanvas.Color = Over(Panel.Color, Base.Color);
        if (Frosted)
        {
            var railAlpha = Sic.Core.Appearance.BarOpacity.RailAlpha(BarOpacity);
            var panelAlpha = Sic.Core.Appearance.BarOpacity.PanelAlpha(BarOpacity);
            var panel = Over(Panel.Color, Base.Color);
            Rail.Color = WithAlpha(StripSurface, railAlpha);
            Panel.Color = WithAlpha(panel, panelAlpha);
            BarEdge.Color = WithAlpha(Over(Stroke.Color, StripSurface), railAlpha);
            PanelEdge.Color = WithAlpha(Over(Stroke.Color, panel), panelAlpha);
        }
        var limits = LimitColors.For(definition);
        BarInk.Color = Parse(limits.Ink);
        LimitOnPace.Color = Parse(limits.OnPace); LimitAhead.Color = Parse(limits.Ahead); LimitNear.Color = Parse(limits.Near);
        LimitTrack.Color = WithAlpha(BarInk.Color, 0.2); LimitUnknown.Color = WithAlpha(BarInk.Color, 0.45); LimitDivider.Color = WithAlpha(BarInk.Color, 0.22);
        var counterpart = ThemeCatalog.Toggle(definition);
        var otherAccent = Parse(counterpart.SystemAccent && TryReadSystemAccent(counterpart.Light, out var systemOther) ? systemOther : counterpart.Accent);
        // A palette's own accent and ink can be fainter on its strip than the strip's glyphs and titles need (Solarized Light,
        // Tokyo Night Day): each then deepens, in its own hue, until it reads.
        RailAccent.Color = Legible(Contrast(Accent.Color, StripSurface) >= Contrast(otherAccent, StripSurface) ? Accent.Color : otherAccent, StripSurface, Needs.Mark);
        Color OnStrip(Color ink) => Parse(PanelColors.StripInk(HexOf(ink), HexOf(StripSurface), InkShare, Needs));
        StripText.Color = OnStrip(Readable(StripSurface, Text.Color, RailText.Color, Needs.Text));
        StripTextSecondary.Color = OnStrip(Readable(StripSurface, TextSecondary.Color, RailText.Color, Needs.Text));
        StripDisabled.Color = WithAlpha(StripText.Color, 0.36);
        var strip = MarksOn(StripSurface, RailAccent.Color, StripTextSecondary.Color);
        SuccessDot.Color = Parse(strip.Ready); WarningDot.Color = Parse(strip.YourTurn); DangerDot.Color = Parse(strip.NeedsYou);
        StripRing.Color = Parse(strip.Working); StripHollow.Color = Parse(strip.NotRunning);
        StripHover.Color = WithAlpha(StripText.Color, 0.09);
        StripPressed.Color = WithAlpha(StripText.Color, 0.06);
        StripStroke.Color = WithAlpha(StripText.Color, 0.14);
        ActiveTabEdge = WithAlpha(StripText.Color, 0.2);
        // High contrast shows where one thing ends and the next begins, and an unknown meter as plainly as a known one.
        if (definition.HighContrast)
        {
            ActiveTabEdge = StripText.Color;
            StripStroke.Color = WithAlpha(StripText.Color, 0.6);
            LimitUnknown.Color = LimitDivider.Color = WithAlpha(BarInk.Color, 0.7);
        }
        SelectedTab.Color = Parse(PanelColors.SelectedTab(definition));
        Display = definition.DisplayFont switch { "Sora" => Sora, "Azeret Mono" => AzeretMono, var name => new FontFamily(name) };
    }

    /// <summary>
    /// Points the TabView's own ink, button and separator resources at the strip brushes, so the add and scroll buttons, close
    /// buttons and tab titles stay legible on the rail color. Per-tab fills and title ink are set on each tab by the window.
    /// </summary>
    internal void StyleTabStrip(ResourceDictionary resources)
    {
        var map = new Dictionary<string, Brush>
        {
            ["TabViewItemHeaderCloseButtonForeground"] = StripTextSecondary, ["TabViewItemHeaderPointerOverCloseButtonForeground"] = StripText,
            ["TabViewItemHeaderPressedCloseButtonForeground"] = StripText, ["TabViewItemHeaderSelectedCloseButtonForeground"] = TextSecondary,
            ["TabViewItemSeparator"] = StripStroke,
            ["TabViewButtonForeground"] = StripText, ["TabViewButtonForegroundPointerOver"] = StripText, ["TabViewButtonForegroundPressed"] = StripText,
            ["TabViewButtonForegroundDisabled"] = StripDisabled, ["TabViewButtonBackgroundPointerOver"] = StripHover, ["TabViewButtonBackgroundPressed"] = StripPressed,
            ["TabViewScrollButtonForeground"] = StripText, ["TabViewScrollButtonForegroundPointerOver"] = StripText, ["TabViewScrollButtonForegroundPressed"] = StripText,
            ["TabViewScrollButtonForegroundDisabled"] = StripDisabled, ["TabViewScrollButtonBackgroundPointerOver"] = StripHover, ["TabViewScrollButtonBackgroundPressed"] = StripPressed
        };
        foreach (var (key, brush) in map) Override(resources, key, brush);
    }

    /// <summary>
    /// Points the WinUI resources that color accent buttons, selection pills, focus borders and checked states at the live
    /// accent brushes, so built-in controls follow the theme instead of the Windows accent. Entries are the live brushes, so a
    /// theme switch recolors them in place. Apply to the root and to any control created outside the tree, such as dialogs.
    /// </summary>
    internal void Accentuate(ResourceDictionary resources)
    {
        var map = new Dictionary<string, Brush>
        {
            ["AccentButtonBackground"] = Accent, ["AccentButtonBackgroundPointerOver"] = AccentHover, ["AccentButtonBackgroundPressed"] = AccentPressed,
            ["AccentButtonBorderBrush"] = Transparent, ["AccentButtonBorderBrushPointerOver"] = Transparent, ["AccentButtonBorderBrushPressed"] = Transparent,
            ["AccentButtonForeground"] = AccentText, ["AccentButtonForegroundPointerOver"] = AccentText, ["AccentButtonForegroundPressed"] = AccentText,
            ["ListViewItemSelectionIndicatorBrush"] = Accent, ["ListViewItemSelectionIndicatorPointerOverBrush"] = AccentHover, ["ListViewItemSelectionIndicatorPressedBrush"] = AccentPressed,
            ["SelectorBarItemPillFill"] = Accent,
            ["TextControlBorderBrushFocused"] = Accent,
            ["RadioButtonOuterEllipseCheckedStroke"] = Accent, ["RadioButtonOuterEllipseCheckedStrokePointerOver"] = AccentHover, ["RadioButtonOuterEllipseCheckedStrokePressed"] = AccentPressed,
            ["RadioButtonOuterEllipseCheckedFill"] = Accent, ["RadioButtonOuterEllipseCheckedFillPointerOver"] = AccentHover, ["RadioButtonOuterEllipseCheckedFillPressed"] = AccentPressed,
            ["AccentFillColorDefaultBrush"] = Accent, ["AccentFillColorSecondaryBrush"] = AccentHover, ["AccentFillColorTertiaryBrush"] = AccentPressed,
            ["SystemControlHighlightAccentBrush"] = Accent, ["AccentTextFillColorPrimaryBrush"] = Accent, ["TextOnAccentFillColorPrimaryBrush"] = AccentText
        };
        foreach (var (key, brush) in map) Override(resources, key, brush);
    }

    /// <summary>Gives a button of the accent style Hand back's colors (<see cref="HandBack"/>), by its own resources; without that style it is as any other.</summary>
    internal void PaintHandBack(ResourceDictionary resources)
    {
        foreach (var (state, fill) in new[] { ("", HandBack), ("PointerOver", HandBackHover), ("Pressed", HandBackPressed) })
        {
            Override(resources, "AccentButtonBackground" + state, fill);
            Override(resources, "AccentButtonBorderBrush" + state, Transparent);
            Override(resources, "AccentButtonForeground" + state, HandBackText);
        }
    }

    /// <summary>Writes one resource as a plain entry and into the Default, Dark and Light theme dictionaries so every lookup path finds it.</summary>
    internal static void Override(ResourceDictionary resources, string key, object value)
    {
        resources[key] = value;
        foreach (var themeKey in new object[] { "Default", "Dark", "Light" })
        {
            if (!resources.ThemeDictionaries.TryGetValue(themeKey, out var existing) || existing is not ResourceDictionary dictionary)
                resources.ThemeDictionaries[themeKey] = dictionary = new ResourceDictionary();
            dictionary[key] = value;
        }
    }

    /// <summary>A theme's main colors laid over one another as the window lays them, round a terminal of its own palette, for a picture of it (<see cref="ThemePicker"/>).</summary>
    internal readonly record struct Paint(Color Panel, Color Strip, Color Tab, Color TabText, Color Text, Color Secondary, Color Selected, Color Accent, Color Terminal, Color TerminalText);

    internal static Paint PaintOf(ThemeDefinition definition, TerminalPalette palette)
    {
        var accent = definition.SystemAccent && TryReadSystemAccent(definition.Light, out var system) ? system : definition.Accent;
        var colors = PanelColors.For(definition, accent);
        var ground = Parse(definition.Base);
        var panel = Over(Parse(definition.Panel), ground);
        var strip = Over(Parse(definition.Rail), ground);
        // The terminals keep their palette in every theme.
        var terminal = Parse(palette.Background);
        var tab = Parse(PanelColors.SelectedTab(definition));
        return new(panel, strip, tab, Readable(tab, Parse(colors.Text), Parse(definition.RailText)), Over(Parse(colors.Text), panel), Over(Parse(colors.Secondary), panel), Over(Parse(colors.Selected), panel),
            Parse(colors.Accent), terminal, Over(WithAlpha(Parse(palette.Foreground), 0.7), terminal));
    }

    private static bool TryReadSystemAccent(bool light, out string hex)
    {
        try
        {
            var settings = new Windows.UI.ViewManagement.UISettings();
            var color = settings.GetColorValue(light ? Windows.UI.ViewManagement.UIColorType.AccentDark1 : Windows.UI.ViewManagement.UIColorType.AccentLight2);
            hex = $"{color.R:X2}{color.G:X2}{color.B:X2}";
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            hex = "";
            return false;
        }
    }

    internal static Color Parse(string hex)
    {
        if (!ThemeCatalog.IsHex(hex)) throw new ArgumentException("Theme colors must be RRGGBB or RRGGBBAA: " + hex, nameof(hex));
        var alpha = hex.Length == 8 ? Convert.ToByte(hex[6..8], 16) : (byte)255;
        return Color.FromArgb(alpha, Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
    }

    internal static Color Blend(Color color, Color toward, double amount) => Color.FromArgb(color.A,
        (byte)Math.Round(color.R + (toward.R - color.R) * amount), (byte)Math.Round(color.G + (toward.G - color.G) * amount), (byte)Math.Round(color.B + (toward.B - color.B) * amount));

    internal static Color WithAlpha(Color color, double opacity) => Color.FromArgb((byte)Math.Round(255 * opacity), color.R, color.G, color.B);

    /// <summary>A translucent color composited over an opaque one.</summary>
    internal static Color Over(Color top, Color bottom) => Blend(Color.FromArgb(255, bottom.R, bottom.G, bottom.B), Color.FromArgb(255, top.R, top.G, top.B), top.A / 255.0);

    /// <summary>Two translucent colors, one over the other, as the one that looks the same on any surface.</summary>
    internal static Color Stacked(Color top, Color under)
    {
        double over = top.A / 255.0, rest = under.A / 255.0 * (1 - over), alpha = over + rest;
        if (alpha <= 0) return top;
        byte Part(byte above, byte below) => (byte)Math.Round((above * over + below * rest) / alpha);
        return Color.FromArgb((byte)Math.Round(255 * alpha), Part(top.R, under.R), Part(top.G, under.G), Part(top.B, under.B));
    }

    /// <summary>A state color as a dot on the surface: the same hue, vivid for the surface's darkness (StateDots).</summary>
    internal static Color Vivid(Color color, Color surface) => Vivid(color, Luminance(surface) < 0.4);

    internal static Color Vivid(Color color, bool onDark)
    {
        var (r, g, b) = StateDots.Vivid(color.R, color.G, color.B, onDark);
        return Color.FromArgb(255, r, g, b);
    }

    /// <summary>A state color as a mark on one surface: vivid for it, and never fainter against it than a mark may be (<see cref="PanelColors.MarkOn"/>).</summary>
    internal static Color MarkOn(Color color, Color surface) => Parse(PanelColors.MarkOn(Hex(color)[1..].ToUpperInvariant(), Hex(surface)[1..].ToUpperInvariant()));

    /// <summary>The status marks for one opaque surface (<see cref="PanelColors.MarksOn"/>).</summary>
    internal PanelColors.Marks MarksOn(Color surface, Color accent, Color quiet)
    {
        static string Plain(Color color) => Hex(color)[1..].ToUpperInvariant();
        return PanelColors.MarksOn(Plain(surface), Plain(Success.Color), Plain(Warning.Color), Plain(Danger.Color), Plain(accent), Plain(Over(quiet, surface)), InkShare, Needs);
    }

    /// <summary>The opacity a blinking dot dims to on an opaque surface (<see cref="PanelColors.DimOn"/>).</summary>
    internal double DimOn(Color mark, Color surface) => PanelColors.DimOn(Hex(mark)[1..].ToUpperInvariant(), Hex(surface)[1..].ToUpperInvariant(), Needs);

    /// <summary>WCAG relative luminance of the opaque part of a color.</summary>
    internal static double Luminance(Color color)
    {
        static double Channel(byte value) { var c = value / 255.0; return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    /// <summary>WCAG contrast ratio of ink (translucent allowed) drawn on an opaque surface.</summary>
    internal static double Contrast(Color ink, Color surface)
    {
        double a = Luminance(Over(ink, surface)), b = Luminance(surface);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>The preferred ink when it reaches the ratio on the surface, 4.5:1 unless the theme asks for more (<see cref="Needs"/>), otherwise whichever of the two reads better.</summary>
    internal static Color Readable(Color surface, Color preferred, Color fallback, double ratio = PanelColors.TextContrast) =>
        Contrast(preferred, surface) >= ratio || Contrast(preferred, surface) >= Contrast(fallback, surface) ? preferred : fallback;

    /// <summary>The ink as it is when it reaches the ratio on the surface; otherwise moved toward black or white, whichever the surface reads better with, only as far as the ratio needs.</summary>
    internal static Color Legible(Color ink, Color surface, double ratio)
    {
        var solid = Over(ink, surface);
        var toward = Ink(surface);
        var moved = solid;
        for (var amount = 0.02; Contrast(moved, surface) < ratio && amount <= 1; amount += 0.02) moved = Blend(solid, toward, amount);
        return Contrast(ink, surface) >= ratio ? ink : moved;
    }

    /// <summary>Every fill a row of the side panel can have, opaque (<see cref="PanelColors.Palette.Surfaces"/>).</summary>
    internal IReadOnlyList<string> PanelSurfaces { get; private set; } = [];

    /// <summary>The opacity of a quieter text or mark: as given, and full in a high contrast theme (<see cref="ContrastNeeds.Faded"/>).</summary>
    internal double Faded(double opacity) => Needs.Faded(opacity);

    /// <summary>Black or white, whichever reads better on the surface.</summary>
    internal static Color Ink(Color surface) =>
        Contrast(Microsoft.UI.Colors.White, surface) >= Contrast(Microsoft.UI.Colors.Black, surface) ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;

    internal static SolidColorBrush Brush(string hex) => new(Parse(hex));
    /// <summary>The color as the color rules in Sic.Core take it: RRGGBB, or RRGGBBAA for a translucent one.</summary>
    internal static string HexOf(Color color) => $"{color.R:X2}{color.G:X2}{color.B:X2}" + (color.A == 255 ? "" : $"{color.A:X2}");
    internal static string Hex(Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";

    internal SolidColorBrush Agent(string id)
    {
        if (!_agents.TryGetValue(id, out var brush)) _agents[id] = brush = Brush(Definition.AgentHue(id));
        return brush;
    }

    internal SolidColorBrush AgentFill(string id)
    {
        if (!_agentFills.TryGetValue(id, out var brush)) _agentFills[id] = brush = Brush(Definition.AgentFill(id));
        return brush;
    }

    internal static string AgentName(string id) => id switch { "agy" => "Antigravity", "claude" => "Claude Code", "codex" => "Codex", "grok" => "Grok", "opencode" => "OpenCode", _ => "PowerShell" };

    /// <summary>The agent of this id as the user sees it: a built-in one's name, or the name of one defined under another id; the id itself for one SicTerm no longer has.</summary>
    internal static string AgentName(string id, IEnumerable<Sic.Core.Agents.AgentDefinition> agents) =>
        AgentName(id) is var name && (name != "PowerShell" || id == "shell") ? name : agents.FirstOrDefault(agent => agent.Id == id) is { Name.Length: > 0 } defined ? defined.Name : id;

    /// <summary>A shell as the user sees it: PowerShell on this PC, and a WSL distribution's by the distribution's name.</summary>
    internal static string ShellName(Sic.Core.Hosts.HostTarget? host) => host is { Kind: Sic.Core.Hosts.HostKind.Wsl } ? "WSL shell — " + host.Name : AgentName("shell");

    /// <summary>What a pane runs, as the user sees it, with its distribution when it runs in one.</summary>
    internal static string PaneAgentName(Sic.Core.State.SavedPane pane, IEnumerable<Sic.Core.Agents.AgentDefinition> agents) => pane.AgentId == "shell" ? ShellName(pane.Host) : Sic.Core.Hosts.HostLabels.Named(AgentName(pane.AgentId, agents), pane.Host);

    /// <summary>The tool an agent id starts, whose hue, letter and icon a tile has where the agent has no icon of its own; the id itself until the window sets it.</summary>
    internal Func<string, string> ToolOf { get; set; } = id => id;

    /// <summary>Where the agents' own icons are cached (docs/decisions/agent-icons.md); none, and every agent has its letter tile.</summary>
    internal AgentIconCache? AgentIcons { get; set; }

    /// <summary>The agent's own icon at a tile of this size, from <see cref="AgentIcons"/>; null when it has none and gets its letter.</summary>
    internal ImageSource? AgentImage(string id, double size = 24)
    {
        if (id == "shell" || AgentIcons?.FramePath(id, size) is not { } path) return null;
        if (!_agentImages.TryGetValue(path, out var image))
            // The file is rewritten in place when the tool's icon changes, so the image is read from it, not from WinUI's cache.
            _agentImages[path] = image = new BitmapImage { CreateOptions = BitmapCreateOptions.IgnoreImageCache, UriSource = new Uri(path) };
        return image;
    }

    /// <summary>Whether <see cref="AgentTile"/> draws the agent's own icon at this size, or its tool's; otherwise it draws a letter.</summary>
    internal bool HasAgentImage(string id, double size) => (AgentImage(id, size) ?? AgentImage(ToolOf(id), size)) is not null;

    /// <summary>
    /// The single agent mark: the tool's own icon where SIC found one, otherwise a tinted rounded tile with the agent's letter in
    /// its hue, or for PowerShell the terminal window of <see cref="TerminalArt"/>. It follows when detection finds the icon or loses it:
    /// redrawn at once while it is on screen, and when it comes back on screen if the icon changed while it was off.
    /// </summary>
    internal Border AgentTile(string id, double size = 24)
    {
        var tile = new Border { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        PaintAgentTile(tile, id, size);
        // The handlers are this theme's, not closures over the tile, so they hold nothing of it.
        tile.Loaded += AgentTileLoaded;
        tile.Unloaded += AgentTileUnloaded;
        return tile;
    }

    /// <summary>What a tile was last drawn for, kept in its Tag (the element's own, so it outlives the tile's C# object).</summary>
    private sealed record AgentTileMark(string Id, double Size, int Generation);

    /// <summary>Whether an element is an agent's icon, which is always drawn at its full strength: nothing that holds one is faded or dimmed.</summary>
    internal static bool IsAgentTile(DependencyObject element) => element is Border { Tag: AgentTileMark };

    /// <summary>
    /// What moves in a list whose rows hold agents' icons: a row dragged among the others. WinUI's own set fades a row in as it is added and
    /// out as it goes, and its icon with it.
    /// </summary>
    internal static Microsoft.UI.Xaml.Media.Animation.TransitionCollection IconRowMotion() => [new Microsoft.UI.Xaml.Media.Animation.ReorderThemeTransition()];

    /// <summary>
    /// The tiles on screen, held for as long as they are loaded. A WinUI element's C# object can be collected while the element
    /// is still shown, so a weak reference to it (as tiles were kept until December 2026) died with the element on screen, and its
    /// tile stayed on the letter drawn before detection. Held only while loaded, a closed pane's or tab's tiles are let go.
    /// </summary>
    private readonly HashSet<Border> _shownTiles = [];

    /// <summary>Each agent's icon generation, moved on whenever its cached icon changes; a tile drawn for an earlier one is redrawn.</summary>
    private readonly Dictionary<string, int> _iconGenerations = new(StringComparer.Ordinal);

    /// <summary>How many tiles are held as on screen, for the smoke.</summary>
    internal int ShownTileCount => _shownTiles.Count;

    private int IconGeneration(string id) => _iconGenerations.GetValueOrDefault(id) + (ToolOf(id) is var tool && tool != id ? _iconGenerations.GetValueOrDefault(tool) : 0);

    private void AgentTileLoaded(object sender, RoutedEventArgs _)
    {
        if (sender is not Border { Tag: AgentTileMark mark } tile) return;
        _shownTiles.Add(tile);
        if (mark.Generation != IconGeneration(mark.Id)) PaintAgentTile(tile, mark.Id, mark.Size);
    }

    // A tile moved from one parent to another can be loaded in its new place before it is unloaded from the old one; it is
    // still loaded then, and stays held.
    private void AgentTileUnloaded(object sender, RoutedEventArgs _)
    {
        if (sender is Border tile && !tile.IsLoaded) _shownTiles.Remove(tile);
    }

    /// <summary>Redraws the tiles of these agents on screen, after their cached icons changed; the rest are redrawn when next shown.</summary>
    internal void RefreshAgentTiles(IReadOnlyCollection<string> ids)
    {
        foreach (var key in _agentImages.Keys.ToArray())
            if (ids.Any(id => Path.GetFileName(key).StartsWith(id + "-", StringComparison.OrdinalIgnoreCase))) _agentImages.Remove(key);
        foreach (var id in ids) _iconGenerations[id] = _iconGenerations.GetValueOrDefault(id) + 1;
        foreach (var tile in _shownTiles.ToArray())
            if (tile.Tag is AgentTileMark mark && (ids.Contains(mark.Id) || ids.Contains(ToolOf(mark.Id)))) PaintAgentTile(tile, mark.Id, mark.Size);
    }

    private void PaintAgentTile(Border tile, string id, double size)
    {
        tile.Tag = new AgentTileMark(id, size, IconGeneration(id));
        var icon = AgentImage(id, size);
        if (icon is null && ToolOf(id) is var tool && tool != id) icon = AgentImage(id = tool, size);
        // Art made for an app's Start tile (Codex's desktop app: the white knot) sits on a tile of the colour its manifest names.
        var plate = icon is null ? null : AgentIcons?.CachedSource(id)?.Plate;
        tile.CornerRadius = icon is null || plate is not null ? new CornerRadius(Math.Max(4, size / 5)) : new CornerRadius(0);
        tile.Background = icon is null ? id == "shell" ? TerminalBody() : AgentFill(id) : plate is not null ? Brush(plate) : null;
        // Start-tile art fills its tile nearly to the edge; inset by an eighth a side it sits on the plate as the app's own tile does.
        var art = plate is null ? size : Math.Round(size * 0.76);
        tile.Child = icon is not null
            ? new Image { Source = icon, Stretch = Stretch.Uniform, Width = art, Height = art, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center }
            : id == "shell" ? TerminalArt(size)
            : new TextBlock
            {
                Text = Sic.Core.Agents.AgentIcons.Letter(id), FontFamily = Display, FontSize = Math.Max(9, size * 0.58), Foreground = Agent(id),
                FontWeight = new Windows.UI.Text.FontWeight { Weight = 700 }, TextLineBounds = TextLineBounds.Tight,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
    }

    /// <summary>The window behind <see cref="TerminalArt"/>: near-black, a shade lighter at the top, on every theme.</summary>
    private static Brush TerminalBody()
    {
        var stops = new GradientStopCollection { new GradientStop { Color = Parse("2A2A2A"), Offset = 0 }, new GradientStop { Color = Parse("161616"), Offset = 1 } };
        return new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1), GradientStops = stops };
    }

    /// <summary>
    /// PowerShell's tile: a terminal window SIC draws, after the manner of Windows Terminal's icon but not its art, since SIC
    /// ships no other company's mark (docs/decisions/agent-icons.md). On the dark window of <see cref="TerminalBody"/>, a lighter
    /// title bar and a white chevron and underscore; over them a faint white rim, which keeps the tile's edge on a dark panel and
    /// goes unseen on a light one. Laid out on the tile's own size, so it is sharp at every scale; the prompt's stroke has a
    /// floor, so it still reads at a pane header's 14 px.
    /// </summary>
    private static Grid TerminalArt(double size)
    {
        static Windows.Foundation.Point At(double x, double y) => new(x, y);
        var radius = Math.Max(4, size / 5);
        // A whole number of DIPs, so the bar's edge is crisp at 100 %.
        var bar = Math.Round(size * 0.22);
        // The prompt is centred in the window below the bar, the chevron a little over half its height, the underscore on its foot.
        var middle = bar + (size - bar) / 2;
        var reach = (size - bar) * 0.28;
        var chevron = new PathFigure
        {
            StartPoint = At(size * 0.23, middle - reach), IsClosed = false,
            Segments = new PathSegmentCollection { new PolyLineSegment { Points = new PointCollection { At(size * 0.46, middle), At(size * 0.23, middle + reach) } } }
        };
        var prompt = new GeometryGroup
        {
            Children = new GeometryCollection
            {
                new PathGeometry { Figures = new PathFigureCollection { chevron } },
                new LineGeometry { StartPoint = At(size * 0.55, middle + reach), EndPoint = At(size * 0.77, middle + reach) }
            }
        };
        var art = new Grid { Width = size, Height = size };
        art.Children.Add(new Border { Height = bar, VerticalAlignment = VerticalAlignment.Top, Background = Brush("4A4A4A"), CornerRadius = new CornerRadius(radius, radius, 0, 0) });
        art.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = prompt, Stroke = new SolidColorBrush(Microsoft.UI.Colors.White), StrokeThickness = Math.Max(1.75, size * 0.115),
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
        });
        art.Children.Add(new Border { BorderBrush = Brush("FFFFFF2E"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(radius) });
        return art;
    }

    internal static FontIcon Icon(string glyph, double size = 16, Brush? foreground = null)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = size, FontFamily = Icons, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        if (foreground is not null) icon.Foreground = foreground;
        return icon;
    }

    /// <summary>The rows' and headers' sizes at the density chosen (Settings → Layout → Interface density).</summary>
    internal InterfaceSizes Sizes { get; set; } = InterfaceSizes.Default;

    internal TextBlock Caption(string text) => new TextBlock { Text = text, FontFamily = Body, Foreground = TextSecondary, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }.Sized(12);
    internal TextBlock Tertiary(string text) => new TextBlock { Text = text, FontFamily = Body, Foreground = TextTertiary, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }.Sized(12);
    internal TextBlock BodyText(string text, double size = 14, ushort weight = 400) => new TextBlock
    {
        Text = text, FontFamily = Body, Foreground = Text, TextTrimming = TextTrimming.CharacterEllipsis,
        FontWeight = new Windows.UI.Text.FontWeight { Weight = weight }, VerticalAlignment = VerticalAlignment.Center
    }.Sized(size);
    internal TextBlock Heading(string text, double size = 14) => new TextBlock
    {
        Text = text, FontFamily = Display, Foreground = Text, TextTrimming = TextTrimming.CharacterEllipsis,
        FontWeight = new Windows.UI.Text.FontWeight { Weight = 600 }, VerticalAlignment = VerticalAlignment.Center
    }.Sized(size);
    internal TextBlock Eyebrow(string text) => new TextBlock
    {
        Text = text.ToUpperInvariant(), FontFamily = Display, Foreground = TextSecondary, CharacterSpacing = 60,
        FontWeight = new Windows.UI.Text.FontWeight { Weight = 600 }, VerticalAlignment = VerticalAlignment.Center
    }.Sized(11);
    internal TextBlock MonoText(string text) => new TextBlock { Text = text, FontFamily = Mono, Foreground = TextSecondary, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }.Sized(12);

    internal Button IconButton(string glyph, string tooltip, double size = 32, double glyphSize = 16, Brush? foreground = null)
        => MarkButton(Icon(glyph, glyphSize, foreground ?? TextSecondary), tooltip, size);

    /// <summary>An icon button around drawn content rather than a font glyph: the pinned mark, say.</summary>
    internal Button MarkButton(UIElement mark, string tooltip, double size = 32)
    {
        var button = new Button
        {
            Content = mark, Width = size, Height = size, Padding = new Thickness(0),
            Background = Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(4),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(button, tooltip);
        return button;
    }

    internal static Button TextButton(string text, string? tooltip = null)
    {
        var button = new Button { Content = text, MinHeight = 32, Padding = new Thickness(12, 4, 12, 5), FontFamily = Body };
        if (tooltip is not null) ToolTipService.SetToolTip(button, tooltip);
        return button;
    }

    internal Button PrimaryButton(string text, string? tooltip = null)
    {
        var button = TextButton(text, tooltip);
        button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        Accentuate(button.Resources);
        button.FontWeight = new Windows.UI.Text.FontWeight { Weight = 600 };
        return button;
    }

    internal static Button IconTextButton(string glyph, string text, string? tooltip = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(Icon(glyph, 14));
        content.Children.Add(new TextBlock { Text = text, FontFamily = Body, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, MinHeight = 32, Padding = new Thickness(10, 4, 12, 5) };
        if (tooltip is not null) ToolTipService.SetToolTip(button, tooltip);
        // The words are in a panel, which gives the button no name of its own.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        return button;
    }

    internal static Ellipse Dot(Brush fill, double size = 6) => new() { Width = size, Height = size, Fill = fill, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>The outline pin, on every pin to the top of Sessions: the rows' buttons, the tab's and the pane's menu items.</summary>
    internal const string PinGlyph = "";
    /// <summary>The unpin glyph beside every Unpin item.</summary>
    internal const string UnpinGlyph = "";
    /// <summary>The tooltip of every Keep panes even item (docs/decisions/keep-panes-even.md).</summary>
    internal const string KeepEvenTip = "Columns equally wide and rows equally high, kept so through splits and closes; dragging a divider turns it off";

    /// <summary>
    /// A "Split right" or "Split down" menu item with the direction's shortcut, for a tab's menu and a pane's: one glyph for both
    /// directions, turned for the split into rows. The caller adds the click and the enabling.
    /// </summary>
    internal static MenuFlyoutItem SplitMenuItem(Sic.Core.State.PaneSplit direction)
    {
        var columns = direction == Sic.Core.State.PaneSplit.Columns;
        var icon = new FontIcon { Glyph = "", FontFamily = Icons };
        if (!columns) { icon.RenderTransform = new RotateTransform { Angle = 90 }; icon.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5); }
        return new MenuFlyoutItem { Text = columns ? "Split right" : "Split down", KeyboardAcceleratorTextOverride = columns ? "Alt+Shift+Plus" : "Alt+Shift+Minus", Icon = icon };
    }

    /// <summary>A rule across a page or a list, in the theme's stroke.</summary>
    internal Border Divider() => new() { Height = 1, Background = Stroke, HorizontalAlignment = HorizontalAlignment.Stretch };
}
