using Sic.Core.State;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace Sic.App.Controls;

/// <summary>Where a drag over the canvas would drop: the pane under the pointer, the side of it nearest, and the half of it the drop would take.</summary>
internal sealed record PaneDrop(string Pane, PaneDirection Side, PaneRect Area);

/// <summary>
/// A tab's content: its panes and the dividers between them, laid out as <see cref="PaneLayout.Arrange"/> says for the tab's
/// split tree. Every pane is a direct child however deep its split, and a change of tree only arranges the children anew, so
/// a live terminal is moved in place and never reparented, which would unload it. Each divider is a <see cref="PaneSplitter"/>
/// that sets the size before it in pixels; the canvas turns that into the split's ratio, clamped to leave a minimum pane on
/// either side while the split has the room. A tab dragged over the canvas is shown where it would land (<see cref="ShowDrop"/>):
/// a translucent mark over the half of the pane under the pointer that the drop would take, with the dragged tab's name on it.
/// </summary>
internal sealed class PaneCanvas : Panel
{
    private readonly Theme _theme;
    private readonly Dictionary<string, PaneSplitter> _dividers = new(StringComparer.Ordinal);
    private PaneArrangement? _arrangement;
    // The drop mark: a fill and border over the area a drop would take, and a pill in its middle naming what is dragged. Never
    // hit-tested, so the drag goes on reaching the panes under it.
    private readonly Grid _dropMark = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Border _dropFill = new() { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(2) };
    // The fill itself, a sheet with the icons under it left out, as the dim's is (_sheet).
    private readonly Microsoft.UI.Xaml.Shapes.Path _dropSheet = new() { IsHitTestVisible = false };
    private (double Width, double Height, List<Rect> Icons)? _dropSheetFor;
    private readonly Border _dropPill = new() { CornerRadius = new CornerRadius(11), Padding = new Thickness(12, 3, 12, 4), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 360 };
    private readonly TextBlock _dropLabel;
    // The mark's brushes, recolored for each showing rather than made anew at every step of a drag.
    private readonly SolidColorBrush _dropFillBrush = new(), _dropBorderBrush = new(), _dropPillBrush = new(), _dropInkBrush = new();
    private PaneRect _dropRect;
    // The zoom (Sic.Core.Appearance.PaneZoom): the zoomed pane's id and its card, in the canvas's own pixels, which may reach past
    // its edges over the window's body; and the dim over the other panes, which takes a press so it never reaches their terminals.
    private readonly Border _dim = new() { Visibility = Visibility.Collapsed };
    // What the dim is drawn by: a sheet with the icons of the panes under it left out, each on its own shade (IconWell), since an
    // agent's icon is never dimmed. The border itself is clear, and takes the presses, the icons' too.
    private readonly Microsoft.UI.Xaml.Shapes.Path _sheet = new() { Fill = new SolidColorBrush(DimColor), IsHitTestVisible = false };
    private static readonly Windows.UI.Color DimColor = Theme.WithAlpha(Microsoft.UI.Colors.Black, 0.55);
    private readonly SolidColorBrush _shade = new(DimColor);
    private readonly List<IconWell> _shaded = [];
    private (double Width, double Height, List<Rect> Icons)? _sheetFor;
    // The zoomed pane's own place, filled with the terminal's background while the card is out (and while it goes back), so it
    // matches the dimmed panes beside it instead of showing the window's background through (Chris, November 28, 2026): the
    // fill of a pane that is not running (Theme.PaneFill), see-through at Terminal opacity when the terminals are.
    private readonly Border _vacancy = new() { IsHitTestVisible = false };
    private string? _vacant;
    private string? _zoomed;
    // The card's share of the canvas (Settings → Zoomed pane size), and the card it makes at the canvas's size, made again at
    // each new size (Placements), so the card follows the window, the panel and the sidebar with no window-wide layout hook.
    private int _zoomPercent;
    private PaneRect _zoomCard;
    // Over the tiled panes and the dividers: the dim, a pane on its way back from the card, the zoomed pane, and the drop mark above them all.
    private const int VacancyLayer = 1, DimLayer = 10, LeavingLayer = 11, ZoomedLayer = 12, DropLayer = 13;
    // The zoom's motion while it runs: the panes it moves, each laid out at its new place at once and drawn from its old one by a
    // render transform that eases away (the terminal is resized once, not at every frame) under a solid cover, which fades once
    // they are there (SessionPane.Cover), and the dim fading in or out.
    private Storyboard? _zoomMotion;
    private readonly List<SessionPane> _moving = [];
    private TaskCompletionSource? _zoomMoved;

