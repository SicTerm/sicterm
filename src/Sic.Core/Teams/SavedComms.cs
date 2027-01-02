using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sic.Core.Shell;

namespace Sic.Core.Teams;

/// <summary>
/// A lead's Team Comms as they are kept on disk (<see cref="TeamCommsStore"/>), so that they are there again after a restart or a crash. No line has a key, token or
/// password that was found in it: each is looked through whole before it is cut (<see cref="SavedCommsEntry.Of"/>).
/// </summary>
/// <param name="Agents">Each pane's agent, by the pane's id, for the cards of one that is closed.</param>
/// <param name="Members">The lead's sub-agents that are open or that a line is about, in the order they started.</param>
/// <param name="Entries">The lines, oldest first.</param>
public sealed record SavedComms(int Version, string LeadPaneId, DateTimeOffset SavedAt, IReadOnlyDictionary<string, string> Agents, IReadOnlyList<string> Members, IReadOnlyList<SavedCommsEntry> Entries)
{
    public const int CurrentVersion = 1;

    /// <summary>The most a lead's file takes; its oldest lines go first.</summary>
    public const int MaxBytes = 1024 * 1024;

    internal static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNameCaseInsensitive = true,
        // No page reads the file: a letter that is not ASCII takes its own bytes, and not six for each.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>The lines as Team Comms has them, without ids yet (<see cref="TeamCommsLog.Restore"/>).</summary>
    public IReadOnlyList<CommsEntry> ToEntries() => [.. Entries.Select(entry => entry.ToEntry()).OfType<CommsEntry>()];

    /// <summary>The conversations its lines are of, as the catalog names them.</summary>
    public IReadOnlySet<string> Conversations() => Entries.SelectMany(entry => new[] { entry.Conversation, entry.LeadConversation }).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>These without the lines that go with deleted conversations (<see cref="Gone"/>).</summary>
    /// <param name="conversations">The deleted conversations, as the catalog names them.</param>
    /// <param name="panes">The panes linked to one of them.</param>
    public SavedComms Without(IReadOnlySet<string> conversations, IReadOnlySet<string> panes)
    {
        var drop = Gone(Entries, LeadPaneId, conversations, panes);
        return drop.Contains(true) ? this with { Entries = [.. Entries.Where((_, at) => !drop[at])] } : this;
    }

    /// <summary>These with as many of the newest lines as may be kept, <see cref="TeamCommsLog.MaxEntries"/> and <see cref="MaxBytes"/>, and the file's text for them.</summary>
    /// <remarks>The panes and their agents take half of that at most: first those go that no line is about, then all.</remarks>
    internal (SavedComms Kept, byte[] Json) Fitted()
    {
        if (Head() > MaxBytes / 2)
        {
            var fewer = NamingOnly();
            return (fewer.Head() > MaxBytes / 2 ? fewer with { Agents = new Dictionary<string, string>(), Members = [] } : fewer).Fitted();
        }
        var room = MaxBytes - Head();
        var from = Entries.Count;
        while (from > 0 && Entries.Count - from < TeamCommsLog.MaxEntries)
        {
            // With the comma after it.
            room -= JsonSerializer.SerializeToUtf8Bytes(Entries[from - 1], Options).Length + 1;
            if (room < 0) break;
            from--;
        }
        var kept = from == 0 ? this : this with { Entries = [.. Entries.Skip(from)] };
        return (kept, JsonSerializer.SerializeToUtf8Bytes(kept, Options));
    }

    /// <summary>These without the panes, and their agents, that none of the lines that may be kept is about. The lead's own stays.</summary>
    internal SavedComms NamingOnly()
    {
        var named = Entries.TakeLast(TeamCommsLog.MaxEntries).Select(entry => entry.ChildId).Append(LeadPaneId).ToHashSet(StringComparer.Ordinal);
        return this with { Agents = Agents.Where(agent => named.Contains(agent.Key)).ToDictionary(StringComparer.Ordinal), Members = [.. Members.Where(named.Contains)] };
    }

    /// <summary>How much the file takes without its lines.</summary>
    private int Head() => JsonSerializer.SerializeToUtf8Bytes(this with { Entries = [] }, Options).Length;

