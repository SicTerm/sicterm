namespace Sic.Core.Teams;

/// <summary>
/// Keeps one prompt the lead is to be told of (<see cref="ChildTurns.Attention"/>) for one answer, until it is disposed. It is of that prompt alone: another that has come in its place
/// meanwhile is not told by it.
/// </summary>
public sealed class AttentionHold : IDisposable
{
    private readonly IDisposable _reserved;

    internal AttentionHold(string turn, string key, IDisposable reserved) => (Turn, Key, _reserved) = (turn, key, reserved);

    /// <summary>The turn the prompt is in.</summary>
    public string Turn { get; }

    /// <summary>The prompt, by a key no other of the sub-agent's has.</summary>
    public string Key { get; }

    public void Dispose() => _reserved.Dispose();
}
