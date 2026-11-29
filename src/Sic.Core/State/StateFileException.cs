namespace Sic.Core.State;

/// <summary>
/// A state file (settings.json, layout.json) that is there and cannot be read: invalid JSON, a value of the wrong type, or a
/// file of another version. The file is left as it is, so nothing in it is lost; <see cref="Notice"/> is what the launch shows
/// before it ends (Program.cs), since a window built on defaults would write them over the file at its first save.
/// </summary>
public sealed class StateFileException(string filePath, string problem, long? line = null, long? position = null, string? where = null, Exception? inner = null)
    : IOException("The saved state is invalid and has been preserved: " + filePath + " (" + problem + ")", inner)
{
    public string FilePath { get; } = filePath;

    /// <summary>What is wrong, in the reader's words, without the location it gives at its end.</summary>
    public string Problem { get; } = problem;

    /// <summary>One-based, where the reader stopped.</summary>
    public long? Line { get; } = line;

    /// <summary>One-based, in bytes from the start of <see cref="Line"/>.</summary>
    public long? Position { get; } = position;

    /// <summary>The setting the reader was in, such as CloseAndMinimize or Tabs[0].Title; null at the top of the file.</summary>
    public string? Where { get; } = where;

    /// <summary>From the JSON reader's failure, its location turned into one-based numbers and the setting's name.</summary>
    public static StateFileException FromJson(string filePath, System.Text.Json.JsonException exception)
    {
        var problem = exception.Message;
        // The reader ends its message with " Path: $.Name | LineNumber: 2 | BytePositionInLine: 30.", said here in numbers.
        var tail = problem.IndexOf(" Path: ", StringComparison.Ordinal);
        if (tail < 0) tail = problem.IndexOf(" LineNumber: ", StringComparison.Ordinal);
        if (tail > 0) problem = problem[..tail];
        var where = exception.Path is { Length: > 1 } path && path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : null;
        return new StateFileException(filePath, problem.Trim(), exception.LineNumber + 1, exception.BytePositionInLine + 1, where, exception);
    }

    /// <summary>
    /// The message box's text: which file, where in it and what, and that it was not changed. For example: "SicTerm could not
    /// read its settings file and did not start." then the path, then "Line 3, position 25 (CloseAndMinimize): The JSON value
    /// could not be converted to System.String." then "The file has not been changed."
    /// </summary>
    public string Notice
    {
        get
        {
            var name = Path.GetFileName(FilePath);
            var kind = name.Equals("settings.json", StringComparison.OrdinalIgnoreCase) ? "settings file"
                : name.Equals("layout.json", StringComparison.OrdinalIgnoreCase) ? "layout file" : "file " + name;
            var at = Line is { } line ? "Line " + line + (Position is { } position ? ", position " + position : "") + (Where is { } where ? " (" + where + ")" : "") + ": " : "";
            return "SicTerm could not read its " + kind + " and did not start." + Environment.NewLine + Environment.NewLine
                + FilePath + Environment.NewLine + at + Problem + Environment.NewLine + Environment.NewLine
                + "The file has not been changed.";
        }
    }
}
