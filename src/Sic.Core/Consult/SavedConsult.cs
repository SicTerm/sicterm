using System.Text.Json;
using System.Text.Json.Serialization;
using Sic.Core.Teams;

namespace Sic.Core.Consult;

/// <summary>
/// What is kept with the pane of an agent that was asked for a second opinion. While a pane has one, every start of it has the options of
/// <see cref="ConsultProfiles.Limited"/>, whatever the record says: a damaged one is still a record, so nothing lost from the file widens what the agent
/// may do. Keep as normal session, and Start new session here, take it off the pane.
/// </summary>
/// <param name="SourcePane">The pane that was asked from, by its id; "" when that is not known.</param>
/// <param name="SourceAgent">Its agent's name, as shown.</param>
/// <param name="SourceTitle">What the pane was called then.</param>
/// <param name="SourceSession">Its conversation then; null for one that had none yet.</param>
/// <param name="Nonce">What the first request is known by; null when that is not known.</param>
/// <param name="AskedAt">When it was asked.</param>
/// <param name="Folder">The name of the folder its file was written in, on this PC.</param>
/// <param name="Session">The consultation's own conversation, once it is known for certain: no other's replies are its answer.</param>
/// <param name="Answered">The mark of the newest answer that was offered (<see cref="ConsultAnswer.MarkOf"/>), so a restart offers none twice.</param>
/// <param name="Question">What was asked, without what looks like a key (<see cref="ConsultPacket.Saved"/>): its file goes with the first answer, and an agent asked about this conversation in turn is told it.</param>
public sealed record SavedConsult(string SourcePane, string SourceAgent, string SourceTitle, string? SourceSession = null, string? Nonce = null,
    DateTimeOffset AskedAt = default, string? Folder = null, string? Session = null, string? Answered = null, string? Question = null)
{
    /// <summary>The effort chosen for it (<see cref="SpawnEffort.Levels"/>), given on every start; null for the agent's default, which any other word becomes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(WordConverter))]
    public string? Effort { get; init => field = value is not null && SpawnEffort.Levels.Contains(value) ? value : null; }

    /// <summary>The model chosen for it, given on every start; null for the agent's default, which anything but a model id (<see cref="SpawnModel.IsSafe"/>) becomes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(WordConverter))]
    public string? Model { get; init => field = SpawnModel.IsSafe(value) ? value : null; }

    /// <summary>What a record that cannot be read becomes: a consultation of nobody known.</summary>
    public static SavedConsult Unknown { get; } = new("", "", "");

    /// <summary>What the pane's strip says of whose question it answers; null when that is not known.</summary>
    [JsonIgnore] public string? Source => SourceAgent.Length == 0 ? null : SourceTitle.Length == 0 ? SourceAgent : SourceAgent + " · " + SourceTitle;

    /// <summary>A word that is null when the file has something else there, so the rest of the record is kept.</summary>
    internal sealed class WordConverter : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString();
            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }

    public sealed class Converter : JsonConverter<SavedConsult>
    {
        private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, RespectNullableAnnotations = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        /// <summary>A null in the file is a record that was lost. A pane that has none has no such property.</summary>
        public override bool HandleNull => true;

        public override SavedConsult Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            try
            {
                return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.Deserialize<SavedConsult>(Options) is { SourcePane: not null, SourceAgent: not null, SourceTitle: not null } read ? read : Unknown;
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException or InvalidOperationException) { return Unknown; }
        }

        public override void Write(Utf8JsonWriter writer, SavedConsult value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value, Options);
    }
}
