namespace Sic.Core.Terminals;

/// <summary>
/// What became of a guarded write (<see cref="ConPtySession.WriteInputGuardedAsync"/>): refused before a byte went (the session
/// had stopped, or its guard no longer held inside the input gate); written and flushed in full; failed while writing, so how
/// much the program received is not known (<see cref="Uncertain"/>); or written in full but its flush failed, so the program may
/// well have received every byte (<see cref="FlushFailed"/>).
/// </summary>
public enum GuardedWrite { RejectedBeforeWrite, Written, Uncertain, FlushFailed }
