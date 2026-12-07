namespace Runwick.Worker;

/// <summary>Local monotonic time (05 §11.1): every engine deadline is a span since engine start, never wall time.</summary>
internal sealed class EngineClock(TimeProvider time)
{
    readonly long _origin = time.GetTimestamp();

    public TimeProvider Time => time;

    public TimeSpan Now => time.GetElapsedTime(_origin);

    public DateTimeOffset WallNow => time.GetUtcNow();

    /// <summary>Wall NotAfter for a command: whole milliseconds, as receipts compare them.</summary>
    public DateTimeOffset NotAfter(TimeSpan lifetime) =>
        DateTimeOffset.FromUnixTimeMilliseconds((time.GetUtcNow() + lifetime).ToUnixTimeMilliseconds());

    public Task Delay(TimeSpan delay, CancellationToken ct) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, time, ct);

    /// <summary>A token cancelled after <paramref name="delay"/> on this clock.</summary>
    public CancellationTokenSource After(TimeSpan delay) => new(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, time);

    /// <summary>value × (1 + u), u uniform in [−fraction, +fraction] (idle backoff, cooldowns).</summary>
    public static TimeSpan Jitter(TimeSpan value, double fraction = WorkerSettings.JitterFraction) =>
        TimeSpan.FromTicks(Math.Max(1, (long)(value.Ticks * (1 + ((Random.Shared.NextDouble() * 2) - 1) * fraction))));

    /// <summary>Uniform in [min, max].</summary>
    public static TimeSpan Uniform(TimeSpan min, TimeSpan max) =>
        max <= min ? min : min + TimeSpan.FromTicks((long)(Random.Shared.NextDouble() * (max - min).Ticks));

    /// <summary>Control retry backoff: nominal initial·2^attempt capped at max, equal jitter (06 F-7).</summary>
    public static TimeSpan ControlBackoff(int attempt, TimeSpan initial, TimeSpan max)
    {
        var nominal = attempt >= 30 ? max : TimeSpan.FromTicks(Math.Min(max.Ticks, initial.Ticks << Math.Max(0, attempt)));
        return Uniform(nominal / 2, nominal);
    }
}

/// <summary>
/// One pool's local capacity (05 §4): a locked counter of outstanding idempotent tickets and a target. A ticket is
/// acquired before a Reserve is created and released exactly once when its holder retires. <paramref name="ahead"/> extra tickets
/// may be held beyond the target by jobs claimed ahead of a free run slot (05 §9.8); 0 unless <c>ClaimAhead</c> is set.
/// </summary>
internal sealed class LocalCapacityGate(int target, int ahead = 0)
{
    readonly Lock _lock = new();
    int _outstanding;
    bool _open = true;

    public int Target { get; private set; } = target;

    /// <summary>Tickets allowed beyond <see cref="Target"/> for claim ahead (05 §9.8).</summary>
    public int Ahead => ahead;

    public int Outstanding
    {
        get
        {
            lock (_lock)
            {
                return _outstanding;
            }
        }
    }

    /// <summary>Raised after a ticket is released (refill wake).</summary>
    public event Action? Released;

    /// <summary>Raised with the new outstanding count after every acquire and release (occupancy integration, 11 §3.1).</summary>
    public event Action<int>? OutstandingChanged;

    /// <summary>
    /// Changes the target (11 §3.5). A reduction only stops refill: outstanding tickets are never revoked and may
    /// exceed the new target until their holders retire.
    /// </summary>
    public void SetTarget(int target)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(target);
        lock (_lock)
        {
            Target = target;
        }
    }

    public CapacityTicket? TryAcquire()
    {
        CapacityTicket ticket;
        int outstanding;
        lock (_lock)
        {
            if (!_open || _outstanding >= Target + ahead)
            {
                return null;
            }

            _outstanding++;
            ticket = new CapacityTicket(this);
            outstanding = _outstanding;
        }

        OutstandingChanged?.Invoke(outstanding);
        return ticket;
    }

    /// <summary>Closes acquisition (drain); outstanding tickets stay held until their holders retire.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _open = false;
        }
    }

    internal void Release(bool refill)
    {
        int outstanding;
        lock (_lock)
        {
            _outstanding--;
            outstanding = _outstanding;
        }

        OutstandingChanged?.Invoke(outstanding);
        if (refill)
        {
            Released?.Invoke();
        }
    }
}

/// <summary>An idempotent ticket: a second release is a no-op.</summary>
internal sealed class CapacityTicket(LocalCapacityGate gate)
{
    int _released;

    public bool IsReleased => Volatile.Read(ref _released) == 1;

    /// <summary>
    /// Hands the slot to a new ticket (finish-and-claim, 05 §12.7): this one then counts as released without freeing the slot, so its
    /// holder's later release is a no-op. Null when it was already released.
    /// </summary>
    public CapacityTicket? Transfer() => Interlocked.Exchange(ref _released, 1) == 0 ? new CapacityTicket(gate) : null;

    /// <summary>Released by a retiring holder: raises the refill wake.</summary>
    public void Release() => Release(refill: true);

    /// <summary>
    /// Returned unused by the opportunity loop (no reservation came of it): no refill wake, which would otherwise end
    /// the loop's own idle backoff at once and turn an idle pool into a probe loop.
    /// </summary>
    public void Return() => Release(refill: false);

    void Release(bool refill)
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            gate.Release(refill);
        }
    }
}

