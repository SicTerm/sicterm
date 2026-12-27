using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sic.Core.State;

namespace Sic.App.Controls;

/// <summary>What a notice over a terminal scrolls in, once it is taller than the room it is given.</summary>
internal static class NoticeScroll
{
    /// <summary>
    /// A scroller around <paramref name="content"/> that the Tab key stops at only while it scrolls (<see cref="Scrolls"/>), since a notice may have
    /// no button in use to scroll from: the arrow and Page keys then scroll it. It takes the keyboard by itself never, nor from a press.
    /// </summary>
    /// <param name="keyboardBack">Gives the keyboard to a terminal, when the notice that had it goes or fits again.</param>
    internal static ScrollViewer Around(FrameworkElement content, Action keyboardBack)
    {
        var view = new ScrollViewer
        {
            Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled, IsTabStop = false, AllowFocusOnInteraction = false, UseSystemFocusVisuals = true
        };
        AutomationProperties.SetName(view, "Notice");
        bool Focused() => view.XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), view);
        void Fit()
        {
            if (Scrolls(view)) view.IsTabStop = true;
            // Left a stop until the keyboard has gone, so that it does not fall to the next control.
            else if (Focused()) keyboardBack();
            else view.IsTabStop = false;
        }
        content.SizeChanged += (_, _) => Fit();
        view.SizeChanged += (_, _) => Fit();
        view.LostFocus += (_, _) => Fit();
        // Nothing in the notice changes size or is told when something it is in is hidden or shown, so each of those is followed while it is in the window.
        var followed = new List<(DependencyObject Part, long Token)>();
        void Unfollow()
        {
            foreach (var (part, token) in followed) part.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token);
            followed.Clear();
        }
        view.Loaded += (_, _) =>
        {
            Unfollow();
            for (DependencyObject? at = view; at is not null; at = VisualTreeHelper.GetParent(at))
                if (at is UIElement) followed.Add((at, at.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Fit())));
            Fit();
        };
        // Moved within the window, it may hear of having left after it has loaded again.
        view.Unloaded += (_, _) => { if (!view.IsLoaded) Unfollow(); };
        return view;
    }

    /// <summary>Whether the notice is in view and has a part out of it to scroll to (<see cref="NoticeLayout.Scrolls"/>).</summary>
    internal static bool Scrolls(ScrollViewer view) =>
        view.Content is FrameworkElement content && NoticeLayout.Scrolls(content.ActualHeight, view.ActualHeight) && InView(view);

    /// <summary>Whether the notice is in the window with room to be seen in, and neither it nor anything it is in is hidden.</summary>
    internal static bool InView(ScrollViewer view)
    {
        if (!view.IsLoaded || !NoticeLayout.HasRoom(view.ActualHeight)) return false;
        for (DependencyObject? at = view; at is not null; at = VisualTreeHelper.GetParent(at)) if (at is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }
}
