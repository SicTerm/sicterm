using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;
using Sic.Core.Markdown;
using Sic.Core.Sessions.Live;

namespace Sic.App;

/// <summary>
/// One row of an app view's transcript: a block of the conversation as it stands, and what the view keeps of it (<see cref="Expanded"/>, <see cref="Document"/>). It holds
/// text and no control, so a conversation of any length costs only its words until a row is seen. A tool's call has its result in it (<see cref="Result"/>).
/// </summary>
internal sealed class AppRow(string? turnId, string blockId, BlockKind kind, DateTimeOffset? at)
{
    /// <summary>The text while it grows; null once <see cref="_text"/> is all of it.</summary>
    private StringBuilder? _growing;
    private string? _text = "";

    internal string? TurnId => turnId;
    internal string BlockId => blockId;
    internal (string? TurnId, string BlockId) Key => (turnId, blockId);
    internal BlockKind Kind => kind;
    internal DateTimeOffset? At => at;
    internal string Text => _text ??= _growing!.ToString();
    internal int Length => _growing?.Length ?? _text!.Length;
    /// <summary>Nothing more is written to it: its Markdown can be drawn.</summary>
    internal bool Finished { get; private set; }
    /// <summary>Its beginning is not here (<see cref="LiveBlock.Truncated"/>).</summary>
    internal bool Truncated { get; private set; }
    internal string? ToolName { get; private set; }
    internal string? CallId { get; private set; }
    internal bool? IsError { get; private set; }
    /// <summary>What the tool this row calls gave; null while it has given nothing.</summary>
    internal AppRow? Result { get; set; }
    /// <summary>The call this row is the result of, which shows it; null for one shown by itself.</summary>
    internal AppRow? Call { get; set; }
    /// <summary>It has a place of its own in the list.</summary>
    internal bool Listed { get; set; }

    /// <summary>The user opened its card. Kept here, since the card itself is another row's once this one is out of sight.</summary>
    internal bool Expanded { get; set; }
    /// <summary>The text as Markdown, while it is kept from being read again; null when it is not.</summary>
    internal MarkdownDocument? Document { get; set; }
    /// <summary>Goes up with each change of the text, so that what was made of an earlier one is not taken for it.</summary>
    internal long Version { get; private set; }
    /// <summary>The row, or the result in it, is another than it was drawn. On the window's thread, once for all the events that came together.</summary>
    internal event Action? Changed;
    internal void Tell() => Changed?.Invoke();

    /// <summary>Takes one change, as <see cref="LiveReducer"/> does.</summary>
    /// <param name="most">The most characters it may have; of a longer text the end is kept.</param>
    internal void Take(BlockChanged change, int most)
    {
        ToolName = change.ToolName ?? ToolName;
        CallId = change.CallId ?? CallId;
        IsError = change.IsError ?? IsError;
        switch (change.Change)
        {
            case BlockChange.Start: if (change.Text is { Length: > 0 } first && !Finished && Length == 0 && !Truncated) Write(first, most); break;
            case BlockChange.Append: if (change.Text is { Length: > 0 } more && !Finished) Append(more, most); break;
            case BlockChange.Replace or BlockChange.Finish:
                if (change.Text is { } whole && whole != Text) { Truncated = false; Write(whole, most); }
                if (change.Change == BlockChange.Finish) Settle();
                break;
        }
    }

    /// <summary>A block whose first event was not its start: its beginning was never seen.</summary>
    internal void BeganUnseen() => Truncated = true;

    /// <summary>Is as <paramref name="block"/> has it from now on; false when it was already.</summary>
    internal bool Take(LiveBlock block)
    {
        var same = block.Finished == Finished && block.Truncated == Truncated && block.ToolName == ToolName && block.CallId == CallId && block.IsError == IsError && block.Text.Length == Length && block.Text == Text;
        if (same) return false;
        if (block.Text != Text) Write(block.Text, int.MaxValue);
        (Finished, Truncated, ToolName, CallId, IsError) = (block.Finished, block.Truncated, block.ToolName, block.CallId, block.IsError);
        return true;
    }

    private void Write(string text, int most)
    {
        (_text, _growing, Document) = (End(text, most), null, null);
        Version++;
    }

    private void Append(string text, int most)
    {
        // Its text is made anew only when it is asked for: a block written in a thousand parts is put together once for each time it is drawn.
        _growing ??= new StringBuilder(_text);
        _growing.Append(text);
        (_text, Document) = (null, null);
        Version++;
        if (_growing.Length > most) Write(_growing.ToString(), most / 2);
    }

    private void Settle()
    {
        if (Finished) return;
        Finished = true;
        (_text, _growing) = (Text, null);
        Version++;
    }

    private string End(string text, int most)
    {
        if (text.Length <= most) return text;
        Truncated = true;
        var from = text.Length - most;
        return text[(char.IsLowSurrogate(text[from]) ? from + 1 : from)..];
    }
}

