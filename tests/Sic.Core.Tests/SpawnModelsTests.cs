using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.Consult;
using Sic.Core.Hosts;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class SpawnModelsTests
{
    private static readonly HostTarget Ubuntu = HostTarget.Wsl("Ubuntu");

    private static AgentDefinition Agent(string tool, string? id = null, HostTarget? host = null, bool? on = true) =>
        new(id ?? tool, tool, tool, [], Path.Combine(Path.GetTempPath(), "sicterm-no-home", id ?? tool), on, Tool: tool, Host: host);

    private static TeamProfile Profile(string agent, bool allowed = true, params string[] arguments) => new("own-" + agent + arguments.Length + allowed, "Own", agent, arguments, "Auto", allowed);

    private static string? Json(string tool, params ConsultModel[] models) => SpawnModels.Json([(Agent(tool), models)])?.ToJsonString();

    private static IEnumerable<string> Asked(IReadOnlyList<TeamProfile> profiles, params AgentDefinition[] agents) => SpawnModels.Agents(HostTarget.Local, profiles, agents).Select(agent => agent.Id);

    [Fact]
    public void AModel_IsItsId_AndItsNameWhereThatSaysMore() =>
        Assert.Equal("""{"codex":[{"id":"gpt-6.2-sol","name":"GPT-6.2 Sol"},{"id":"plain"},{"id":"same"},{"id":"blank"}]}""",
            Json("codex", new("gpt-6.2-sol", "GPT-6.2 Sol"), new("plain"), new("same", "Same"), new("blank", " ")));

    [Fact]
    public void WhatSpawnWouldRefuse_IsLeftOut()
    {
        Assert.Equal("""{"claude":[{"id":"good"}]}""", Json("claude", ConsultModel.AgentDefault, new(""), new(" "), new("--yolo"), new("two words"), new(@"C:\Users\me"), new("a/../b"), new("good")));
        // OpenCode takes provider/model alone; a slash is no matter to the others.
        Assert.Equal("""{"opencode":[{"id":"openai/gpt-6.2-sol"}]}""", Json("opencode", new("gpt-6.2-sol"), new("openai/gpt-6.2-sol"), new("openai/gpt-6.2-sol#high")));
        Assert.Equal("""{"codex":[{"id":"openai/gpt-6.2-sol"}]}""", Json("codex", new ConsultModel("openai/gpt-6.2-sol")));
    }

    [Fact]
    public void EachId_IsListedOnce_AndNoMoreThanTheMost()
    {
        var many = Enumerable.Range(0, SpawnModels.MostPerAgent + 5).Select(i => new ConsultModel("m" + i)).ToArray();
        // What cannot be named takes no place from what can, nor does one that is there twice.
        var listed = SpawnModels.Json([(Agent("grok"), [ConsultModel.AgentDefault, new("bad id"), many[0], .. many])])!["grok"]!.AsArray();
        Assert.Equal(many.Take(SpawnModels.MostPerAgent).Select(model => model.Id), listed.Select(item => item!["id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task TwoHomesOfOneTool_HaveAnEntryEach_ByTheIdTheirProfilesName()
    {
        AgentDefinition own = Agent("codex"), work = Agent("codex", "codex-work");
        var models = new ConsultModels((agent, _) => [new("both"), .. Enumerable.Range(0, SpawnModels.MostPerAgent).Select(i => new ConsultModel(agent.Id + "-" + i))]);
        TeamProfile[] profiles = [Profile("codex"), Profile("codex-work")];
        var read = (await SpawnModels.ReadAsync(SpawnModels.Agents(HostTarget.Local, profiles, [own, work]), models))!;
        Assert.Equal(profiles.Select(profile => profile.Agent), read.Select(entry => entry.Key));
        // Neither takes a place of the other's, or is given a model of it.
        foreach (var (id, listed) in read)
            Assert.Equal(["both", .. Enumerable.Range(0, SpawnModels.MostPerAgent - 1).Select(i => id + "-" + i)], listed!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        // OpenCode's rule goes by the tool, whatever the agent's id.
        Assert.Equal("""{"mine":[{"id":"openai/x"}]}""", SpawnModels.Json([(Agent("opencode", "mine"), [new("x"), new("openai/x")])])!.ToJsonString());
    }

    [Fact]
    public void AgentsWithoutAModel_AreLeftOut_AndSoIsTheWholeOfNone()
    {
        Assert.Null(SpawnModels.Json([]));
        Assert.Null(Json("codex", ConsultModel.AgentDefault));
        Assert.Equal("""{"grok":[{"id":"grok-4.7"}]}""", SpawnModels.Json([(Agent("codex"), []), (Agent("grok"), [new("grok-4.7")])])!.ToJsonString());
    }

    [Fact]
    public void OnlyAgentsHereThatALeadMayStart_AreAsked()
    {
        AgentDefinition codex = Agent("codex"), far = Agent("codex", "codex-far", Ubuntu);
        Assert.Equal(["codex"], Asked([Profile("codex"), Profile("codex-far")], codex, far));
        Assert.Empty(Asked([Profile("codex", allowed: false)], codex));
        Assert.Empty(Asked([], codex));
        // Off, or not found yet.
        Assert.Empty(Asked([Profile("codex")], Agent("codex", on: false)));
        Assert.Empty(Asked([Profile("codex")], Agent("codex", on: null)));
        Assert.Equal(["agy", "claude", "codex", "grok", "opencode"], Asked(TeamProfiles.Defaults(), [.. new[] { "agy", "claude", "codex", "grok", "opencode" }.Select(tool => Agent(tool))]));
        // A lead in a distribution starts nothing on Windows.
        Assert.Empty(SpawnModels.Agents(Ubuntu, [Profile("codex"), Profile("codex-far")], [codex, far]));
    }

    [Fact]
    public void AnAgentWhoseEveryProfilePinsAModel_IsNotAsked()
    {
        var agy = Agent("agy");
        var pinned = Profile("agy", true, "--model", "claude-opus-5-5-high");
        Assert.Empty(Asked([pinned], agy));
        Assert.Empty(Asked([pinned, Profile("agy", allowed: false)], agy));
        Assert.Equal(["agy"], Asked([pinned, Profile("agy")], agy));
    }

    [Fact]
    public async Task Read_ListsWhatIsFound_AndLooksAtNoAgentOfADistribution()
    {
        var looked = new System.Collections.Concurrent.ConcurrentBag<string>();
        var models = new ConsultModels((agent, _) => { looked.Add(agent.Id); return [new("found-" + agent.ToolId, "Found")]; });
        var read = await SpawnModels.ReadAsync([Agent("codex"), Agent("claude"), Agent("grok", "far", Ubuntu)], models);
        Assert.Equal("""{"codex":[{"id":"found-codex","name":"Found"}],"claude":[{"id":"opus"},{"id":"sonnet"},{"id":"haiku"},{"id":"found-claude","name":"Found"}]}""", read!.ToJsonString());
        Assert.Equal(["claude", "codex"], looked.Order());
        Assert.Null(await SpawnModels.ReadAsync([], models));
        Assert.Null(await SpawnModels.ReadAsync([Agent("codex")], new ConsultModels((_, _) => throw new IOException("held"))));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("opencode")]
    public async Task Read_NeverTellsWhatTheUserTypedOrSet_WhetherTheFilesAreReadInTimeOrNot(string tool)
    {
        var time = new ManualTime();
        using var held = new ManualResetEventSlim();
        var models = new ConsultModels((_, _) => { held.Wait(TimeSpan.FromSeconds(30)); return [new("lab/found")]; }, time);
        var agent = Agent(tool) with { Arguments = ["--model", "lab/pinned"] };
        models.Remember(agent, "lab/typed");
        // The picker, which the user alone sees, has both.
        Assert.Equal(["lab/typed", "lab/pinned"], models.Known(agent).Select(model => model.Id).Where(id => id?.StartsWith("lab/", StringComparison.Ordinal) == true));
        string[] families = tool == "claude" ? ["opus", "sonnet", "haiku"] : [];
        var slow = SpawnModels.ReadAsync([agent], models);
        Assert.False(slow.IsCompleted);
        time.Advance(SpawnModels.Patience);
        Assert.Equal(families, Ids(await slow.WaitAsync(TimeSpan.FromSeconds(30)), tool));
        held.Set();
        Assert.Equal([.. families, "lab/found"], Ids(await SpawnModels.ReadAsync([agent], models), tool));
    }

    private static IEnumerable<string> Ids(JsonObject? read, string agent) => read?[agent]?.AsArray().Select(item => item!["id"]!.GetValue<string>()) ?? [];

    [Fact]
    public async Task Read_OfAHomeThatHangs_IsOneRead_HoweverOftenItIsAskedFor()
    {
        var (time, begun) = (new ManualTime(), 0);
        using var held = new ManualResetEventSlim();
        var models = new ConsultModels((agent, _) =>
        {
            if (agent.ToolId == "codex") { Interlocked.Increment(ref begun); held.Wait(TimeSpan.FromSeconds(60)); }
            return [new("found")];
        }, time);
        // The same home under another agent's name is the same read.
        var codex = Agent("codex");
        var same = codex with { Id = "codex-too", HistoryDirectory = codex.HistoryDirectory.ToUpperInvariant() + "\\" };
        // Well past the read's own deadline.
        for (var i = 0; i < 6; i++)
        {
            var reading = SpawnModels.ReadAsync([codex, same], models);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref begun) > 0, TimeSpan.FromSeconds(30)));
            time.Advance(SpawnModels.Patience);
            Assert.Null(await reading.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        Assert.Equal(1, Volatile.Read(ref begun));
        // One who gives up takes the read from nobody else, and another home is not kept waiting.
        using var stop = new CancellationTokenSource();
        var (left, stays) = (SpawnModels.ReadAsync([codex], models, stop.Token), SpawnModels.ReadAsync([codex], models));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(["found"], Ids(await SpawnModels.ReadAsync([Agent("grok")], models).WaitAsync(TimeSpan.FromSeconds(30)), "grok"));
        Assert.Equal(1, Volatile.Read(ref begun));
        held.Set();
        Assert.Equal(["found"], Ids(await stays.WaitAsync(TimeSpan.FromSeconds(30)), "codex"));
        // Once it has ended the home is read anew.
        Assert.Equal(["found"], Ids(await SpawnModels.ReadAsync([codex], models).WaitAsync(TimeSpan.FromSeconds(30)), "codex"));
        Assert.Equal(2, Volatile.Read(ref begun));
    }

    [Fact]
    public async Task Read_ThatIsNotWantedAnyMore_IsCancelled()
    {
        using var held = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();
        var reading = SpawnModels.ReadAsync([Agent("codex")], new ConsultModels((_, _) => { held.Wait(TimeSpan.FromSeconds(30)); return []; }, new ManualTime()), stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(30)));
        held.Set();
    }

    [Fact]
    public async Task Current_GoesByTheAgentsAsTheyAreAfterTheRead()
    {
        var looked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var models = new ConsultModels((agent, _) => { looked.Enqueue(agent.Id); return [new("of-" + Path.GetFileName(agent.HistoryDirectory))]; });
        AgentDefinition codex = Agent("codex"), grok = Agent("grok"), agy = Agent("agy");
        var moved = codex with { HistoryDirectory = Path.Combine(Path.GetTempPath(), "sicterm-no-home", "elsewhere") };
        async Task<string> Current(IReadOnlyList<AgentDefinition> asked, params IReadOnlyList<AgentDefinition>[] later)
        {
            var (reading, i) = (SpawnModels.ReadAsync(asked, models), 0);
            await reading;
            looked.Clear();
            var read = await SpawnModels.CurrentAsync(reading, asked, () => later[Math.Min(i++, later.Length - 1)], models);
            return string.Join(" ", read?.Select(entry => entry.Key + "=" + string.Join(",", Ids(read, entry.Key))) ?? ["none"]);
        }
        // Nothing changed that a read goes by: there is no other.
        Assert.Equal("codex=of-codex grok=of-grok", await Current([codex, grok], [codex with { Name = "Mine", Arguments = ["-x"] }, grok]));
        Assert.Empty(looked);
        // Switched off, switched on, or of another home while it was read.
        Assert.Equal("codex=of-codex", await Current([codex, grok], [codex]));
        Assert.Equal("codex=of-codex agy=of-agy", await Current([codex], [codex, agy]));
        Assert.Equal("codex=of-elsewhere", await Current([codex], [moved]));
        Assert.Equal("none", await Current([codex], later: [[]]));
        // Once more during the second read: what is no longer so is left out.
        Assert.Equal("codex=of-codex", await Current([codex], [codex, grok], [codex]));
        Assert.Equal("grok=of-grok", await Current([codex], [codex, grok], [moved, grok]));
        Assert.Equal("none", await Current([grok], [codex], []));
    }

    [Fact]
    public void TheTools_SayWhereTheModelsAre()
    {
        JsonNode ToolOf(string name) => TeamMcpServer.Tools().Single(tool => tool!["name"]!.GetValue<string>() == name)!;
        Assert.Contains("(" + SpawnModels.Field + ", by agent: what spawn's model takes", ToolOf(TeamProtocol.List)["description"]!.GetValue<string>());
        Assert.Contains("ls lists known ids in " + SpawnModels.Field + ", by the profile's agent", ToolOf(TeamProtocol.Spawn)["inputSchema"]!["properties"]!["model"]!["description"]!.GetValue<string>());
    }
}
