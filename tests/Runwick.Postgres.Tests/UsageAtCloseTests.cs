using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using static Runwick.Postgres.Tests.DispatchSupport;

namespace Runwick.Postgres.Tests;

/// <summary>
/// Stage 4 P3 (migration 0031): with PostgresOptions.UsageAtClose, Finish and FinishMany write resource usage in the update that
/// closes the attempt (finish_v4, finish_many_v4) instead of a second update after it (finish_v3, finish_many_v3). The same
/// script runs on a store with the switch off and on; every reply and every attempt row must match.
/// </summary>
public sealed class UsageAtCloseTests
{
    static StoreCommand<FinishRequest> WithUsage(StoreCommand<FinishRequest> command, long cpu) =>
        command with { Body = command.Body with { Usage = new AttemptResourceUsage(cpu, 20, 30, 40, 50, 0) } };

    static string Line<T>(StoreReply<T> r) where T : class => $"{r.Status}/{r.Effect}/{r.Replayed}/{r.Error?.Code}";

    static string Line(StoreReply<FinishedMany> r) =>
        Line<FinishedMany>(r) + " [" + string.Join(", ", r.Value?.Outcomes.Select(o => Line(o) + "/" + o.Value?.Disposition) ?? []) + "]";

    /// <summary>Runs the script and returns one line per reply and per attempt (state, outcome, disposition, stored CPU figure).</summary>
    static async Task<List<string>> ScriptAsync(bool usageAtClose)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await DriverFixture.StartAsync("usage_close_" + (usageAtClose ? "on" : "off") + "_" + Guid.NewGuid().ToString("N")[..8]);
        var c = await f.OpenClient(configure: r => TestJobs.Register(r), postgres: o => o.UsageAtClose = usageAtClose);
        // The other path's functions are hidden, so a call that took the wrong one fails instead of passing.
        await f.ExecAsync(usageAtClose
            ? "ALTER FUNCTION runwick.finish_v3 RENAME TO finish_v3_hidden; ALTER FUNCTION runwick.finish_many_v3 RENAME TO finish_many_v3_hidden"
            : "ALTER FUNCTION runwick.finish_v4 RENAME TO finish_v4_hidden; ALTER FUNCTION runwick.finish_many_v4 RENAME TO finish_many_v4_hidden");
        foreach (var i in Enumerable.Range(0, 8))
        {
            await c.Dispatcher.DispatchAsync(new PingJob("u" + i));
            await Task.Delay(2, ct);
        }

        var claimed = await c.ReserveAndBeginAsync(8);
        var leases = claimed.Value!.Outcomes.Select(o => o.Begun!.Lease.Handle).ToArray();
        Assert.Equal(8, leases.Length);
        var log = new List<string>();

        // Direct Finish with usage, an exact replay, and a replay with other usage (a different fingerprint).
        var single = WithUsage(c.FinishCommand(leases[0], AttemptOutcome.Succeeded), 11);
        log.Add("single " + Line(await c.FinishAsync(single)));
        log.Add("replay " + Line(await c.FinishAsync(single)));
        log.Add("conflict " + Line(await c.FinishAsync(WithUsage(single, 99))));

        // Usage lost after the close: a replay-only call rolls back; a batch that also applies a new item commits the backfill.
        await f.ExecAsync("UPDATE runwick.job_attempts SET usage = NULL WHERE attempt_id = @a", ("a", leases[0].AttemptId));
        log.Add("replay-null " + Line(await c.FinishAsync(single)));
        log.Add("many-replay-only " + Line(await c.FinishManyAsync([single])));
        log.Add("after-replay-only usage=" + string.Join(",", await TextAsync(f,
            "SELECT coalesce(usage ->> 'cpuUs', 'null') FROM runwick.job_attempts WHERE attempt_id = @a", ("a", leases[0].AttemptId))));