/// <summary>
/// A conversation as an app view shows it: its rows, in order, and what its bars say. Fed on the window's thread by <see cref="AppFeedBinding"/>, with a snapshot and then
/// the events after it. A snapshot changes only the rows that differ, so the place the user reads at, and the cards they opened, outlast one. It is bounded as the feed
/// is, the oldest rows going first. Knows nothing of the window, so that the tests can run it.
/// </summary>
internal sealed partial class AppTranscriptModel
{
    /// <summary>The most characters and rows that are kept: as many as a feed keeps, whose snapshot must fit.</summary>
    internal const int MostCharacters = LiveReducer.DefaultBudget / 2, MostRows = 8192;

    private readonly int _most;
    private readonly Dictionary<string, AppRow> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppRow> _calls = new(StringComparer.Ordinal);
    /// <summary>The results whose call is not here, by the call's id.</summary>
    private readonly Dictionary<string, AppRow> _alone = new(StringComparer.Ordinal);
    private readonly HashSet<(string? Turn, string Request)> _pending = [];
    private readonly HashSet<AppRow> _touched = [];
    private long _characters;

    internal AppTranscriptModel(int most = MostCharacters) => _most = most;

    /// <summary>The rows the list shows, each an <see cref="AppRow"/>; of objects, as a list takes them.</summary>
    internal ObservableCollection<object> Rows { get; } = [];
    /// <summary>The turn under way, or the last one there was.</summary>
    internal LiveTurn? Turn { get; private set; }
    internal string? Model { get; private set; }
    /// <summary>The agent waits for the user's word on something.</summary>
    internal bool AwaitsApproval => _pending.Count > 0;
    /// <summary>Why the conversation cannot be read for now; null when it can. What is shown stands.</summary>
    internal string? Unavailable { get; private set; }
    /// <summary>Something that came before the first row was let go of.</summary>
    internal bool EarlierDropped { get; private set; }

    /// <summary>So many rows were added after the last one there was. Not raised for the first ones.</summary>
    internal event Action<int>? Added;

    internal void Clear()
    {
        Rows.Clear();
        _byId.Clear(); _calls.Clear(); _alone.Clear(); _pending.Clear(); _touched.Clear();
        (_characters, Turn, Model, Unavailable, EarlierDropped) = (0, null, null, null, false);
    }

    /// <summary>Lets go of what was made of the rows' texts, which is made again when they are seen.</summary>
    internal void ReleaseCaches()
    {
        foreach (var row in _byId.Values) row.Document = null;
    }

