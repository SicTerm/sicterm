using Sic.Core.Appearance;
using Sic.Core.State;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Sic.App;

/// <summary>
/// A folder's color and emoji, chosen as the folder is added: beside each folder of Add folders, under the question New session asks about
/// a folder that is not listed, and behind the notice that one was added from a folder tree. Neither has to be chosen, and adding waits
/// for neither.
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>The question about a folder that is not listed, while it is up; for verification.</summary>
    private (ContentDialog Dialog, FolderLook Look)? _folderOffer;

    /// <summary>The two buttons, a swatch that opens the colors and an emoji that opens Windows' emoji panel, and what they hold.</summary>
    private sealed class FolderLook
    {
        private readonly MainWindow _window;
        private readonly string _folder;
        private readonly Action _repaint;

        internal Button Color { get; }
        internal Button Emoji { get; }
        /// <summary>The unseen box behind the emoji button that Windows' emoji panel writes into. It goes where the button goes, under it.</summary>
        internal TextBox EmojiBox { get; }
        internal string? ChosenColor { get; private set; }
        /// <summary>How often Windows' emoji panel was asked for; for verification.</summary>
        internal int PanelsAsked { get; private set; }
        internal string? ChosenEmoji => FolderMarks.Last(EmojiBox.Text);

        /// <param name="trouble">Says what went wrong, where these controls are.</param>
        internal FolderLook(MainWindow window, string folder, Action<string> trouble)
        {
            _window = window; _folder = folder;
            var theme = window._theme;
            // The emoji sits on a button, as a folder's own Emoji… does: the button opens Windows' emoji panel over an unseen box
            // behind it and shows the emoji chosen; with one chosen, it offers Change emoji… and Remove emoji.
            var emoji = new TextBox
            {
                Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0), Opacity = 0,
                IsHitTestVisible = false, IsTabStop = false, MaxLength = FolderMarks.MaxLength, VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(emoji, "Emoji box for " + Paths.Leaf(folder));
            var swatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), BorderBrush = theme.StrokeStrong };
            var color = new Button { Content = swatch, Width = 32, Height = 32, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            void PaintSwatch()
            {
                var hex = window.ResolveColor(ChosenColor, theme.StripDark);
                swatch.Background = hex is null ? theme.Transparent : new SolidColorBrush(Theme.Parse(hex));
                ToolTipService.SetToolTip(color, hex is null ? "Color: none" : "Color");
                AutomationProperties.SetName(color, "Color for " + Paths.Leaf(folder) + (hex is null ? ", none" : ""));
            }
            PaintSwatch();
            color.Click += (_, _) =>
            {
                var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };
                void Take(string? value) { flyout.Hide(); ChosenColor = value; PaintSwatch(); }
                var stack = new StackPanel { Spacing = 8, Width = 4 * 32 + 3 * 8 };
                stack.Children.Add(theme.Eyebrow("Color for " + Paths.Leaf(folder)));
                stack.Children.Add(window.SwatchGrid(TabColors.Presets.Select(preset => (preset.Name, window.ResolveColor(preset.Id, theme.StripDark)!, (string?)preset.Id)), ChosenColor, Take));
                window.AddThemeSwatches(stack, ChosenColor, Take);
                stack.Children.Add(theme.Divider());
                var none = FlyoutAction(((char)0xE711).ToString(), "No color");
                none.IsEnabled = ChosenColor is not null;
                none.Click += (_, _) => Take(null);
                stack.Children.Add(none);
                flyout.Content = stack;
                flyout.ShowAt(color);
            };
            var pick = new Button { Width = 32, Height = 32, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            void PaintEmoji()
            {
                var mark = FolderMarks.Last(emoji.Text);
                pick.Content = mark is null
                    ? new FontIcon { Glyph = ((char)0xE76E).ToString(), FontFamily = Theme.Icons, FontSize = 14, Foreground = theme.TextTertiary }
                    : new TextBlock { Text = mark, FontFamily = EmojiFont, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }.Sized(16);
                ToolTipService.SetToolTip(pick, mark is null ? "Emoji: none" : "Emoji");
                AutomationProperties.SetName(pick, "Emoji for " + Paths.Leaf(folder) + (mark is null ? ", none" : ", " + mark));
            }
            async Task OpenPanelAsync()
            {
                // A control that is no tab stop takes no focus; the box is one until it loses the focus again.
                emoji.IsTabStop = true;
                emoji.Focus(FocusState.Programmatic);
                // The panel attaches to the control focused when the chord arrives; a moment lets the focus settle.
                await Task.Delay(80);
                // The chord goes to whatever has the keyboard: not sent when the box lost it meanwhile, or the window is closing.
                if (window._closing || emoji.XamlRoot is not { } shown || !ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(shown), emoji)) return;
                PanelsAsked++;
                if (window._options.SmokeTest) return;
                if (!EmojiPanel.Open()) trouble("The emoji panel did not open. Win + . opens it.");
            }
            // One emoji kept, the last one chosen. TextChanging, not TextChanged: the box is never drawn (see BuildFolderEmojiBox).
            var keeping = false;
            emoji.TextChanging += (_, _) =>
            {
                if (keeping) return;
                window.DispatcherQueue.TryEnqueue(() =>
                {
                    var mark = FolderMarks.Last(emoji.Text);
                    if ((mark ?? "") != emoji.Text)
                    {
                        keeping = true;
                        try { emoji.Text = mark ?? ""; } finally { keeping = false; }
                    }
                    PaintEmoji();
                });
            };
            // Escape or Enter ends the choosing, back on the button, and not on the popup's own buttons.
            emoji.KeyDown += (_, args) =>
            {
                if (args.Key is not (Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.Enter)) return;
                args.Handled = true;
                pick.Focus(FocusState.Keyboard);
            };
            emoji.LostFocus += (_, _) => emoji.IsTabStop = false;
            pick.Click += async (_, _) =>
            {
                if (FolderMarks.Last(emoji.Text) is null) { await OpenPanelAsync(); return; }
                var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
                var change = new MenuFlyoutItem { Text = "Change emoji…", Icon = new FontIcon { Glyph = ((char)0xE76E).ToString(), FontFamily = Theme.Icons } };
                change.Click += async (_, _) => await OpenPanelAsync();
                var remove = new MenuFlyoutItem { Text = "Remove emoji", Icon = new FontIcon { Glyph = ((char)0xE711).ToString(), FontFamily = Theme.Icons } };
                remove.Click += (_, _) => { emoji.Text = ""; PaintEmoji(); };
                menu.Items.Add(change);
                menu.Items.Add(remove);
                menu.ShowAt(pick);
            };
            PaintEmoji();
            Color = color; Emoji = pick; EmojiBox = emoji;
            _repaint = () => { PaintSwatch(); PaintEmoji(); };
        }

        /// <summary>Takes a color and an emoji, as the two buttons do.</summary>
        internal void Choose(string? color, string? emoji) { ChosenColor = color; EmojiBox.Text = emoji ?? ""; _repaint(); }

        /// <summary>The two buttons in a row of their own, saying that they need not be used.</summary>
        internal StackPanel Row()
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var emoji = new Grid();
            emoji.Children.Add(EmojiBox); emoji.Children.Add(Emoji);
            row.Children.Add(Color); row.Children.Add(emoji);
            row.Children.Add(_window._theme.Caption("Color and emoji for " + Paths.Leaf(_folder) + ", optional"));
            return row;
        }

        /// <summary>Gives a listed folder what was chosen; what was not chosen stays as the folder has it.</summary>
        internal void GiveTo(string folder)
        {
            if (ChosenColor is not null) _window.SetFolderColor(folder, ChosenColor);
            if (ChosenEmoji is { Length: > 0 } emoji) _window.SetFolderEmoji(folder, emoji);
        }
    }

    /// <summary>
    /// Adds a folder at once, from a folder tree's menu, and says so in a brief notice that offers its color and emoji: the folder is
    /// listed whether or not the notice is heeded.
    /// </summary>
    internal void AddFolderAtOnce(string folder)
    {
        AddFolder(folder);
        var choose = Theme.TextButton("Color and emoji…");
        choose.Click += async (_, _) =>
        {
            try { await AskFolderLookAsync(folder); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
        };
        ShowNotice(InfoBarSeverity.Informational, "Added to Folders", Paths.Leaf(folder), choose, brief: true);
    }

    private async Task AskFolderLookAsync(string folder)
    {
        if (_dialogsOpen > 0 || _closing || !IsFolder(folder)) return;
        var (look, content) = LookFor(folder, null);
        var dialog = Dialog("Color and emoji", content, "Save");
        _folderOffer = (dialog, look);
        try { if (await dialog.ShowAsync() == ContentDialogResult.Primary && IsFolder(folder)) look.GiveTo(folder); }
        finally { _folderOffer = null; }
    }

    /// <summary>The controls for a dialog, under <paramref name="text"/> when it has any, with a line for what goes wrong.</summary>
    private (FolderLook Look, StackPanel Content) LookFor(string folder, TextBlock? text)
    {
        var content = new StackPanel { Spacing = 12 };
        var trouble = _theme.Caption("");
        trouble.TextWrapping = TextWrapping.Wrap; trouble.TextTrimming = TextTrimming.None; trouble.Visibility = Visibility.Collapsed;
        var look = new FolderLook(this, folder, words => { trouble.Text = words; trouble.Visibility = Visibility.Visible; });
        if (text is not null) content.Children.Add(text);
        content.Children.Add(look.Row());
        content.Children.Add(trouble);
        return (look, content);
    }
}
