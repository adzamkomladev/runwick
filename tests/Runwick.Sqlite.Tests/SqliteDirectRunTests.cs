using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Runwick.Harness.Faults;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Sqlite.Store;
using static Runwick.Sqlite.Tests.SqliteClaimPayloadTests;

namespace Runwick.Sqlite.Tests;

/// <summary>
/// Stage 4 S2: a fully plain claim page is reserved and begun in one pass, straight to running; a page with any non-plain job takes the per-job path
/// (Reserve then Begin per job) before any write. Both give the rows, events and replies Reserve then Begin define.
/// </summary>
[Trait("Category", "Contract")]
public sealed class SqliteDirectRunTests
{
    sealed record Run(DriverFixture F, TestClient C, long[] Statements);

    sealed record Before(long Revision, long Reservations, long Executions, int Started);

    static void RegisterWithRates(RunwickBuilder r)
    {
        Register(r);
        RateJobs.Register(r);
    }

    // One decision time and one command deadline (the seed's jobs are eligible a minute before it).
    static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddSeconds(1);
    static readonly DateTimeOffset NotAfter = At.AddSeconds(30);

    /// <summary>The direct pass's statement budget for a page of n (two updates per job plus a fixed handful); the per-job path needs more.</summary>
    static long DirectBudget(int n) => (2 * n) + 16;

    static async Task<Run> OpenAsync(DriverFixture f, Action<RunwickBuilder>? register = null)
    {
        var c = await f.OpenClient(configure: register ?? Register, time: new FakeTimeProvider(At));
        var statements = new long[1];
        await c.Services.GetRequiredService<SqExecutor>().WriteAsync(SqLane.Background, conn =>
        {
            SQLitePCL.raw.sqlite3_profile(conn.Handle, (SQLitePCL.delegate_profile)((_, _, _) => Interlocked.Increment(ref statements[0])), null);
            return true;
        }, Ct);
        return new Run(f, c, statements);
    }

    static Task<StoreReply<ClaimedJobs>> Claim(Run run, int n, Guid id, CandidateCursor? after = null) =>
        run.C.ReserveAndBeginAsync(n, after: after, commandId: id, notAfter: NotAfter);