        // One batch: replay with backfill, plain success with usage, plain success without usage, permanent failure,
        // retryable failure (retry path), stale token.
        var mixed = await c.FinishManyAsync([
            single,
            WithUsage(c.FinishCommand(leases[1], AttemptOutcome.Succeeded), 13),
            c.FinishCommand(leases[2], AttemptOutcome.Succeeded),
            WithUsage(c.FinishCommand(leases[3], AttemptOutcome.PermanentFailure), 14),
            WithUsage(c.FinishCommand(leases[4], AttemptOutcome.RetryableFailure), 15),
            WithUsage(c.FinishCommand(leases[5] with { OwnershipToken = Guid.NewGuid() }, AttemptOutcome.Succeeded), 16)]);
        log.Add("mixed " + Line(mixed));
        Assert.Equal([StoreStatus.Applied, StoreStatus.Applied, StoreStatus.Applied, StoreStatus.Applied, StoreStatus.Applied, StoreStatus.StaleLease],
            mixed.Value!.Outcomes.Select(o => o.Status));

        // A direct Finish with a stale token, then a retryable failure alone.
        log.Add("stale " + Line(await c.FinishAsync(WithUsage(c.FinishCommand(leases[5] with { OwnershipToken = Guid.NewGuid() }, AttemptOutcome.Succeeded), 17))));
        log.Add("retry " + Line(await c.FinishAsync(WithUsage(c.FinishCommand(leases[6], AttemptOutcome.RetryableFailure), 18))));

        // Staged: rolled back leaves nothing; committed stores the usage with the caller's transaction.
        var staged = WithUsage(c.FinishCommand(leases[7], AttemptOutcome.Succeeded), 21);
        await using (var conn = await OpenBusinessAsync(f))
        {
            await using (var tx = await conn.BeginTransactionAsync(ct))
            {
                log.Add("staged-rollback " + Line(await c.Store.StageFinishAsync(tx, staged, ct)));
                await tx.RollbackAsync(ct);
            }

            log.Add("after-rollback receipts=" + await Receipts(f, staged.CommandId));
            await using (var tx = await conn.BeginTransactionAsync(ct))
            {
                log.Add("staged-commit " + Line(await c.Store.StageFinishAsync(tx, staged, ct)));
                await tx.CommitAsync(ct);
            }
        }

        foreach (var (lease, i) in leases.Select((l, i) => (l, i)))
        {
            log.Add($"attempt {i} " + string.Join(" | ", await TextAsync(f, """
                SELECT concat_ws('/', j.state, coalesce(a.outcome, '-'), coalesce(a.disposition, '-'), coalesce(a.usage ->> 'cpuUs', 'null'))
                FROM runwick.job_attempts AS a JOIN runwick.jobs AS j ON j.application = a.application AND j.job_id = a.job_id
                WHERE a.attempt_id = @a
                """, ("a", lease.AttemptId))));
        }

        Assert.Empty(await f.HistoryViolations());
        return log;
    }

    [Fact]
    [Trait("Category", "Contract")]
    public async Task Usage_at_close_gives_the_same_replies_and_rows_as_the_separate_update()
    {
        var off = await ScriptAsync(false);
        var on = await ScriptAsync(true);
        Assert.Equal(off, on);

        // The script itself is what the released path does.
        Assert.Contains("attempt 0 succeeded/succeeded/succeeded/11", off);
        Assert.Contains("attempt 1 succeeded/succeeded/succeeded/13", off);
        Assert.Contains("attempt 2 succeeded/succeeded/succeeded/null", off);
        Assert.Contains("attempt 3 failed/permanent_failure/failed/14", off);
        Assert.Contains("attempt 5 running/-/-/null", off);
        Assert.Contains("attempt 7 succeeded/succeeded/succeeded/21", off);
        Assert.Contains("after-rollback receipts=0", off);
        Assert.Contains("after-replay-only usage=null", off);
        Assert.StartsWith("conflict CommandConflict/", off.Single(l => l.StartsWith("conflict ", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void Usage_at_close_is_off_by_default() => Assert.False(new PostgresOptions().UsageAtClose);
}