    /// <summary>Has the conversation as <paramref name="snapshot"/> has it.</summary>
    internal void Apply(LiveSnapshot snapshot)
    {
        var kept = snapshot.Blocks.Select(block => block.BlockId).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _byId.Values.Where(row => !kept.Contains(row.BlockId)).ToList()) Forget(gone);
        var (at, added) = (0, Rows.Count == 0 ? (int?)null : 0);
        foreach (var block in snapshot.Blocks)
        {
            if (!_byId.TryGetValue(block.BlockId, out var row)) _byId.Add(block.BlockId, row = new AppRow(block.TurnId, block.BlockId, block.Kind, block.At));
            _characters -= row.Length;
            if (row.Take(block)) _touched.Add(row);
            _characters += row.Length;
            // One taken out from before this place moves it.
            if (Joined(row) is { } from && from < at) at--;
            if (row.Call is not null) continue;
            if (at < Rows.Count && ReferenceEquals(Rows[at], row)) { at++; if (added is not null) added = 0; continue; }
            // One that has another place now is taken out of the one it had.
            if (row.Listed) Rows.Remove(row);
            Rows.Insert(at++, row);
            row.Listed = true;
            added++;
        }
        Turn = snapshot.OpenTurn ?? snapshot.Turns.LastOrDefault();
        Model = Turn?.Model ?? snapshot.Turns.LastOrDefault(turn => turn.Model is not null)?.Model;
        _pending.Clear();
        foreach (var approval in snapshot.Approvals) if (approval is { State: ApprovalState.Pending, Actionable: true }) _pending.Add((approval.TurnId, approval.RequestId));
        (Unavailable, EarlierDropped) = (snapshot.Unavailable, snapshot.EarlierDropped);
        Tell();
        if (added > 0) Added?.Invoke(added.Value);
    }

    /// <summary>Takes events that came together, in order, and then tells of each row they changed once.</summary>
    internal void Apply(IReadOnlyList<LiveEvent> events)
    {
        int? added = Rows.Count == 0 ? null : 0;
        foreach (var live in events)
        {
            if (live.Payload is SourceUnavailable gone) { Unavailable = gone.Reason; continue; }
            Unavailable = null;
            switch (live.Payload)
            {
                case SourceReset: Clear(); added = null; break;
                case TurnStarted started: Started(started, live); break;
                case TurnEnded ended:
                    if (Turn is { } turn && (live.TurnId is null ? turn.Outcome is null : turn.TurnId == live.TurnId))
                        Turn = turn with { Outcome = ended.Outcome, ProviderReason = ended.ProviderReason, EndedAt = live.At, ApprovalRejected = ended.ApprovalRejected };
                    break;
                case ApprovalChanged approval:
                    if (approval is { State: ApprovalState.Pending, Actionable: true }) _pending.Add((live.TurnId, approval.RequestId)); else _pending.Remove((live.TurnId, approval.RequestId));
                    break;
                case BlockChanged change: if (Changed(change, live)) added++; break;
            }
        }
        Trim();
        Tell();
        if (added > 0) Added?.Invoke(added.Value);
    }

    private void Started(TurnStarted started, LiveEvent live)
    {
        Model = started.Model ?? Model;
        if (Turn is { } turn && turn.TurnId == live.TurnId && (live.TurnId is not null || turn.Outcome is null)) Turn = turn with { Model = started.Model ?? turn.Model };
        else Turn = new LiveTurn(live.TurnId, started.Model, live.At);
    }

    /// <summary>Whether the change added a row to the list.</summary>
    private bool Changed(BlockChanged change, LiveEvent live)
    {
        var isNew = !_byId.TryGetValue(change.BlockId, out var row);
        if (isNew)
        {
            if (change is { Change: BlockChange.Finish or BlockChange.Append, Text: null or "" }) return false;
            _byId.Add(change.BlockId, row = new AppRow(live.TurnId, change.BlockId, change.Kind, live.At));
            if (change.Change == BlockChange.Append) row.BeganUnseen();
        }
        _characters -= row!.Length;
        row.Take(change, _most);
        _characters += row.Length;
        _touched.Add(row);
        Joined(row);
        if (row.Call is not null || row.Listed) return false;
        Rows.Add(row);
        row.Listed = true;
        return true;
    }

    /// <summary>Puts a result into the card of its call, whichever of the two came first, by the id the agent gave both. Gives the place in the list the result had; null for none.</summary>
    private int? Joined(AppRow row)
    {
        if (row.CallId is not { } id) return null;
        if (row.Kind == BlockKind.ToolCall) return _calls.TryAdd(id, row) && _alone.Remove(id, out var result) ? Join(row, result) : null;
        if (row is not { Kind: BlockKind.ToolResult, Call: null }) return null;
        if (_calls.TryGetValue(id, out var call) && call.Result is null)
        {
            _alone.Remove(id);
            return Join(call, row);
        }
        _alone.TryAdd(id, row);
        return null;
    }

    private int? Join(AppRow call, AppRow result)
    {
        (result.Call, call.Result) = (call, result);
        _touched.Add(call);
        if (!result.Listed) return null;
        var from = Rows.IndexOf(result);
        Rows.RemoveAt(from);
        result.Listed = false;
        return from;
    }

    private void Forget(AppRow row)
    {
        _byId.Remove(row.BlockId);
        _touched.Remove(row);
        _characters -= row.Length;
        if (row.CallId is { } id)
        {
            if (_calls.TryGetValue(id, out var call) && ReferenceEquals(call, row)) _calls.Remove(id);
            if (_alone.TryGetValue(id, out var alone) && ReferenceEquals(alone, row)) _alone.Remove(id);
        }
        // A result whose call has gone is shown by itself, if it is kept.
        if (row.Result is { } result) result.Call = null;
        if (row.Call is { } of) { of.Result = null; _touched.Add(of); }
        if (row.Listed) { Rows.Remove(row); row.Listed = false; }
    }

    /// <summary>Lets go of the oldest rows, a call's result with it, down to seven eighths of what may be kept. The newest row stays.</summary>
    private void Trim()
    {
        if (_characters <= _most && Rows.Count <= MostRows) return;
        while (Rows.Count > 1 && (_characters > _most / 8 * 7 || Rows.Count > MostRows / 8 * 7))
        {
            var oldest = (AppRow)Rows[0];
            if (oldest.Result is { } result) Forget(result);
            Forget(oldest);
            EarlierDropped = true;
        }
    }

    private void Tell()
    {
        // A result is drawn by its call.
        var changed = _touched.Select(row => row.Call ?? row).Distinct().ToList();
        _touched.Clear();
        foreach (var row in changed) row.Tell();
    }

    /// <summary>What a command, a hook or a task put into the conversation, without the tags its agent writes round it.</summary>
    internal static string Activity(string text) => Blanks().Replace(Tags().Replace(text, " "), " ").Trim();

    [GeneratedRegex("</?[a-z][a-z-]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Blanks();
}