    /// <summary>
    /// Reads a file's text. A line that is damaged, or of a kind not known here, is left out, and the others stay. Null for a file of a newer SicTerm.
    /// </summary>
    /// <exception cref="JsonException">It is no such file, or not that of <paramref name="leadPaneId"/>.</exception>
    internal static SavedComms? Read(ReadOnlyMemory<byte> json, string leadPaneId)
    {
        // An editor may have put a byte order mark before it.
        if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
        using var file = JsonDocument.Parse(json, new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = file.RootElement;
        try
        {
            if (root.ValueKind != JsonValueKind.Object || Property(nameof(Version)) is not { ValueKind: JsonValueKind.Number } number || !number.TryGetInt64(out var version) || version < 1)
                throw new JsonException("The file has no version.");
            if (version > CurrentVersion) return null;
            if (Property(nameof(LeadPaneId)) is not { ValueKind: JsonValueKind.String } lead || lead.GetString() != leadPaneId) throw new JsonException("The file is another lead's.");
            if (Property(nameof(Entries)) is not { ValueKind: JsonValueKind.Array } lines) throw new JsonException("The file has no lines.");
            var agents = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Property(nameof(Agents)) is { ValueKind: JsonValueKind.Object } named)
                foreach (var agent in named.EnumerateObject())
                    if (agent.Value.ValueKind == JsonValueKind.String && agent.Value.GetString() is { Length: > 0 } id) agents[agent.Name] = id;
            List<string> members = Property(nameof(Members)) is { ValueKind: JsonValueKind.Array } started
                ? [.. started.EnumerateArray().Where(member => member.ValueKind == JsonValueKind.String).Select(member => member.GetString()!).Where(member => member.Length > 0).Distinct(StringComparer.Ordinal)] : [];
            var saved = Property(nameof(SavedAt)) is { ValueKind: JsonValueKind.String } at && at.TryGetDateTimeOffset(out var when) ? when : default;
            return new((int)version, leadPaneId, saved, agents, members, [.. lines.EnumerateArray().Select(SavedCommsEntry.Read).OfType<SavedCommsEntry>().TakeLast(TeamCommsLog.MaxEntries)]);
        }
        // A string that is no text.
        catch (InvalidOperationException exception) { throw new JsonException("The file holds what is no text.", exception); }

        JsonElement? Property(string name) => root.TryGetProperty(name, out var value) ? value : null;
    }

    /// <summary>
    /// Which of a lead's <paramref name="entries"/> go with conversations that were deleted. What is said of a sub-agent is of the conversation the sub-agent was in (<see cref="SavedCommsEntry.Conversation"/>), and a request
    /// where that is not known of the one its reply was written in. A request is the lead's words as well, and what is said of the lead itself is the lead's alone: these are of the lead's conversation at that time
    /// (<see cref="SavedCommsEntry.LeadConversation"/>), whichever its pane is in now. Where none is known, it is the one the pane is linked to.
    /// </summary>
    /// <param name="conversations">The deleted conversations, as the catalog names them.</param>
    /// <param name="panes">The panes linked to one of them.</param>
    internal static bool[] Gone(IReadOnlyList<SavedCommsEntry> entries, string leadPaneId, IReadOnlySet<string> conversations, IReadOnlySet<string> panes)
    {
        var gone = new bool[entries.Count];
        for (var i = 0; i < gone.Length; i++)
        {
            var ofLead = entries[i].ChildId == leadPaneId;
            gone[i] = (ofLead || IsRequest(entries[i])) && IsDeleted(entries[i].LeadConversation, leadPaneId) || !ofLead && IsDeleted(ConversationOf(i), entries[i].ChildId);
        }
        return gone;

        bool IsDeleted(string? conversation, string pane) => conversation is null ? panes.Contains(pane) : conversations.Contains(conversation);

        string? ConversationOf(int at)
        {
            var entry = entries[at];
            if (entry.Conversation is not null || entry.Turn is null) return entry.Conversation;
            foreach (var later in entries.Skip(at + 1).Where(later => later.ChildId == entry.ChildId && later.Turn == entry.Turn))
            {
                if (later.Conversation is { } its) return its;
                // Turns are counted anew for a sub-agent begun again in the same pane.
                if (IsRequest(later)) return null;
            }
            return null;
        }

        static bool IsRequest(SavedCommsEntry entry) => entry.Kind is nameof(CommsKind.Task) or nameof(CommsKind.Message);
    }
}

/// <summary>What a message's card says of it until it is opened (<see cref="CommsSummary"/>), made of the text as it is saved.</summary>
public sealed record SavedCommsBrief(string? Text, bool HasMore, string? Verdict = null, string? VerdictWords = null, bool OpenItems = false);

