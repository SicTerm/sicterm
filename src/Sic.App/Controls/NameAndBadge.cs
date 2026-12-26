using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Appearance;
using Windows.Foundation;

namespace Sic.App.Controls;

/// <summary>A name and, at the right of what it leaves, a badge that is cut or left out before the name is (<see cref="SidebarRows.BadgeRoom"/>).</summary>
internal sealed partial class NameAndBadge : Panel
{
    private const double Gap = 6;
    private readonly FrameworkElement _name, _badge;
    /// <summary>The badge's width now, 0 while it is left out.</summary>
    internal double BadgeWidth { get; private set; }

    internal NameAndBadge(FrameworkElement name, FrameworkElement badge)
    {
        (_name, _badge) = (name, badge);
        Children.Add(name); Children.Add(badge);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _name.Measure(availableSize);
        _badge.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        BadgeWidth = SidebarRows.BadgeRoom(availableSize.Width, _name.DesiredSize.Width, _badge.DesiredSize.Width, Gap);
        if (BadgeWidth < _badge.DesiredSize.Width) _badge.Measure(new Size(BadgeWidth, availableSize.Height));
        return new Size(_name.DesiredSize.Width + (BadgeWidth > 0 ? Gap + BadgeWidth : 0), Math.Max(_name.DesiredSize.Height, BadgeWidth > 0 ? _badge.DesiredSize.Height : 0));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _badge.Opacity = BadgeWidth > 0 ? 1 : 0;
        _badge.Arrange(new Rect(Math.Max(0, finalSize.Width - BadgeWidth), 0, BadgeWidth, finalSize.Height));
        _name.Arrange(new Rect(0, 0, Math.Max(0, finalSize.Width - (BadgeWidth > 0 ? Gap + BadgeWidth : 0)), finalSize.Height));
        return finalSize;
    }
}
