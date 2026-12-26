using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sic.Core.Sessions;

namespace Sic.Core.Teams;

/// <summary>
/// What the user last did in Claude Code's conversations, by their transcripts (<see cref="LeadUser"/>): when a turn was stopped, and when they wrote. The whole transcript is read once, as that
/// may be far behind a lead that was woken for hours, and then only what was added. So it holds over a restart of SicTerm too. Thread-safe.
/// </summary>
public sealed partial class ClaudeUserLog
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Log> _logs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>By <paramref name="path"/>'s records as they are now. One that cannot be read now stands as it was.</summary>
    public LeadUser Of(string path)
    {
        lock (_gate)
        {
            var log = _logs.TryGetValue(path, out var known) ? known : _logs[path] = new();
            log.Read(path);
            return log.User;
        }
    }

    /// <summary>The whole of the record a hook that wakes leaves (Claude Code 2.1.358, December 24, 2026): the event the hook was of, and what it said.</summary>
    [GeneratedRegex(@"\A<task-notification>\n<summary>Stop hook feedback</summary>\n</task-notification>\n<system-reminder>\nStop hook blocking error from command ""[A-Za-z]+(?::[a-z]+)?"": (.+)\n</system-reminder>\z", RegexOptions.CultureInvariant)] private static partial Regex Woken();

    private sealed class Log
    {
        private long _read;
        private DateTimeOffset _last;
        /// <summary>This Claude Code says whose a message is.</summary>
        private bool _tells;
        /// <summary>The wakes the conversation has had: one that comes again is quoted.</summary>
        private readonly HashSet<string> _wakes = new(StringComparer.Ordinal);

        public LeadUser User { get; private set; }

        public void Read(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                if (stream.Length < _read)
                {
                    (_read, _last, _tells, User) = (0, default, false, default);
                    _wakes.Clear();
                }
                stream.Position = _read;
                var (line, buffer) = (new MemoryStream(), new byte[1 << 16]);
                for (int count; (count = stream.Read(buffer)) > 0;)
                {
                    var from = 0;
                    for (int end; (end = Array.IndexOf(buffer, (byte)'\n', from, count - from)) >= 0; from = end + 1)
                    {
                        line.Write(buffer, from, end - from);
                        // A record still being written has no end, and is read whole the next time.
                        _read += line.Length + 1;
                        Take(line.GetBuffer().AsSpan(0, (int)line.Length));
                        line.SetLength(0);
                    }
                    line.Write(buffer, from, count - from);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        private void Take(ReadOnlySpan<byte> line)
        {
            // Most of a transcript is replies and tools' output: only a record that may tell is parsed.
            if (line.IndexOf("\"user\""u8) < 0) return;
            try
            {
                using var document = JsonDocument.Parse(Encoding.UTF8.GetString(line));
                var row = document.RootElement;
                if (row.ValueKind != JsonValueKind.Object || TranscriptReader.Property(row, "isSidechain").ValueKind == JsonValueKind.True) return;
                if (DateTimeOffset.TryParse(TranscriptReader.Text(row, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) _last = at;
                switch (TranscriptTail.ClaudeUserSays(row))
                {
                    case ClaudeUserRecord.Stopped: User = User with { StoppedAt = _last }; break;
                    case ClaudeUserRecord.Human: _tells = true; Wrote(); break;
                    // An older Claude Code names nobody. Where one does, a message it names nobody for was not shown to be the user's.
                    case ClaudeUserRecord.Unnamed when !_tells: Wrote(); break;
                    case ClaudeUserRecord.Note when Clicked(row): Wrote(); break;
                }
            }
            catch (JsonException) { }
        }

        private void Wrote() => User = new(null, _last);

        /// <summary>The wake of a click as it came: the record of the hook that woke the lead, whole and word for word, and for the first time. What quotes one, a hook, a task or the rules, is none.</summary>
        private bool Clicked(JsonElement row)
        {
            if (Woken().Match(TranscriptReader.Text(TranscriptReader.Property(row, "message"), "content") ?? "") is not { Success: true } woken) return false;
            var said = woken.Groups[1].Value;
            return said.StartsWith(LeadWaiters.NoError, StringComparison.Ordinal) && WakeMessage.Of(said[LeadWaiters.NoError.Length..]) is { } wake && _wakes.Add(wake.Id) && wake.Pressed;
        }
    }
}

/// <summary>What a record of a Claude Code conversation says of its user (<see cref="TranscriptTail.ClaudeUserSays"/>).</summary>
internal enum ClaudeUserRecord
{
    /// <summary>Nothing.</summary>
    None,
    /// <summary>They stopped a turn.</summary>
    Stopped,
    /// <summary>They wrote, and Claude Code says that it was a person.</summary>
    Human,
    /// <summary>Someone's words, with no word on whose.</summary>
    Unnamed,
    /// <summary>Something put in that is not theirs: a hook's feedback, a scheduled task's prompt.</summary>
    Note
}
