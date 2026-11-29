using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Faults;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Sqlite.Store;
using static Runwick.Sqlite.Tests.SqliteClaimPayloadTests;

namespace Runwick.Sqlite.Tests;

/// <summary>
/// Stage 4 S3: a FinishMany batch of only new, in-time Succeeded finishes of running jobs their leases own (no unique key, no permit) is checked in one
/// read and closed set-based; any other batch goes item by item before any write. Both give the rows, events, receipts and replies Finish/1 defines.
/// </summary>
[Trait("Category", "Contract")]
public sealed class SqliteBulkFinishTests
{
    sealed record Run(DriverFixture F, TestClient C, List<LeaseHandle> Leases, long[] Statements);

    sealed record Before(long Revision, int Generation);

    /// <summary>A bulk close's statements: transaction, check read, attempts, jobs, events, receipts; independent of the batch size.</summary>
    const long BulkBudget = 10;

    /// <summary>Usage every attempt carries before the finish, so a finish that sends none must leave it in place.</summary>
    const string PresetUsage = """{"v":1,"scope":"process","preset":true}""";

    /// <summary>n claimed jobs (a five-minute lease), each attempt holding <see cref="PresetUsage"/>; a client counting the writer's statements.</summary>
    static async Task<Run> SeedClaimedAsync(string name, int n)
    {
        var f = await SeedAsync(name, n);
        var c = await f.OpenClient(configure: Register);
        var claimed = await c.ReserveAndBeginAsync(n, lease: TimeSpan.FromMinutes(5));
        Assert.Equal(n, claimed.Value!.Outcomes.Count(o => o.Status == StoreStatus.Applied));
        using (var conn = Open(f.SqlitePath))
        {
            Exec(conn, $"UPDATE runwick_job_attempts SET usage = '{PresetUsage}'");
        }

        var statements = new long[1];
        await c.Services.GetRequiredService<SqExecutor>().WriteAsync(SqLane.Background, conn =>
        {
            SQLitePCL.raw.sqlite3_profile(conn.Handle, (SQLitePCL.delegate_profile)((_, _, _) => Interlocked.Increment(ref statements[0])), null);
            return true;
        }, Ct);
        return new Run(f, c, [.. claimed.Value.Outcomes.Select(o => o.Begun!.Lease.Handle)], statements);
    }

