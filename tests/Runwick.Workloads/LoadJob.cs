using System.Globalization;
using System.Text.Json.Serialization;
using Runwick.Serialization;

namespace Runwick.Workloads;

/// <summary>Workload job: <see cref="Pad"/> sizes the payload (≈ 1 KiB for P-01, 07 §14.3).</summary>
public sealed record LoadJob(string Id, string Pad) : IQueueJob
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ExtraPad { get; init; }

    public static LoadJob Create(long sequence, int payloadBytes)
    {
        var id = sequence.ToString(CultureInfo.InvariantCulture);
        var padLength = Math.Max(0, payloadBytes - 32);
        if (padLength <= PayloadBounds.MaxStringBytes)
        {
            return new LoadJob(id, new string('x', padLength));
        }

        // Leave room for the property names, ID and array delimiters at the payload cap.
        var chunks = new List<string>();
        for (var remaining = payloadBytes - 128 - PayloadBounds.MaxStringBytes; remaining > 0; remaining -= PayloadBounds.MaxStringBytes)
        {
            chunks.Add(new string('x', Math.Min(remaining, PayloadBounds.MaxStringBytes)));
        }

        return new LoadJob(id, new string('x', PayloadBounds.MaxStringBytes)) { ExtraPad = [.. chunks] };
    }
}

/// <summary>Stage 6: a rate-limited job type on its own queue, standing in for a throttled tenant.</summary>
public sealed record ThrottledJob(string Id) : IQueueJob;

/// <summary>Stage 5 fixture F2: a contract no bench worker has a handler for, so it sits ready in the queue and is never claimed.</summary>
public sealed record ForeignJob(string Id) : IQueueJob;

/// <summary>Handler duration for this worker process (0 = no-op); every <see cref="SlowEvery"/>-th job by sequence takes <see cref="SlowDelay"/> instead.</summary>
public sealed record LoadBehaviour(TimeSpan Delay, int SlowEvery = 0, TimeSpan SlowDelay = default)
{
    internal Action<string>? OnReturned { get; init; }
}

internal sealed class LoadHandler(LoadBehaviour behaviour) : IJobHandler<LoadJob>
{
    // Shared CPU-heavy job (eng/bench-compare/ci/README.md): BENCH_CPU_ITERS rounds of SHA-256 over 1 KiB; unset or 0 = no-op.
    static readonly int CpuIters = int.TryParse(Environment.GetEnvironmentVariable("BENCH_CPU_ITERS"), out var n) ? n : 0;

    /// <summary>Handlers that have returned in this process; the recoverable mode kills the worker while some are not yet settled.</summary>
    public static long Returned;

    public async Task HandleAsync(LoadJob job, CancellationToken cancellationToken)
    {
        if (CpuIters > 0)
        {
            var b = new byte[1024];
            b.AsSpan().Fill((byte)'x');
            Span<byte> d = stackalloc byte[32];
            for (var i = 0; i < CpuIters; i++)
            {
                System.Security.Cryptography.SHA256.HashData(b, d);
                d.CopyTo(b);
            }
        }

        var delay = behaviour.SlowEvery > 0 && long.Parse(job.Id, CultureInfo.InvariantCulture) % behaviour.SlowEvery == 0 ? behaviour.SlowDelay : behaviour.Delay;
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        Interlocked.Increment(ref Returned);
        behaviour.OnReturned?.Invoke(job.Id);
    }
}

internal static class LoadRegistration
{
    public const string Queue = "load";
    public const string JobName = "wl.load";

    public const string ForeignJobName = "wl.foreign";

    public static void Register(RunwickBuilder r, int? typeCeiling)
    {
        r.AddJob<ForeignJob>().Named(ForeignJobName).ToQueue(Queue); // no handler: not in this worker's capabilities
        var job = r.AddJob<LoadJob>().Named(JobName).ToQueue(Queue).WithMaxExecutions(3);
        if (typeCeiling is { } ceiling)
        {
            job.MaxConcurrent(ceiling);
        }
    }
}