    /// <summary>How long the card takes to grow out of the pane's place or to shrink back into it. The smoke slows it to watch it.</summary>
    internal static TimeSpan ZoomMotion { get; set; } = TimeSpan.FromMilliseconds(90);

    /// <summary>Whether the zoom's motion is running or a cover it laid over a pane has yet to go, for verification.</summary>
    internal bool ZoomMoving => _zoomMotion is not null || Panes.Any(pane => pane.Covered);

    /// <summary>A press on the dim behind the zoomed pane, with the pane under it (the nearest, on a divider), already found.</summary>
    internal event Action<string>? DimPressed;

    /// <summary>The tree as it is now, the ratio of a divider being dragged included.</summary>
    internal PaneNode Tree { get; private set; }

    /// <summary>Once a divider's drag ends, with the split's path and its new ratio, already applied.</summary>
    internal event Action<string, double>? RatioChanged;

    internal PaneCanvas(Theme theme, PaneNode tree)
    {
        _theme = theme;
        Tree = tree;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        _dropLabel = _theme.BodyText("", 12, 600);
        _dropLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _dropLabel.Foreground = _dropInkBrush;
        _dropSheet.Fill = _dropFillBrush; _dropFill.Child = _dropSheet; _dropFill.BorderBrush = _dropBorderBrush; _dropPill.Background = _dropPillBrush;
        _dropPill.Child = _dropLabel;
        _dropMark.Children.Add(_dropFill);
        _dropMark.Children.Add(_dropPill);
        Canvas.SetZIndex(_dropMark, DropLayer);
        Children.Add(_dropMark);
        _dim.Background = _theme.Transparent;
        _dim.Child = _sheet;
        // An icon moves with its pane, a header's fit or a page scrolled, so the sheet is looked at after every layout while it shows.
        LayoutUpdated += (_, _) => { if (Dimmed) CutSheet(); if (_dropMark.Visibility == Visibility.Visible) CutDropSheet(); };
        Canvas.SetZIndex(_dim, DimLayer);
        _dim.PointerPressed += (_, args) =>
        {
            args.Handled = true;
            if (NearestPane(args.GetCurrentPoint(this).Position) is { } pressed) DimPressed?.Invoke(pressed.Pane);
        };
        Children.Add(_dim);
        _vacancy.Background = theme.PaneFill;
        Canvas.SetZIndex(_vacancy, VacancyLayer);
        Children.Add(_vacancy);
        // Another tab shown: nothing here is seen to move, and an animation out of the window may not end.
        Unloaded += (_, _) => { if (!IsLoaded && ZoomMoving) FinishZoomMotion(fade: false); };
    }

    /// <summary>The pane shown as a card over the others, by id; null while none is.</summary>
    internal string? Zoomed => _zoomed;

    /// <summary>Where the zoomed pane's card is, in the canvas's pixels; empty while none is zoomed.</summary>
    internal PaneRect ZoomCard => _zoomed is null ? default : _zoomCard;

    /// <summary>Whether the dim behind the zoomed pane shows, for verification.</summary>
    internal bool Dimmed => _dim.Visibility == Visibility.Visible;

    /// <summary>The icons the dim leaves out, in the canvas's pixels, for verification.</summary>
    internal IReadOnlyList<Rect> IconsLeftOut => Dimmed && _sheetFor is { } sheet ? sheet.Icons : [];

    /// <summary>How many icons the drop mark's fill leaves out, for verification.</summary>
    internal int IconsOutOfDrop => DropShown is not null && _dropSheetFor is { } sheet ? sheet.Icons.Count : 0;

