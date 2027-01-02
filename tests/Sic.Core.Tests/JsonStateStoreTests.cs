using Sic.Core.Appearance;
using Sic.Core.Shell;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

public sealed class JsonStateStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "command-central-state-tests-" + Guid.NewGuid().ToString("N"));
    public JsonStateStoreTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Save_PreservesExactResumeDescriptorsAndSplitLayoutAcrossRestart()
    {
        var path = Path.Combine(_root, "layout.json");
        var store = new JsonStateStore<WorkspaceLayout>(path);
        var empty = store.Load(() => new WorkspaceLayout());
        Assert.Empty(empty.Tabs);
        var layout = new WorkspaceLayout
        {
            SelectedTabId = "tab-1",
            Tabs = [new("tab-1", "Workspace", [
                new("pane-1", "claude", "First", _root, _root, "01234567-89ab-4def-8123-456789abcdef"),
                new("pane-2", "codex", "Unlinked new Codex", _root, _root)])]
        };
        store.Save(layout);
        var restored = new JsonStateStore<WorkspaceLayout>(path).Load(() => new WorkspaceLayout());
        Assert.Equal("tab-1", restored.SelectedTabId);
        Assert.Equal(layout.Tabs[0].Panes, Assert.Single(restored.Tabs).Panes);
        Assert.DoesNotContain("ProcessId", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void Load_ReadsSettingsThatStillHoldShowReadyIndicators_AndASaveDropsIt(string saved)
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, $$"""{ "ShowSubfolderNames": false, "ShowReadyIndicators": {{saved}}, "SteadyDots": true }""");
        var store = new JsonStateStore<AppPreferences>(path);
        var preferences = store.Load(() => throw new InvalidOperationException("The file was not read."));
        Assert.False(preferences.ShowSubfolderNames);
        Assert.True(preferences.SteadyDots);
        store.Save(preferences);
        Assert.DoesNotContain("ShowReadyIndicators", File.ReadAllText(path));
    }

    [Fact]
    public void Save_PreservesASixPaneTabsSplitTreeAndPaneNamesAndReadsOlderTabsFromTheirRatios()
    {
        var path = Path.Combine(_root, "layout.json");
        var panes = Enumerable.Range(1, 6).Select(index => new SavedPane("pane-" + index, "shell", "Pane " + index, _root, "", CustomTitle: index == 2 ? "Build watch" : null)).ToList();
        var tree = PaneLayout.SplitNode(PaneSplit.Columns, 0.4,
            PaneLayout.SplitNode(PaneSplit.Rows, 0.65, PaneLayout.Leaf("pane-1"), PaneLayout.SplitNode(PaneSplit.Columns, 0.5, PaneLayout.Leaf("pane-2"), PaneLayout.Leaf("pane-3"))),
            PaneLayout.SplitNode(PaneSplit.Rows, 0.5, PaneLayout.Leaf("pane-4"), PaneLayout.SplitNode(PaneSplit.Rows, 0.3, PaneLayout.Leaf("pane-5"), PaneLayout.Leaf("pane-6"))));
        new JsonStateStore<WorkspaceLayout>(path).Save(new WorkspaceLayout { Tabs = [new("tree", "Tree", panes, Layout: tree)] });
        var restored = Assert.Single(new JsonStateStore<WorkspaceLayout>(path).Load(() => new WorkspaceLayout()).Tabs);
        Assert.Equal(panes, restored.Panes);
        Assert.Equal(tree, restored.Layout);
        Assert.Equal("Build watch", restored.Panes[1].CustomTitle);
        Assert.Null(restored.SplitRatio);
        Assert.Null(restored.RowRatio);
        Assert.Equal(tree, PaneLayout.TreeOf(restored));
        var text = File.ReadAllText(path);
        Assert.Contains("\"Split\": \"columns\"", text);
        Assert.Contains("\"Split\": \"rows\"", text);

        // A file from before there were trees: the ratios stand in for one, and a pane without a name reads as unnamed.
        var folder = System.Text.Json.JsonSerializer.Serialize(_root);
        File.WriteAllText(path, $$"""
            { "Version": 1, "Tabs": [ { "Id": "t", "Title": "T", "SplitRatio": 0.3, "RowRatio": 0.7, "Panes": [
                { "Id": "a", "AgentId": "shell", "Title": "A", "WorkingDirectory": {{folder}}, "HistoryDirectory": "" },
                { "Id": "b", "AgentId": "shell", "Title": "B", "WorkingDirectory": {{folder}}, "HistoryDirectory": "" },
                { "Id": "c", "AgentId": "shell", "Title": "C", "WorkingDirectory": {{folder}}, "HistoryDirectory": "" } ] } ] }
            """);
        var older = Assert.Single(new JsonStateStore<WorkspaceLayout>(path).Load(() => new WorkspaceLayout()).Tabs);
        Assert.Equal(3, older.Panes.Count);
        Assert.Null(older.Layout);
        Assert.All(older.Panes, pane => Assert.Null(pane.CustomTitle));
        Assert.Equal(PaneLayout.SplitNode(PaneSplit.Columns, 0.3, PaneLayout.Leaf("a"), PaneLayout.SplitNode(PaneSplit.Rows, 0.7, PaneLayout.Leaf("b"), PaneLayout.Leaf("c"))), PaneLayout.TreeOf(older));
    }

    [Fact]
    public void Load_RejectsCorruptStateInsteadOfSilentlyDiscardingSavedSessions()
    {
        var path = Path.Combine(_root, "layout.json");
        File.WriteAllText(path, "{broken");
        Assert.Throws<StateFileException>(() => new JsonStateStore<WorkspaceLayout>(path).Load(() => new WorkspaceLayout()));
        Assert.Equal("{broken", File.ReadAllText(path));
    }

    [Fact]
    public void Load_NamesTheFileTheLineAndTheSettingOfAWrongType()
    {
        var path = Path.Combine(_root, "settings.json");
        var text = "{\n  \"Version\": 1,\n  \"CloseAndMinimize\": false\n}";
        File.WriteAllText(path, text);
        var failure = Assert.Throws<StateFileException>(() => new JsonStateStore<AppPreferences>(path).Load(() => new AppPreferences()));
        Assert.Equal((3L, 28L, "CloseAndMinimize"), (failure.Line, failure.Position, failure.Where));
        Assert.Equal("SicTerm could not read its settings file and did not start." + Environment.NewLine + Environment.NewLine
            + Path.GetFullPath(path) + Environment.NewLine
            + "Line 3 (CloseAndMinimize): The JSON value could not be converted to System.String." + Environment.NewLine + Environment.NewLine
            + "The file has not been changed.", failure.Notice);
        Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public void Load_NamesTheLineOfInvalidJson()
    {
        var path = Path.Combine(_root, "layout.json");
        File.WriteAllText(path, "{\n  \"Tabs\": [,]\n}");
        var failure = Assert.Throws<StateFileException>(() => new JsonStateStore<WorkspaceLayout>(path).Load(() => new WorkspaceLayout()));
        Assert.StartsWith("SicTerm could not read its layout file and did not start.", failure.Notice);
        Assert.Equal(2L, failure.Line);
        Assert.DoesNotContain("LineNumber", failure.Notice);
        Assert.EndsWith("The file has not been changed.", failure.Notice);
    }

    [Fact]
    public void Save_RetainsCustomTabNameAndConversationNameAcrossRestart()
    {
        var key = "claude:01234567-89ab-4def-8123-456789abcdef";
        var preferences = new AppPreferences { ConversationNames = new Dictionary<string, string> { [key] = "Blue Maple migration" } };
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(preferences);
        Assert.Equal("Blue Maple migration", new JsonStateStore<AppPreferences>(settings.FilePath)
            .Load(() => throw new Exception("Missing preferences")).ConversationNames[key]);

        var layout = new WorkspaceLayout { Tabs = [new SavedTab("tab", "Original history title",
            [new SavedPane("pane", "claude", "Original history title", _root, _root, key[7..])],
            CustomTitle: "Blue Maple migration")] };
        var tabs = new JsonStateStore<WorkspaceLayout>(Path.Combine(_root, "layout.json"));
        tabs.Save(layout);
        Assert.Equal("Blue Maple migration", Assert.Single(tabs.Load(() => throw new Exception("Missing layout")).Tabs).CustomTitle);
    }

    [Fact]
    public void Save_KeepsTheMotionChoiceAndTheFoldersOnceSuggestedAndReadsAnOlderFileWithoutThem()
    {
        var path = Path.Combine(_root, "settings.json");
        new JsonStateStore<AppPreferences>(path).Save(new AppPreferences { Motion = "off", AutoPinnedFolders = [@"C:\repos\sic", @"D:\notes"] });
        var restored = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal("off", restored.Motion);
        Assert.Equal([@"C:\repos\sic", @"D:\notes"], restored.AutoPinnedFolders);

        File.WriteAllText(path, "{\"Version\":1,\"Theme\":\"sic-dark\"}");
        var older = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal("on", older.Motion);
        Assert.Empty(older.AutoPinnedFolders);
        Assert.Null(older.PinnedFolders);
    }

    [Fact]
    public void Save_KeepsEachAgentsSwitchAndReadsAnOlderAgentWithoutOneAsOn()
    {
        var path = Path.Combine(_root, "settings.json");
        new JsonStateStore<AppPreferences>(path).Save(new AppPreferences
        {
            Agents = [new("codex", "Codex", "codex", [], @"C:\h\codex", false), new("opencode", "OpenCode", "opencode", [], @"C:\h\opencode", null)]
        });
        var restored = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal(new bool?[] { false, null }, restored.Agents.Select(agent => agent.Enabled));
        Assert.DoesNotContain("IsOn", File.ReadAllText(path));

        File.WriteAllText(path, """{"Version":1,"Agents":[{"Id":"codex","Name":"Codex","Executable":"codex","Arguments":[],"HistoryDirectory":"C:\\h\\codex"}]}""");
        var older = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.True(Assert.Single(older.Agents).IsOn);
    }

    [Fact]
    public void Save_KeepsTheSidebarSideAndTheReadyChimeAndReadsAnOlderFileWithTheRailLeftAndTheChimeOn()
    {
        var path = Path.Combine(_root, "settings.json");
        new JsonStateStore<AppPreferences>(path).Save(new AppPreferences { Sidebar = "right", ReadyChime = false });
        var restored = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal("right", restored.Sidebar);
        Assert.False(restored.ReadyChime);

        File.WriteAllText(path, "{\"Version\":1,\"Theme\":\"sic-dark\"}");
        var older = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal("left", older.Sidebar);
        Assert.True(older.ReadyChime);
    }

    [Fact]
    public void TheReadyChime_IsOnInANewInstall()
    {
        Assert.Equal((true, true, "chime"), (new AppPreferences().ReadyChime, new AppPreferences().AttentionChime, new AppPreferences().Sound));
        var store = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        store.Save(store.Load(() => new AppPreferences()));
        Assert.True(store.Load(() => throw new Exception("Missing preferences")).ReadyChime);
    }

    [Theory]
    [InlineData("{\"ReadyChime\":false}", true)]
    [InlineData("{\"readychime\":false,\"AttentionChime\":true,\"LastSeenVersion\":\"0.9.83\"}", true)]
    // The other sound turned off was somebody's choice.
    [InlineData("{\"ReadyChime\":false,\"AttentionChime\":false}", false)]
    [InlineData("{\"Version\":1}", true)]
    [InlineData("{}", true)]
    [InlineData("{\"ReadyChime\":true}", true)]
    public void TheReadyChime_IsTurnedOnOnceInAnOlderFile_AndAnOffChosenAfterThatStays(string json, bool attention)
    {
        var store = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        AppPreferences Launch() => store.Load(() => throw new Exception("Missing preferences"));
        File.WriteAllText(store.FilePath, json);
        // Read again before anything was saved, it is on all the same.
        Assert.True(Launch().ReadyChime);
        var settings = Launch();
        Assert.Equal((true, attention), (settings.ReadyChime, settings.AttentionChime));
        // Turned off right after the upgrade: that save is the first this version makes.
        settings.ReadyChime = false;
        store.Save(settings);
        for (var launch = 0; launch < 2; launch++)
        {
            settings = Launch();
            Assert.Equal((false, attention), (settings.ReadyChime, settings.AttentionChime));
            store.Save(settings);
        }
        settings.ReadyChime = true;
        store.Save(settings);
        Assert.True(Launch().ReadyChime);
    }

    /// <summary>A file as 0.9.83 wrote it, with both off: read and saved, nothing in it is another but those two, and the mark that says it was done.</summary>
    [Fact]
    public void AnOlderFile_KeepsEverythingElse_AsTheTwoAreTurnedOn()
    {
        const string mark = nameof(AppPreferences.OnDefaultsTaken);
        var store = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        store.Save(new AppPreferences { AttentionChime = false, AllowAgentTeams = false, TeamNotifications = false, Sound = "ding", AttentionSound = "glass", TeamWakeLimit = 7, SteadyDots = true });
        var older = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        Assert.True(older.Remove(mark));
        (older["ReadyChime"], older["TeamAutoWake"]) = (false, false);
        File.WriteAllText(store.FilePath, older.ToJsonString());
        store.Save(store.Load(() => throw new Exception("Missing preferences")));
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        (older["ReadyChime"], older["TeamAutoWake"], older[mark]) = (true, true, true);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(older, saved), saved.ToJsonString());
    }

    [Fact]
    public void Save_KeepsTheAttentionChimeOffAndReadsAnOlderFileWithItOn()
    {
        var path = Path.Combine(_root, "settings.json");
        Assert.True(new AppPreferences().AttentionChime);
        new JsonStateStore<AppPreferences>(path).Save(new AppPreferences { AttentionChime = false });
        Assert.False(new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences")).AttentionChime);

        File.WriteAllText(path, "{\"Version\":1,\"ReadyChime\":true}");
        Assert.True(new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences")).AttentionChime);
    }

    [Theory]
    [InlineData("off", false)]
    [InlineData("rail", true)]
    [InlineData("all", true)]
    public void Save_KeepsTheAutohideModeAndWritesTheSwitchAnEarlierVersionReads(string mode, bool on)
    {
        var path = Path.Combine(_root, "settings.json");
        new JsonStateStore<AppPreferences>(path).Save(new AppPreferences { SidebarAutoHideMode = mode });
        var text = File.ReadAllText(path);
        Assert.Contains($"\"SidebarAutoHideMode\": \"{mode}\"", text);
        Assert.Contains($"\"SidebarAutoHide\": {(on ? "true" : "false")}", text);
        var restored = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal(mode, restored.SidebarAutoHideMode);
        Assert.Equal(on, restored.SidebarAutoHide);
    }

    [Theory]
    [InlineData("{\"Version\":1,\"SidebarAutoHide\":true}", "rail")]
    [InlineData("{\"Version\":1,\"sidebarAutoHide\":true}", "rail")]
    [InlineData("{\"Version\":1,\"SidebarAutoHide\":false}", "off")]
    [InlineData("{\"Version\":1,\"Theme\":\"sic-dark\"}", "off")]
    // A mode saved beside the switch wins, whichever comes first.
    [InlineData("{\"SidebarAutoHideMode\":\"all\",\"SidebarAutoHide\":true}", "all")]
    [InlineData("{\"SidebarAutoHide\":true,\"SidebarAutoHideMode\":\"off\"}", "off")]
    // Read by the store itself, without the window's own pass over the settings.
    [InlineData("{\"SidebarAutoHideMode\":\" ALL \"}", "all")]
    [InlineData("{\"SidebarAutoHideMode\":\"sideways\",\"SidebarAutoHide\":true}", "off")]
    [InlineData("{\"SidebarAutoHideMode\":null,\"SidebarAutoHide\":true}", "off")]
    public void Load_ReadsTheAutohideSwitchOfAnEarlierFileAsItsMode(string text, string expected)
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, text);
        var store = new JsonStateStore<AppPreferences>(path);
        var loaded = store.Load(() => throw new Exception("Missing preferences"));
        Assert.Equal(expected, loaded.SidebarAutoHideMode);
        // Saved once more, it reads the same.
        store.Save(loaded);
        Assert.Equal(expected, store.Load(() => throw new Exception("Missing preferences")).SidebarAutoHideMode);
    }

    [Fact]
    public void Save_KeepsThePaneBorderWidthAndCloseAndMinimizeAndReadsA0926FileWithTheirOlderKeys()
    {
        var path = Path.Combine(_root, "settings.json");
        new JsonStateStore<AppPreferences>(path).Save(new AppPreferences { PaneBorderWidth = 6, CloseAndMinimize = "quit" });
        var text = File.ReadAllText(path);
        Assert.Contains("\"PaneBorderWidth\": 6", text);
        Assert.Contains("\"CloseAndMinimize\": \"quit\"", text);
        // The old word is cleared once read, and a null is not written.
        Assert.DoesNotContain("\"PaneBorder\"", text);
        var restored = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal(6, restored.PaneBorderWidth);
        Assert.Null(restored.PaneBorder);
        Assert.Equal("quit", restored.CloseAndMinimize);

        // As 0.9.26 and 0.9.27 wrote them: the width as a word, and the minimize switch, which is no longer read.
        File.WriteAllText(path, "{\"Version\":1,\"Theme\":\"sic-dark\",\"PaneBorder\":\"thick\",\"MinimizeToTray\":false}");
        var older = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal("thick", older.PaneBorder);
        Assert.Equal(PaneBorder.Default, older.PaneBorderWidth);
        Assert.Equal(3, PaneBorder.FromWord(older.PaneBorder));
        Assert.Equal(CloseAndMinimize.Tray, older.CloseAndMinimize);
    }

    [Fact]
    public void Save_KeepsMultiLinePasteQuestionOffAndReadsAnOlderFileWithItOn()
    {
        var path = Path.Combine(_root, "settings.json");
        Assert.True(new AppPreferences().ConfirmMultiLinePaste);
        new JsonStateStore<AppPreferences>(path).Save(new AppPreferences { ConfirmMultiLinePaste = false });
        Assert.Contains("\"ConfirmMultiLinePaste\": false", File.ReadAllText(path));
        Assert.False(new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences")).ConfirmMultiLinePaste);

        File.WriteAllText(path, "{\"Version\":1,\"Theme\":\"sic-dark\",\"CopyOnSelect\":true}");
        Assert.True(new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences")).ConfirmMultiLinePaste);
    }

    [Fact]
    public void Save_RetainsTabColorConversationColorAndRecentCustomColorsAcrossRestart()
    {
        var key = "claude:01234567-89ab-4def-8123-456789abcdef";
        var preferences = new AppPreferences { ConversationColors = new Dictionary<string, string> { [key] = "blue" }, RecentTabColors = ["12AB34"] };
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(preferences);
        var loaded = new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal("blue", loaded.ConversationColors[key]);
        Assert.Equal(["12AB34"], loaded.RecentTabColors);

        var layout = new WorkspaceLayout { Tabs = [new SavedTab("tab", "Title", [new SavedPane("pane", "claude", "Title", _root, _root, key[7..])], Color: "12AB34")] };
        var tabs = new JsonStateStore<WorkspaceLayout>(Path.Combine(_root, "layout.json"));
        tabs.Save(layout);
        Assert.Equal("12AB34", Assert.Single(tabs.Load(() => throw new Exception("Missing layout")).Tabs).Color);
    }

    [Fact]
    public void Save_RetainsTheFolderSicKeptForAConversationAndOlderSettingsHaveNone()
    {
        var key = "claude:01234567-89ab-4def-8123-456789abcdef";
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(new AppPreferences { ConversationFolders = new Dictionary<string, string> { [key] = _root } });
        Assert.Equal(_root, new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences")).ConversationFolders[key]);

        File.WriteAllText(settings.FilePath, """{ "Version": 1, "Theme": "sic-dark", "ConversationNames": {} }""");
        Assert.Empty(new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences")).ConversationFolders);
    }

    [Fact]
    public void Load_GivesSettingsWrittenBeforeTabColorsEmptyColorState()
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{ "Version": 1, "Theme": "sic-dark", "ConversationNames": {} }""");
        var loaded = new JsonStateStore<AppPreferences>(path).Load(() => throw new Exception("Missing preferences"));
        Assert.Empty(loaded.ConversationColors);
        Assert.Empty(loaded.RecentTabColors);
        Assert.Null(loaded.Window);
        Assert.Equal(PanelLayout.DefaultWidth, loaded.PanelWidth);
        // A file from before the switch existed reads as on, the default for a new install since October 16, 2026.
        Assert.True(loaded.AlwaysExitCleanly);
        Assert.Empty(loaded.TabGroups);
    }

    [Fact]
    public void Save_RetainsAlwaysExitCleanlyAcrossRestart()
    {
        // On by default; a file that records it off stays off.
        Assert.True(new AppPreferences().AlwaysExitCleanly);
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(new AppPreferences { AlwaysExitCleanly = false });
        Assert.False(new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences")).AlwaysExitCleanly);
    }

    [Fact]
    public void Save_RetainsPinnedTabsWithTheirTreesAcrossRestart()
    {
        var panes = new List<SavedPane>
        {
            new("p1", "claude", "Claude Code · repo", @"C:\work\repo", @"C:\history", "s1", CustomTitle: "Schema"),
            new("p2", "shell", "PowerShell · repo", @"C:\work\repo", "")
        };
        var tree = new PaneNode(Split: "columns", Ratio: 0.4, First: new PaneNode("p1"), Second: new PaneNode("p2"));
        var group = new SavedTab("tab-1", "Claude Code · repo", panes, "Blue Maple", Color: "blue", Layout: tree);
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(new AppPreferences { TabGroups = [group] });
        var loaded = new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences"));
        var restored = Assert.Single(loaded.TabGroups);
        Assert.True(TabGroups.Same(group, restored));
        Assert.Equal("Schema", restored.Panes[0].CustomTitle);
        Assert.Equal(0.4, restored.Layout!.Ratio);
    }

    [Fact]
    public void Save_RetainsPanelWidthAcrossRestart()
    {
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(new AppPreferences { PanelWidth = 412 });
        var loaded = new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal(412, loaded.PanelWidth);
    }

    [Theory]
    // The drawer open in an open panel, dragged or not, is the Settings panel now, whichever comes first in the file.
    [InlineData("\"PanelOpen\": true, \"ActivePanel\": \"workspaces\", \"SettingsOpen\": true, \"SettingsHeight\": 420, \"SettingsHeightDragged\": false", true, "settings")]
    [InlineData("\"SettingsHeightDragged\": true, \"SettingsHeight\": 612, \"SettingsOpen\": true, \"ActivePanel\": \"folders\", \"PanelOpen\": true", true, "settings")]
    // No word of the panel being shut: it is open by default.
    [InlineData("\"ActivePanel\": \"sessions\", \"settingsopen\": true", true, "settings")]
    // In a shut panel, or not open: the panel above it is the one that comes back.
    [InlineData("\"PanelOpen\": false, \"ActivePanel\": \"workspaces\", \"SettingsOpen\": true", false, "workspaces")]
    [InlineData("\"PanelOpen\": true, \"ActivePanel\": \"folders\", \"SettingsOpen\": false, \"SettingsHeight\": 260", true, "folders")]
    // Of no use, and no reason to refuse the file.
    [InlineData("\"ActivePanel\": \"folders\", \"SettingsOpen\": null, \"SettingsHeight\": null, \"SettingsHeightDragged\": \"yes\"", true, "folders")]
    // The panel itself, as saved before the drawer and since.
    [InlineData("\"PanelOpen\": true, \"ActivePanel\": \"settings\"", true, "settings")]
    [InlineData("\"PanelOpen\": false, \"ActivePanel\": \"settings\"", false, "settings")]
    public void Load_BringsTheSettingsDrawerBackAsAPanel(string saved, bool open, string panel)
    {
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        File.WriteAllText(settings.FilePath, "{ " + saved + ", \"Version\": 1, \"Theme\": \"sic-dark\" }");
        var loaded = settings.Load(() => throw new Exception("Missing preferences"));
        Assert.Equal((open, panel), (loaded.PanelOpen, loaded.ActivePanel));

        // Saved, the drawer's words are gone, so another panel chosen since stays the one shown.
        settings.Save(loaded);
        var text = File.ReadAllText(settings.FilePath);
        foreach (var word in new[] { "SettingsOpen", "SettingsHeight", "SettingsHeightDragged" }) Assert.DoesNotContain("\"" + word + "\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(panel, settings.Load(() => throw new Exception("Missing preferences")).ActivePanel);
        loaded.ActivePanel = "sessions";
        settings.Save(loaded);
        Assert.Equal("sessions", settings.Load(() => throw new Exception("Missing preferences")).ActivePanel);
    }

    [Fact]
    public void Save_KeepsTheSicTeamsNoticeWhileDueAndLeavesItOutOtherwise()
    {
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(new AppPreferences { SicTeamsNoticeDue = true });
        var loaded = new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences"));
        Assert.True(loaded.SicTeamsNoticeDue);
        loaded.SicTeamsNoticeDue = false;
        settings.Save(loaded);
        Assert.DoesNotContain("SicTeamsNoticeDue", File.ReadAllText(settings.FilePath));
        Assert.False(new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences")).SicTeamsNoticeDue);
    }

    [Fact]
    public void Save_RetainsWindowPlacementAcrossRestart()
    {
        var settings = new JsonStateStore<AppPreferences>(Path.Combine(_root, "settings.json"));
        settings.Save(new AppPreferences { Window = new WindowPlacement(-1800, 40, 1600, 1000, true) });
        var loaded = new JsonStateStore<AppPreferences>(settings.FilePath).Load(() => throw new Exception("Missing preferences"));
        Assert.Equal(new WindowPlacement(-1800, 40, 1600, 1000, true), loaded.Window);
    }

    /// <summary>A preview build may have run before this one, with settings that this one does not have: they are passed over, and everything else is as it was chosen.</summary>
    [Fact]
    public void Load_ReadsTheSettingsOfAPreviewBuild_WithWhatThisOneDoesNotKnow_AndKeepsEveryChoice()
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """
            {
              "WorkspaceDockPinned": true, "WorkspaceDockTeamWidth": 512, "WorkspaceDockFilesWidth": 400, "WorkspaceDockTeamSplitRatio": 0.4,
              "WorkspaceDockRecentFiles": [{ "Path": "C:\\work\\notes.md", "Pinned": true }], "FolderEnvironments": { "C:\\work": "PROD" },
              "SomethingLater": { "Deep": [1, { "er": null }] },
              "AllowAgentTeams": true, "TeamAutoWake": true, "TeamRunningLimit": 4, "TeamHourlyLimit": 12, "TeamSendLimit": 60,
              "TeamCommsOpen": false, "TeamCommsWidth": 512, "ConversationNames": { "claude:one": "Mine" }, "AlwaysExitCleanly": true,
              "Agents": [{ "Id": "claude", "Name": "Claude Code", "Executable": "claude", "Arguments": ["--verbose"], "HistoryDirectory": "C:\\home\\.claude", "Enabled": false, "LaterField": 3 }]
            }
            """);
        var store = new JsonStateStore<AppPreferences>(path);
        void Holds(AppPreferences read)
        {
            Sic.Core.Teams.TeamSettings.Normalize(read);
            Assert.Equal((true, true, false, true), (read.AllowAgentTeams, read.TeamAutoWake, read.TeamCommsOpen, read.AlwaysExitCleanly));
            Assert.Equal((4, 12, 60, 512), (read.TeamRunningLimit, read.TeamHourlyLimit, read.TeamSendLimit, read.TeamCommsWidth));
            Assert.Equal("Mine", read.ConversationNames["claude:one"]);
            var agent = Assert.Single(read.Agents, item => item.Id == "claude");
            Assert.Equal((false, "--verbose"), (agent.IsOn, Assert.Single(agent.Arguments)));
        }
        var settings = store.Load(() => throw new InvalidOperationException("The file was not read."));
        Holds(settings);
        store.Save(settings);
        Holds(store.Load(() => throw new InvalidOperationException("The file was not read.")));
    }

    [Fact]
    public void Load_ReadsTheLayoutOfAPreviewBuild_AndLosesNoSession()
    {
        var path = Path.Combine(_root, "layout.json");
        const string tabs = """
            [{ "Id": "t1", "Title": "Work", "LaterTab": [1], "Panes": [
                { "Id": "p1", "AgentId": "claude", "Title": "First", "WorkingDirectory": "C:\\work", "HistoryDirectory": "C:\\home", "SessionId": "01234567-89ab-4def-8123-456789abcdef", "SourceFolder": "C:\\repo", "LaterPane": { "x": 1 } },
                { "Id": "p2", "AgentId": "codex", "Title": "Second", "WorkingDirectory": "C:\\work", "HistoryDirectory": "C:\\home", "SessionId": "11234567-89ab-4def-8123-456789abcdef", "ViewMode": "SomethingLater",
                  "Tasks": { "Tasks": [{ "Id": "t1", "Title": "Icons", "LaterTask": ["t9"] }], "LastId": 1, "LaterList": true } }] }]
            """;
        File.WriteAllText(path, $$"""{ "Version": 1, "SelectedTabId": "t1", "LaterLayout": "x", "Tabs": {{tabs}}, "Workspaces": [{ "Id": "w1", "Home": "C:\\work", "LaterWorkspace": 1, "SelectedTabId": "t1", "Tabs": {{tabs}} }], "SelectedWorkspaceId": "w1" }""");
        var store = new JsonStateStore<WorkspaceLayout>(path);
        static void Holds(WorkspaceLayout read)
        {
            foreach (var tab in new[] { Assert.Single(read.Tabs), Assert.Single(Assert.Single(read.Workspaces!).Tabs) })
            {
                Assert.Equal(["01234567-89ab-4def-8123-456789abcdef", "11234567-89ab-4def-8123-456789abcdef"], tab.Panes.Select(pane => pane.SessionId));
                Assert.Equal(Sic.Core.Sessions.Runtime.ViewMode.Terminal, tab.Panes[1].ViewMode);
                Assert.Equal(("t1", "Icons"), (tab.Panes[1].Tasks!.Tasks[0].Id, tab.Panes[1].Tasks!.Tasks[0].Title));
            }
        }
        var layout = store.Load(() => throw new InvalidOperationException("The file was not read."));
        Holds(layout);
        store.Save(layout);
        Holds(store.Load(() => throw new InvalidOperationException("The file was not read.")));
    }
}