    static Dictionary<Guid, Before> Snapshot(DriverFixture f)
    {
        using var conn = Open(f.SqlitePath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT j.job_id, j.revision, j.reservation_count, j.execution_count, g.started_count FROM runwick_jobs AS j
            JOIN runwick_job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
            """;
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<Guid, Before>();
        while (r.Read())
        {
            result[new Guid((byte[])r[0], bigEndian: true)] = new Before(r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt32(4));
        }

        return result;
    }

    /// <summary>
    /// Every Applied outcome is the Reserve-then-Begin result for its job at the decision time: reply positions and numbers, the running job row,
    /// the attempt row, the generation's started count, and attempt_reserved then attempt_started for that job, in candidate order.
    /// </summary>
    static void AssertApplied(Run run, Dictionary<Guid, Before> before, StoreReply<ClaimedJobs> reply, Guid commandId)
    {
        var now = reply.DecidedAt.ToUnixTimeMilliseconds();
        var applied = reply.Value!.Outcomes.Where(o => o.Status == StoreStatus.Applied).ToList();
        using var conn = Open(run.F.SqlitePath);
        foreach (var o in applied)
        {
            var b = before[o.JobId];
            var h = o.Reserved!.Lease.Handle;
            Assert.Equal((o.JobId, b.Revision + 1, "reserved"), (o.Reserved.Position.JobId, o.Reserved.Position.Revision, o.Reserved.Position.State));
            Assert.Equal(b.Reservations + 1, o.Reserved.ReservationNumber);
            Assert.Equal(run.C.WorkerInstanceId, h.WorkerInstanceId);
            Assert.Equal((b.Revision + 2, "running"), (o.Begun!.Position.Revision, o.Begun.Position.State));
            Assert.Equal(h, o.Begun.Lease.Handle);
            Assert.Equal(b.Started + 1, o.Begun.ExecutionNumber);
            Assert.Equal(b.Executions + 1, o.Begun.TotalExecutionNumber);
            Assert.Equal(now, o.Begun.AuthorizedAt.ToUnixTimeMilliseconds());

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT j.state, j.revision, j.reservation_count, j.execution_count, j.current_attempt_id, j.ownership_token, j.lease_expires_at,
                       g.started_count, a.reservation_number, a.execution_number, a.reserved_at, a.authorized_at, a.ownership_token
                FROM runwick_jobs AS j
                JOIN runwick_job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
                JOIN runwick_job_attempts AS a ON a.application = j.application AND a.attempt_id = j.current_attempt_id
                WHERE j.job_id = @id
                """;
            cmd.Parameters.AddWithValue("@id", SqUuid.Bytes(o.JobId));
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal(("running", b.Revision + 2, b.Reservations + 1, b.Executions + 1), (r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)));
            Assert.Equal(SqUuid.Bytes(h.AttemptId), (byte[])r[4]);
            Assert.Equal(SqUuid.Bytes(h.OwnershipToken), (byte[])r[5]);
            Assert.Equal(o.Begun.Lease.ExpiresAt.ToUnixTimeMilliseconds(), r.GetInt64(6));
            Assert.Equal(b.Started + 1, r.GetInt32(7));
            Assert.Equal<(long, long, long, long)>((b.Reservations + 1, (long)b.Started + 1, now, now), (r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), r.GetInt64(11)));
            Assert.Equal(SqUuid.Bytes(h.OwnershipToken), (byte[])r[12]);
        }

        var events = new List<(Guid Job, Guid Attempt, string Kind)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT job_id, attempt_id, event_kind FROM runwick_queue_events
                WHERE command_id = @id AND event_kind IN ('attempt_reserved', 'attempt_started') ORDER BY event_id
                """;
            cmd.Parameters.AddWithValue("@id", SqUuid.Bytes(commandId));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                events.Add((new Guid((byte[])r[0], bigEndian: true), new Guid((byte[])r[1], bigEndian: true), r.GetString(2)));
            }
        }

        var appliedIds = applied.Select(o => o.JobId).ToHashSet();
        Assert.Equal(
            applied.SelectMany(o => new[] { (o.JobId, o.Reserved!.Lease.Handle.AttemptId, "attempt_reserved"), (o.JobId, o.Reserved.Lease.Handle.AttemptId, "attempt_started") }),
            events.Where(e => appliedIds.Contains(e.Job)));
        AssertPayloadsMatchRows(run.F, reply);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(IReserveAndBeginStore.MaxJobs)]
    public async Task A_plain_page_goes_straight_to_running_in_one_pass(int n)
    {
        await using var f = await SeedAsync("s2plain", n);
        var before = Snapshot(f);
        var run = await OpenAsync(f);
        var id = Guid.CreateVersion7();
        var reply = await Claim(run, n, id);
        Assert.Equal(n, reply.Value!.Outcomes.Count(o => o.Status == StoreStatus.Applied));
        Assert.True(run.Statements[0] <= DirectBudget(n), $"{run.Statements[0]} statements for a plain page of {n}");
        AssertApplied(run, before, reply, id);
    }

    /// <summary>Ready at the fixed decision time, as the seeded jobs are.</summary>
    static void Backdate(DriverFixture f, string jobName)
    {
        using var conn = Open(f.SqlitePath);
        Exec(conn, $"UPDATE runwick_jobs SET eligible_at = eligible_at - 60000 WHERE job_name = '{jobName}'");
    }

    [Theory]
    [InlineData("resource")]
    [InlineData("capacity")]
    [InlineData("rate")]
    [InlineData("cancel")]
    [InlineData("exhausted")]
    public async Task A_page_with_one_non_plain_job_takes_the_per_job_path(string kind)
    {
        await using var seed = await SeedAsync("s2mixed", 8);
        var register = kind == "rate" ? RegisterWithRates : (Action<RunwickBuilder>)Register;
        var extra = 0;
        switch (kind)
        {
            case "resource" or "capacity":
                {
                    // capacity: two jobs on one resource of capacity 1, so the second is capacity-blocked on the per-job path.
                    var c = await seed.OpenClient(configure: Register);
                    foreach (var id in kind == "resource" ? ["r1"] : new[] { "r1", "r2" })
                    {
                        await c.Dispatcher.DispatchAsync(new ResourceJob(id, "res"), cancellationToken: Ct);
                        extra++;
                    }

                    Backdate(seed, "test.resource");
                    break;
                }

            case "rate":
                {
                    var c = await seed.OpenClient(configure: RegisterWithRates);
                    var activated = await ((IRateControlStore)c.Driver).ActivateCapabilitiesAsync(c.Command(new ActivateCapabilitiesRequest(
                        new Dictionary<string, int> { ["rate_admission"] = 1 }, new ControlActor("user:ops", null, "host", "s2"))), Ct);
                    Assert.Equal(StoreStatus.Applied, activated.Status);
                    await c.Dispatcher.DispatchAsync(new RatedCrashJob("x"), cancellationToken: Ct);
                    extra++;
                    Backdate(seed, "test.rate.crash");
                    break;
                }

            default:
                {
                    using var conn = Open(seed.SqlitePath);
                    const string fourth = "(SELECT job_id FROM runwick_jobs ORDER BY job_id DESC LIMIT 1 OFFSET 3)"; // claimed fourth
                    Exec(conn, kind == "cancel"
                        ? $"UPDATE runwick_jobs SET cancel_requested_at = updated_at WHERE job_id = {fourth}"
                        : $"UPDATE runwick_job_generations SET started_count = max_executions WHERE job_id = {fourth}");
                    break;
                }
        }

        var before = Snapshot(seed);
        var run = await OpenAsync(seed, register);
        var command = Guid.CreateVersion7();
        var reply = await Claim(run, 8 + extra, command);
        var outcomes = reply.Value!.Outcomes;
        Assert.Equal(8 + extra, outcomes.Count);
        Assert.Equal(kind is "capacity" or "cancel" or "exhausted", outcomes.Any(o => o.Status != StoreStatus.Applied));
        Assert.Equal(kind == "capacity", outcomes.Any(o => o.Status == StoreStatus.CapacityBlocked));
        Assert.Equal(kind == "cancel", outcomes.Any(o => o.Status == StoreStatus.InvalidState));
        Assert.Equal(kind == "exhausted", outcomes.Any(o => o.Status == StoreStatus.BudgetExhausted));
        if (kind == "rate")
        {
            // The rated job started through the rate step: its grant is recorded.
            using var conn = Open(seed.SqlitePath);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM runwick_rate_grants";
            Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
        }

        // More statements than the direct pass's budget: the page went through Reserve then Begin per job.
        Assert.True(run.Statements[0] > DirectBudget(8 + extra), $"{run.Statements[0]} statements for a mixed page of {8 + extra}");
        AssertApplied(run, before, reply, command);
    }

    [Fact]
    public async Task A_cursor_resume_skips_claimable_jobs_before_the_cursor()
    {
        await using var seed = await SeedAsync("s2cursor", 16);
        // Claim order from the database; the cursor names the eighth, so jobs 1-8 stay pending and claimable but must be skipped.
        var order = new List<(long EligibleAt, Guid JobId)>();
        using (var conn = Open(seed.SqlitePath))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT eligible_at, job_id FROM runwick_jobs ORDER BY eligible_at, job_id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                order.Add((r.GetInt64(0), new Guid((byte[])r[1], bigEndian: true)));
            }
        }

        var before = Snapshot(seed);
        var run = await OpenAsync(seed);
        var after = new CandidateCursor(DateTimeOffset.FromUnixTimeMilliseconds(order[7].EligibleAt), order[7].JobId);
        var command = Guid.CreateVersion7();
        var reply = await Claim(run, 8, command, after);
        Assert.Equal(order.Skip(8).Select(x => x.JobId), reply.Value!.Outcomes.Select(o => o.JobId));
        AssertApplied(run, before, reply, command);
        var now = Snapshot(seed);
        Assert.All(order.Take(8), x => Assert.Equal(before[x.JobId], now[x.JobId]));
    }

    [Fact]
    public async Task A_replay_after_a_lost_direct_reply_matches_the_committed_claim()
    {
        await using var f = await SeedAsync("s2lost", IReserveAndBeginStore.MaxJobs);
        var before = Snapshot(f);
        var run = await OpenAsync(f);
        var id = Guid.CreateVersion7();
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(id));
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => Claim(run, 32, id));
        var first = await Claim(run, 32, id);
        var second = await Claim(run, 32, id);

        Assert.True(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(32, first.Value!.Outcomes.Count(o => o.Status == StoreStatus.Applied));
        Assert.Equal(first.DecidedAt, second.DecidedAt);
        Assert.Equal(Bytes(first), Bytes(second));
        AssertApplied(run, before, first, id);
    }
}
