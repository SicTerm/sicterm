namespace Sic.Core.State;

internal interface IJsonStateMigration
{
    void Migrate(System.Text.Json.JsonElement saved);
}

public sealed class JsonStateStore<T>(string path) where T : class
{
    public string FilePath { get; } = Path.GetFullPath(path);
    private static readonly System.Text.Json.JsonSerializerOptions Options = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true
    };

    /// <summary>
    /// The file's state, or <paramref name="createDefault"/>'s when there is no file. A file that is there and cannot be read
    /// throws <see cref="StateFileException"/>, naming where and what, and is left as it is.
    /// </summary>
    public T Load(Func<T> createDefault)
    {
        if (!File.Exists(FilePath)) return createDefault();
        string text;
        try { text = File.ReadAllText(FilePath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new StateFileException(FilePath, exception.Message, inner: exception);
        }
        try
        {
            var state = System.Text.Json.JsonSerializer.Deserialize<T>(text, Options)
                ?? throw new StateFileException(FilePath, "The file holds null.");
            if (state is IJsonStateMigration migration)
            {
                using var file = System.Text.Json.JsonDocument.Parse(text, new() { CommentHandling = Options.ReadCommentHandling, AllowTrailingCommas = Options.AllowTrailingCommas });
                migration.Migrate(file.RootElement);
            }
            return state;
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw StateFileException.FromJson(FilePath, exception);
        }
    }

    public void Save(T value) => Write(Serialize(value));

    /// <summary>Writes a file that is not there yet, whole or not at all.</summary>
    /// <exception cref="IOException">One is there, also one another writer has put there in the same moment: it stays as it is.</exception>
    public void SaveNew(T value) => Write(Serialize(value), overwrite: false);

    /// <summary>The file's text for <paramref name="value"/>, taken on the thread that owns the value so <see cref="Write"/> can run on another.</summary>
    public byte[] Serialize(T value) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, Options);

    /// <summary>Writes the serialized text to the file atomically: a temporary file beside it, flushed to disk, then moved into place.</summary>
    public void Write(byte[] serialized) => Write(serialized, overwrite: true);

    private void Write(byte[] serialized, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(serialized);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
