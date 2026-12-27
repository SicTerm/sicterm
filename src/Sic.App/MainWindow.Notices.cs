using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Sic.App.Controls;
using Sic.Core.State;

namespace Sic.App;

/// <summary>
/// Where the window's notice lies: over the terminals, at the foot of those along the shown tab's lower edge. It had a row of its
/// own under them until December 27, 2026: each notice that came or went resized every terminal shown, and a resize drops a
/// terminal's selection.
/// </summary>
internal sealed partial class MainWindow
{
    private ScrollViewer _noticeScroll = null!;

    private void BuildNoticeHost()
    {
        // An informational notice's fill is all but clear, so the window's own color is laid under it. A notice too tall for the room scrolls.
        _noticeCard.Background = _theme.Base;
        _noticeCard.Child = _noticeScroll = NoticeScroll.Around(_notice, () => _activePane?.FocusInput());
        _noticeCard.RenderTransform = _noticeSlide;
        _notice.Closed += (_, _) => RestNotice();
        _noticeHost.Children.Add(_noticeCard);
        _noticeHost.SizeChanged += (_, changed) => (_noticeHost.Clip ??= new RectangleGeometry()).Rect = new Windows.Foundation.Rect(0, 0, changed.NewSize.Width, changed.NewSize.Height);
        // Another tab, a split, a find bar, Team Comms or a new window size moves the terminals under an open notice.
        _tabs.LayoutUpdated += (_, _) => PlaceNotice();
    }

    /// <summary>Lays an open notice over the terminals where they are now (<see cref="NoticeLayout"/>). Moves nothing but the notice.</summary>
    private void PlaceNotice()
    {
        if (!_notice.IsOpen || _closing || _work.ActualWidth <= 0 || _work.ActualHeight <= _workFoot.Height) return;
        var strip = _stripBackdrop.ActualHeight > 0 ? _stripBackdrop.ActualHeight : TabsBottom ? BottomStripHeight : StripHeight;
        var place = NoticeLayout.OverWindow(_work.ActualWidth, _work.ActualHeight - _workFoot.Height, ShownPaneAreas(), TabsBottom ? 0 : strip, TabsBottom ? strip : 0);
        // Set only when it differs, since this runs after each layout, the one it causes included.
        var margin = _noticeHost.Margin;
        if (Differs(margin.Left, place.Left) || Differs(margin.Right, place.Right) || Differs(margin.Bottom, place.Bottom)) _noticeHost.Margin = new Thickness(place.Left, 0, place.Right, place.Bottom);
        if (Differs(_noticeHost.MaxHeight, place.MostHeight)) _noticeHost.MaxHeight = place.MostHeight;

        static bool Differs(double now, double wanted) => !(Math.Abs(now - wanted) < 0.5);
    }

    /// <summary>
    /// Each pane of the shown tab and its terminal, where they are laid out in the work area: a pane being zoomed is drawn elsewhere
    /// until it gets there. A zoomed pane's card lies over the others, so it alone counts.
    /// </summary>
    private List<(NoticeArea Pane, NoticeArea Terminal)> ShownPaneAreas()
    {
        if (SelectedHost is not { Content.IsLoaded: true } host) return [];
        var origin = host.Content.TransformToVisual(_work).TransformPoint(default);
        var zoomed = host.Panes.FirstOrDefault(pane => pane.IsZoomed);
        return [.. host.Panes.Where(pane => pane.IsLoaded && (zoomed is null || pane == zoomed)).Select(pane =>
        {
            var slot = LayoutInformation.GetLayoutSlot(pane);
            var (left, top) = (origin.X + slot.X, origin.Y + slot.Y);
            var body = pane.TerminalArea;
            var at = body.TransformToVisual(pane).TransformPoint(default);
            return (new NoticeArea(left, top, left + slot.Width, top + slot.Height),
                new NoticeArea(left + at.X, top + at.Y, left + at.X + body.ActualWidth, top + at.Y + body.ActualHeight));
        })];
    }
}
