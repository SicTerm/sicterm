namespace Sic.Core.Terminals;

/// <summary>
/// What of a terminal's page still counts while another view of its pane lies over it. The user does nothing there then: a press, a key or a drop that comes was
/// under way as it was covered, and would reach a program they no longer see. What the terminal itself says goes on, its answers to the program's questions
/// among it, or the program would wait for them.
/// </summary>
public static class CoveredInput
{
    /// <param name="type">The kind of the page's message.</param>
    /// <param name="fromUser">For <c>input</c>, whether the user made it; no other kind goes by it. Text the host itself had the page make is not the user's.</param>
    public static bool Counts(string? type, bool fromUser) => type switch
    {
        "pointer-down" or "program-click" or "link" or "drop" or "contextmenu" or "shortcut" or "too-large" or "focus-input" => false,
        "input" => !fromUser,
        _ => true
    };
}
