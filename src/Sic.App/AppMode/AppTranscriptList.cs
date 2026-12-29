using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace Sic.App;

/// <summary>
/// The transcript of an app view: a list that makes controls only for the rows in sight and a few beside them, and uses them again for others (<see cref="AppBlockPresenter"/>).
/// It stays at the end of the conversation while the user is there. Once they have scrolled up it stays at what they read, whatever comes, opens or goes, and a button leads
/// back to the end and says how much has come meanwhile.
/// </summary>
internal sealed class AppTranscriptList
{
    /// <summary>So near the end, the list counts as at it.</summary>
    internal const double PinnedWithin = 32;
    private const string Xaml = " xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">";

    private readonly Theme _theme;
    private readonly AppTranscriptModel _model;
    private readonly Action<string> _copy;
    private readonly ListView _list;
    private readonly TextBlock _earlier;
    private readonly Button _latest;
    private readonly TextBlock _latestWords;
    private ScrollViewer? _scroll;
    private ItemsStackPanel? _panel;
    private double _offset;
    private bool _pinned = true, _settling;
    /// <summary>The user opened or folded a card, and has not scrolled since: the list does not go to the end by itself, however near that is.</summary>
    private bool _folded;
    private int _unread;

    internal AppTranscriptList(Theme theme, AppTranscriptModel model, Action<string> copy)
    {
        (_theme, _model, _copy) = (theme, model, copy);
        _earlier = theme.Tertiary("Only the latest part of this conversation is shown.");
        _earlier.TextWrapping = TextWrapping.Wrap; _earlier.HorizontalAlignment = HorizontalAlignment.Center; _earlier.Margin = new Thickness(12, 4, 12, 12);
        _earlier.Visibility = Visibility.Collapsed;
        _list = new ListView
        {
            SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = false, Background = theme.Transparent, Padding = new Thickness(8, 12, 8, 16), Header = _earlier,
            // Rows come many at a time, and nothing is to move for each.
            ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection(),
            ItemsPanel = (ItemsPanelTemplate)XamlReader.Load("<ItemsPanelTemplate" + Xaml + "<ItemsStackPanel ItemsUpdatingScrollMode=\"KeepLastItemInView\" /></ItemsPanelTemplate>"),
            ItemTemplate = (DataTemplate)XamlReader.Load("<DataTemplate" + Xaml + "<Border HorizontalAlignment=\"Stretch\" /></DataTemplate>")
        };
        AutomationProperties.SetName(_list, "Conversation");
        // A row is no button: it does not light up under the pointer.
        foreach (var state in new[] { "PointerOver", "Pressed" }) Theme.Override(_list.Resources, "ListViewItemBackground" + state, theme.Transparent);
        _list.ContainerContentChanging += OnContainer;
        _list.ItemsSource = model.Rows;
        _list.Loaded += (_, _) => Settle();
        model.Added += OnAdded;

        _latestWords = theme.BodyText("Jump to latest", 12);
        var words = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        words.Children.Add(Theme.Icon("\uE74B", 11, theme.Text));
        words.Children.Add(_latestWords);
        _latest = new Button
        {
            Content = words, Background = theme.AppCanvas, BorderBrush = theme.StrokeStrong, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 4, 14, 5), MinHeight = 28,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed
        };
        // It lies over the text, so none of its states lets that through.
        foreach (var state in new[] { "PointerOver", "Pressed" })
        {
            Theme.Override(_latest.Resources, "ButtonBackground" + state, theme.AppCanvas);
            Theme.Override(_latest.Resources, "ButtonBorderBrush" + state, theme.Accent);
        }
        AutomationProperties.SetName(_latest, "Jump to latest");
        _latest.Click += (_, _) => JumpToLatest();
        Root.Children.Add(_list);
        Root.Children.Add(_latest);
    }

    internal Grid Root { get; } = new();

    /// <summary>The list keeps to the end of the conversation.</summary>
    internal bool Pinned => _pinned;
    /// <summary>How many rows have come since the user scrolled up from the end.</summary>
    internal int Unread => _unread;
    /// <summary>How many rows have controls now, for verification.</summary>
    internal int Realized => _panel?.Children.Count ?? 0;

    internal bool EarlierLeftOut
    {
        set
        {
            var to = value ? Visibility.Visible : Visibility.Collapsed;
            if (_earlier.Visibility != to) _earlier.Visibility = to;
        }
    }

    /// <summary>Shows the end of a conversation that is another than before.</summary>
    internal void Restart()
    {
        _unread = 0;
        Pin(true);
    }

    internal void JumpToLatest()
    {
        _unread = 0;
        Pin(true);
        if (_model.Rows.Count > 0) _list.ScrollIntoView(_model.Rows[^1]);
        ToEnd();
    }

    /// <summary>Moves by so many views, up for less than nothing, as the Page keys do.</summary>
    internal void Page(double views) { if (_scroll is { } scroll) scroll.ChangeView(null, scroll.VerticalOffset + views * scroll.ViewportHeight, null); }

    internal void ToStart()
    {
        if (_model.Rows.Count == 0) return;
        Pin(false);
        _list.ScrollIntoView(_model.Rows[0], ScrollIntoViewAlignment.Leading);
    }

    private void OnContainer(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        // The first rows come unannounced, long after Loaded, to a list that was collapsed and so had no parts until now. Taken hold of once this layout is over.
        if (_scroll is null || _panel is null) Settle();
        if (args.ItemContainer.ContentTemplateRoot is not Border place) return;
        // Kept in the place's Tag, which lives as long as the element does.
        var presenter = place.Tag as AppBlockPresenter;
        if (args.InRecycleQueue) { presenter?.Release(); return; }
        if (args.Item is not AppRow row) return;
        if (presenter is null)
        {
            place.Tag = presenter = new AppBlockPresenter(_theme, _copy, OnFolding);
            place.Child = presenter.Root;
            var container = args.ItemContainer;
            (container.HorizontalContentAlignment, container.Padding, container.MinHeight, container.Margin) = (HorizontalAlignment.Stretch, new Thickness(0), 0, new Thickness(0, 0, 0, 8));
        }
        presenter.Show(row);
        AutomationProperties.SetName(args.ItemContainer, AppBlockPresenter.NameOf(row));
        args.Handled = true;
    }

    /// <summary>A card is opened or folded by the user: it stays where it is, though the end moves away from it.</summary>
    private void OnFolding(AppRow row)
    {
        Pin(false);
        _folded = true;
        Settle();
    }

    private void OnAdded(int rows)
    {
        // The rows are not laid out yet: a list that a card has kept from following is still at the end if it was before they came.
        if (_folded && FromEnd <= PinnedWithin) Pin(true);
        if (_pinned) { Settle(); return; }
        _unread += rows;
        ShowLatest();
    }

    /// <summary>Takes hold of the list's own parts, which it has once it was laid out for the first time.</summary>
    private void Attach()
    {
        if (_scroll is not null && _panel is not null) return;
        if (_scroll is null && Within(_list) is { } scroll)
        {
            _scroll = scroll;
            _offset = scroll.VerticalOffset;
            _scroll.ViewChanged += (_, args) => Moved(args.IsIntermediate);
            _scroll.SizeChanged += (_, _) => Settle();
        }
        if (_panel is null && _list.ItemsPanelRoot is ItemsStackPanel panel)
        {
            _panel = panel;
            // A row that grows, as the reply being written does, moves nothing by itself.
            _panel.SizeChanged += (_, _) => Settle();
        }
        KeepBy();
    }

    private static ScrollViewer? Within(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if ((child as ScrollViewer ?? Within(child)) is { } found) return found;
        }
        return null;
    }

    private double FromEnd => _scroll is { } scroll ? scroll.ScrollableHeight - scroll.VerticalOffset : 0;

    private void Moved(bool under)
    {
        if (_scroll is not { } scroll) return;
        var up = scroll.VerticalOffset < _offset - 1;
        _offset = scroll.VerticalOffset;
        if (FromEnd <= PinnedWithin) Pin(true);
        // Only a move up leaves the end: that there is more below says that something came.
        else if (up) Pin(false);
        else if (_pinned && !under) ToEnd();
    }

    /// <summary>Once the rows are laid out: at the end still, or again, or no longer.</summary>
    private void Settle()
    {
        if (_settling) return;
        _settling = _list.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _settling = false;
            Attach();
            if (_pinned) ToEnd();
            else if (!_folded && _scroll is not null && FromEnd <= PinnedWithin) Pin(true);
            else ShowLatest();
        });
    }

    private void ToEnd()
    {
        if (_scroll is { } scroll && FromEnd > 0.5) scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
    }

    private void Pin(bool pinned)
    {
        _folded = false;
        if (pinned) _unread = 0;
        if (_pinned != pinned)
        {
            _pinned = pinned;
            KeepBy();
        }
        ShowLatest();
    }

    /// <summary>What the list itself holds still as rows come and go: its last row while it is at the end, and the first one in sight otherwise.</summary>
    private void KeepBy()
    {
        if (_panel is { } panel) panel.ItemsUpdatingScrollMode = _pinned ? ItemsUpdatingScrollMode.KeepLastItemInView : ItemsUpdatingScrollMode.KeepItemsInView;
    }

    private void ShowLatest()
    {
        var to = _pinned || _model.Rows.Count == 0 || _unread == 0 && FromEnd <= PinnedWithin ? Visibility.Collapsed : Visibility.Visible;
        if (_latest.Visibility != to) _latest.Visibility = to;
        var words = _unread == 0 ? "Jump to latest" : "Jump to latest · " + _unread.ToString(System.Globalization.CultureInfo.CurrentCulture) + " new";
        if (_latestWords.Text == words) return;
        _latestWords.Text = words;
        AutomationProperties.SetName(_latest, words);
    }

    /// <summary>The button back to the end shows, for verification.</summary>
    internal bool LatestShown => _latest.Visibility == Visibility.Visible;
}
