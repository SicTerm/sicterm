using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Sic.Core.Agents;
using Sic.Core.Appearance;

namespace Sic.App.Controls;

/// <summary>The brushes a status mark is drawn in, chosen for the surface it lies on: the tab strip, the side panel or a pane's header.</summary>
internal sealed record StatusInks(Brush Working, Brush YourTurn, Brush NeedsYou, Brush NotRunning);

/// <summary>
/// A session's status mark, the same in the sidebar, on a tab and in a pane's header (<see cref="StatusMark"/>): a dot, a hollow
/// circle or the spinning ring, in a slot of a fixed width, so nothing beside it moves as a state comes and goes.
/// </summary>
internal sealed partial class StatusMarkView : Grid
{
    internal Ellipse Dot { get; }
    internal ProgressRing Ring { get; }
    /// <summary>The mark shown now.</summary>
    internal StatusMark Shown { get; private set; }

    internal StatusMarkView(double slot, double dot, double ring)
    {
        Width = slot;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        Dot = new Ellipse { Width = dot, Height = dot, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        Ring = new ProgressRing
        {
            Width = ring, Height = ring, MinWidth = 0, MinHeight = 0, IsIndeterminate = true, IsActive = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
        };
        Children.Add(Dot);
        Children.Add(Ring);
        Loaded += (_, _) => FollowSight();
        Unloaded += (_, _) => FollowSight();
    }

    // While the mark is the ring: itself and everything over it in the window, whose Visibility says whether it can be seen.
    private readonly List<(UIElement On, long Token)> _over = [];

    /// <summary>
    /// The ring turns only while it can be seen: in the window, with neither it nor anything over it collapsed. A ring in a folded
    /// workspace, a folder's closed tree or a hidden panel would go on turning otherwise, as a collapsed one does by itself.
    /// </summary>
    private void FollowSight()
    {
        if (Shown != StatusMark.Working || !IsLoaded)
        {
            foreach (var (on, token) in _over) on.UnregisterPropertyChangedCallback(VisibilityProperty, token);
            _over.Clear();
        }
        else if (_over.Count == 0)
        {
            for (DependencyObject? at = this; at is not null; at = VisualTreeHelper.GetParent(at))
                if (at is UIElement on) _over.Add((on, on.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Turn())));
        }
        Turn();
    }

    private void Turn()
    {
        var turning = _over.Count > 0 && _over.All(each => each.On.Visibility == Visibility.Visible);
        if (Ring.IsActive != turning) Ring.IsActive = turning;
    }

    /// <summary>A mark in a sidebar row or on a tab, at the shared sizes.</summary>
    internal static StatusMarkView ForRow() => new(InterfaceSizes.Default.StatusSlot, InterfaceSizes.Default.StatusDot, InterfaceSizes.Default.StatusRing);

    private Storyboard? _pulse;
    /// <summary>How many times the dot has pulsed, for verification.</summary>
    internal int Pulses { get; private set; }

    /// <summary>
    /// Swells the dot once and lets it settle (<see cref="CompletionPulse"/>). Only the dot, inside this mark's own slot: nothing round it
    /// moves, the agent's icon beside it included. A mark that shows no dot, or cannot be seen, does nothing.
    /// </summary>
    internal void Pulse()
    {
        if (Dot.Visibility != Visibility.Visible || !IsLoaded) return;
        EndPulse();
        var scale = new ScaleTransform();
        Dot.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        Dot.RenderTransform = scale;
        var story = _pulse = new Storyboard();
        foreach (var side in new[] { "ScaleX", "ScaleY" })
        {
            var swell = new DoubleAnimationUsingKeyFrames();
            swell.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = CompletionPulse.Length * 0.35, Value = CompletionPulse.Swell, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            swell.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = CompletionPulse.Length, Value = 1, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });
            Storyboard.SetTarget(swell, scale); Storyboard.SetTargetProperty(swell, side);
            story.Children.Add(swell);
        }
        story.Completed += (_, _) => { if (ReferenceEquals(_pulse, story)) EndPulse(); };
        Pulses++;
        story.Begin();
    }

    private void EndPulse()
    {
        if (_pulse is null) return;
        _pulse.Stop();
        _pulse = null;
        Dot.RenderTransform = null;
    }

    internal void Show(StatusMark mark, StatusInks inks)
    {
        if (Shown != mark) EndPulse();
        Shown = mark;
        var spinning = mark == StatusMark.Working;
        FollowSight();
        Ring.Visibility = spinning ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(Ring.Foreground, inks.Working)) Ring.Foreground = inks.Working;
        Dot.Visibility = spinning || mark == StatusMark.None ? Visibility.Collapsed : Visibility.Visible;
        var fill = mark switch
        {
            StatusMark.NeedsYou => inks.NeedsYou,
            StatusMark.YourTurn => inks.YourTurn,
            _ => null
        };
        if (!ReferenceEquals(Dot.Fill, fill)) Dot.Fill = fill;
        var hollow = mark == StatusMark.NotRunning;
        Dot.Stroke = hollow ? inks.NotRunning : null;
        Dot.StrokeThickness = hollow ? 1.25 : 0;
    }
}
