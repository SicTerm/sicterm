using System.Text.Json.Nodes;
using Sic.Core.Teams;
using Xunit;

namespace Sic.Core.Tests;

public sealed class LeadLookTests
{
    private readonly ManualTime _time = new();
    private readonly LeadLook _look;
    private readonly List<TaskCompletionSource<string?>> _tries = [];
    private DateTimeOffset _submitted = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private DateTimeOffset? _checked;
    private TeamConversation _conversation = new("before");
    private string? _linked = "before";
    private LeadTaskList _tasks = LeadTaskList.Empty.InConversation("before");

    public LeadLookTests() => _look = new(_time);

    /// <summary>As a lead's call asks (MainWindow.CheckJoinsAsync), each try answered by the test.</summary>
    private Task<bool> Ask(bool tasksOnly = true)
    {
        // What follows an answer runs with it, as nothing else does meanwhile on the UI thread.
        SynchronizationContext.SetSynchronizationContext(null);
        return _look.AskAsync(
            () => _checked == _submitted ? null : new(_submitted, _conversation, _conversation.SessionId, _linked),
            () => { _tries.Add(new()); return _tries[^1].Task; },
            (place, session) =>
            {
                _checked = place.Submitted;
                _conversation = _conversation.Observe(session);
                _tasks = _tasks.InConversation(session);
            }, tasksOnly);
    }

    /// <summary>The look under way finds nothing, however often it tries.</summary>
    private void FindNothing()
    {
        for (var tries = 1; ; tries++)
        {
            _tries[^1].SetResult(null);
            if (tries == LeadLook.Tries) return;
            Assert.True(_time.IsWaiting(LeadLook.Between));
            _time.Advance(LeadLook.Between);
        }
    }

    [Fact]
    public async Task TheOlderLook_EndingLast_LeavesTheConversationAndItsTasks()
    {
        var older = Ask();
        _submitted += TimeSpan.FromSeconds(5);
        var newer = Ask();
        Assert.Equal(2, _tries.Count);
        _tries[1].SetResult("b");
        Assert.True(await newer);
        _tasks = _tasks.Apply([new JsonObject { ["title"] = "Of b" }], _ => default);
        _tries[0].SetResult("a");
        Assert.True(await older);
        Assert.Equal("b", _conversation.SessionId);
        Assert.True(_tasks is { Session: "b", Tasks: [{ Title: "Of b" }] });
        Assert.Equal(2, _tries.Count);
    }

    [Theory]
    [InlineData("submission")]
    [InlineData("conversation")]
    [InlineData("conversation and back")]
    [InlineData("session")]
    public async Task WhatWasFound_IsDropped_OnceTheLeadsPlaceChanged_AndLookedForAnew(string changed)
    {
        var asked = Ask();
        switch (changed)
        {
            case "submission": _submitted += TimeSpan.FromSeconds(5); break;
            case "conversation": _conversation = _conversation.Observe("other"); break;
            case "conversation and back": _conversation = _conversation.Observe("other").Observe("before"); break;
            default: _linked = "other"; break;
        }
        _tries[0].SetResult("a");
        Assert.Null(_checked);
        Assert.NotEqual("a", _conversation.SessionId);
        Assert.Equal(2, _tries.Count);
        _tries[1].SetResult("b");
        Assert.True(await asked);
        Assert.Equal(("b", _submitted), (_conversation.SessionId, _checked));
    }

    [Fact]
    public async Task CallsAtOnce_ShareOneLook()
    {
        var calls = new[] { Ask(), Ask(tasksOnly: false), Ask() };
        Assert.Single(_tries);
        _tries[0].SetResult("a");
        Assert.All(await Task.WhenAll(calls), Assert.True);
        // Known for this line of the user's.
        Assert.True(await Ask());
        Assert.Single(_tries);
    }

    [Fact]
    public async Task AfterOneThatFoundNothing_TheTasksAloneWaitForThePause()
    {
        var calls = new[] { Ask(), Ask() };
        FindNothing();
        Assert.All(await Task.WhenAll(calls), Assert.False);
        Assert.Equal(LeadLook.Tries, _tries.Count);
        _time.Advance(LeadLook.Pause - TimeSpan.FromSeconds(1));
        Assert.False(await Ask());
        Assert.Equal(LeadLook.Tries, _tries.Count);
        _time.Advance(TimeSpan.FromSeconds(1));
        var after = Ask();
        Assert.Equal(LeadLook.Tries + 1, _tries.Count);
        _tries[^1].SetResult("a");
        Assert.True(await after);
    }

    [Fact]
    public async Task ThePause_IsNotForSubAgentsJoinedAgain_NorForTheUsersNextLine()
    {
        var first = Ask();
        FindNothing();
        Assert.False(await first);
        var joined = Ask(tasksOnly: false);
        Assert.Equal(LeadLook.Tries + 1, _tries.Count);
        FindNothing();
        Assert.False(await joined);
        _submitted += TimeSpan.FromSeconds(5);
        var next = Ask();
        Assert.Equal(2 * LeadLook.Tries + 1, _tries.Count);
        _tries[^1].SetResult("a");
        Assert.True(await next);
    }

    [Fact]
    public async Task ALookThatFailed_IsNotSharedLater()
    {
        var failed = Ask();
        _tries[0].SetException(new IOException());
        await Assert.ThrowsAsync<IOException>(() => failed);
        var next = Ask();
        _tries[1].SetResult("a");
        Assert.True(await next);
    }
}
