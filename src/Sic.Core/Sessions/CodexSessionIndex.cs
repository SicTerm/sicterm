using System.Text.Json;

namespace Sic.Core.Sessions;

/// <summary>
/// Codex's own names for its threads: <c>session_index.jsonl</c> in its home, a line per naming or renaming
/// (<c>{"id":"…","thread_name":"…","updated_at":"…"}</c>), the last non-empty name of an id being the one that stands. Read only:
/// the file is opened so Codex can go on writing, renaming or deleting it, and a line that does not parse is passed over.
/// </summary>
public static class CodexSessionIndex
{
    public const string FileName = "session_index.jsonl";

    /// <summary>Each thread's name by session id; empty when the file is missing or cannot be read.</summary>
    public static IReadOnlyDictionary<string, string> Read(string codexHistoryDirectory)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(codexHistoryDirectory, FileName);
        try
        {
            if (!File.Exists(path)) return names;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 } sessionId) continue;
                    if (!root.TryGetProperty("thread_name", out var name) || name.ValueKind != JsonValueKind.String) continue;
                    var threadName = name.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(threadName) && !threadName.Any(char.IsControl)) names[sessionId] = threadName;
                }
                catch (JsonException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return names;
    }

    /// <summary>The session id at the end of a rollout's file name (<c>rollout-&lt;local time&gt;-&lt;id&gt;.jsonl</c>), or null.</summary>
    public static string? SessionIdOf(string rolloutPath)
    {
        var name = Path.GetFileNameWithoutExtension(rolloutPath);
        if (name.Length < 36) return null;
        var id = name[^36..];
        return Guid.TryParse(id, out _) ? id : null;
    }
}