/// <summary>Arbiter priorities (05 §6 rule 3): resolution, Finish/Release, Begin, Renew. Lower is served first.</summary>
internal static class ControlPriority
{
    public const int Resolution = 0;
    public const int Settlement = 1;
    public const int Begin = 2;
    public const int Renew = 3;
}

/// <summary>
/// A counted gate whose waiters are served by priority, then arrival. With capacity 1 it is the per-attempt control
/// arbiter (05 §6); with larger capacities it bounds an I/O class (05 §18). A slot is held until disposed, i.e.
/// until the provider task terminated; it is never freed early because a wait timed out.
/// </summary>
internal sealed class PriorityGate(int capacity)
{
    readonly Lock _lock = new();
    readonly List<(int Priority, long Sequence, TaskCompletionSource<Slot> Waiter)> _waiters = [];
    long _sequence;
    int _held;

    public int Held
    {
        get
        {
            lock (_lock)
            {
                return _held;
            }
        }
    }

    public int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _waiters.Count;
            }
        }
    }

    /// <summary>When the oldest current holder acquired its slot (arbiter-blocked detection).</summary>
    public long HeldSinceTimestamp { get; private set; }

    public Task<Slot> AcquireAsync(int priority, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_held < capacity && _waiters.Count == 0)
            {
                _held++;
                HeldSinceTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                return Task.FromResult(new Slot(this));
            }

            var tcs = new TaskCompletionSource<Slot>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((priority, _sequence++, tcs));
            if (!ct.CanBeCanceled)
            {
                return tcs.Task;
            }

            // The registration is disposed once the wait ends: long-lived stop tokens must not accumulate callbacks.
            var registration = ct.Register(() =>
            {
                bool removed;
                lock (_lock)
                {
                    removed = _waiters.RemoveAll(w => w.Waiter == tcs) > 0;
                }

                if (removed)
                {
                    tcs.TrySetCanceled(ct);
                }
            });
            return WaitAsync(tcs.Task, registration);
        }
    }

    /// <summary>
    /// A slot only when one is free now and nobody is waiting (the same condition under which
    /// <see cref="AcquireAsync"/> completes synchronously); otherwise null, without queueing.
    /// </summary>
    public Slot? TryAcquire()
    {
        lock (_lock)
        {
            if (_held < capacity && _waiters.Count == 0)
            {
                _held++;
                HeldSinceTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                return new Slot(this);
            }

            return null;
        }
    }

    static async Task<Slot> WaitAsync(Task<Slot> wait, CancellationTokenRegistration registration)
    {
        try
        {
            return await wait.ConfigureAwait(false);
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    void Free()
    {
        TaskCompletionSource<Slot>? next = null;
        lock (_lock)
        {
            if (_waiters.Count == 0)
            {
                _held--;
                return;
            }

            var best = 0;
            for (var i = 1; i < _waiters.Count; i++)
            {
                if (_waiters[i].Priority < _waiters[best].Priority
                    || (_waiters[i].Priority == _waiters[best].Priority && _waiters[i].Sequence < _waiters[best].Sequence))
                {
                    best = i;
                }
            }

            next = _waiters[best].Waiter;
            _waiters.RemoveAt(best);
            HeldSinceTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        // The slot passes directly to the chosen waiter (held count unchanged).
        next.TrySetResult(new Slot(this));
    }

    internal sealed class Slot(PriorityGate owner) : IDisposable
    {
        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Free();
            }
        }
    }
}

/// <summary>A capacity-1 coalescing wake signal (05 §7.2): extra signals merge, nothing is allocated per signal.</summary>
internal sealed class WakeSignal
{
    readonly Lock _lock = new();
    TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Drops every signal (harness hook for driver-contract-suite:OBS-01): waiters then wake only by their timeouts,
    /// i.e. by polling.
    /// </summary>
    public bool Suppressed { get; set; }

    public void Set()
    {
        if (Suppressed)
        {
            return;
        }

        lock (_lock)
        {
            _tcs.TrySetResult();
        }
    }

    /// <summary>Waits for a signal or the delay. Returns whether a pending signal was consumed.</summary>
    public Task<bool> WaitAsync(EngineClock clock, TimeSpan timeout, CancellationToken ct) =>
        WaitAsync(clock, timeout, null, ct);

    /// <summary>Also ends the wait when the attempt completes.</summary>
    public async Task<bool> WaitAsync(EngineClock clock, TimeSpan timeout, Task? completion, CancellationToken ct = default)
    {
        Task signal;
        lock (_lock)
        {
            signal = _tcs.Task;
        }

        if (!signal.IsCompleted && completion?.IsCompleted != true)
        {
            using var cts = ct.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
            var delay = clock.Delay(timeout, cts.Token);
            var wake = completion is null ? Task.WhenAny(signal, delay) : Task.WhenAny([signal, delay, completion]);
            await wake.ConfigureAwait(false);
            // The only callback on this private token is the delay's own (timer dispose, no user code), so it runs inline: CancelAsync
            // would queue it to the thread pool and resume this wait there, one more work item per wake.
#pragma warning disable CA1849
            cts.Cancel();
#pragma warning restore CA1849
        }

        bool signalled;
        lock (_lock)
        {
            signalled = _tcs.Task.IsCompleted;
            if (signalled)
            {
                _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        ct.ThrowIfCancellationRequested();
        return signalled;
    }
}