    /// <summary>Cuts the icons of the panes under the dim out of it, and puts a shade behind each. A pane above the dim, or on its way there or back, has none.</summary>
    private void CutSheet()
    {
        var wells = new List<(IconWell Well, Rect At)>();
        if (Dimmed)
            foreach (var pane in Panes)
                if (pane.Descriptor.Id != _zoomed && !_moving.Contains(pane))
                    foreach (var well in pane.IconWells)
                        if (well.ShownIn(this) is { } at) wells.Add((well, at));
        foreach (var gone in _shaded.Where(well => wells.All(item => !ReferenceEquals(item.Well, well))).ToList())
        {
            gone.Shade.Visibility = Visibility.Collapsed;
            _shaded.Remove(gone);
        }
        foreach (var (well, _) in wells)
        {
            if (_shaded.Contains(well)) continue;
            well.Shade.Background = _shade; well.Shade.Opacity = 1; well.Shade.Visibility = Visibility.Visible;
            _shaded.Add(well);
        }
        var icons = wells.Select(item => item.At).ToList();
        if (!Dimmed || _sheetFor is { } was && was.Width == ActualWidth && was.Height == ActualHeight && was.Icons.SequenceEqual(icons)) return;
        _sheetFor = (ActualWidth, ActualHeight, icons);
        _sheet.Data = SheetOf(ActualWidth, ActualHeight, icons);
    }

    /// <summary>Cuts the icons under the drop mark out of its fill. One under the zoomed pane's card is out of sight, and is not cut out of the card's.</summary>
    private void CutDropSheet()
    {
        var edge = _dropFill.BorderThickness.Left;
        var (width, height) = (Math.Max(0, _dropFill.ActualWidth - 2 * edge), Math.Max(0, _dropFill.ActualHeight - 2 * edge));
        var icons = new List<Rect>();
        foreach (var pane in Panes)
            foreach (var well in pane.IconWells)
            {
                if (_zoomed is not null && pane.Descriptor.Id != _zoomed && well.ShownIn(this) is { } at && at.Right > _zoomCard.X && at.X < _zoomCard.Right && at.Bottom > _zoomCard.Y && at.Y < _zoomCard.Bottom) continue;
                if (well.ShownIn(_dropFill) is not { } icon) continue;
                icon = new Rect(icon.X - edge, icon.Y - edge, icon.Width, icon.Height);
                icon.Intersect(new Rect(0, 0, width, height));
                if (icon is { IsEmpty: false, Width: > 0, Height: > 0 }) icons.Add(icon);
            }
        if (_dropSheetFor is { } was && was.Width == width && was.Height == height && was.Icons.SequenceEqual(icons)) return;
        _dropSheetFor = (width, height, icons);
        _dropSheet.Data = SheetOf(width, height, icons);
    }

