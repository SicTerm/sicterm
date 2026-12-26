using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sic.Core.Agents;
using Sic.Core.Hosts;
using Sic.Core.Sessions;
using Sic.Core.State;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What is kept of a host in settings, layouts and the catalog, and that a tool is known by <see cref="AgentDefinition.ToolId"/>, whatever the agent's id.</summary>
public sealed class HostStateTests : IDisposable
{
    private const string SessionId = "01234567-89ab-4def-8123-456789abcdef";
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu-24.04");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sic-host-state-" + Guid.NewGuid().ToString("N"));

    public HostStateTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private JsonStateStore<T> Store<T>(string name) where T : class => new(Path.Combine(_root, name));

    // --- files -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void LocalPanesAndAgents_AreWrittenAsBeforeThereWereHosts()
    {
        var pane = new SavedPane("p1", "claude", "Title", @"C:\Work", @"C:\Home", SessionId);
        var agent = new AgentDefinition("claude", "Claude Code", "claude", [], @"C:\Home");
        foreach (var text in new[] { JsonSerializer.Serialize(pane), JsonSerializer.Serialize(pane with { Host = HostTarget.Local }), JsonSerializer.Serialize(agent), JsonSerializer.Serialize(agent with { Host = HostTarget.Local }) })
            foreach (var added in new[] { "Host", "RunsOn", "FolderKey", "HistoryKey" }) Assert.DoesNotContain("\"" + added + "\"", text);
        // This PC said outright is the same record as this PC left unsaid.
        Assert.Equal(pane, pane with { Host = HostTarget.Local });
        Assert.Equal(HostTarget.Local, pane.RunsOn);
        Assert.Equal((@"C:\Work", @"C:\Work"), (pane.FolderKey, pane.FullFolderKey));
        Assert.Equal(@"C:\Home", agent.HistoryKey);
    }

    [Fact]
    public void FilesFromBeforeThereWereHosts_ReadAsThisPc()
    {
        File.WriteAllText(Path.Combine(_root, "state.json"), """
            {"Version":1,"SelectedTabId":"t1","Tabs":[{"Id":"t1","Title":"Tab","Panes":[
              {"Id":"p1","AgentId":"claude","Title":"Title","WorkingDirectory":"C:\\Work","HistoryDirectory":"C:\\Home","SessionId":"01234567-89ab-4def-8123-456789abcdef"}]}]}
            """);
        var pane = Store<WorkspaceLayout>("state.json").Load(() => throw new InvalidOperationException("Not read")).Tabs[0].Panes[0];
        Assert.Null(pane.Host);
        Assert.Equal(new SavedPane("p1", "claude", "Title", @"C:\Work", @"C:\Home", SessionId), pane);

        File.WriteAllText(Path.Combine(_root, "settings.json"), """
            {"Agents":[{"Id":"claude","Name":"Claude Code","Executable":"claude","Arguments":[],"HistoryDirectory":"C:\\Home"}],
             "Folders":["C:\\Work"],"FolderColor":{"C:\\Work":"teal"}}
            """);
        var settings = Store<AppPreferences>("settings.json").Load(() => throw new InvalidOperationException("Not read"));
        Assert.Null(settings.Agents.Single(agent => agent.Id == "claude").Host);
        Assert.Equal("claude", settings.Agents.Single(agent => agent.Id == "claude").ToolId);
        Assert.Equal("teal", settings.FolderColor[@"C:\Work"]);
    }

    [Fact]
    public void PanesAndAgents_OnAnotherHost_RoundTrip()
    {
        var pane = new SavedPane("p1", "claudeubuntu1", "Title", "/home/me/App", "/home/me/.claude", SessionId, Host: Ubuntu);
        var layouts = Store<WorkspaceLayout>("state.json");
        layouts.Save(new WorkspaceLayout { Tabs = [new SavedTab("t1", "Tab", [pane])] });
        Assert.Contains("\"wsl:Ubuntu-24.04\"", File.ReadAllText(layouts.FilePath));
        var read = layouts.Load(() => throw new InvalidOperationException("Not read")).Tabs[0].Panes[0];
        Assert.Equal(pane, read);
        Assert.Equal(("wsl:Ubuntu-24.04:/home/me/App", "/home/me/App"), (read.FolderKey, read.WorkingDirectory));
        Assert.Equal("wsl:Ubuntu-24.04:/home/me/App", Workspaces.FolderOf(new SavedTab("t1", "Tab", [read])));

        var agent = new AgentDefinition("claudeubuntu1", "Claude Code · Ubuntu", "claude", [], "/home/me/.claude", Tool: "claude", Host: Ubuntu);
        var settings = Store<AppPreferences>("settings.json");
        settings.Save(new AppPreferences { Agents = [agent], Folders = ["wsl:Ubuntu-24.04:/home/me/App", "wsl:Ubuntu-24.04:/home/me/app", @"C:\Work"] });
        var kept = settings.Load(() => throw new InvalidOperationException("Not read"));
        var back = kept.Agents.Single(item => item.Id == "claudeubuntu1");
        Assert.Equal((Ubuntu, "claude", "wsl:Ubuntu-24.04:/home/me/.claude"), (back.RunsOn, back.ToolId, back.HistoryKey));
        Assert.Equal(["wsl:Ubuntu-24.04:/home/me/App", "wsl:Ubuntu-24.04:/home/me/app", @"C:\Work"], PinnedFolders.Clean(kept.Folders));
    }

    [Fact]
    public void AHostThatCannotBeRead_NeverReadsAsThisPc() =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SavedPane>("""{"Id":"p","AgentId":"claude","Title":"T","WorkingDirectory":"/a","HistoryDirectory":"","Host":"docker:web"}"""));

    // --- catalog ---------------------------------------------------------------------------------------------------------------

    private static string WriteClaude(string home, string text)
    {
        var project = Path.Combine(home, "projects", "fixture-project");
        Directory.CreateDirectory(project);
        var path = Path.Combine(project, SessionId + ".jsonl");
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "user", sessionId = SessionId, cwd = project, message = new { role = "user", content = text } }) + "\n");
        return path;
    }

    [Fact]
    public void Refresh_KeepsWhatTheCatalogHoldsOfAnAgentOnAnotherHost()
    {
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var agent = new AgentDefinition("claudeubuntu1", "Claude Code · Ubuntu", "claude", [], "/home/me/.claude", Tool: "claude", Host: Ubuntu);
        var now = DateTimeOffset.UtcNow;
        var there = new Conversation(agent.Id, SessionId, "There", HostPath.KeyOf(Ubuntu, "/home/me/app"), now, now, HostPath.KeyOf(Ubuntu, "/home/me/.claude/a.jsonl"), agent.HistoryKey, "cobalt lighthouse");
        catalog.Upsert(there);
        var local = Path.Combine(_root, "local");
        WriteClaude(local, "amber beacon");

        // The unread host is named, this PC's agent is read, and nothing of the other's is dropped or marked.
        var result = new HistoryIndexer(catalog).Refresh([agent, new("claude", "Claude Code", "claude", [], local)]);
        Assert.Contains("wsl:Ubuntu-24.04", Assert.Single(result.Warnings));
        Assert.Equal(1, result.Imported);
        Assert.Equal(there, catalog.Get(there.Key));
        Assert.Null(catalog.Get(there.Key)!.RemovedAt);

        // Two agents may hold one session id: each keeps its own.
        Assert.Equal(["claude:" + SessionId, "claudeubuntu1:" + SessionId], catalog.Search("").Select(item => item.Key).Order(StringComparer.Ordinal));

        // Nor does Remove from SicTerm take it: a home that cannot be scanned says nothing of what is gone.
        Assert.Equal((Ubuntu, "/home/me/.claude"), (RemovedConversations.HomesOf([there], [agent]).Single().RunsOn, RemovedConversations.HomesOf([there], [agent]).Single().HistoryDirectory));
        Assert.False(RemovedConversations.StillGone(RemovedConversations.HomesOf([there], [agent]), catalog)(there));
        Assert.Equal(ResumeVerdict.Unavailable, ResumeSource.Check(agent, there, SessionId));
    }

    [Fact]
    public void Search_InAFolderOfAnotherHost_MindsCase()
    {
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var now = DateTimeOffset.UtcNow;
        Conversation At(string id, string folder) => new("claudeubuntu1", id, "Cobalt", folder, now, now, folder + "/a", "wsl:Ubuntu:/home", "cobalt");
        catalog.Upsert(At("01234567-89ab-4def-8123-456789abcdef", "wsl:Ubuntu:/home/me/App/src"));
        catalog.Upsert(At("11234567-89ab-4def-8123-456789abcdef", "wsl:Ubuntu:/home/me/app"));
        catalog.Upsert(At("21234567-89ab-4def-8123-456789abcdef", @"C:\Work\App"));
        Assert.StartsWith("0", Assert.Single(catalog.Search("cobalt", folderScope: "wsl:Ubuntu:/home/me/App")).SessionId);
        Assert.StartsWith("1", Assert.Single(catalog.Search("cobalt", folderScope: "wsl:Ubuntu:/home/me/app/")).SessionId);
        Assert.StartsWith("2", Assert.Single(catalog.Search("cobalt", folderScope: @"c:\work")).SessionId);
        Assert.Empty(catalog.Search("cobalt", folderScope: "wsl:Debian:/home/me/app"));
    }

    // --- the tool, not the id --------------------------------------------------------------------------------------------------

    [Fact]
    public void AGeneratedId_IsReadAsItsTool_AndKeptUnderItsId()
    {
        var agent = new AgentDefinition("claudeubuntu1", "Claude Code · Ubuntu", "claude", [], _root, Tool: "claude");
        var path = WriteClaude(_root, "cobalt lighthouse");
        var catalog = new ConversationCatalog(Path.Combine(_root, "catalog.db"));
        var result = new HistoryIndexer(catalog).Refresh([agent]);
        Assert.Equal((1, 0), (result.Imported, result.Failed));
        var found = Assert.Single(catalog.Search("cobalt"));
        Assert.Equal(("claudeubuntu1", "claudeubuntu1:" + SessionId), (found.AgentId, found.Key));
        Assert.Empty(catalog.Search("cobalt", agentId: "claude"));
        Assert.Equal(SessionId, TranscriptReader.ReadSessionId(agent, path));
        Assert.Equal(ResumeVerdict.Ready, ResumeSource.Check(agent, catalog.Get(found.Key), SessionId));
        Assert.True(TranscriptScan.Scan(agent).IsComplete);
        Assert.True(RemovedConversations.ScanOf(agent, catalog.Fingerprints()).Holds(SessionId, path));

        // Gone from its history, it is found gone, as the built-in agent's is.
        const string other = "11234567-89ab-4def-8123-456789abcdef";
        File.WriteAllText(path.Replace(SessionId, other), File.ReadAllText(path).Replace(SessionId, other));
        File.Delete(path);
        Assert.Equal(["claudeubuntu1:" + SessionId], new HistoryIndexer(catalog).Refresh([agent]).Dropped);
    }

    [Fact]
    public void Launch_UsesTheTool_AndRefusesAnotherHost()
    {
        var agent = new AgentDefinition("claudeubuntu1", "Claude Code · Ubuntu", "claude", [], _root, Tool: "claude");
        var request = AgentLaunchBuilder.Build("pwsh.exe", agent, _root, resumeId: SessionId);
        Assert.Equal("claude", request.Tool);
        var refused = Assert.Throws<InvalidOperationException>(() => AgentLaunchBuilder.Build("pwsh.exe", agent with { Host = Ubuntu }, _root, resumeId: SessionId));
        Assert.Contains("wsl:Ubuntu-24.04", refused.Message);
    }
}
