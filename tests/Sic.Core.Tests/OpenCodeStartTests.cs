using System.Text;
using System.Text.Json.Nodes;
using Sic.Core.Agents;
using Sic.Core.State;
using Sic.Core.Teams;
using Sic.Core.Terminals;
using Xunit;

namespace Sic.Core.Tests;

/// <summary>What an OpenCode start says in its config layer: the model, which its window takes by no option, and the plugin that looks at a sub-agent's first prompt.</summary>
public sealed class OpenCodeStartTests : IDisposable
{
    private const string Session = "ses_d5905504bfff7g716trXAlAtyV";
    private readonly string _folder = Directory.CreateTempSubdirectory("sic-opencode-start-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static AgentDefinition Agent(params string[] arguments) => new("opencode", "OpenCode", "opencode", arguments, Path.Combine(Path.GetTempPath(), "opencode"));

    private static TeamProfile Profile(params string[] arguments) => new("custom", "Custom", "opencode", arguments, "Default", true);

    private static string Script(TerminalLaunchRequest request) => Encoding.Unicode.GetString(Convert.FromBase64String(request.Arguments.Last()));

    private static JsonNode Layer(TerminalLaunchRequest request) => JsonNode.Parse(request.Environment![TeamLaunch.OpenCodeConfigVariable]!)!;

    private string Word => Path.Combine(_folder, "word.json");

    private string PluginFolder(params string[] without)
    {
        foreach (var name in new[] { "package.json", "server.js", "start.js", "tui.js" }.Except(without)) File.WriteAllText(Path.Combine(_folder, name), "{}");
        return _folder;
    }

    // "Unrecognized flag: --model in command opencode" ended every such start.
    [Theory]
    [InlineData("a/b", "--model", "a/b")]
    [InlineData("a/b", "--model=a/b")]
    [InlineData("a/b", "-m", "a/b")]
    [InlineData("a/b/c", "-ma/b/c")]
    [InlineData("a/b#high", "--model", "a/b#high", "--variant", "low")]
    [InlineData("a/b#low", "--variant=low", "--model", "a/b")]
    [InlineData("a/b", "--model", "x/y", "-m", "a/b")]
    public void AModelInTheOptionsGoesIntoTheLayerForEveryStart(string expected, params string[] options)
    {
        // A pane of the user's own, a sub-agent by its profile, and both resumed.
        var own = AgentLaunchBuilder.Build("pwsh", Agent([.. options, "--auto"]), _folder, newSessionId: Session);
        var resumed = AgentLaunchBuilder.Build("pwsh", Agent([.. options, "--auto"]), _folder, resumeId: Session);
        var profile = Profile([.. options, "--auto"]);
        var child = AgentLaunchBuilder.Build("pwsh", Agent(), _folder, newSessionId: Session, extraArguments: profile.Arguments, firstPrompt: "Read the brief.", follower: true,
            effort: SpawnEffort.Resolve(Agent(), profile, null, _ => null), startWord: Word);
        foreach (var request in new[] { own, resumed, child })
        {
            var script = Script(request);
            Assert.DoesNotContain("'--model", script);
            Assert.DoesNotContain("'-m", script);
            Assert.DoesNotContain("--variant", script);
            Assert.Contains("'--auto'", script);
            Assert.Equal(expected, Layer(request)["model"]!.GetValue<string>());
            Assert.Equal(expected, Layer(request)["agents"]!["build"]!["model"]!.GetValue<string>());
        }
        // The plugin has the same, a --variant of its own in it.
        var model = Assert.Single(Layer(child)["plugins"]!.AsArray())!["options"]!["model"]!;
        Assert.Equal(expected, model["providerID"] + "/" + model["id"] + (model["variant"] is { } variant ? "#" + variant : ""));
        Assert.Equal(expected.Split('#')[0], SpawnEffort.Resolve(Agent(), profile, null, _ => null).BudgetModel);
    }

    [Fact]
    public void ASavedStartWithTheOldOptionComesUp()
    {
        var profile = Profile("--model", "a/b", "--auto") with { PermissionMode = "Auto" };
        var saved = SavedStart.Of(Agent("--model=x/y"), profile);
        Assert.Null(saved.Problem("opencode"));
        var leftOut = new List<string>();
        var words = SavedStart.Words("opencode", [.. saved.Agent, .. saved.Profile], saved.Salt, [], leftOut);
        Assert.Contains("--model", words);
        var again = AgentLaunchBuilder.Build("pwsh", Agent(words), _folder, resumeId: Session);
        Assert.DoesNotContain("--model", Script(again));
        Assert.Equal("a/b", Layer(again)["model"]!.GetValue<string>());
    }

    [Fact]
    public void TheLayerKeepsWhatElseItSaysAndTheAgentTheUserStartsWith()
    {
        List<string> arguments = ["--auto", "--model", "a/b"];
        var layer = JsonNode.Parse(OpenCodeStart.WithModel(arguments, """{ "default_agent": "mine", "agents": { "mine": { "color": "blue", "model": "x/y" } }, "theme": "t", /* kept out */ }""")!)!;
        Assert.Equal(["--auto"], arguments);
        Assert.Equal(("a/b", "a/b", "blue", "t"), (layer["model"]!.GetValue<string>(), layer["agents"]!["mine"]!["model"]!.GetValue<string>(), layer["agents"]!["mine"]!["color"]!.GetValue<string>(), layer["theme"]!.GetValue<string>()));
    }

    // Nothing is guessed: OpenCode says itself what is wrong with these.
    [Theory]
    [InlineData("unqualified", null)]
    [InlineData("a/", null)]
    [InlineData("/b", null)]
    [InlineData("a/b", "not JSON")]
    [InlineData("a/b", "[]")]
    public void WhatCannotBeSaidInTheLayerStaysAsItIs(string model, string? layer)
    {
        List<string> arguments = ["--model", model];
        Assert.Equal(layer, OpenCodeStart.WithModel(arguments, layer));
        Assert.Equal(["--model", model], arguments);
    }

    [Fact]
    public void WithoutAModelNothingIsSaid()
    {
        Assert.Null(OpenCodeStart.WithModel(["--auto"], null));
        Assert.False(AgentLaunchBuilder.Build("pwsh", Agent("--auto"), _folder, newSessionId: Session).Environment!.TryGetValue(TeamLaunch.OpenCodeConfigVariable, out var layer) && layer != Environment.GetEnvironmentVariable(TeamLaunch.OpenCodeConfigVariable));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("a/b/c", """{"providerID":"a","id":"b/c"}""")]
    [InlineData("a/b#high", """{"providerID":"a","id":"b","variant":"high"}""")]
    public void TheFirstPromptHasItsPlugin(string? model, string? option)
    {
        // The layer of a lead that SicTerm itself was started from.
        var inherited = """{ "plugins": ["theirs", { "package": "x", "options": { "sicterm": "lead" } }] }""";
        var plugins = JsonNode.Parse(OpenCodeStart.WithFirstPrompt(inherited, PluginFolder(), Session, model, "Read the brief.", Word))!["plugins"]!.AsArray();
        Assert.Equal(2, plugins.Count);
        Assert.Equal("theirs", plugins[0]!.GetValue<string>());
        Assert.Equal((Path.GetFullPath(_folder), "start", Session), (plugins[1]!["package"]!.GetValue<string>(), plugins[1]!["options"]!["sicterm"]!.GetValue<string>(), plugins[1]!["options"]!["session"]!.GetValue<string>()));
        Assert.Equal(("Read the brief.", Word), (plugins[1]!["options"]!["prompt"]!.GetValue<string>(), plugins[1]!["options"]!["word"]!.GetValue<string>()));
        Assert.Equal(option, plugins[1]!["options"]!["model"]?.ToJsonString());
    }

    /// <summary>With no plugin nothing would look at the prompt, so there is no start.</summary>
    [Fact]
    public void WithoutThePluginThereIsNoStart()
    {
        string Refused(string? layer, string folder, string session, string? model) =>
            Assert.Throws<ArgumentException>(() => OpenCodeStart.WithFirstPrompt(layer, folder, session, model, "Read the brief.", Word)).Message;
        foreach (var file in new[] { "package.json", "server.js", "start.js", "tui.js" })
        {
            PluginFolder();
            File.Delete(Path.Combine(_folder, file));
            Assert.Contains("plugin for OpenCode are missing", Refused(null, _folder, Session, "a/b"));
        }
        foreach (var layer in new[] { "not JSON", "[]", """{ "plugins": "x" }""" }) Assert.Contains("OPENCODE_CONFIG_CONTENT could not be read", Refused(layer, PluginFolder(), Session, "a/b"));
        Assert.Contains("needs the session", Refused(null, PluginFolder(), "no-session", "a/b"));
        Assert.Contains("unqualified is not", Refused(null, PluginFolder(), Session, "unqualified"));
        Assert.DoesNotMatch(@"\b[Yy]ou(r)?\b", Refused(null, PluginFolder(), Session, "unqualified"));
    }

    /// <summary>A sub-agent's first prompt goes with the plugin alone; the plugin's files lie beside SicTerm, and here beside the tests.</summary>
    [Fact]
    public void OnlyAStartWithAFirstPromptHasThePlugin()
    {
        TerminalLaunchRequest Start(string? prompt, bool follower, bool resume = false) => AgentLaunchBuilder.Build("pwsh", Agent("--model", "a/b", "--variant", "high"), _folder, newSessionId: resume ? null : Session, resumeId: resume ? Session : null, firstPrompt: prompt, follower: follower, startWord: Word);
        var start = Start("Read the brief n1.", true);
        var options = Assert.Single(Layer(start)["plugins"]!.AsArray())!["options"]!;
        Assert.Equal(("b", "high", "Read the brief n1.", Word), ((string?)options["model"]!["id"], (string?)options["model"]!["variant"], (string?)options["prompt"], (string?)options["word"]));
        // OpenCode's window would send one on its command line by itself.
        Assert.DoesNotContain("--prompt", Script(start));
        Assert.DoesNotContain("brief n1", Script(start));
        foreach (var other in new[] { Start(null, false), Start(null, true), Start(null, true, resume: true) }) Assert.Null(Layer(other)["plugins"]);
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build("pwsh", Agent(), _folder, newSessionId: Session, firstPrompt: "Read the brief.", follower: true));
        Assert.Throws<ArgumentException>(() => AgentLaunchBuilder.Build("pwsh", Agent(), _folder, firstPrompt: "Read the brief.", follower: true, startWord: Word));
    }

