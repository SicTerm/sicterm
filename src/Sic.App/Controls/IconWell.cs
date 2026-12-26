using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Sic.App.Controls;

/// <summary>
/// An agent's icon in a pane, with a shade behind it. While another pane is zoomed the dim leaves the icon out (<see cref="PaneCanvas"/>),
/// and the shade dims what is behind it in the dim's place: the icon stands as it is drawn, on a surface as dim as the rest.
/// </summary>
internal sealed class IconWell : Grid
{
    internal FrameworkElement Icon { get; }
    /// <summary>The shade, as large as the icon; shown and faded with the dim.</summary>
    internal Border Shade { get; } = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };

    internal IconWell(FrameworkElement icon)
    {
        Icon = icon;
        VerticalAlignment = icon.VerticalAlignment;
        Children.Add(Shade);
        Children.Add(icon);
    }

    /// <summary>The part of the icon that shows, in <paramref name="over"/>'s pixels: less what a scrolled page has out of view. Null when none does.</summary>
    internal Windows.Foundation.Rect? ShownIn(UIElement over)
    {
        if (!IsLoaded || Icon.ActualWidth <= 0 || Icon.ActualHeight <= 0) return null;
        static Windows.Foundation.Rect Bounds(FrameworkElement element, UIElement over) =>
            element.TransformToVisual(over).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var shown = Bounds(Icon, over);
        for (var at = VisualTreeHelper.GetParent(this); at is not null and not SessionPane; at = VisualTreeHelper.GetParent(at))
            if (at is ScrollContentPresenter view) shown.Intersect(Bounds(view, over));
        return shown is { IsEmpty: false, Width: > 0, Height: > 0 } ? shown : null;
    }
}
