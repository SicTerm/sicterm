using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Sic.Core.Appearance;

namespace Sic.App;

/// <summary>
/// Settings → Appearance → Theme: a card per theme family, in groups (<see cref="ThemeGroups"/>), each a small picture of the
/// window in that theme: the sidebar with its selected row, the tab strip, and a terminal, which is dark in every theme. A family
/// with variants has a swatch for each under its name. A click chooses; the pointer resting on a card or a swatch shows the window
/// in it until it leaves (<see cref="ThemePreview"/>), which the window is asked for and does.
/// </summary>
internal sealed partial class ThemePicker : StackPanel
{
    private sealed record Card(ThemeFamily Family, Button Face, Border Picture, TextBlock Variant, FontIcon Check, IReadOnlyList<Swatch> Swatches, Grid Whole);
    /// <summary>A variant's button: the ring round its disc while it is the theme in use, and the disc's own thin edge while it is not.</summary>
    private sealed record Swatch(string Id, Button Face, Ellipse Ring, Ellipse Edge);

    private const double CardLeast = 124, CardGap = 8, PictureHeight = 62;

    private readonly Theme _theme;
    private readonly Func<TerminalPalette> _terminal;
    private readonly Action<string> _choose, _preview;
    private readonly Action _leave;
    private readonly StackPanel _groups = new() { Spacing = 8 };
    private readonly List<(Grid Grid, List<Card> Cards)> _grids = [];
    private readonly DispatcherQueueTimer _rest, _left;
    private string? _over;
    private string _chosen = "";

    /// <summary>The theme files that could not be used, each with its error; the line is hidden while every file reads.</summary>
    internal TextBlock Problems { get; }
    /// <summary>The theme the picker marks as chosen.</summary>
    internal string SelectedId => _chosen;
    /// <summary>Every theme the picker offers, by id, in its order.</summary>
    internal IReadOnlyList<string> Ids => _grids.SelectMany(grid => grid.Cards).SelectMany(card => card.Family.Variants).Select(theme => theme.Id).ToList();

    /// <summary>The palettes of the terminals in the pictures, for verification.</summary>
    internal IReadOnlyList<TerminalPalette> PictureTerminals => _grids.SelectMany(grid => grid.Cards).Select(card => ((string Id, TerminalPalette Terminal))card.Picture.Tag).Select(drawn => drawn.Terminal).Distinct().ToList();

