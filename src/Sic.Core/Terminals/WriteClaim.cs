namespace Sic.Core.Terminals;

/// <summary>
/// A write that whoever asked for it may still give up while it waits (<see cref="ConPtySession.WriteInputClaimedAsync"/>). Either it is given up, and
/// not a byte of it is ever written, or it is taken to be written, and can no longer be given up: one of the two, whichever is first. Safe from any thread.
/// </summary>
public sealed class WriteClaim
{
    private const int Open = 0, Taken = 1, Dropped = 2;
    private int _state;
    private readonly TaskCompletionSource _givenUp = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gives the write up. False when it was already taken: its bytes may be with the program.</summary>
    public bool GiveUp()
    {
        if (Interlocked.CompareExchange(ref _state, Dropped, Open) == Taken) return false;
        _givenUp.TrySetResult();
        return true;
    }

    /// <summary>Ends once the write is given up.</summary>
    internal Task GivenUp => _givenUp.Task;

    /// <summary>Right before the first byte: whether the write may go.</summary>
    internal bool Take() => Interlocked.CompareExchange(ref _state, Taken, Open) == Open;
}