    /// <summary>SicTerm's plugin is not in a distribution, so nothing there would look at the prompt.</summary>
    [Fact]
    public void InADistributionThereIsNoFirstPrompt()
    {
        var there = new AgentDefinition("opencode@Ubuntu", "OpenCode", "/usr/bin/opencode", [], "/home/me/.local/share/opencode", Tool: "opencode", Host: Sic.Core.Hosts.HostTarget.Wsl("Ubuntu"));
        Assert.Contains("SicTerm's plugin for OpenCode is not there", Assert.Throws<ArgumentException>(() =>
            AgentLaunchBuilder.Arguments(there, "/home/me", newSessionId: Session, extraArguments: ["--model", "a/b"], firstPrompt: "Read the brief.", follower: true, startWord: Word)).Message);
    }

    [Theory]
    [InlineData("""{"sent":true}""", null)]
    [InlineData("""{"held":"missing","about":"mine/good"}""", "OpenCode does not have the model it is set to, mine/good.")]
    [InlineData("""{"held":"config","about":"C:\\w\\opencode.json"}""", @"OpenCode could not read C:\w\opencode.json, so which model it is set to is not certain.")]
    [InlineData("""{"held":"value","about":"C:\\w\\opencode.json"}""", @"the model named in C:\w\opencode.json is not one OpenCode can read")]
    [InlineData("""{"held":"recent"}""", "the model last picked in OpenCode could not be read")]
    [InlineData("""{"held":"calls"}""", "this version of OpenCode lacks")]
    [InlineData("""{"held":"new word"}""", "OpenCode did not say which model")]
    [InlineData("""{"sent":"yes"}""", "OpenCode did not say which model")]
    public async Task ThePluginsWordIsWhatTheLeadIsTold(string word, string? told)
    {
        File.WriteAllText(Word, word);
        var held = await OpenCodeStart.HeldAsync(Word, () => true, default);
        if (told is null) { Assert.Null(held); return; }
        Assert.StartsWith("The sub-agent's first prompt was not sent: ", held);
        Assert.Contains(told, held);
        Assert.EndsWith(". No sub-agent was started.", held);
        Assert.DoesNotMatch(@"\b[Yy]ou(r)?\b", held);
    }

