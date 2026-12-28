namespace Sic.Core.Sessions.Runtime;

/// <summary>One run of an agent in a pane: the pane's live id, and which start in it this is. A restart in the same pane is another generation.</summary>
public readonly record struct RunKey(string LiveId, long Generation);

/// <summary>
/// The conversation a run is in, as of one <see cref="IdentityRevision"/>: it goes up each time the run is found to be in another
/// conversation (a clear, a resume inside the agent), so what was read of the one before is never taken for the one there now.
/// </summary>
public readonly record struct SessionStamp(RunKey Run, long IdentityRevision);
