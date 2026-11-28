using Microsoft.Data.Sqlite;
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
/// Stage 4 S2: a fully plain claim page reserved and begun in one pass (SqliteOptions.DirectRunClaims) gives the same replies, receipts, rows and events
/// as the per-job path, from copies of one database at a fixed command time; any other page takes the per-job path before any write.
/// </summary>
[Trait("Category", "Contract")]
public sealed class SqliteDirectRunTests
{
    enum Arm { Off, OneRead, Direct }

    sealed record Run(DriverFixture F, TestClient C, long[] Statements);

    static void RegisterWithRates(RunwickBuilder r)
    {
        Register(r);
        RateJobs.Register(r);
    }

    static async Task<Run> OpenAsync(DriverFixture seed, DriverFixture f, Arm arm, DateTimeOffset at, Action<RunwickBuilder>? register = null)
    {
        var c = await f.OpenClient(configure: register ?? Register, application: seed.Application, time: new FakeTimeProvider(at));
        var o = c.Services.GetRequiredService<SqRunner>().Options;
        o.OneReadClaimPayloads = arm != Arm.Off;
        o.DirectRunClaims = arm == Arm.Direct;
        var statements = new long[1];
        await c.Services.GetRequiredService<SqExecutor>().WriteAsync(SqLane.Background, conn =>
        {
            SQLitePCL.raw.sqlite3_profile(conn.Handle, (SQLitePCL.delegate_profile)((_, _, _) => Interlocked.Increment(ref statements[0])), null);
            return true;
        }, Ct);
        return new Run(f, c, statements);
    }

    /// <summary>The claimed tables of this application, one sorted line per row, with the per-command random values masked.</summary>
    static string State(Run run)
    {
        using var conn = Open(run.F.SqlitePath);
        var masks = new List<(string From, string To)> { (Convert.ToHexString(SqUuid.Bytes(run.C.WorkerInstanceId)), "worker") };
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT attempt_id, ownership_token FROM runwick_job_attempts ORDER BY job_id, reservation_number";
            using var r = cmd.ExecuteReader();
            for (var i = 0; r.Read(); i++)
            {
                masks.Add((Convert.ToHexString((byte[])r[0]), "attempt" + i));
                masks.Add((Convert.ToHexString((byte[])r[1]), "token" + i));
            }
        }

        var lines = new List<string>();
        foreach (var table in new[]
        {
            "runwick_jobs", "runwick_job_attempts", "runwick_job_generations", "runwick_queue_events", "runwick_storage_commands",
            "runwick_concurrency_permits", "runwick_concurrency_scopes", "runwick_rate_grants", "runwick_rate_scopes",
        })
        {
            using var cmd = conn.CreateCommand();
            // The receipt's fingerprint covers the worker ID, so it differs by construction; the rest of the receipt row must match.
            cmd.CommandText = table == "runwick_storage_commands"
                ? "SELECT operation, status, result, decided_at, not_after FROM runwick_storage_commands WHERE operation = 'ReserveAndBegin'"
                : $"SELECT * FROM {table}";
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

        var text = string.Join("\n", lines);
        foreach (var (from, to) in masks)
        {
            text = text.Replace(from, to, StringComparison.OrdinalIgnoreCase);
            text = text.Replace(new Guid(Convert.FromHexString(from), bigEndian: true).ToString("D"), to, StringComparison.OrdinalIgnoreCase);
        }

        return string.Join("\n", text.Split('\n').Order(StringComparer.Ordinal));
    }

