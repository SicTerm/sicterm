using System.Text;

namespace Sic.Core.Terminals;

public static class WindowsCommandLine
{
    /// <summary>
    /// A command line for CreateProcess that a program reads back as <paramref name="arguments"/>. The program is always quoted; an
    /// argument only when it needs to be (<see cref="FormatArgument"/>).
    /// </summary>
    public static string Build(string executable, IEnumerable<string> arguments)
    {
        var line = new StringBuilder(QuoteArgument(executable));
        foreach (var argument in arguments) line.Append(' ').Append(FormatArgument(argument));
        return line.ToString();
    }

    /// <summary>
    /// The argument as it is when it is a plain word, a switch, an identifier or a path of plain characters, and quoted otherwise.
    /// Windows programs take both for the same, but for those that read their command line themselves: <c>wsl.exe</c> does not know
    /// <c>"-d"</c> for its switch, and hands it to the distribution's shell as a command.
    /// </summary>
    public static string FormatArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        return IsPlain(argument) ? argument : QuoteArgument(argument);
    }

    /// <summary>Letters, digits and <c>- _ . / \ :</c> alone: nothing any program or shell on the way gives a meaning of its own. An empty argument needs its quotes to be one.</summary>
    private static bool IsPlain(string argument) => argument.Length > 0 && argument.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '\\' or ':');

    public static string QuoteArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Contains('\0'))
        {
            throw new ArgumentException("Windows arguments cannot contain NUL characters.", nameof(argument));
        }

        var result = new StringBuilder();
        result.Append('"');
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                result.Append('\\', backslashes * 2 + 1);
                result.Append('"');
            }
            else
            {
                result.Append('\\', backslashes);
                result.Append(character);
            }
            backslashes = 0;
        }
        result.Append('\\', backslashes * 2);
        result.Append('"');
        return result.ToString();
    }
}
