using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Sic.App.Controls;

/// <summary>The in-terminal search strip: query, match position, previous/next, close. Search itself runs in the renderer.</summary>
internal sealed class FindBar : Grid
{
    private readonly TextBox _query = new() { PlaceholderText = "Find in terminal", MinWidth = 220, MaxLength = 512 };
    private readonly TextBlock _count;
    // On the alternate screen a full-screen program (Claude Code, say) draws every row and scrolls by drawing them again, so the
    // terminal holds only the screen shown and find searches that alone; the note says so, where a step that scrolled nowhere
    // looked broken (December 2, 2026).
    private readonly TextBlock _screenNote;
    internal const string ScreenNoteText = "Only the screen shown is searched; the program keeps its own scrollback.";
    // A search as typed runs once the typing has paused: each one scans the whole scrollback and marks every match, so a word
    // typed as five keystrokes used to be five scans, each across to the page and back.
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _typing;
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(100);

    internal event Action<string, bool, bool>? FindRequested;
    internal event Action? Closed;
    internal string Query { get => _query.Text; set => _query.Text = value; }
    /// <summary>The match position as shown ("2 of 5"), for verification.</summary>
    internal string Count => _count.Text;

    internal FindBar(Theme theme)
    {
        _typing = DispatcherQueue.CreateTimer();
        _typing.Interval = TypingPause;
        _typing.IsRepeating = false;
        _typing.Tick += (_, _) => FindRequested?.Invoke(_query.Text, false, true);
        Visibility = Visibility.Collapsed;
        Background = theme.Layer;
        BorderBrush = theme.Stroke;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(8, 6, 8, 6);
        ColumnSpacing = 6;
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 420 });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var glyph = Theme.Icon("", 14, theme.TextSecondary);
        glyph.Margin = new Thickness(4, 0, 2, 0);
        Children.Add(glyph);
        _query.TextChanged += (_, _) => { _typing.Stop(); _typing.Start(); };
        _query.KeyDown += (_, args) =>
        {
            var shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            if (args.Key == Windows.System.VirtualKey.Enter) { FlushTyping(); FindRequested?.Invoke(_query.Text, shift, false); args.Handled = true; }
            else if (args.Key == Windows.System.VirtualKey.Escape) { Close(); args.Handled = true; }
        };
        SetColumn(_query, 1); Children.Add(_query);
        _count = theme.Tertiary("");
        _count.MinWidth = 56; _count.Margin = new Thickness(6, 0, 2, 0);
        SetColumn(_count, 2); Children.Add(_count);
        var previous = theme.IconButton("", "Previous match (Shift+Enter or Shift+F3)", 28, 12);
        previous.Click += (_, _) => { FlushTyping(); FindRequested?.Invoke(_query.Text, true, false); };
        SetColumn(previous, 3); Children.Add(previous);
        var next = theme.IconButton("", "Next match (Enter or F3)", 28, 12);
        next.Click += (_, _) => { FlushTyping(); FindRequested?.Invoke(_query.Text, false, false); };
        SetColumn(next, 4); Children.Add(next);
        var close = theme.IconButton("", "Close (Esc)", 28, 12);
        close.Click += (_, _) => Close();
        _screenNote = theme.Tertiary(ScreenNoteText);
        _screenNote.Margin = new Thickness(8, 0, 4, 0);
        _screenNote.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(_screenNote, ScreenNoteText);
        SetColumn(_screenNote, 5); Children.Add(_screenNote);
        SetColumn(close, 6); Children.Add(close);
    }

    /// <summary>Runs a search as typed that still waits for the typing to pause, so Enter and the buttons step on from its match as they did when every keystroke searched.</summary>
    private void FlushTyping()
    {
        if (!_typing.IsRunning) return;
        _typing.Stop();
        FindRequested?.Invoke(_query.Text, false, true);
    }

    internal void Open()
    {
        Visibility = Visibility.Visible;
        _query.Focus(FocusState.Programmatic);
        _query.SelectAll();
    }

    internal void Close()
    {
        if (Visibility == Visibility.Collapsed) return;
        _typing.Stop();
        Visibility = Visibility.Collapsed;
        _count.Text = "";
        Closed?.Invoke();
    }

    internal bool IsOpen => Visibility == Visibility.Visible;

    /// <summary>One of its controls has the keyboard.</summary>
    internal bool HasKeyboard => Children.OfType<Control>().Any(part => part.FocusState != FocusState.Unfocused);

    /// <summary>Whether an app view lies over the open bar and its terminal: the bar keeps its room and its search, and takes no key, no Tab and no press; a screen reader does not find it.</summary>
    internal void Cover(bool covered)
    {
        IsHitTestVisible = !covered;
        foreach (var part in Children)
        {
            if (part is Control control) control.IsEnabled = !covered;
            if (covered) AutomationProperties.SetAccessibilityView(part, AccessibilityView.Raw); else part.ClearValue(AutomationProperties.AccessibilityViewProperty);
        }
    }

    /// <summary>What the count reads once the wheel has paused the search (terminal.ts, the wheel), until the next search.</summary>
    internal const string PausedText = "Scrolled; F3 finds again";

    /// <summary>The wheel went to the program, which drew other rows where the marks were; the page cleared them.</summary>
    internal void SetPaused()
    {
        if (IsOpen) _count.Text = PausedText;
    }

    /// <summary>Shows the note while the alternate screen shows (<see cref="_screenNote"/>).</summary>
    internal void SetAlternateScreen(bool alternate) => _screenNote.Visibility = alternate ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Whether the note shows, for verification.</summary>
    internal bool ScreenNoteShown => _screenNote.Visibility == Visibility.Visible;

    /// <summary>F3 and Shift+F3: the next or previous match of the query, as Enter and Shift+Enter step, wherever the keyboard is.</summary>
    internal void Step(bool backward)
    {
        FlushTyping();
        FindRequested?.Invoke(_query.Text, backward, false);
    }

    internal void SetResults(int index, int count) =>
        _count.Text = _query.Text.Length == 0 ? "" : count == 0 ? "No matches" : index < 0 ? count + " matches" : (index + 1) + " of " + count;
}
