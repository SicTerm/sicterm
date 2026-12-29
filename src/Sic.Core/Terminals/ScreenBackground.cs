using System.Text.Json;

namespace Sic.Core.Terminals;

/// <summary>
/// The page's <c>background</c> message (terminal.ts, followScreen): the background a program set for itself, as #rrggbb, or
/// null once the palette's is back.
/// </summary>
public static class ScreenBackground
{
    /// <summary>
    /// The background the terminal now shows, as RRGGBB: the message's color, or <paramref name="palette"/> for an explicit null.
    /// Null for a message that says neither, which changes nothing: a color that cannot be read is no reason to fail a live pane.
    /// </summary>
    public static string? Read(JsonElement message, string palette)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("color", out var color)) return null;
        if (color.ValueKind == JsonValueKind.Null) return palette;
        return color.ValueKind == JsonValueKind.String && color.GetString() is { Length: 7 } hex && hex[0] == '#' && hex.Skip(1).All(char.IsAsciiHexDigit) ? hex[1..] : null;
    }
}
