namespace Runwick.Harness.Timing;

/// <summary>Reconstruct scheduled demand at each whole second after a steady run drains.
/// An offer belongs to the first cutoff strictly after its due time. A settlement
/// at the cutoff counts as finished. Unfulfilled offers stay outstanding.</summary>
public sealed class OfferBacklog(int seconds, long frequency)
{
    readonly int[] _changes = new int[seconds];
    readonly double[] _oldestMs = new double[seconds];
    int _covered;
    long _lastDue;

    /// <summary>Supply ticks relative to the beginning of the run, in schedule order.</summary>
    public void Add(long due, long? settled)
    {
        if (due < _lastDue || settled < due)
        {
            throw new ArgumentOutOfRangeException(nameof(due));
        }

        _lastDue = due;
        var first = due / frequency;
        if (first >= _changes.Length)
        {
            return;
        }

        var end = settled is { } at ? Math.Min(_changes.Length, Math.Max(first, (at - 1) / frequency)) : _changes.Length;
        _changes[first]++;
        if (end < _changes.Length)
        {
            _changes[end]--;
        }

        // The first outstanding offer covering a cutoff is its oldest. Since
        // due times never decrease, no later offer can fill an earlier gap.
        for (var i = Math.Max(first, _covered); i < end; i++)
        {
            _oldestMs[i] = ((i + 1) * frequency - due) * 1000d / frequency;
        }

        _covered = Math.Max(_covered, (int)end);
    }

    public IEnumerable<int> Counts()
    {
        var pending = 0;
        foreach (var delta in _changes)
        {
            pending += delta;
            yield return pending;
        }
    }

    public IReadOnlyList<double> OldestMs => _oldestMs;
}
