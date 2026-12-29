namespace Sic.App;

/// <summary>
/// Whether this SicTerm offers panes an app view at all. Off unless asked for at launch, with <see cref="Option"/> or <see cref="Variable"/> set to 1: the view is still being
/// built, and nothing in SicTerm tells of the switch. While it is off every pane is its terminal, whatever view was saved for it, and what was saved stays as it is.
/// Set at launch and read on the window's thread. Knows nothing of the window, so that the tests can run it.
/// </summary>
internal static class AppModeGate
{
    internal const string Option = "--enable-app-mode", Variable = "SICTERM_APP_MODE";

    internal static bool IsOn { get; private set; }

    /// <summary>Whether a launch asks for it. A smoke run never does, so that it checks what users have on a developer's PC too; it turns the gate on where it needs it (<see cref="Hold"/>).</summary>
    internal static bool Asked(bool option, string? variable, bool smoke) => !smoke && (option || variable?.Trim() == "1");

    /// <summary>Sets it for the run, before the window is made.</summary>
    internal static void Launch(bool on) => IsOn = on;

    /// <summary>For the smoke and the tests: on or off until what is returned is disposed, and then as it was.</summary>
    internal static IDisposable Hold(bool on)
    {
        var held = new Held(IsOn);
        IsOn = on;
        return held;
    }

    private sealed class Held(bool before) : IDisposable
    {
        private bool _over;

        public void Dispose()
        {
            if (_over) return;
            _over = true;
            IsOn = before;
        }
    }
}
