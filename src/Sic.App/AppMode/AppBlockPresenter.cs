using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sic.App.Controls;
using Sic.Core.Markdown;
using Sic.Core.Sessions.Live;

namespace Sic.App;

/// <summary>
/// Draws one row of an app view's transcript (<see cref="AppRow"/>) in a place of the list, and another once the place is given to that one. What someone wrote is drawn as
/// Markdown (<see cref="MarkdownView"/>) when it is whole, read off the window's thread, and as plain text until then. What the agent thought and what its tools were
/// given and gave are cards, folded at first, with nothing in them until they are opened.
/// </summary>
internal sealed class AppBlockPresenter(Theme theme, Action<string> copy, Action<AppRow> folding)
{
    /// <summary>The most characters of a tool's words that are drawn, and of a text that is still being written; Copy has all of it.</summary>
    private const int MostPlain = 20_000;

    private AppRow? _row;
    /// <summary>Draws what has changed of the row, without making its parts anew.</summary>
    private Action? _refresh;

    internal Grid Root { get; } = new() { MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Stretch };

    internal void Show(AppRow row)
    {
        if (ReferenceEquals(_row, row)) return;
        Release();
        _row = row;
        row.Changed += Refresh;
        switch (row.Kind)
        {
            case BlockKind.UserText or BlockKind.AssistantText: Prose(row); break;
            case BlockKind.Thinking or BlockKind.ToolCall or BlockKind.ToolResult: Card(row); break;
            default: Line(row); break;
        }
    }

    /// <summary>Lets go of the row and of all that was drawn of it.</summary>
    internal void Release()
    {
        if (_row is { } row) row.Changed -= Refresh;
        (_row, _refresh) = (null, null);
        Root.Children.Clear();
    }

    private void Refresh() => _refresh?.Invoke();

    /// <summary>What a screen reader says of a row in the list.</summary>
    internal static string NameOf(AppRow row) => row.Kind switch
    {
        BlockKind.UserText => "You: " + Brief(row.Text, 200),
        BlockKind.AssistantText => "Agent: " + Brief(row.Text, 200),
        BlockKind.Thinking => "Thinking",
        BlockKind.ToolCall => "Tool call: " + ToolOf(row) + ", " + StateOf(row),
        BlockKind.ToolResult => "Tool result",
        _ => Brief(AppTranscriptModel.Activity(row.Text), 200)
    };

    // ---- what someone wrote ----

    private void Prose(AppRow row)
    {
        var mine = row.Kind == BlockKind.UserText;
        var stack = new StackPanel { Spacing = 6 };
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var who = theme.Tertiary(mine ? "You" : "Agent");
        if (row.At is { } at) ToolTipService.SetToolTip(who, at.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture));
        head.Children.Add(who);
        var body = new ContentControl { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        var note = theme.Tertiary("");
        note.TextWrapping = TextWrapping.Wrap;
        note.Visibility = Visibility.Collapsed;
        Button? copyButton = null;
        if (!mine)
        {
            copyButton = theme.IconButton("\uE8C8", "Copy reply", 24, 12);
            AutomationProperties.SetName(copyButton, "Copy reply");
            copyButton.Click += (_, _) => copy(row.Text);
            Grid.SetColumn(copyButton, 1);
            head.Children.Add(copyButton);
        }
        stack.Children.Add(head); stack.Children.Add(body); stack.Children.Add(note);
        Root.Children.Add(mine
            ? new Border { Background = theme.Layer, BorderBrush = theme.Stroke, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 10), Child = stack }
            : new Border { Padding = new Thickness(12, 4, 12, 6), Child = stack });