    static string Reply(Run run, StoreReply<ClaimedJobs> reply)
    {
        var text = Bytes(reply).Replace(run.C.WorkerInstanceId.ToString("D"), "worker", StringComparison.OrdinalIgnoreCase);
        using var conn = Open(run.F.SqlitePath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT attempt_id, ownership_token FROM runwick_job_attempts ORDER BY job_id, reservation_number";
        using var r = cmd.ExecuteReader();
        for (var i = 0; r.Read(); i++)
        {
            text = text.Replace(new Guid((byte[])r[0], bigEndian: true).ToString("D"), "attempt" + i, StringComparison.OrdinalIgnoreCase)
                .Replace(new Guid((byte[])r[1], bigEndian: true).ToString("D"), "token" + i, StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    /// <summary>Three copies of <paramref name="seed"/> (per-job, S1 only, S1+S2) run the same commands; returns the replies of the last command.</summary>
    static async Task<(Run[] Runs, StoreReply<ClaimedJobs>[] Last)> RunArmsAsync(DriverFixture seed, Func<Run, Task<StoreReply<ClaimedJobs>>> commands,
        Action<RunwickBuilder>? register = null)
    {
        var at = At;
        var runs = new List<Run>();
        var last = new List<StoreReply<ClaimedJobs>>();
        foreach (var arm in new[] { Arm.Off, Arm.OneRead, Arm.Direct })
        {
            var run = await OpenAsync(seed, await CopyAsync(seed), arm, at, register);
            runs.Add(run);
            last.Add(await commands(run));
        }

        for (var i = 1; i < runs.Count; i++)
        {
            Assert.Equal(last[0].Status, last[i].Status);
            Assert.Equal(last[0].DecidedAt, last[i].DecidedAt);
            Assert.Equal(Reply(runs[0], last[0]), Reply(runs[i], last[i]));
            Assert.Equal(State(runs[0]), State(runs[i]));
        }

        return ([.. runs], [.. last]);
    }

    // One decision time and one command deadline for every arm (the seed's jobs are eligible a minute before it).
    static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddSeconds(1);
    static readonly DateTimeOffset NotAfter = At.AddSeconds(30);

    static Task<StoreReply<ClaimedJobs>> Claim(Run run, int n, Guid id, CandidateCursor? after = null) =>
        run.C.ReserveAndBeginAsync(n, after: after, commandId: id, notAfter: NotAfter);

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(IReserveAndBeginStore.MaxJobs)]
    public async Task A_plain_page_matches_the_per_job_path_with_fewer_statements(int n)
    {
        await using var seed = await SeedAsync("s2plain", n);
        var id = Guid.CreateVersion7();
        var (runs, last) = await RunArmsAsync(seed, run => Claim(run, n, id));
        Assert.Equal(n, last[2].Value!.Outcomes.Count(o => o.Status == StoreStatus.Applied));
        Assert.True(runs[2].Statements[0] < runs[1].Statements[0], $"direct {runs[2].Statements[0]} vs one-read {runs[1].Statements[0]}");
        foreach (var run in runs)
        {
            await run.F.DisposeAsync();
        }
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
    public async Task A_page_with_one_non_plain_job_takes_the_per_job_path_before_any_write(string kind)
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

        var command = Guid.CreateVersion7();
        var (runs, last) = await RunArmsAsync(seed, run => Claim(run, 8 + extra, command), register);
        var outcomes = last[2].Value!.Outcomes;
        Assert.Equal(8 + extra, outcomes.Count);
        Assert.Equal(kind is "capacity" or "cancel" or "exhausted", outcomes.Any(o => o.Status != StoreStatus.Applied));
        Assert.Equal(kind == "capacity", outcomes.Any(o => o.Status == StoreStatus.CapacityBlocked));
        if (kind == "rate")
        {
            // The rated job started through the rate step: its grant is recorded (and matched across arms by the state comparison).
            using var conn = Open(runs[2].F.SqlitePath);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM runwick_rate_grants";
            Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
        }

        // The direct path adds its one eligibility read and nothing else: the page went through the per-job path.
        Assert.Equal(runs[1].Statements[0] + 1, runs[2].Statements[0]);
        foreach (var run in runs)
        {
            await run.F.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_cursor_resume_matches_the_per_job_path_and_skips_claimable_jobs_before_the_cursor()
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

        var after = new CandidateCursor(DateTimeOffset.FromUnixTimeMilliseconds(order[7].EligibleAt), order[7].JobId);
        var command = Guid.CreateVersion7();
        var (runs, last) = await RunArmsAsync(seed, run => Claim(run, 8, command, after));
        Assert.Equal(order.Skip(8).Select(x => x.JobId), last[2].Value!.Outcomes.Select(o => o.JobId));
        foreach (var run in runs)
        {
            await run.F.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_replay_after_a_lost_direct_reply_matches_the_per_job_path()
    {
        await using var seed = await SeedAsync("s2lost", IReserveAndBeginStore.MaxJobs);
        var id = Guid.CreateVersion7();
        var (notAfter, at) = (NotAfter, At);
        var control = await OpenAsync(seed, await CopyAsync(seed), Arm.Off, at);
        var direct = await OpenAsync(seed, await CopyAsync(seed), Arm.Direct, at);
        var fresh = await control.C.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);

        direct.F.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(id));
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => direct.C.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter));
        var viaDirect = await direct.C.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);
        var options = direct.C.Services.GetRequiredService<SqRunner>().Options;
        (options.OneReadClaimPayloads, options.DirectRunClaims) = (false, false);
        var viaEach = await direct.C.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);

        Assert.True(viaDirect.Replayed);
        Assert.True(viaEach.Replayed);
        Assert.Equal(fresh.DecidedAt, viaDirect.DecidedAt);
        Assert.Equal(Reply(control, fresh), Reply(direct, viaDirect));
        Assert.Equal(Reply(control, fresh), Reply(direct, viaEach));
        Assert.Equal(State(control), State(direct));
        await control.F.DisposeAsync();
        await direct.F.DisposeAsync();
    }
}