    /// <param name="terminal">The palette of the terminals started now, which the pictures show.</param>
    internal ThemePicker(Theme theme, Func<TerminalPalette> terminal, Action<string> choose, Action<string> preview, Action leave)
    {
        _theme = theme; _terminal = terminal; _choose = choose; _preview = preview; _leave = leave;
        Spacing = 8;
        Problems = theme.Tertiary("");
        Problems.Foreground = theme.WarningInk; Problems.TextWrapping = TextWrapping.Wrap; Problems.TextTrimming = TextTrimming.None; Problems.Visibility = Visibility.Collapsed;
        Children.Add(_groups);
        _rest = DispatcherQueue.CreateTimer(); _rest.Interval = ThemePreview.Rest; _rest.IsRepeating = false;
        _rest.Tick += (_, _) => { if (_over is { } id) _preview(id); };
        _left = DispatcherQueue.CreateTimer(); _left.Interval = ThemePreview.Leave; _left.IsRepeating = false;
        _left.Tick += (_, _) => { if (_over is null) _leave(); };
        SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) Place(args.NewSize.Width); };
        // Out of the window's tree, as when another page takes its place, nothing says the pointer left. Said late, when the page is back
        // already, it is no reason to drop what the pointer rests on now.
        Unloaded += (_, _) => { if (!IsLoaded) Forget(); };
    }

    /// <summary>Drops a preview waited for or shown, at once.</summary>
    internal void Forget()
    {
        _over = null;
        _rest.Stop(); _left.Stop();
        _leave();
    }

    /// <summary>Lists the themes as they are now.</summary>
    internal void Fill(IReadOnlyList<ThemeDefinition> themes)
    {
        _groups.Children.Clear();
        _grids.Clear();
        foreach (var (title, families) in ThemeGroups.Of(themes))
        {
            var heading = _theme.Caption(title);
            heading.Margin = new Thickness(0, _grids.Count == 0 ? 0 : 6, 0, 0);
            AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3);
            _groups.Children.Add(heading);
            var grid = new Grid { ColumnSpacing = CardGap, RowSpacing = CardGap };
            var cards = families.Select(MakeCard).ToList();
            foreach (var card in cards) grid.Children.Add(card.Whole);
            _grids.Add((grid, cards));
            _groups.Children.Add(grid);
        }
        Place(ActualWidth);
        Select(_chosen);
    }

    /// <summary>Marks a theme as the one chosen, on its family's card and its swatch.</summary>
    internal void Select(string id)
    {
        _chosen = id;
        var current = ThemeCatalog.Find(id);
        var terminal = _terminal();
        foreach (var card in _grids.SelectMany(grid => grid.Cards))
        {
            var shown = card.Family.Shown(current);
            var chosen = shown.Id == id;
            if (!Equals(card.Picture.Tag, (shown.Id, terminal))) { card.Picture.Tag = (shown.Id, terminal); card.Picture.Child = Picture(shown, terminal); }
            var several = card.Family.Variants.Count > 1;
            card.Variant.Text = several ? card.Family.VariantName(shown) : "";
            card.Variant.Visibility = several ? Visibility.Visible : Visibility.Collapsed;
            card.Check.Visibility = chosen ? Visibility.Visible : Visibility.Collapsed;
            card.Face.BorderBrush = chosen ? _theme.PanelAccent : _theme.StrokeStrong;
            card.Face.BorderThickness = new Thickness(chosen ? 2 : 1);
            card.Face.Padding = new Thickness(chosen ? 0 : 1);
            card.Face.Tag = shown.Id;
            AutomationProperties.SetName(card.Face, "Theme " + shown.Name + (chosen ? ", in use" : ""));
            foreach (var swatch in card.Swatches)
            {
                swatch.Ring.Visibility = swatch.Id == id ? Visibility.Visible : Visibility.Collapsed;
                swatch.Edge.Visibility = swatch.Id == id ? Visibility.Collapsed : Visibility.Visible;
            }
        }
    }

    internal void ShowProblems(IReadOnlyCollection<(string File, string Error)> problems)
    {
        Problems.Text = string.Join("\n", problems.Select(problem => problem.File + ": " + problem.Error));
        Problems.Visibility = problems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The card and swatch buttons of a theme, for the keyboard and for verification: the swatch where its family has several.</summary>
    internal Button ButtonOf(string id)
    {
        var card = _grids.SelectMany(grid => grid.Cards).First(card => card.Family.Variants.Any(theme => theme.Id == id));
        return card.Swatches.FirstOrDefault(swatch => swatch.Id == id)?.Face ?? card.Face;
    }

    /// <summary>The pointer came onto a theme's card or swatch: it is shown after a rest, or, from one theme to the next, after another.</summary>
    internal void Enter(string id)
    {
        _over = id;
        _left.Stop();
        _rest.Stop(); _rest.Start();
    }

    /// <summary>The pointer left it: the chosen theme is back a moment later, unless it is on another by then.</summary>
    internal void Exit()
    {
        _over = null;
        _rest.Stop();
        _left.Stop(); _left.Start();
    }

    private void Choose(string id)
    {
        _rest.Stop(); _left.Stop();
        _choose(id);
    }

    private Card MakeCard(ThemeFamily family)
    {
        var picture = new Border { Height = PictureHeight, CornerRadius = new CornerRadius(5) };
        var check = new FontIcon { Glyph = "\uE73E", FontFamily = Theme.Icons, FontSize = 11, Foreground = _theme.PanelAccent, VerticalAlignment = VerticalAlignment.Center };
        var face = new Button
        {
            Content = picture, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(6), Background = _theme.Transparent, MinHeight = 0
        };
        foreach (var key in new[] { "ButtonBorderBrushPointerOver", "ButtonBorderBrushPressed" }) Theme.Override(face.Resources, key, _theme.PanelAccent);
        face.Click += (_, _) => { if (face.Tag is string id) Choose(id); };
        face.PointerEntered += (_, _) => { if (face.Tag is string id) Enter(id); };
        foreach (var gone in new[] { UIElement.PointerExitedEvent, UIElement.PointerCanceledEvent }) face.AddHandler(gone, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Exit()), handledEventsToo: true);
        var name = _theme.BodyText(family.Name, 12);
        var variant = _theme.Tertiary(""); variant.Sized(11);
        // The name keeps its room; the variant's is cut first.
        var words = new Grid { ColumnSpacing = 5, Margin = new Thickness(2, 4, 2, 0) };
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        words.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(variant, 1); Grid.SetColumn(check, 2);
        words.Children.Add(name); words.Children.Add(variant); words.Children.Add(check);
        var swatches = family.Variants.Count > 1 ? family.Variants.Select(theme => MakeSwatch(family, theme)).ToList() : [];
        var swatchLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 2, 0, 0) };
        foreach (var swatch in swatches) swatchLine.Children.Add(swatch.Face);
        var whole = new Grid();
        for (var row = 0; row < 3; row++) whole.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(words, 1); Grid.SetRow(swatchLine, 2);
        whole.Children.Add(face); whole.Children.Add(words); whole.Children.Add(swatchLine);
        return new Card(family, face, picture, variant, check, swatches, whole);
    }

    /// <summary>
    /// A variant's swatch: a disc split corner to corner, its window's color at the top left and its accent at the bottom right. In use, one
    /// accent ring lies round it with a gap between; otherwise a thin edge keeps a dark disc apart from a dark panel. Never both.
    /// </summary>
    private Swatch MakeSwatch(ThemeFamily family, ThemeDefinition theme)
    {
        const double size = 24, disc = 16;
        var paint = Theme.PaintOf(theme, _terminal());
        var halves = new Grid { Background = new SolidColorBrush(paint.Panel) };
        halves.Children.Add(new Polygon
        {
            Points = [new(disc, 0), new(disc, disc), new(0, disc)], Fill = new SolidColorBrush(paint.Accent)
        });
        // Clipped to a circle by a border of its own, since a panel does not clip.
        var face = new Border { Width = disc, Height = disc, CornerRadius = new CornerRadius(disc / 2), Child = halves, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var edge = new Ellipse { Width = disc, Height = disc, Stroke = _theme.StrokeStrong, StrokeThickness = 1, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var ring = new Ellipse { Width = size, Height = size, Stroke = _theme.PanelAccent, StrokeThickness = 2, Visibility = Visibility.Collapsed };
        var mark = new Grid { Width = size, Height = size };
        mark.Children.Add(ring); mark.Children.Add(face); mark.Children.Add(edge);
        var swatch = new Button
        {
            Content = mark, Tag = theme.Id, Width = size, Height = size, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(size / 2), Background = _theme.Transparent,
            BorderThickness = new Thickness(0)
        };
        // Under the pointer the button fills behind the disc, so the ring is only ever the theme in use.
        Theme.Override(swatch.Resources, "ButtonBackgroundPointerOver", _theme.Hover);
        Theme.Override(swatch.Resources, "ButtonBackgroundPressed", _theme.Pressed);
        ToolTipService.SetToolTip(swatch, family.VariantName(theme));
        AutomationProperties.SetName(swatch, "Theme " + theme.Name);
        swatch.Click += (_, _) => Choose(theme.Id);
        swatch.PointerEntered += (_, _) => Enter(theme.Id);
        foreach (var gone in new[] { UIElement.PointerExitedEvent, UIElement.PointerCanceledEvent }) swatch.AddHandler(gone, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Exit()), handledEventsToo: true);
        return new Swatch(theme.Id, swatch, ring, edge);
    }

    /// <summary>The window in a theme, small: the sidebar with a selected row, the strip with a tab, and the terminal under it.</summary>
    private static UIElement Picture(ThemeDefinition theme, TerminalPalette palette)
    {
        var paint = Theme.PaintOf(theme, palette);
        static SolidColorBrush Of(Windows.UI.Color color) => new(color);
        static Rectangle Line(Windows.UI.Color color, double width, double height = 3) => new() { Width = width, Height = height, RadiusX = height / 2, RadiusY = height / 2, Fill = Of(color), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var picture = new Grid { Background = Of(paint.Panel) };
        picture.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        picture.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        var rows = new StackPanel { Spacing = 2, Margin = new Thickness(4, 7, 4, 0) };
        for (var index = 0; index < 4; index++)
        {
            var selected = index == 1;
            var row = new Grid { Height = 10, CornerRadius = new CornerRadius(2), Background = selected ? Of(paint.Selected) : null };
            if (selected) row.Children.Add(new Rectangle { Width = 2, Fill = Of(paint.Accent), HorizontalAlignment = HorizontalAlignment.Left });
            var words = Line(selected || index == 0 ? paint.Text : paint.Secondary, index switch { 0 => 26, 1 => 20, 2 => 24, _ => 16 });
            words.Margin = new Thickness(index == 0 ? 3 : 7, 0, 0, 0);
            row.Children.Add(words);
            rows.Children.Add(row);
        }
        picture.Children.Add(rows);
        var work = new Grid { Background = Of(paint.Strip) };
        work.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
        work.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var tab = new Border { Width = 34, Margin = new Thickness(4, 3, 0, 0), CornerRadius = new CornerRadius(3, 3, 0, 0), Background = Of(paint.Tab), HorizontalAlignment = HorizontalAlignment.Left };
        var tabWords = Line(paint.TabText, 18); tabWords.HorizontalAlignment = HorizontalAlignment.Center;
        tab.Child = tabWords;
        work.Children.Add(tab);
        var terminal = new StackPanel { Background = Of(paint.Terminal), Spacing = 5, Padding = new Thickness(6, 8, 6, 0) };
        terminal.Children.Add(Line(paint.TerminalText, 44)); terminal.Children.Add(Line(paint.Accent, 14)); terminal.Children.Add(Line(paint.TerminalText, 32));
        Grid.SetRow(terminal, 1); work.Children.Add(terminal);
        Grid.SetColumn(work, 1); picture.Children.Add(work);
        // Clipped to the card's corners by a border of its own, since a panel does not clip.
        return new Border { Child = picture, CornerRadius = new CornerRadius(4) };
    }

    /// <summary>The text took another size, which the cards' least width goes by.</summary>
    internal void Refit() => Place(ActualWidth);

    /// <summary>The columns the cards lie in, for verification.</summary>
    internal int Columns => _grids[0].Grid.ColumnDefinitions.Count;

    /// <summary>Lays the cards in as many columns as the width has room for, one to three.</summary>
    private void Place(double width)
    {
        var least = CardLeast * Math.Max(1, TextSizes.Scale);
        var columns = width <= 0 ? 2 : (int)Math.Clamp(Math.Floor((width + CardGap) / (least + CardGap)), 1, 3);
        foreach (var (grid, cards) in _grids)
        {
            var rows = (cards.Count + columns - 1) / columns;
            if (grid.ColumnDefinitions.Count == columns && grid.RowDefinitions.Count == rows) continue;
            grid.ColumnDefinitions.Clear(); grid.RowDefinitions.Clear();
            for (var column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var row = 0; row < rows; row++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var index = 0; index < cards.Count; index++) { Grid.SetColumn(cards[index].Whole, index % columns); Grid.SetRow(cards[index].Whole, index / columns); }
        }
    }
}
