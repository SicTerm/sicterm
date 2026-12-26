using Sic.Core.Agents;
using Sic.Core.Teams;

namespace Sic.Core.Consult;

/// <summary>
/// The file a second opinion starts from, where it is written and the line that points at it: outside every repository, in a folder of its own under a
/// name nobody can know beforehand, with the checks a sub-agent's brief has (<see cref="TaskFiles"/>). It goes once the first answer is in,
/// and nothing else goes with it.
/// </summary>
public static class ConsultFiles
{
    /// <summary>Writes the file on this PC.</summary>
    /// <param name="question">What was typed, for the pointer.</param>
    /// <param name="nonce">What the answer will be known by.</param>
    public static TaskFile Write(string folder, ConsultPacket packet, string? question, string nonce)
    {
        var path = TaskFiles.WriteBody(folder, ConsultPacket.FileName(nonce), packet.Body);
        return new(path, nonce, ConsultPacket.Pointer(path, question));
    }

    /// <summary>Writes it on a Linux host, in the pane's own folder there. The pointer is on the agent's command line, which every user there can read, so it does not say what is asked.</summary>
    public static async Task<TaskFile> WriteAsync(TeamHost host, string pane, string tool, ConsultPacket packet, string nonce, CancellationToken cancellationToken = default)
    {
        var path = await host.WriteFileAsync(pane, ConsultPacket.FileName(nonce), packet.Body, linked: tool == "codex", cancellationToken).ConfigureAwait(false);
        return new(path, nonce, ConsultPacket.Pointer(path));
    }

    /// <summary>
    /// Removes the file <see cref="Write"/> wrote for <paramref name="nonce"/>, with the word of OpenCode's plugin beside it and the folder. A folder that does not
    /// hold that file, or holds anything else, is left as it is, whatever name was saved.
    /// </summary>
    /// <returns>Whether it is gone.</returns>
    public static bool Drop(string folder, string nonce) =>
        SavedTeam.IsMarker(nonce) && TaskFiles.Drop(folder, ConsultPacket.FileName(nonce), OpenCodeStart.WordName(nonce));

    /// <summary>The same by the name that was saved (<see cref="SavedConsult.Folder"/>).</summary>
    public static bool Drop(string tool, string dataDirectory, string tempDirectory, string name, string nonce) =>
        TaskFiles.IsChildFolderName(name) && Drop(TaskFiles.ChildFolder(AgentAdapters.Of(tool), dataDirectory, tempDirectory, name), nonce);

    /// <summary>What lets the agent read the file without asking, where it asks: Claude Code's rule for that folder alone. Another option has to follow it.</summary>
    public static string[] ReadOptions(string tool, string folder, bool linux = false) =>
        tool != "claude" ? [] : ["--allowedTools", linux ? TaskFiles.ClaudeReadRuleAt(folder) : TaskFiles.ClaudeReadRule(folder)];
}