        TextBlock? plain = null;
        long drawn = -1;
        void Note(bool whole, bool cut)
        {
            var words = row.Truncated ? "The beginning of this message is not kept here." : cut || !whole ? "This message is too long to show whole." + (mine ? "" : " Copy has all of it.") : "";
            note.Text = words;
            note.Visibility = words.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (copyButton is null) return;
            var tip = row.Truncated ? "Copy what is kept of this reply" : "Copy reply";
            if (ToolTipService.GetToolTip(copyButton) as string == tip) return;
            ToolTipService.SetToolTip(copyButton, tip);
            AutomationProperties.SetName(copyButton, tip);
        }
        void Draw()
        {
            if (drawn == row.Version) return;
            if (row.Finished && row.Document is { } document)
            {
                var view = new MarkdownView(document, theme);
                (body.Content, plain, drawn) = (view.Root, null, row.Version);
                Note(view.Whole, cut: false);
                return;
            }
            if (plain is null) body.Content = plain = Plain(mono: false);
            var (text, cut) = Newest(row.Text);
            plain.Text = text;
            Note(whole: true, cut);
            drawn = row.Version;
            if (row.Finished) ReadMarkdown(row, () => { drawn = -1; Draw(); });
        }
        _refresh = Draw;
        Draw();
    }

    /// <summary>Reads the row's Markdown off the window's thread; <paramref name="then"/> runs on it once that is there, if the row still is drawn here and says the same.</summary>
    private async void ReadMarkdown(AppRow row, Action then)
    {
        var (text, version) = (row.Text, row.Version);
        try
        {
            var document = await Task.Run(() => SafeMarkdown.Parse(text));
            if (!ReferenceEquals(_row, row) || row.Version != version) return;
            row.Document = document;
            then();
        }
        // The plain text stands.
        catch (Exception exception) when (exception is not OutOfMemoryException) { Diagnostics.Log("app view: a message could not be drawn: " + exception.Message); }
    }

    // ---- cards ----

    private void Card(AppRow row)
    {
        var (glyph, title) = row.Kind switch { BlockKind.Thinking => ("\uEA80", "Thinking"), BlockKind.ToolCall => ("\uE90F", ""), _ => ("\uE8A5", "Tool result") };
        var head = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) head.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        head.Children.Add(Theme.Icon(glyph, 12, theme.TextSecondary));
        var name = theme.BodyText(title, 12, 600);
        Grid.SetColumn(name, 1); head.Children.Add(name);
        var about = theme.MonoText("");
        Grid.SetColumn(about, 2); head.Children.Add(about);
        var state = theme.Tertiary("");
        Grid.SetColumn(state, 3); head.Children.Add(state);
        var card = new Expander
        {
            Header = head, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 32, Margin = new Thickness(12, 0, 12, 0)
        };
        foreach (var (key, value) in new (string, object)[]
        {
            ("ExpanderHeaderBackground", theme.Layer), ("ExpanderContentBackground", theme.Transparent), ("ExpanderHeaderBorderBrush", theme.Stroke), ("ExpanderContentBorderBrush", theme.Stroke),
            ("ExpanderHeaderForeground", theme.Text), ("ExpanderChevronForeground", theme.TextSecondary), ("ExpanderChevronPointerOverForeground", theme.Text),
            ("ExpanderMinHeight", 32d), ("ExpanderHeaderPadding", new Thickness(10, 0, 0, 0)), ("ExpanderContentPadding", new Thickness(10, 8, 10, 10)), ("ExpanderChevronButtonSize", 24d)
        }) Theme.Override(card.Resources, key, value);

        (long, long) drawn = (-1, -1);
        void Fill()
        {
            var version = (row.Version, row.Result?.Version ?? -1);
            if (card.Content is not null && drawn == version) return;
            drawn = version;
            card.Content = Inside(row);
        }
        void Head()
        {
            if (row.Kind == BlockKind.ToolCall)
            {
                name.Text = ToolOf(row);
                about.Text = AboutOf(row.Text);
            }
            state.Text = StateOf(row);
            state.Foreground = Failed(row) ? theme.DangerInk : theme.TextTertiary;
            AutomationProperties.SetName(card, NameOf(row));
        }
        Head();
        if (row.Expanded) { Fill(); card.IsExpanded = true; }
        card.Expanding += (_, _) =>
        {
            if (!ReferenceEquals(_row, row) || row.Expanded) return;
            row.Expanded = true;
            folding(row);
            Fill();
        };
        card.Collapsed += (_, _) =>
        {
            if (!ReferenceEquals(_row, row) || !row.Expanded) return;
            row.Expanded = false;
            folding(row);
            card.Content = null;
        };
        _refresh = () => { Head(); if (row.Expanded) Fill(); };
        Root.Children.Add(card);
    }

    private StackPanel Inside(AppRow row)
    {
        var stack = new StackPanel { Spacing = 8 };
        void Part(string? heading, AppRow part, bool mono, string copyWords)
        {
            if (heading is not null) stack.Children.Add(theme.Caption(heading));
            var (text, cut) = Oldest(part.Text);
            if (text.Length == 0) { stack.Children.Add(theme.Tertiary("Nothing")); return; }
            var words = Plain(mono);
            words.Text = text;
            stack.Children.Add(words);
            if (cut || part.Truncated)
            {
                var note = theme.Tertiary(part.Truncated ? "The beginning of this is not kept here." : "Only the beginning is shown. Copy has all of it.");
                note.TextWrapping = TextWrapping.Wrap;
                stack.Children.Add(note);
            }
            var button = Theme.TextButton(copyWords).Sized(12);
            button.MinHeight = 24; button.Padding = new Thickness(8, 1, 8, 2);
            button.Click += (_, _) => copy(part.Text);
            stack.Children.Add(button);
        }
        if (row.Kind == BlockKind.ToolCall)
        {
            Part("Given", row, mono: true, "Copy what it was given");
            if (row.Result is { } result) Part(Failed(row) ? "Error" : "Result", result, mono: true, Failed(row) ? "Copy error" : "Copy result");
        }
        else Part(null, row, mono: row.Kind == BlockKind.ToolResult, row.Kind == BlockKind.Thinking ? "Copy thinking" : "Copy result");
        return stack;
    }

    // ---- the rest ----

    /// <summary>What a command, a task or the agent's program put in: a line or a few.</summary>
    private void Line(AppRow row)
    {
        var line = row.IsError == true ? theme.Caption("") : theme.Tertiary("");
        line.TextWrapping = TextWrapping.Wrap; line.MaxLines = 6; line.IsTextSelectionEnabled = true; line.Margin = new Thickness(12, 0, 12, 0);
        if (row.IsError == true) line.Foreground = theme.DangerInk;
        void Draw() => line.Text = Brief(AppTranscriptModel.Activity(row.Text), 2000);
        _refresh = Draw;
        Draw();
        Root.Children.Add(line);
    }

    private TextBlock Plain(bool mono) =>
        new TextBlock { FontFamily = mono ? Theme.Mono : Theme.Body, Foreground = theme.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }.Sized(mono ? 12 : 14);

    /// <summary>The end of a text too long to draw, as of one that is being written.</summary>
    private static (string Text, bool Cut) Newest(string text)
    {
        if (text.Length <= MostPlain) return (text, false);
        var from = text.Length - MostPlain;
        return (text[(char.IsLowSurrogate(text[from]) ? from + 1 : from)..], true);
    }

    private static (string Text, bool Cut) Oldest(string text) =>
        text.Length <= MostPlain ? (text, false) : (text[..(char.IsHighSurrogate(text[MostPlain - 1]) ? MostPlain - 1 : MostPlain)], true);

    private static string ToolOf(AppRow row) => row.ToolName is { Length: > 0 } tool ? tool : "Tool";

    private static bool Failed(AppRow row) => (row.IsError ?? row.Result?.IsError) == true;

    private static string StateOf(AppRow row) => row.Kind == BlockKind.Thinking ? "" : Failed(row) ? "Failed" : row.Kind == BlockKind.ToolResult || row.Result is not null || row.IsError == false ? "Done" : row.Finished ? "No result" : "Running…";

    /// <summary>The one value of what a tool was given that says most of it: its command, its file, its pattern; else the beginning of it all.</summary>
    internal static string AboutOf(string given)
    {
        if (given.Length is > 1 and <= 64 * 1024 && given[0] == '{')
        {
            try
            {
                using var json = JsonDocument.Parse(given);
                foreach (var name in new[] { "command", "file_path", "path", "pattern", "query", "url", "description", "prompt" })
                    if (json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } said) return Brief(said, 160);
            }
            // Cut, or of another form: its beginning is shown as it is.
            catch (JsonException) { }
        }
        return Brief(given, 160);
    }

    /// <summary>The beginning of a text on one line.</summary>
    private static string Brief(string text, int most)
    {
        var start = text.Length > most * 4 ? text[..(most * 4)] : text;
        var line = string.Join(' ', start.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= most) return start.Length < text.Length ? line + "…" : line;
        return line[..(char.IsHighSurrogate(line[most - 1]) ? most - 1 : most)] + "…";
    }
}