    private static GeometryGroup SheetOf(double width, double height, List<Rect> icons)
    {
        var sheet = new GeometryGroup { FillRule = FillRule.EvenOdd };
        sheet.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, width, height) });
        foreach (var icon in icons) sheet.Children.Add(new RectangleGeometry { Rect = icon });
        return sheet;
    }

    /// <summary>
    /// Shows the pane <paramref name="pane"/> as a card of <paramref name="percent"/> of the canvas, centred (<see cref="Sic.Core.Appearance.PaneZoom.Card"/>),
    /// over the other panes, which stay tiled under a dim; null puts it back in its place. Only the arrangement
    /// changes: the pane stays a child of the canvas, so its terminal is resized and never reloaded. With <paramref name="animate"/>
    /// the card grows out of the pane's place, or shrinks back into it, and the dim fades, over <see cref="ZoomMotion"/>; a zoom
    /// moved to another pane does both at once. The task ends when the motion has, at once without one. A new card for the same
    /// pane (another size) is never animated, and leaves a motion under way running; a new size of the canvas makes the card
    /// again by itself.
    /// </summary>
    internal Task Zoom(string? pane, int percent, bool animate = false)
    {
        if (_zoomed == pane && (pane is null || _zoomPercent == percent)) return _zoomMoved?.Task ?? Task.CompletedTask;
        var card = Sic.Core.Appearance.PaneZoom.Card(new PaneRect(0, 0, ActualWidth, ActualHeight), percent);
        var leaving = _zoomed is not null && _zoomed != pane ? PaneById(_zoomed) : null;
        var arriving = pane is not null && pane != _zoomed ? PaneById(pane) : null;
        var wasZoomed = _zoomed is not null;
        // Where each moving pane is drawn now, before any motion under way is cut short: its slot, or the card it was on.
        var leavingFrom = leaving is null ? default : Slot(leaving);
        var arrivingFrom = arriving is null ? default : Slot(arriving);
        var moves = animate && ZoomMotion > TimeSpan.Zero && (leaving is not null || arriving is not null);
        if (leaving is not null || arriving is not null) FinishZoomMotion(fade: moves);
        if (leaving is not null) Canvas.SetZIndex(leaving, 0);
        _zoomed = pane;
        _zoomPercent = percent;
        _zoomCard = card;
        // The place left empty: the zoomed pane's, or, zooming out, the one the pane is going back to until it gets there.
        _vacant = pane ?? leaving?.Descriptor.Id;
        if (pane is not null && PaneById(pane) is { } zoomed) Canvas.SetZIndex(zoomed, ZoomedLayer);
        // Zooming out, the dim stays to fade, and no longer takes a press.
        _dim.Visibility = pane is not null || (moves && wasZoomed) ? Visibility.Visible : Visibility.Collapsed;
        _dim.IsHitTestVisible = pane is not null;
        // Only a pane that has just become the zoomed one: a new card for the same pane (the window resized) leaves the children alone.
        if (arriving is not null) KeepZoomedLast();
        ForgetPlacements();
        InvalidateMeasure();
        if (!moves) { CutSheet(); return Task.CompletedTask; }

        var motion = new Storyboard();
        if (arriving is not null) Flip(motion, arriving, arrivingFrom, card);
        if (leaving is not null && _arrangement?.Panes.FirstOrDefault(placement => placement.Pane == leaving.Descriptor.Id) is { } home)
        {
            // Above the dim until it is back in its place, under a pane taking the zoom from it. One turned round before it was
            // ever laid out on the card is in its place already: nothing moves, and no motion's end would take it off that layer.
            if (Flip(motion, leaving, leavingFrom, home.Rect)) Canvas.SetZIndex(leaving, LeavingLayer);
        }
        if (wasZoomed != (pane is not null))
        {
            var fade = new DoubleAnimation { From = wasZoomed ? 1 : 0, To = wasZoomed ? 0 : 1, Duration = new Duration(ZoomMotion), EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 } };
            Storyboard.SetTarget(fade, _dim);
            Storyboard.SetTargetProperty(fade, "Opacity");
            motion.Children.Add(fade);
            // The shades behind the icons come and go with it.
            CutSheet();
            foreach (var well in _shaded)
            {
                var shade = new DoubleAnimation { From = fade.From, To = fade.To, Duration = fade.Duration, EasingFunction = fade.EasingFunction };
                Storyboard.SetTarget(shade, well.Shade);
                Storyboard.SetTargetProperty(shade, "Opacity");
                motion.Children.Add(shade);
            }
        }
        if (motion.Children.Count == 0) { FinishZoomMotion(fade: false); return Task.CompletedTask; }
        var moved = _zoomMoved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _zoomMotion = motion;
        motion.Completed += (_, _) => { if (ReferenceEquals(_zoomMotion, motion)) FinishZoomMotion(fade: true); };
        motion.Begin();
        _ = FinishStalledMotionAsync(motion);
        return moved.Task;
    }

    /// <summary>
    /// Puts the zoomed pane last among the panes in the children, so its terminal is drawn over the others'. Each terminal is a
    /// WebView2, which WinUI composes outside XAML's own drawing (a ContentExternalOutputLink, with a hole in the XAML beneath
    /// it): <see cref="Canvas.ZIndex"/> orders the headers, the dim and the dividers, but once a pane has been zoomed and put
    /// back the terminals' outputs no longer follow it, and other panes' text showed inside the card. They do follow the order
    /// of the children, the last on top (tested on DEVBOX, November 28, 2026; put back at its own index instead, the first child
    /// still had two panes above it). A pane is moved within the same canvas, as a pane moved to another tab is, so its
    /// terminal is neither reloaded nor refitted, but it loses the keyboard until it has loaded again, and the keys typed meanwhile
    /// are lost: a zoomed pane that has the keyboard stays, and those after it are moved before it.
    /// </summary>
    private void KeepZoomedLast()
    {
        if (_zoomed is null || PaneById(_zoomed) is not { } zoomed) return;
        var above = Panes.SkipWhile(pane => pane != zoomed).Skip(1).ToList();
        if (above.Count == 0) return;
        // A cover still fading from the zoom before goes at once: its animation may not outlive the pane's leaving the children.
        if (!zoomed.HoldsFocus())
        {
            zoomed.ClearCover();
            Children.Remove(zoomed);
            Children.Insert(Children.IndexOf(_dropMark), zoomed);
            return;
        }
        foreach (var pane in above)
        {
            pane.ClearCover();
            Children.Remove(pane);
            Children.Insert(Children.IndexOf(zoomed), pane);
        }
    }

    private SessionPane? PaneById(string id) => Panes.FirstOrDefault(item => item.Descriptor.Id == id);

    /// <summary>Where the pane was last laid out, in the canvas's pixels.</summary>
    private static PaneRect Slot(FrameworkElement element)
    {
        var slot = Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(element);
        return new PaneRect(slot.X, slot.Y, slot.Width, slot.Height);
    }

    /// <summary>
    /// The pane laid out at <paramref name="to"/> drawn at <paramref name="from"/> by a scale and a shift from its top-left corner,
    /// both easing to nothing in the panel's curve, so it is seen to grow or shrink from one place to the other. It is covered
    /// first, header and all, so nothing in it is seen stretched, and its terminal refits to the new size beneath the cover.
    /// False when it has nowhere to go, and is left as it is.
    /// </summary>
    private bool Flip(Storyboard motion, SessionPane pane, PaneRect from, PaneRect to)
    {
        if (from.Width <= 0 || from.Height <= 0 || to.Width <= 0 || to.Height <= 0 || from == to) return false;
        pane.Cover();
        var transform = new CompositeTransform { ScaleX = from.Width / to.Width, ScaleY = from.Height / to.Height, TranslateX = from.X - to.X, TranslateY = from.Y - to.Y };
        pane.RenderTransformOrigin = new Point(0, 0);
        pane.RenderTransform = transform;
        _moving.Add(pane);
        foreach (var (property, value) in new[] { ("ScaleX", 1.0), ("ScaleY", 1.0), ("TranslateX", 0.0), ("TranslateY", 0.0) })
        {
            var animation = new DoubleAnimation { To = value, Duration = new Duration(ZoomMotion), EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 } };
            Storyboard.SetTarget(animation, transform);
            Storyboard.SetTargetProperty(animation, property);
            motion.Children.Add(animation);
        }
        return true;
    }

    /// <summary>The compositor does not tick while the window is hidden; a motion that never completes must not leave a pane drawn part-way.</summary>
    private async Task FinishStalledMotionAsync(Storyboard motion)
    {
        await Task.Delay(ZoomMotion + TimeSpan.FromSeconds(1));
        if (ReferenceEquals(_zoomMotion, motion)) FinishZoomMotion(fade: false);
    }

    /// <summary>
    /// Ends the zoom's motion where it was going: every moved pane drawn where it is laid out, on its own layer, and the dim at rest.
    /// With <paramref name="fade"/> the panes' covers fade; otherwise every cover in the canvas goes at once, one already fading too.
    /// </summary>
    private void FinishZoomMotion(bool fade)
    {
        if (_zoomMotion is { } motion) { _zoomMotion = null; motion.Stop(); }
        foreach (var pane in _moving)
        {
            pane.RenderTransform = null;
            if (fade) pane.FadeCover(); else pane.ClearCover();
            if (pane.Descriptor.Id != _zoomed) Canvas.SetZIndex(pane, 0);
        }
        _moving.Clear();
        if (!fade) foreach (var pane in Panes) pane.ClearCover();
        _dim.Opacity = 1;
        if (_zoomed is null) _vacant = null;
        if (_zoomed is null && _dim.Visibility == Visibility.Visible)
        {
            _dim.Visibility = Visibility.Collapsed;
            ForgetPlacements();
            InvalidateMeasure();
        }
        CutSheet();
        _zoomMoved?.TrySetResult();
        _zoomMoved = null;
    }

    /// <summary>The panes shown, in no set order: the zoomed one is kept last (<see cref="KeepZoomedLast"/>). For lookups; the tree says where each is.</summary>
    internal IEnumerable<SessionPane> Panes => Children.OfType<SessionPane>();

    /// <summary>The dividers shown, one per split, by path.</summary>
    internal IReadOnlyDictionary<string, PaneSplitter> Dividers => _dividers;

    /// <summary>Where everything was last laid out, for verification.</summary>
    internal PaneArrangement? Arrangement => _arrangement;

    /// <summary>The drop mark's place and text while it shows, for verification; null while it is hidden.</summary>
    internal (PaneRect Area, string Label, bool Allowed)? DropShown => _dropMark.Visibility == Visibility.Visible ? (_dropRect, _dropLabel.Text, _dropAllowed) : null;
    private bool _dropAllowed;

    /// <summary>
    /// Shows <paramref name="panes"/> tiled by <paramref name="tree"/>. A pane already shown stays in the children (its terminal
    /// is not unloaded); one no longer listed is taken out; the dividers are made afresh for the tree's splits. The drop mark
    /// stays the last child, over everything.
    /// </summary>
    internal void Show(PaneNode tree, IReadOnlyList<SessionPane> panes)
    {
        // A new tiling ends a zoom's motion where it was going.
        FinishZoomMotion(fade: false);
        Tree = tree;
        foreach (var stale in Children.Where(child => child is PaneSplitter || (child is SessionPane pane && !panes.Contains(pane))).ToArray()) Children.Remove(stale);
        Children.Remove(_dropMark);
        foreach (var pane in panes) if (!Children.Contains(pane)) Children.Add(pane);
        _dividers.Clear();
        foreach (var (path, direction) in PaneLayout.Splits(tree))
        {
            var splitter = new PaneSplitter(rows: direction == PaneSplit.Rows, () => Before(path), size => Resize(path, size), _theme);
            // The terminals refit once, at the drag's end, not at every pause of the pointer (HoldFit).
            splitter.DragStarted += () => HoldPaneFits(true);
            splitter.Released += () => { HoldPaneFits(false); RatioChanged?.Invoke(path, RatioAt(path)); };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(splitter, direction == PaneSplit.Rows ? "Pane divider: drag to resize the panes above and below" : "Pane divider: drag to resize the panes on either side");
            _dividers[path] = splitter;
            Children.Add(splitter);
        }
        Children.Add(_dropMark);
        // A zoomed pane that has left the tab takes the zoom with it.
        if (_zoomed is not null && !panes.Any(pane => pane.Descriptor.Id == _zoomed)) { _zoomed = null; _dim.Visibility = Visibility.Collapsed; }
        // A pane moved in from another tab may still carry the layer it was zoomed on there.
        foreach (var pane in panes) Canvas.SetZIndex(pane, pane.Descriptor.Id == _zoomed ? ZoomedLayer : 0);
        // A pane added by the retile lands after the zoomed one.
        KeepZoomedLast();
        CutSheet();
        ForgetPlacements();
        InvalidateMeasure();
    }

    /// <summary>Takes a pane out of the children without retiling, for a pane on its way to another tab's canvas; a pane may have one parent at a time.</summary>
    internal void Detach(SessionPane pane)
    {
        FinishZoomMotion(fade: false);
        Children.Remove(pane);
        Canvas.SetZIndex(pane, 0);
        if (pane.Descriptor.Id == _zoomed) { _zoomed = null; _dim.Visibility = Visibility.Collapsed; }
        CutSheet();
        ForgetPlacements();
    }

    /// <summary>
    /// Where a drop at <paramref name="point"/> (in the canvas's own pixels) would land, from the last layout: the pane under the
    /// point, or the nearest when it is on a divider, the side of it the point is nearest (<see cref="PaneLayout.DropSide"/>),
    /// and the half of it the drop would take (<see cref="PaneLayout.DropArea"/>). Null before the canvas is laid out.
    /// </summary>
    internal PaneDrop? DropAt(Point point)
    {
        if (NearestPane(point) is not { } nearest) return null;
        var side = PaneLayout.DropSide(nearest.Rect, point.X, point.Y);
        return new PaneDrop(nearest.Pane, side, PaneLayout.DropArea(nearest.Rect, side, PaneSplitter.GrabSize));
    }

    /// <summary>The pane under <paramref name="point"/> (the canvas's pixels) as last tiled, or the nearest when the point is on a divider; null before the canvas is laid out.</summary>
    private PanePlacement? NearestPane(Point point)
    {
        if (_arrangement is null || _arrangement.Panes.Count == 0) return null;
        PanePlacement? nearest = null;
        var least = double.PositiveInfinity;
        foreach (var placement in _arrangement.Panes)
        {
            var rect = placement.Rect;
            var dx = Math.Max(Math.Max(rect.X - point.X, 0), point.X - rect.Right);
            var dy = Math.Max(Math.Max(rect.Y - point.Y, 0), point.Y - rect.Bottom);
            var distance = dx * dx + dy * dy;
            if (distance >= least) continue;
            (nearest, least) = (placement, distance);
        }
        return nearest;
    }

    /// <summary>
    /// Shows the drop mark over <paramref name="area"/> with <paramref name="label"/> on it: in the accent for a drop that may
    /// happen, in the danger color, the label saying why, for one that may not; an empty label leaves the mark alone to say it.
    /// </summary>
    internal void ShowDrop(PaneRect area, string label, bool allowed)
    {
        var color = allowed ? _theme.Accent.Color : _theme.Danger.Color;
        _dropFillBrush.Color = Theme.WithAlpha(color, allowed ? 0.22 : 0.16);
        _dropBorderBrush.Color = Theme.WithAlpha(color, 0.9);
        _dropPillBrush.Color = color;
        _dropInkBrush.Color = Theme.Ink(color);
        _dropLabel.Text = label;
        // No pill for a mark that says enough by itself (a tab over its own panes).
        _dropPill.Visibility = label.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _dropAllowed = allowed;
        // Laid out again only when the mark's place changes; a step of the drag within the same half changes nothing but the text.
        var moved = _dropRect != area || _dropMark.Visibility != Visibility.Visible;
        _dropRect = area;
        _dropMark.Visibility = Visibility.Visible;
        if (moved) { ForgetPlacements(); InvalidateMeasure(); }
    }

    internal void HideDrop()
    {
        if (_dropMark.Visibility == Visibility.Collapsed) return;
        _dropMark.Visibility = Visibility.Collapsed;
        ForgetPlacements();
        InvalidateMeasure();
    }

    private DividerPlacement? Placed(string path) => _arrangement?.Dividers.FirstOrDefault(divider => divider.Path == path);

    private double Before(string path) => Placed(path)?.Before ?? 0;

    /// <summary>
    /// Holds every pane's refit while a divider is dragged, or lets them refit once it is released: each refit resizes the
    /// pseudoconsole, and an agent that draws inline (agy) prints its whole conversation again at each new width.
    /// A zoom holds no fits, so it neither keeps a pane out of this nor ends it early.
    /// </summary>
    internal void HoldPaneFits(bool held)
    {
        foreach (var pane in Panes) pane.Views.HoldFit(held);
    }

    /// <summary>A drag step: the size asked for before the divider, as the split's ratio, clamped, and the panes laid out again.</summary>
    private void Resize(string path, double size)
    {
        if (Placed(path) is not { } divider || divider.Room <= 0) return;
        var minimum = divider.Direction == PaneSplit.Columns ? PaneLayout.MinPaneWidth : PaneLayout.MinPaneHeight;
        Tree = PaneLayout.WithRatio(Tree, path, PaneLayout.ClampRatio(size / divider.Room, divider.Room, minimum));
        ForgetPlacements();
        InvalidateMeasure();
    }

    /// <summary>A divider dragged to <paramref name="ratio"/> and released, as the pointer would do it: what the smoke test does in place of one.</summary>
    internal void DragTo(string path, double ratio)
    {
        Tree = PaneLayout.WithRatio(Tree, path, ratio);
        ForgetPlacements();
        InvalidateMeasure();
        RatioChanged?.Invoke(path, RatioAt(path));
    }

    private double RatioAt(string path)
    {
        var node = Tree;
        foreach (var step in path) node = step == '0' ? node.First! : node.Second!;
        return PaneLayout.ClampRatio(node.Ratio);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : 0;
        var height = double.IsFinite(availableSize.Height) ? availableSize.Height : 0;
        foreach (var (child, rect) in Placements(width, height)) child.Measure(new Size(rect.Width, rect.Height));
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (child, rect) in Placements(finalSize.Width, finalSize.Height)) child.Arrange(new Rect(rect.X, rect.Y, rect.Width, rect.Height));
        return finalSize;
    }

    // The last placements and the size they were made for: the arrange that follows a measure of the same size reuses them, so
    // a layout pass (every frame of the panel's slide, every step of a divider drag) lays the tree out once rather than twice.
    private List<(UIElement Child, PaneRect Rect)>? _placements;
    private (double Width, double Height) _placedFor;

    /// <summary>The size the tab's panes were last laid out in: the content area, which every tab shares (for a hidden tab's start, InitialGridEstimator).</summary>
    internal (double Width, double Height) LaidOutSize => _placedFor;

    /// <summary>Each child with its place for this size; the arrangement is kept for the dividers' drags and for verification. The drop mark takes its area while it shows and nothing otherwise.</summary>
    private List<(UIElement Child, PaneRect Rect)> Placements(double width, double height)
    {
        if (_placements is not null && _placedFor == (width, height)) return _placements;
        _arrangement = PaneLayout.Arrange(Tree, width, height, PaneSplitter.GrabSize);
        if (_zoomed is not null) _zoomCard = Sic.Core.Appearance.PaneZoom.Card(new PaneRect(0, 0, width, height), _zoomPercent);
        var panes = Panes.ToDictionary(pane => pane.Descriptor.Id, StringComparer.Ordinal);
        var placements = new List<(UIElement, PaneRect)>(_arrangement.Panes.Count + _arrangement.Dividers.Count + 1);
        // The zoomed pane at its card; the others where the tree tiles them, under the dim, which covers the canvas.
        foreach (var placement in _arrangement.Panes)
            if (panes.TryGetValue(placement.Pane, out var pane)) placements.Add((pane, placement.Pane == _zoomed ? _zoomCard : placement.Rect));
        foreach (var placement in _arrangement.Dividers)
            if (_dividers.TryGetValue(placement.Path, out var divider)) placements.Add((divider, placement.Rect));
        placements.Add((_dim, _dim.Visibility == Visibility.Visible ? new PaneRect(0, 0, width, height) : new PaneRect(0, 0, 0, 0)));
        var vacancy = _dim.Visibility == Visibility.Visible && _vacant is { } vacant ? _arrangement.Panes.FirstOrDefault(placement => placement.Pane == vacant) : null;
        placements.Add((_vacancy, vacancy?.Rect ?? new PaneRect(0, 0, 0, 0)));
        placements.Add((_dropMark, _dropMark.Visibility == Visibility.Visible ? _dropRect : new PaneRect(0, 0, 0, 0)));
        _placements = placements; _placedFor = (width, height);
        return placements;
    }

    /// <summary>The placements are made again at the next pass: the tree, the children, a divider's ratio or the drop mark changed.</summary>
    private void ForgetPlacements() => _placements = null;
}
