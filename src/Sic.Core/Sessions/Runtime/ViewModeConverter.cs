using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sic.Core.Sessions.Runtime;

/// <summary>A <see cref="ViewMode"/> as its word. Whatever else the file has there is a terminal, and the rest of the file is read as ever (<see cref="ViewModes.Parse"/>).</summary>
public sealed class ViewModeConverter : JsonConverter<ViewMode>
{
    public override bool HandleNull => true;

    public override ViewMode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) { reader.Skip(); return ViewMode.Terminal; }
        // Text whose escapes are half a character.
        try { return ViewModes.Parse(reader.GetString()); }
        catch (InvalidOperationException) { return ViewMode.Terminal; }
    }

    public override void Write(Utf8JsonWriter writer, ViewMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value == ViewMode.App ? nameof(ViewMode.App) : nameof(ViewMode.Terminal));
}
