using System.Text.Json;
using Sic.Core.Sessions.Runtime;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>The view a pane is saved with, and the one a new pane starts in: a terminal, unless the file plainly says otherwise.</summary>
public sealed class SavedViewModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "sic-view-mode-tests-" + Guid.NewGuid().ToString("N"));
    public SavedViewModeTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private static SavedPane Pane(string agent) => new("pane", agent, "A title", @"C:\work", "");

    public static TheoryData<string, ViewMode> Words => new()
    {
        { "\"App\"", ViewMode.App }, { "\"app\"", ViewMode.App }, { "\"Terminal\"", ViewMode.Terminal }, { "\"\"", ViewMode.Terminal },
        // One a newer SicTerm saved, and what is no word at all.
        { "\"Split\"", ViewMode.Terminal }, { "\"1\"", ViewMode.Terminal }, { "1", ViewMode.Terminal }, { "null", ViewMode.Terminal }, { "true", ViewMode.Terminal },
        { "[\"App\"]", ViewMode.Terminal }, { "{ \"Mode\": [\"App\", 1] }", ViewMode.Terminal }, { "\"\\ud800\"", ViewMode.Terminal }
    };

    [Theory]
    [MemberData(nameof(Words))]
    public void WhateverTheFileHasThere_ThePaneIsRead(string saved, ViewMode expected)
    {
        var pane = JsonSerializer.Deserialize<SavedPane>($$"""{ "Id": "pane", "AgentId": "claude", "ViewMode": {{saved}}, "Title": "A title", "WorkingDirectory": "C:\\work", "HistoryDirectory": "", "Yolo": true }""")!;
        Assert.Equal(expected, pane.ViewMode);
        Assert.Equal(("pane", "A title", true), (pane.Id, pane.Title, pane.Yolo));
    }

    [Theory]
    [MemberData(nameof(Words))]
    public void WhateverTheFileHasThere_TheSettingsAreRead(string saved, ViewMode expected)
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, $$"""{ "ShowSubfolderNames": false, "DefaultPaneView": {{saved}}, "SteadyDots": true }""");
        var preferences = new JsonStateStore<AppPreferences>(path).Load(() => throw new InvalidOperationException("The file was not read."));
        Assert.Equal(expected, preferences.DefaultPaneView);
        Assert.Equal((false, true), (preferences.ShowSubfolderNames, preferences.SteadyDots));
    }

    [Fact]
    public void ATerminalIsTheDefaultAndIsNotWritten()
    {
        Assert.Equal((ViewMode.Terminal, ViewMode.Terminal), (Pane("claude").ViewMode, new AppPreferences().DefaultPaneView));
        Assert.DoesNotContain("ViewMode", JsonSerializer.Serialize(Pane("claude")));
        Assert.DoesNotContain("DefaultPaneView", JsonSerializer.Serialize(new AppPreferences()));
        // A file from before there were views.
        Assert.Equal(ViewMode.Terminal, JsonSerializer.Deserialize<SavedPane>("""{ "Id": "pane", "AgentId": "claude", "Title": "A title", "WorkingDirectory": "", "HistoryDirectory": "" }""")!.ViewMode);
    }

    [Fact]
    public void AnAppViewIsKeptAsAWordAcrossARestart()
    {
        var layouts = new JsonStateStore<WorkspaceLayout>(Path.Combine(_root, "layout.json"));
        var pane = Pane("claude") with { ViewMode = ViewMode.App };
        layouts.Save(new() { Tabs = [new("tab", "A tab", [pane, Pane("codex")])] });
        Assert.Contains("\"ViewMode\": \"App\"", File.ReadAllText(layouts.FilePath));
        var restored = Assert.Single(layouts.Load(() => new()).Tabs).Panes;
        Assert.Equal([ViewMode.App, ViewMode.Terminal], restored.Select(each => each.ViewMode));
        Assert.Equal(pane, restored[0]);

        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(new() { DefaultPaneView = ViewMode.App });
        Assert.Contains("\"DefaultPaneView\": \"App\"", File.ReadAllText(settings.FilePath));
        Assert.Equal(ViewMode.App, settings.Load(() => new()).DefaultPaneView);
    }

    [Theory]
    [InlineData("shell")]
    [InlineData("PowerShell")]
    [InlineData("")]
    public void AShellIsATerminalWhateverWasSaved(string agent)
    {
        Assert.Equal(ViewMode.Terminal, (Pane(agent) with { ViewMode = ViewMode.App }).ViewMode);
        // Asked for as an agent's, and the agent changed after.
        var changed = Pane("claude") with { ViewMode = ViewMode.App } with { AgentId = agent };
        Assert.Equal(ViewMode.Terminal, changed.ViewMode);
        Assert.DoesNotContain("ViewMode", JsonSerializer.Serialize(changed));
        Assert.Equal(ViewMode.Terminal, JsonSerializer.Deserialize<SavedPane>($$"""{ "ViewMode": "App", "Id": "pane", "AgentId": "{{agent}}", "Title": "A title", "WorkingDirectory": "", "HistoryDirectory": "" }""")!.ViewMode);
    }

    [Fact]
    public void AValueThatIsNoViewIsATerminal()
    {
        Assert.Equal(ViewMode.Terminal, (Pane("claude") with { ViewMode = (ViewMode)7 }).ViewMode);
        Assert.Equal(ViewMode.Terminal, new AppPreferences { DefaultPaneView = (ViewMode)7 }.DefaultPaneView);
    }
}