    static Dictionary<Guid, Before> Snapshot(DriverFixture f)
    {
        using var conn = Open(f.SqlitePath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT job_id, revision, generation FROM runwick_jobs";
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<Guid, Before>();
        while (r.Read())
        {
            result[new Guid((byte[])r[0], bigEndian: true)] = new Before(r.GetInt64(1), r.GetInt32(2));
        }

        return result;
    }

    /// <summary>Every row of the finish-touched tables, sorted (for rollback checks).</summary>
    static string State(DriverFixture f)
    {
        using var conn = Open(f.SqlitePath);
        var lines = new List<string>();
        foreach (var table in new[] { "runwick_jobs", "runwick_job_attempts", "runwick_job_generations", "runwick_queue_events", "runwick_storage_commands" })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {table}";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                lines.Add(table + ": " + string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i) switch
                {
                    DBNull => "NULL",
                    byte[] b => Convert.ToHexString(b),
                    var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
                })));
            }
        }

        return string.Join("\n", lines.Order(StringComparer.Ordinal));
    }

    static SqliteCommand Query(SqliteConnection conn, string sql, Guid id)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@id", SqUuid.Bytes(id));
        return cmd;
    }

    static AttemptResourceUsage Usage(int i) => new(1000 + i, 2000 + i, 3000, 4000 + i, 5000 + i, 1);

    /// <summary>Succeeded finishes for the leases; with <paramref name="usage"/>, even items send usage and odd items send none.</summary>
    static List<StoreCommand<FinishRequest>> Succeed(Run run, bool usage = false)
    {
        var notAfter = DateTimeOffset.UtcNow.AddSeconds(30);
        return
        [
            .. run.Leases.Select((l, i) =>
            {
                var cmd = run.C.FinishCommand(l, AttemptOutcome.Succeeded, TimeSpan.FromMilliseconds(7 + i), commandId: Guid.CreateVersion7(), notAfter: notAfter);
                return usage && i % 2 == 0 ? cmd with { Body = cmd.Body with { Usage = Usage(i) } } : cmd;
            }),
        ];
    }

    /// <summary>
    /// Items <paramref name="indexes"/> are the Succeeded close Finish/1 defines: the reply, the terminal job row at revision +1, the closed attempt
    /// row (usage sent, or the preset kept), attempt_finished per item in request order, and a receipt whose replay is the same reply.
    /// </summary>
    static async Task AssertSucceeded(Run run, Dictionary<Guid, Before> before, StoreReply<FinishedMany> reply, IReadOnlyList<StoreCommand<FinishRequest>> items,
        IEnumerable<int> indexes, bool replayed = false)
    {
        var ks = indexes.ToList();
        using var conn = Open(run.F.SqlitePath);
        foreach (var k in ks)
        {
            var (item, o) = (items[k], reply.Value!.Outcomes[k]);
            var lease = item.Body.Lease;
            var b = before[lease.JobId];
            var now = o.DecidedAt.ToUnixTimeMilliseconds();
            Assert.Equal((StoreStatus.Applied, StoreEffect.Applied, replayed), (o.Status, o.Effect, o.Replayed));
            Assert.Equal(new FinishedAttempt(new JobPosition(lease.JobId, b.Generation, b.Revision + 1, "succeeded"), "succeeded", "succeeded", "succeeded", null),
                o.Value);

            using (var cmd = Query(conn, """
                SELECT state, revision, current_attempt_id, worker_instance_id, ownership_token, lease_expires_at, terminal_at, terminal_reason, updated_at
                FROM runwick_jobs WHERE job_id = @id
                """, lease.JobId))
            using (var r = cmd.ExecuteReader())
            {
                Assert.True(r.Read());
                Assert.Equal(("succeeded", b.Revision + 1), (r.GetString(0), r.GetInt64(1)));
                Assert.True(r.IsDBNull(2) && r.IsDBNull(3) && r.IsDBNull(4) && r.IsDBNull(5));
                Assert.Equal((now, "succeeded", now), (r.GetInt64(6), r.GetString(7), r.GetInt64(8)));
            }

            using (var cmd = Query(conn, """
                SELECT finished_at, outcome, disposition, applied_reason, execution_elapsed_ms, retry_delay_ms, next_eligible_at, error, closed_by_command_id, usage
                FROM runwick_job_attempts WHERE attempt_id = @id
                """, lease.AttemptId))
            using (var r = cmd.ExecuteReader())
            {
                Assert.True(r.Read());
                Assert.Equal((now, "succeeded", "succeeded", "succeeded", (long)item.Body.ExecutionElapsed.TotalMilliseconds),
                    (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4)));
                Assert.True(r.IsDBNull(5) && r.IsDBNull(6) && r.IsDBNull(7));
                Assert.Equal(SqUuid.Bytes(item.CommandId), (byte[])r[8]);
                Assert.Equal(item.Body.Usage is { } u ? Worker.ResourceUsageJson.Write(u) : PresetUsage, r.GetString(9));
            }

            using (var cmd = Query(conn, "SELECT operation, status, decided_at FROM runwick_storage_commands WHERE command_id = @id", item.CommandId))
            using (var r = cmd.ExecuteReader())
            {
                Assert.True(r.Read());
                Assert.Equal((Operations.Finish, "Applied", now), (r.GetString(0), r.GetString(1), r.GetInt64(2)));
                Assert.False(r.Read());
            }
        }

        var events = new List<(Guid Command, Guid Job, Guid Attempt, string Details)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT command_id, job_id, attempt_id, details FROM runwick_queue_events WHERE event_kind = 'attempt_finished' ORDER BY event_id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                events.Add((new Guid((byte[])r[0], bigEndian: true), new Guid((byte[])r[1], bigEndian: true), new Guid((byte[])r[2], bigEndian: true), r.GetString(3)));
            }
        }

        var ids = ks.Select(k => items[k].CommandId).ToHashSet();
        Assert.Equal(
            ks.Select(k => (items[k].CommandId, items[k].Body.Lease.JobId, items[k].Body.Lease.AttemptId,
                $$"""{"generation":{{before[items[k].Body.Lease.JobId].Generation}},"outcome":"succeeded","disposition":"succeeded","terminalReason":"succeeded"}""")),
            events.Where(e => ids.Contains(e.Command)));

        // Each receipt replays as Finish/1 with the reply the batch gave.
        foreach (var k in ks)
        {
            var replay = await run.C.FinishAsync(items[k]);
            Assert.True(replay.Replayed);
            Assert.Equal((reply.Value!.Outcomes[k].Value, reply.Value.Outcomes[k].DecidedAt), (replay.Value, replay.DecidedAt));
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public async Task An_all_success_batch_closes_in_a_fixed_handful_of_statements(int n, bool usage)
    {
        var run = await SeedClaimedAsync("s3ok", n);
        await using var _ = run.F;
        var before = Snapshot(run.F);
        var items = Succeed(run, usage);
        var start = run.Statements[0];
        var reply = await run.C.FinishManyAsync(items);
        var spent = run.Statements[0] - start;
        Assert.True(spent <= BulkBudget, $"{spent} statements for an all-success batch of {n}");
        await AssertSucceeded(run, before, reply, items, Enumerable.Range(0, n));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("failure")]
    [InlineData("retry")]
    [InlineData("replay")]
    public async Task A_batch_with_one_other_item_goes_item_by_item(string kind)
    {
        var run = await SeedClaimedAsync("s3mixed", 8);
        await using var _ = run.F;
        var before = Snapshot(run.F);
        var items = Succeed(run);
        var odd = items[3];
        items[3] = kind switch
        {
            "stale" => odd with { Body = odd.Body with { Lease = odd.Body.Lease with { OwnershipToken = Guid.NewGuid() } } },
            "failure" => odd with { Body = odd.Body with { Outcome = AttemptOutcome.PermanentFailure, Error = new AttemptError("boom", "System.Exception", "it broke", null) } },
            "retry" => odd with { Body = odd.Body with { Outcome = AttemptOutcome.RetryableFailure, RequestedRetryDelay = TimeSpan.FromMilliseconds(500) } },
            _ => odd,
        };
        var earlier = kind == "replay" ? await run.C.FinishAsync(odd) : null;
        if (earlier is not null)
        {
            Assert.Equal(StoreStatus.Applied, earlier.Status);
        }

        var start = run.Statements[0];
        var reply = await run.C.FinishManyAsync(items);
        // Seven items closed one by one: well past the bulk close of the whole batch.
        Assert.True(run.Statements[0] - start > BulkBudget + 7 * 4, $"{run.Statements[0] - start} statements for a mixed batch");
        await AssertSucceeded(run, before, reply, items, Enumerable.Range(0, 8).Where(i => i != 3));

        var o = reply.Value!.Outcomes[3];
        var lease = items[3].Body.Lease;
        var b = before[lease.JobId];
        using var conn = Open(run.F.SqlitePath);
        using var cmd = Query(conn, "SELECT j.state, j.revision, j.terminal_reason, j.eligible_at, a.outcome, a.retry_delay_ms, a.error IS NOT NULL FROM runwick_jobs AS j "
            + "JOIN runwick_job_attempts AS a ON a.attempt_id = @attempt WHERE j.job_id = @id", lease.JobId);
        cmd.Parameters.AddWithValue("@attempt", SqUuid.Bytes(lease.AttemptId));
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        switch (kind)
        {
            case "stale":
                Assert.Equal(StoreStatus.StaleLease, o.Status);
                Assert.Equal(("running", b.Revision), (r.GetString(0), r.GetInt64(1)));
                Assert.True(r.IsDBNull(4));
                break;
            case "failure":
                Assert.Equal(("failed", "permanent_failure", "failed"), (o.Value!.Position.State, o.Value.TerminalReason, o.Value.Disposition));
                Assert.Equal(("failed", b.Revision + 1, "permanent_failure", "permanent_failure", true),
                    (r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(4), r.GetBoolean(6)));
                break;
            case "retry":
                Assert.Equal(("retrying", (DateTimeOffset?)o.DecidedAt.AddMilliseconds(500)), (o.Value!.Position.State, o.Value.EligibleAt));
                Assert.Equal(("retrying", b.Revision + 1, o.DecidedAt.ToUnixTimeMilliseconds() + 500, "retryable_failure", 500L),
                    (r.GetString(0), r.GetInt64(1), r.GetInt64(3), r.GetString(4), r.GetInt64(5)));
                break;
            default:
                Assert.True(o.Replayed);
                Assert.Equal((earlier!.Value, earlier.DecidedAt), (o.Value, o.DecidedAt));
                Assert.Equal(("succeeded", b.Revision + 1), (r.GetString(0), r.GetInt64(1)));
                break;
        }
    }

    [Fact]
    public async Task A_replay_after_a_lost_bulk_reply_gives_the_same_items()
    {
        var run = await SeedClaimedAsync("s3lost", IFinishManyStore.MaxItems);
        await using var _ = run.F;
        var before = Snapshot(run.F);
        var items = Succeed(run, usage: true);
        var batch = Guid.CreateVersion7();
        run.F.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(batch));
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => run.C.FinishManyAsync(items, batch));

        var first = await run.C.FinishManyAsync(items, batch);
        var second = await run.C.FinishManyAsync(items, batch);
        Assert.Equal(first.Value!.Outcomes.Select(o => (o.Status, o.Replayed, o.DecidedAt, o.Value)),
            second.Value!.Outcomes.Select(o => (o.Status, o.Replayed, o.DecidedAt, o.Value)));
        Assert.Single(first.Value.Outcomes.Select(o => o.DecidedAt).Distinct());
        await AssertSucceeded(run, before, first, items, Enumerable.Range(0, items.Count), replayed: true);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_fault_at_a_bulk_write_rolls_everything_back_and_a_retry_closes_the_batch(int step)
    {
        var run = await SeedClaimedAsync("s3crash", 8);
        await using var _ = run.F;
        var before = Snapshot(run.F);
        var items = Succeed(run);
        var batch = Guid.CreateVersion7();
        var untouched = State(run.F);
        run.F.ArmFault(FaultPoint.AfterMutation, FaultSpec.Throw(), new FaultTarget { CommandId = batch, Step = step });
        await Assert.ThrowsAsync<StoreNotAppliedException>(() => run.C.FinishManyAsync(items, batch));
        Assert.Equal(untouched, State(run.F));

        var reply = await run.C.FinishManyAsync(items, batch);
        await AssertSucceeded(run, before, reply, items, Enumerable.Range(0, items.Count));
    }
}