/// <summary>One line of Team Comms as it is kept on disk (<see cref="CommsEntry"/>).</summary>
/// <param name="Digest">Of a whole reply of which the line holds only the start, and in which nothing was found: beside a text with something hidden it would tell whoever guesses that when they are right.</param>
/// <param name="Conversation">The conversation the sub-agent was in, for a reply the one it was written in, as the catalog names it; null while it is not known. The line goes when that is deleted.</param>
/// <param name="LeadConversation">The same of the lead, whose requests, and what is said of it, go with that.</param>
public sealed record SavedCommsEntry(DateTimeOffset At, string Kind, string ChildId, string Role, string Text, string? Profile = null, string? Turn = null, string? Via = null, string? Model = null,
    string? Detail = null, string? Summary = null, long? Upgrade = null, string? Digest = null, string? Conversation = null, SavedCommsBrief? Brief = null, string? LeadConversation = null)
{
    /// <summary>The most of a role, a summary or a detail that is kept.</summary>
    private const int MaxWords = 2000;

    private static readonly Dictionary<string, CommsKind> Kinds = Enum.GetValues<CommsKind>().ToDictionary(kind => kind.ToString(), StringComparer.Ordinal);

    /// <summary>
    /// A line as it may be kept. Its message is looked through whole and only then cut: a key that the cut goes through is none any more to whoever looks at what is left of it. A text that could not be
    /// looked through is <see cref="SecretScanner.HiddenMark"/> alone. Not quick on a long message, so not for the window's thread.
    /// </summary>
    /// <param name="whole">All of the message, of which <paramref name="entry"/> may hold only the start.</param>
    /// <param name="look">Looks a text through (<see cref="RedactedCopy.LookAtMarkdown"/>).</param>
    /// <param name="leadConversation">The conversation the lead is in, as the catalog names it; null when that is not known.</param>
    /// <param name="conversation">The same of the sub-agent; a reply names its own (<see cref="ReplyOrigin.Conversation"/>).</param>
    internal static SavedCommsEntry Of(CommsEntry entry, string whole, Func<string, (SecretVerdict Verdict, Redacted Clean)> look, string? leadConversation = null, string? conversation = null)
    {
        var (verdict, text) = Clean(whole);
        var summary = Words(entry.Summary);
        var brief = CommsSummary.Of(entry.Kind, text, summary);
        // Looked through by itself: it leaves out a link's address and the marks, and what it joins may be a key that the message has in two parts.
        if (brief is not null && Clean(brief.Text).Text is var said && said != brief.Text)
            brief = brief with { Text = said, VerdictWords = said.StartsWith(brief.VerdictWords, StringComparison.Ordinal) ? brief.VerdictWords : "" };
        var cut = TeamCommsLog.Bounded(text);
        return new(entry.At, entry.Kind.ToString(), entry.ChildId, Words(entry.Role) ?? "", cut, Words(entry.Profile), entry.Turn, Words(entry.Via), Words(entry.Model), Words(entry.Detail), summary, entry.Upgrade,
            verdict == SecretVerdict.Clear && IsCut(cut) ? entry.Origin?.Digest : null, entry.Origin?.Conversation ?? conversation,
            brief is null ? null : new(brief.Text, brief.HasMore, brief.Verdict.ToString(), brief.VerdictWords, brief.OpenItems), leadConversation);

        (SecretVerdict Verdict, string Text) Clean(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return (SecretVerdict.Clear, value ?? "");
            try
            {
                var (found, clean) = look(value);
                return (found, found == SecretVerdict.Unread ? SecretScanner.HiddenMark : clean.Text);
            }
            // Whatever kept it from being looked through, it was not.
            catch (Exception exception) when (exception is not OutOfMemoryException) { return (SecretVerdict.Unread, SecretScanner.HiddenMark); }
        }

        string? Words(string? value)
        {
            if (value is null) return null;
            var words = Clean(value).Text;
            return words.Length > MaxWords ? words[..MaxWords] : words;
        }
    }

    /// <summary>A line of a file; null for one that is damaged, or of a kind not known here.</summary>
    internal static SavedCommsEntry? Read(JsonElement line)
    {
        try { return line.Deserialize<SavedCommsEntry>(SavedComms.Options) is { } entry && entry.ToEntry() is not null ? entry : null; }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException) { return null; }
    }

    /// <summary>The line as Team Comms has it, without an id yet; null when it cannot be one. A file may have been edited, so nothing in it is taken for what it should be.</summary>
    internal CommsEntry? ToEntry()
    {
        if (Kind is null || !Kinds.TryGetValue(Kind, out var kind) || string.IsNullOrEmpty(ChildId) || Text is null || At == default) return null;
        var text = IsCut(Text) ? TeamCommsLog.Bounded(Text) : Text;
        return new(0, At, kind, ChildId, Role ?? "", text, Profile, Turn, Via, Model, Detail)
        {
            Summary = Summary, Upgrade = Upgrade, Brief = BriefOf(kind, text),
            // Without its digest no reply is taken for the whole of this one.
            Origin = kind != CommsKind.Reply || Digest is null && Conversation is null ? null : new(IsCut(text) && Digest is { Length: 64 } && Digest.All(char.IsAsciiHexDigitLower) ? Digest : "", Conversation)
        };
    }

    private static bool IsCut(string text) => text.Length > TeamCommsLog.MaxText;

    /// <summary>The saved summary, its verdict only where <see cref="CommsSummary.Text"/> does begin with its words, as the card takes it to; one made anew where the saved one is of no use.</summary>
    private CommsSummary? BriefOf(CommsKind kind, string text)
    {
        if (kind is not (CommsKind.Task or CommsKind.Message or CommsKind.Reply)) return null;
        if (Brief is not { Text: { Length: <= MaxWords } words }) return CommsSummary.Of(kind, text, Summary);
        var verdict = Enum.TryParse<CommsVerdict>(Brief.Verdict, out var said) && Enum.IsDefined(said) ? said : CommsVerdict.None;
        return verdict != CommsVerdict.None && Brief.VerdictWords is { Length: > 0 } opening && words.StartsWith(opening, StringComparison.Ordinal)
            ? new(words, Brief.HasMore, verdict, opening, Brief.OpenItems) : new(words, Brief.HasMore, OpenItems: Brief.OpenItems);
    }
}
