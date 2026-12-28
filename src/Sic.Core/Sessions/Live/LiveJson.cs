using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sic.Core.Sessions.Runtime;

namespace Sic.Core.Sessions.Live;

/// <summary>A change before its source has numbered it.</summary>
public sealed record LiveChange(string? TurnId, DateTimeOffset? At, LivePayload Payload);

/// <summary>Numbers one source's events, from 1.</summary>
internal sealed class LiveNumbering(SessionStamp session)
{
    private long _last;

    public IReadOnlyList<LiveEvent> Take(List<LiveChange> changes)
    {
        if (changes.Count == 0) return [];
        var events = new List<LiveEvent>(changes.Count);
        foreach (var change in changes) events.Add(new LiveEvent(session, ++_last, change.TurnId, change.At, change.Payload));
        changes.Clear();
        return events;
    }
}

/// <summary>Reads agents' JSON leniently: a field that is not there, or is of another kind, is null, never an exception.</summary>
internal static partial class LiveJson
{
    internal static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    internal static string? Text(JsonElement element, string name) => Text(Property(element, name));

    /// <summary>A JSON string's text. Half a surrogate pair, which an agent leaves where it cuts a text short, is read as U+FFFD.</summary>
    internal static string? Text(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException)
        {
            using var repaired = JsonDocument.Parse(Escapes().Replace(value.GetRawText(), escape => escape.Length == 6 ? "\\ufffd" : escape.Value));
            return repaired.RootElement.GetString();
        }
    }

    /// <summary>A whole surrogate pair (12 characters), half of one alone (6), or any other escape (2).</summary>
    [GeneratedRegex(@"\\(?:u[dD][89abAB][0-9a-fA-F]{2}\\u[dD][c-fC-F][0-9a-fA-F]{2}|u[dD][89a-fA-F][0-9a-fA-F]{2}|.)", RegexOptions.Singleline)]
    private static partial Regex Escapes();

    internal static bool Flag(JsonElement element, string name) => Property(element, name).ValueKind == JsonValueKind.True;

    internal static long? Whole(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;

    internal static double? Real(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    internal static IEnumerable<JsonElement> Items(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [];

    /// <summary>A JSON-RPC id as it stands in the JSON, so that 1 and "1" stay two; null for none. Held to a length, as <see cref="Key"/> is.</summary>
    internal static string? Id(JsonElement value) => value.ValueKind is JsonValueKind.Number or JsonValueKind.String ? LiveBounds.Id(value.GetRawText()) : null;

    /// <summary>An agent's own id for something, which may be kept: <see cref="LiveBounds.Id"/> holds it to a length.</summary>
    internal static string? Key(JsonElement element, string name) => LiveBounds.Id(Text(element, name));

    /// <summary>A tool's or a model's name, which may be kept.</summary>
    internal static string? Name(JsonElement element, string name) => LiveBounds.Cut(Text(element, name), LiveBounds.NameLimit);

    /// <summary>An object or a list as it stands in the JSON; null for one that is empty, and for anything else.</summary>
    internal static string? Raw(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object when value.EnumerateObject().Any() => value.GetRawText(),
        JsonValueKind.Array when value.GetArrayLength() > 0 => value.GetRawText(),
        _ => null
    };

    internal static DateTimeOffset? Time(JsonElement element, string name) => Text(element, name) is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>
    /// The words of a message's or a tool result's content, in any of the agents' forms: a text, one content block, or a list of them. What is
    /// no text is named in brackets, or by its address.
    /// </summary>
    internal static string Words(JsonElement content) => content.ValueKind switch
    {
        JsonValueKind.String => Text(content) ?? "",
        JsonValueKind.Array => string.Join("\n", Items(content).Select(Words).Where(words => words.Length > 0)),
        JsonValueKind.Object => Text(content, "type") switch
        {
            "image" or "localImage" or "input_image" or "inputImage" => "[Image]",
            "audio" or "localAudio" or "input_audio" or "inputAudio" => "[Audio]",
            "document" => "[Document]",
            "resource_link" => Text(content, "uri") ?? "[Resource]",
            "resource" => Text(Property(content, "resource"), "text") ?? Text(Property(content, "resource"), "uri") ?? "[Resource]",
            _ => Text(content, "text") ?? ""
        },
        _ => ""
    };
}
