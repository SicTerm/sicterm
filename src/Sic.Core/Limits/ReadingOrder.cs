namespace Sic.Core.Limits;

/// <summary>
/// The order of the readings of one thing that is read again before the last read of it is done, so that a slow read never puts back what a later
/// one has replaced. Each read takes a number as it begins, and is shown only while nothing that began after it was. For one thread.
/// </summary>
public sealed class ReadingOrder
{
    private long _begun, _shown;

    /// <summary>A read begins; the number is what it is shown under.</summary>
    public long Begin() => ++_begun;

    /// <summary>Whether something that began after the read <paramref name="number"/> was shown.</summary>
    public bool IsLate(long number) => number < _shown;

    /// <summary>The read <paramref name="number"/> is done; true when it is to be shown, which it then counts as.</summary>
    public bool Take(long number)
    {
        if (IsLate(number)) return false;
        _shown = number;
        return true;
    }

    /// <summary>Something is shown that was not read for: every read under way is late.</summary>
    public void Supersede() => _shown = Begin();
}
