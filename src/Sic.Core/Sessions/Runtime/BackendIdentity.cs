namespace Sic.Core.Sessions.Runtime;

/// <summary>What a session runs through: a pseudoconsole, or an agent's own protocol.</summary>
public enum BackendKind { ConPty, Codex, Acp }

/// <summary>
/// One process, or one connection where there is no process of this PC's to name. <paramref name="Instance"/> is new with each, since Windows gives a
/// process id out again.
/// </summary>
/// <param name="Pid">Its process id; null while it has none, or none that can be told.</param>
public readonly record struct ProcessKey(Guid Instance, int? Pid, DateTimeOffset StartedAt);

/// <summary>What a session runs on now.</summary>
/// <param name="EngineSessionId">The conversation as the agent itself names it; null while that is not known.</param>
public readonly record struct BackendIdentity(BackendKind Kind, ProcessKey Process, string? EngineSessionId);