    [Fact]
    public async Task AWordThatComesLater_IsWaitedFor_AlsoWhileItIsWritten()
    {
        var held = OpenCodeStart.HeldAsync(Word, () => true, default);
        File.WriteAllText(Word, "{\"se");
        await Task.Delay(250);
        Assert.False(held.IsCompleted);
        File.WriteAllText(Word, """{"sent":true}""");
        Assert.Null(await held.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>The plugin was first by a moment: its word, not whole yet, is what counts.</summary>
    [Theory]
    [InlineData("""{"sent":true}""", null)]
    [InlineData("""{"held":"none"}""", "")]
    public async Task GivenUpWhileThePluginWrites_ItsWordCounts(string word, string? held)
    {
        File.WriteAllText(Word, "{\"");
        var told = OpenCodeStart.HeldAsync(Word, () => true, default, TimeSpan.Zero);
        await Task.Delay(100);
        File.WriteAllText(Word, word);
        var said = await told.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(held is null, said is null);
        Assert.DoesNotContain("did not answer in time", said ?? "");
    }

    /// <summary>The plugin leaves its word last of all before the prompt goes, and only where there is none: once SicTerm has given up, the prompt is not sent.</summary>
    [Fact]
    public async Task GivenUp_ThePluginFindsAWordThere()
    {
        Assert.Contains("did not answer in time", await OpenCodeStart.HeldAsync(Word, () => true, default, TimeSpan.Zero));
        Assert.True(File.Exists(Word));
        File.Delete(Word);
        Assert.Contains("OpenCode ended first", await OpenCodeStart.HeldAsync(Word, () => false, default));
        Assert.True(File.Exists(Word));
        File.Delete(Word);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OpenCodeStart.HeldAsync(Word, () => true, new CancellationToken(true)));
        Assert.True(File.Exists(Word));
    }
}
