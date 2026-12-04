using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Sic.App;

/// <summary>
/// Trial only (December 4, 2026), removed before the release: why a terminal is not see-through. On one PC (CL1W100) some
/// starts of SicTerm leave every terminal solid under the Frosted or Clear chrome while the bars and the panel show through,
/// and nothing changed in Settings brings them back; other starts are fine, and no other PC shows it. sic.log gets a report
/// of every layer a terminal's see-through depends on (<see cref="TerminalView.SeeThroughReportAsync"/>) and of the XAML it
/// sits in: a little after the start, after a change of chrome or of Terminal opacity, and after a drag of the window.
/// Measurement only: nothing here changes what is drawn.
/// </summary>
internal sealed partial class MainWindow
{
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _seeThroughTimer;
    private string _seeThroughWhy = "";

    /// <summary>Asks for a report a moment from now, so a slider dragged writes one report and not one for every step.</summary>
    private void TraceSeeThrough(string why, double seconds = 1.5)
    {
        _seeThroughWhy = why;
        if (_seeThroughTimer is null)
        {
            _seeThroughTimer = DispatcherQueue.CreateTimer();
            _seeThroughTimer.IsRepeating = false;
            _seeThroughTimer.Tick += async (_, _) =>
            {
                try { await WriteSeeThroughAsync(_seeThroughWhy); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("see-through: the report failed: " + exception.Message); }
            };
        }
        _seeThroughTimer.Stop();
        _seeThroughTimer.Interval = TimeSpan.FromSeconds(seconds);
        _seeThroughTimer.Start();
    }

    private async Task WriteSeeThroughAsync(string why)
    {
        Diagnostics.Log($"see-through ({why}): chrome {_preferences.Chrome}, terminal opacity {_preferences.TerminalOpacity}, bar opacity {_preferences.BarOpacity}, "
            + $"backdrop {_backdrop.Style}{(_backdrop.ClearDrawn ? " (alpha composed)" : "")}, system backdrop {SystemBackdrop?.GetType().Name ?? "none"}, "
            + $"root background {BrushAlpha(_root.Background)}, theme {_preferences.Theme}, {AllPanes.Count(pane => pane.IsRunning)} running");
        var panes = SelectedHost?.Panes.ToArray() ?? [];
        if (panes.Length == 0) Diagnostics.Log("see-through: no tab is shown");
        for (var index = 0; index < panes.Length; index++)
        {
            if (panes[index].Terminal is not { } terminal) { Diagnostics.Log($"see-through pane {index + 1}: not started"); continue; }
            string report;
            try { report = await terminal.SeeThroughReportAsync(); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { report = "failed: " + exception.Message; }
            Diagnostics.Log($"see-through pane {index + 1}: {report}; around it: {Around(terminal)}");
        }
    }

    private static string BrushAlpha(Brush? brush) => brush switch { null => "none", SolidColorBrush solid => "alpha " + solid.Color.A, _ => brush.GetType().Name };

    private static Brush? BackgroundOf(DependencyObject element) => element switch
    {
        Panel panel => panel.Background,
        Border border => border.Background,
        Control control => control.Background,
        ContentPresenter presenter => presenter.Background,
        _ => null
    };

    private static string Named(DependencyObject element) =>
        element.GetType().Name + (element is FrameworkElement { Name.Length: > 0 } named ? " " + named.Name : "");

    /// <summary>
    /// The XAML the terminal sits in, from the terminal out to the window's root: each element with a background or an
    /// opacity of its own, and whatever a panel paints beneath the branch the terminal is in, where the two overlap.
    /// </summary>
    private static string Around(FrameworkElement terminal)
    {
        var parts = new List<string>();
        DependencyObject child = terminal;
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null; child = parent, parent = VisualTreeHelper.GetParent(parent))
        {
            var background = BackgroundOf(parent);
            var opacity = parent is UIElement element ? element.Opacity : 1;
            if (background is not null || opacity < 1) parts.Add($"{Named(parent)} {BrushAlpha(background)}{(opacity < 1 ? $" opacity {opacity:0.##}" : "")}");
            if (parent is not Panel panel || child is not FrameworkElement branch) continue;
            foreach (var sibling in panel.Children)
            {
                if (ReferenceEquals(sibling, child)) break; // The children before it are painted beneath it.
                if (sibling is not FrameworkElement beneath || beneath.Visibility != Visibility.Visible || beneath.ActualWidth < 1 || beneath.ActualHeight < 1) continue;
                try
                {
                    var mine = branch.TransformToVisual(panel).TransformBounds(new Windows.Foundation.Rect(0, 0, branch.ActualWidth, branch.ActualHeight));
                    var theirs = beneath.TransformToVisual(panel).TransformBounds(new Windows.Foundation.Rect(0, 0, beneath.ActualWidth, beneath.ActualHeight));
                    theirs.Intersect(mine);
                    if (theirs.IsEmpty || theirs.Width < 2 || theirs.Height < 2) continue;
                    parts.Add($"beneath in {Named(panel)}: {Named(beneath)} {BrushAlpha(BackgroundOf(beneath))} over {theirs.Width:0}x{theirs.Height:0}");
                }
                catch (ArgumentException) { }
            }
        }
        return parts.Count == 0 ? "nothing with a background" : string.Join(" < ", parts);
    }
}
