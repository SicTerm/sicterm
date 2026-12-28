namespace Sic.Core.Shell;

/// <summary>One timed stretch of a live smoke run: a section, a part of one, or the run's own steps between sections.</summary>
/// <param name="Name">The section's name (<see cref="SmokeSections"/>), "parent/part" for a part of one, or what the steps were.</param>
/// <param name="Kind"><see cref="SmokeTimings.Section"/>, <see cref="SmokeTimings.Part"/> or <see cref="SmokeTimings.Steps"/>.</param>
/// <param name="Milliseconds">How long it took.</param>
/// <param name="Passed">False when it ended on an exception, or on a result that says it did not hold.</param>
public sealed record SmokePhase(string Name, string Kind, long Milliseconds, bool Passed);

/// <summary>
/// The timeline of a live smoke run, written into its report (terminal-smoke.json) so that how long each section took, and what a
/// change saved, can be read from any run. Top-level sections are timed back to back with the run's own steps between them, so the
/// phases add up to the run; a section inside another is timed as a part of it and leaves that timeline alone. Not thread-safe: the
/// smoke runs its sections one after another on the window's thread.
/// </summary>
public sealed class SmokeTimings
{
    public const string Section = "section", Part = "part", Steps = "steps";

    private readonly Func<long> _now;
    private readonly long _start;
    private readonly List<SmokePhase> _phases = [];
    private readonly Stack<string> _open = new();
    private long _cursor;

    /// <param name="milliseconds">The clock, in milliseconds; <see cref="Environment.TickCount64"/> when null.</param>
    public SmokeTimings(Func<long>? milliseconds = null)
    {
        _now = milliseconds ?? (() => Environment.TickCount64);
        _start = _cursor = _now();
    }

    public IReadOnlyList<SmokePhase> Phases => _phases;

    /// <summary>From the start of the run until now.</summary>
    public long TotalMilliseconds => _now() - _start;

    /// <summary>
    /// The run's own steps since the last phase ended, named <paramref name="name"/>: kept only when they took any time, and only at
    /// the top level (inside a section they are that section's).
    /// </summary>
    public void Mark(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_open.Count > 0) return;
        var now = _now();
        if (now > _cursor) _phases.Add(new(name, Steps, now - _cursor, true));
        _cursor = now;
    }

    /// <summary>Times <paramref name="run"/> as the section <paramref name="name"/>, or as a part of the section it runs in.</summary>
    public async Task SectionAsync(string name, Func<Task> run)
    {
        ArgumentNullException.ThrowIfNull(run);
        await SectionAsync(name, async () => { await run().ConfigureAwait(true); return true; }).ConfigureAwait(true);
    }

    /// <summary>
    /// How each of <paramref name="sections"/> has come out, by its own checks alone: true when every phase of that name passed, at the top or as a part of another section,
    /// however that one ended. One that has not ended is left out.
    /// </summary>
    public IReadOnlyDictionary<string, bool> Outcomes(IEnumerable<string> sections)
    {
        var outcomes = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var section in sections)
            if (_phases.Where(phase => phase.Kind != Steps && (phase.Name == section || phase.Name.EndsWith("/" + section, StringComparison.Ordinal))).ToList() is { Count: > 0 } own)
                outcomes[section] = own.All(phase => phase.Passed);
        return outcomes;
    }

    /// <summary>Times <paramref name="run"/> as the section <paramref name="name"/>, or as a part of the section it runs in, and returns its result.</summary>
    public Task<T> SectionAsync<T>(string name, Func<Task<T>> run) => SectionAsync(name, run, _ => true);

    /// <summary>As the other, for a check that returns what it found instead of throwing: it passed only if <paramref name="held"/> says so of the result.</summary>
    public async Task<T> SectionAsync<T>(string name, Func<Task<T>> run, Func<T, bool> held)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(held);
        var top = _open.Count == 0;
        // The steps before a top-level section are the run's own, kept under the section they led to.
        if (top) Mark("before " + name);
        var label = top ? name : _open.Peek() + "/" + name;
        var began = _now();
        _open.Push(label);
        var passed = false;
        try
        {
            // The window's thread is kept: the smoke's checks touch its controls.
            var result = await run().ConfigureAwait(true);
            passed = held(result);
            return result;
        }
        finally
        {
            _open.Pop();
            var ended = _now();
            _phases.Add(new(label, top ? Section : Part, ended - began, passed));
            if (top) _cursor = ended;
        }
    }
}
