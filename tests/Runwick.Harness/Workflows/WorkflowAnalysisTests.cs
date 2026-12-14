using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using StackExchange.Redis;
using static Runwick.Harness.Store.WorkflowSql;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

/// <summary>Two versions of one workflow whose steps differ in name and result type (WF39), and a workflow with its own metric names (WF42).</summary>
[WorkflowName("test.analysis", Version = 1)]
public sealed record AnalysisV1(string Script) : IWorkflow<string>;

[WorkflowName("test.analysis", Version = 2)]
public sealed record AnalysisV2(string Script) : IWorkflow<string>;

[WorkflowName("test.analysis.emit")]
public sealed record AnalysisEmit(string Script) : IWorkflow<string>;

internal sealed class AnalysisHandler : IWorkflowHandler<AnalysisV1, string>, IWorkflowHandler<AnalysisV2, string>
{
    // Version 1: "charge" returns a string and "legacy" exists. Version 2: "charge" returns an int and "notify" is new.
    public async Task<string> RunAsync(AnalysisV1 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        if (input.Script == "wait")
        {
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        }

        if (input.Script == "keyed")
        {
            foreach (var key in new[] { "east", "west" })
            {
                await wf.StepAsync("charge", async attempt =>
                {
                    await Task.Delay(10, cancellationToken);
                    return attempt.Attempt == 1 ? throw new InvalidOperationException("retry") : "c";
                }, key: key);
            }

            return "ok";
        }

        await wf.StepAsync("charge", () => Task.FromResult("c"));
        await wf.StepAsync("legacy", () => Task.FromResult("l"));
        return "ok";
    }

    public async Task<string> RunAsync(AnalysisV2 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        if (input.Script == "wait")
        {
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        }

        await wf.StepAsync("charge", () => Task.FromResult(1));
        await wf.StepAsync("notify", () => Task.FromResult("n"));
        return "ok";
    }
}

internal sealed class AnalysisEmitHandler : IWorkflowHandler<AnalysisEmit, string>
{
    public async Task<string> RunAsync(AnalysisEmit input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        // The step ahead of the wait is replayed by the activation that follows the signal: it must not be counted twice.
        await wf.StepAsync("emit_once_step", () => Task.FromResult("e"));
        return (await wf.WaitForEventAsync<string>("go")).Value!;
    }
}

/// <summary>Moves a run's stored creation and finish times, so a fixture's durations are exact and can be worked out by hand.</summary>
internal static class AnalysisPlant
{
    static string Inv(DateTimeOffset t) => (DateTimeOffset.MaxValue.UtcTicks - t.UtcTicks).ToString("D19", CultureInfo.InvariantCulture);

    static string T19(DateTimeOffset t) => t.UtcTicks.ToString("D19", CultureInfo.InvariantCulture);

    /// <summary>Sets <c>created_at</c> and, when given, <c>completed_at</c>, and the store's own indexes that hold them.</summary>
    public static async Task SetTimesAsync(DriverFixture f, Guid run, DateTimeOffset created, DateTimeOffset? completed)
    {
        switch (f.Kind)
        {
            case StoreKind.Redis:
                await RedisAsync(f, run, created, completed).ConfigureAwait(false);
                break;
            case StoreKind.Sqlite:
                using (var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA busy_timeout = 10000; UPDATE runwick_wf_runs SET created_at = @c"
                        + (completed is null ? "" : ", completed_at = @d") + " WHERE run_id = @r";
                    cmd.Parameters.AddWithValue("@c", created.ToUnixTimeMilliseconds());
                    if (completed is { } done)
                    {
                        cmd.Parameters.AddWithValue("@d", done.ToUnixTimeMilliseconds());
                    }

                    cmd.Parameters.AddWithValue("@r", run.ToByteArray(bigEndian: true));
                    cmd.ExecuteNonQuery();
                }

                break;
            default:
                if (completed is { } end)
                {
                    await f.ExecAsync("UPDATE runwick.wf_runs SET created_at = @c, completed_at = @d WHERE run_id = @r", ("c", created), ("d", end), ("r", run))
                        .ConfigureAwait(false);
                }
                else
                {
                    await f.ExecAsync("UPDATE runwick.wf_runs SET created_at = @c WHERE run_id = @r", ("c", created), ("r", run)).ConfigureAwait(false);
                }

                break;
        }
    }

    static async Task RedisAsync(DriverFixture f, Guid run, DateTimeOffset created, DateTimeOffset? completed)
    {
        var db = (await RedisServer.AdminAsync().ConfigureAwait(false)).GetDatabase();
        var hex = run.ToString("N");
        var key = RedisServer.Key(f.Application, "wf:" + hex);
        var doc = JsonNode.Parse((string)(await db.HashGetAsync(key, "doc").ConfigureAwait(false))!)!.AsObject();
        var oldCreated = DateTimeOffset.Parse((string)doc["CreatedAt"]!, CultureInfo.InvariantCulture);
        DateTimeOffset? oldDone = doc["CompletedAt"] is { } d && d.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? DateTimeOffset.Parse(d.GetValue<string>(), CultureInfo.InvariantCulture) : null;
        doc["CreatedAt"] = created;
        if (completed is { } end)
        {
            doc["CompletedAt"] = end;
        }

        await db.HashSetAsync(key, "doc", doc.ToJsonString()).ConfigureAwait(false);

        // The created-order indexes (all runs, and the run's cell) and the retention index hold these times in their members: move them.
        var (oldMember, newMember) = (Inv(oldCreated) + "|" + hex, Inv(created) + "|" + hex);
        var keys = new List<string> { RedisServer.Key(f.Application, "wf:ix:c") };
        foreach (var cell in await db.SortedSetRangeByValueAsync(RedisServer.Key(f.Application, "wf:ix:cells")).ConfigureAwait(false))
        {
            keys.Add(RedisServer.Key(f.Application, "wf:ix:k:" + (string)cell!));
        }

        foreach (var k in keys)
        {
            if (await db.SortedSetRemoveAsync(k, oldMember).ConfigureAwait(false))
            {
                await db.SortedSetAddAsync(k, newMember, 0).ConfigureAwait(false);
            }
        }

        if (oldDone is { } was && completed is { } now)
        {
            var done = RedisServer.Key(f.Application, "wf:ix:done");
            if (await db.SortedSetRemoveAsync(done, T19(was) + "|" + hex).ConfigureAwait(false))
            {
                await db.SortedSetAddAsync(done, T19(now) + "|" + hex, 0).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// Workflows B8 batch 10 on every store: analysis and comparison fixtures worked out by hand (WF39), analysis under load (WF42), run
/// retention (WF13), progress and bounded history (WF31) and attribute lookup (WF44). Each expected number is derived in a comment.
/// </summary>
public abstract class WorkflowAnalysisTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static IManagementSession Session(WorkerHost w) => w.Services.GetRequiredService<IManagementSession>();

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static WorkerHost AnalysisHost(DriverFixture f, SuiteScripts scripts, int concurrency = 2) => Host(f, scripts, concurrency: concurrency, more: r =>
    {
        r.AddWorkflow<AnalysisV1, AnalysisHandler>();
        r.AddWorkflow<AnalysisV2, AnalysisHandler>();
        r.AddWorkflow<AnalysisEmit, AnalysisEmitHandler>();
    });

    static async Task WaitState(WorkerHost w, Guid run, string state) =>
        await WorkerHost.WaitUntil(() => Session(w).GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().Run.State == state, Long, $"run {run} {state}");

    static (double?, double?) P(double? a, double? b) => (a, b);

    static WorkflowControlRequest Command(WorkflowDetail d) => new(Guid.CreateVersion7(), d.Run.Revision, d.Run.Generation, null);

    static ManagementCaller Scoped(string subject, string queue) => new(new ManagementActor(subject + "@example.test", null, "test"),
        [new ManagementGrant(ManagementPermissions.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { queue })]);

    static async Task<Guid> Run(WorkerHost w, string script, string business, IReadOnlyDictionary<string, string>? attributes = null) =>
        (await Session(w).StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse($$"""{"script":"{{script}}"}"""), BusinessId: business, Attributes: attributes), Ct)).RunId;

    /// <summary>Runs expiry batches of the completed-detail class until its pass is complete.</summary>
    static async Task ExpireAsync(WorkerHost w, DriverFixture f, CleanupLimits? limits = null)
    {
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        for (var i = 0; i < 100; i++)
        {
            var r = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted,
                limits ?? new CleanupLimits(500, 1 << 20, TimeSpan.FromSeconds(10)), Ct);
            Assert.Equal("done", r.Status);
            if (r.PassComplete)
            {
                return;
            }
        }

        Assert.Fail("the retention pass did not complete");
    }

    // ------------------------------------------------------------------ WF39

    /// <summary>
    /// WF39: two periods of one workflow, planted so every figure is worked out here. Durations are in seconds (completed minus created).
    ///   period A (6 completed runs):  1 2 3 4 5 6       p50 = nearest rank ceil(.5 * 6) = 3rd = 3 s      p95 = ceil(.95 * 6) = 6th = 6 s
    ///   period B (5 completed, 1 cancelled, 1 still waiting):  2 4 6 8 10
    ///        p50 = ceil(.5 * 5) = 3rd = 6 s    p95 = ceil(.95 * 5) = 5th = 10 s
    ///        finished runs = 5 + 1 = 6, so completion rate = 5 / 6; the waiting run is "live" and in no duration; the cancelled one is in none
    ///   B minus A:  completion -1/6, p50 +3 s (+100 %), p95 +4 s (+66.67 %)
    ///   one wide side over A and B together: 11 durations 1 2 2 3 4 4 5 6 6 8 10:  p50 = ceil(5.5) = 6th = 4 s, p95 = ceil(10.45) = 11th = 10 s;
    ///        the two sides' p50s averaged would be 4.5 s: percentiles come from the raw sample, never from an average of percentiles
    ///   period C is empty: a zero baseline, so no percentage and no completion delta, and the note says side A has too few samples
    ///   period D has two completed runs (5 s, 7 s): below five samples, so no percentile and no delta
    ///   a caller who may read only another queue sees no run, no count and no step of these runs
    /// </summary>
    [Fact]
    [Trait("Case", "WF39")]
    public async Task Two_periods_match_a_hand_calculated_comparison_with_a_zero_baseline_sparse_data_ongoing_runs_and_no_hidden_queue_data()
    {
        await using var f = await Start("wfan_per");
        await using var w = AnalysisHost(f, new SuiteScripts());
        await w.StartAsync();
        var (session, client) = (Session(w), Client(w));
        var day0 = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-20), TimeSpan.Zero);
        var (dayB, dayC, dayD) = (day0.AddDays(1), day0.AddDays(2), day0.AddDays(3));

        async Task<Guid> Begin(string id, string script) =>
            (await client.StartAsync(new AnalysisV1(script), new WorkflowStartOptions { BusinessId = id }, Ct)).RunId.Value;
        async Task Done(string id, DateTimeOffset created, int seconds)
        {
            var run = await Begin(id, "quick");
            await WaitState(w, run, "completed");
            await AnalysisPlant.SetTimesAsync(f, run, created, created.AddSeconds(seconds));
        }

        for (var i = 0; i < 6; i++)
        {
            await Done("a" + i, day0.AddHours(1).AddMinutes(10 * i), i + 1);
        }

        for (var i = 0; i < 5; i++)
        {
            await Done("b" + i, dayB.AddHours(1).AddMinutes(10 * i), 2 * (i + 1));
        }

        var cancelled = await Begin("b-cancelled", "wait");
        await WaitState(w, cancelled, "waiting");
        Assert.True(await client.CancelAsync(new WorkflowRunId(cancelled), Ct));
        await WaitState(w, cancelled, "cancelled");
        await AnalysisPlant.SetTimesAsync(f, cancelled, dayB.AddHours(3), dayB.AddHours(3).AddSeconds(3));
        var open = await Begin("b-open", "wait");
        await WaitState(w, open, "waiting");
        await AnalysisPlant.SetTimesAsync(f, open, dayB.AddHours(4), null);
        await Done("d0", dayD.AddHours(1), 5);
        await Done("d1", dayD.AddHours(2), 7);

        static WorkflowCompareSide Day(DateTimeOffset from) => new(From: from, To: from.AddDays(1).AddTicks(-1));
        Task<WorkflowComparison> Compare(WorkflowCompareSide a, WorkflowCompareSide b, ManagementCaller? caller = null) =>
            session.CompareWorkflowsAsync(caller ?? Admin, new WorkflowCompareQuery("test.analysis", a, b), Ct);

        var ab = await Compare(Day(day0), Day(dayB));
        Assert.Equal((6L, 6, 1.0), (ab.A.Runs, ab.A.Sampled, ab.A.Coverage));
        Assert.Equal(6L, ab.A.States["completed"]);
        Assert.Equal(1.0, ab.A.CompletionRate!.Value);
        Assert.Equal((6, 0L), (ab.A.Durations, ab.A.Live));
        Assert.Equal(P(3000d, 6000d), P(ab.A.DurationP50Ms, ab.A.DurationP95Ms));
        Assert.Equal(7L, ab.B.Runs);
        Assert.Equal((5L, 1L, 1L), (ab.B.States["completed"], ab.B.States["cancelled"], ab.B.States["waiting"]));
        Assert.Equal((1L, 5), (ab.B.Live, ab.B.Durations)); // the waiting run is live and in no duration
        Assert.Equal(5d / 6d, ab.B.CompletionRate!.Value, 9);
        Assert.Equal(P(6000d, 10_000d), P(ab.B.DurationP50Ms, ab.B.DurationP95Ms));
        Assert.Equal(-1d / 6d, ab.CompletionRateDelta!.Value, 9);
        Assert.Equal(P(3000d, 4000d), P(ab.DurationP50DeltaMs, ab.DurationP95DeltaMs));
        Assert.Equal(100d, ab.DurationP50DeltaPercent!.Value, 6);
        Assert.Equal(400d / 6d, ab.DurationP95DeltaPercent!.Value, 6);
        Assert.Empty(ab.Notes!);

        // One wide side: the raw sample's percentiles, not the average of the two periods'.
        var wide = new WorkflowCompareSide(From: day0, To: dayC.AddTicks(-1));
        var both = await Compare(wide, wide);
        Assert.Equal((13L, 11), (both.A.Runs, both.A.Durations));
        Assert.Equal(P(4000d, 10_000d), P(both.A.DurationP50Ms, both.A.DurationP95Ms));

        // Zero baseline: no runs on side A, so no percentage and no delta, and the note says why.
        var zero = await Compare(Day(dayC), Day(dayB));
        Assert.Equal(0L, zero.A.Runs);
        Assert.Null(zero.A.CompletionRate);
        Assert.Null(zero.A.DurationP50Ms);
        Assert.Null(zero.CompletionRateDelta);
        Assert.Null(zero.DurationP50DeltaMs);
        Assert.Null(zero.DurationP50DeltaPercent);
        Assert.Contains("a_insufficient_samples", zero.Notes!);
        Assert.Equal(6000d, zero.B.DurationP50Ms); // the other side still reports its own figures

        // Sparse data: two durations are not enough for a percentile or a delta.
        var sparse = await Compare(Day(day0), Day(dayD));
        Assert.Equal((2L, 2), (sparse.B.Runs, sparse.B.Durations));
        Assert.Null(sparse.B.DurationP50Ms);
        Assert.Null(sparse.DurationP50DeltaMs);
        Assert.Contains("b_insufficient_samples", sparse.Notes!);
        Assert.DoesNotContain("a_insufficient_samples", sparse.Notes!);

        // Hidden queue: a caller who may read another queue sees none of it.
        var hidden = await Compare(Day(day0), Day(dayB), Scoped("elsewhere", "other-queue"));
        Assert.Equal((0L, 0L), (hidden.A.Runs, hidden.B.Runs));
        Assert.Empty(hidden.Steps!);
        Assert.Empty((await session.ListWorkflowsAsync(Scoped("elsewhere", "other-queue"), new WorkflowListQuery(Name: "test.analysis"), Ct)).Items);
    }

    /// <summary>
    /// WF39: two versions, changed step contracts, added and removed steps, and unequal retention. Five version 1 runs (durations 1..5 s)
    /// and five version 2 runs (2, 4, 6, 8, 10 s).
    ///   p50 = 3rd = 3 s for version 1 and 6 s for version 2; p95 = 5th = 5 s and 10 s; B minus A: p50 +3 s (+100 %), p95 +5 s (+100 %)
    ///   steps: "charge" in 5 and 5 runs, its result changed from string to int -> contract_changed; "legacy" only in version 1 -> removed;
    ///          "notify" only in version 2 -> new
    ///   After the version 1 runs' detail expires (their planted age is 60 days; version 2's is about a day or two): the counts and the durations
    ///   stay (a run keeps its times), but no step of version 1 can be read any more, so its side offers no steps (0 runs) and every step reads
    ///   from version 2's five runs only.
    /// </summary>
    [Fact]
    [Trait("Case", "WF39")]
    public async Task Two_versions_show_added_removed_and_changed_steps_and_unequal_retention_leaves_the_counts_and_durations_in_place()
    {
        await using var f = await Start("wfan_ver");
        await using var w = AnalysisHost(f, new SuiteScripts());
        await w.StartAsync();
        var (session, client) = (Session(w), Client(w));
        var old = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-60), TimeSpan.Zero);
        var recent = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-1), TimeSpan.Zero).AddHours(1);
        for (var i = 0; i < 5; i++)
        {
            var one = (await client.StartAsync(new AnalysisV1("quick"), new WorkflowStartOptions { BusinessId = "v1-" + i }, Ct)).RunId.Value;
            var two = (await client.StartAsync(new AnalysisV2("quick"), new WorkflowStartOptions { BusinessId = "v2-" + i }, Ct)).RunId.Value;
            await WaitState(w, one, "completed");
            await WaitState(w, two, "completed");
            await AnalysisPlant.SetTimesAsync(f, one, old.AddHours(1).AddMinutes(10 * i), old.AddHours(1).AddMinutes(10 * i).AddSeconds(i + 1));
            await AnalysisPlant.SetTimesAsync(f, two, recent.AddMinutes(10 * i), recent.AddMinutes(10 * i).AddSeconds(2 * (i + 1)));
        }

        Task<WorkflowComparison> Compare() => session.CompareWorkflowsAsync(Admin,
            new WorkflowCompareQuery("test.analysis", new WorkflowCompareSide(Version: 1), new WorkflowCompareSide(Version: 2)), Ct);
        var c = await Compare();
        Assert.Equal((5L, 5L), (c.A.Runs, c.B.Runs));
        Assert.Equal(P(3000d, 5000d), P(c.A.DurationP50Ms, c.A.DurationP95Ms));
        Assert.Equal(P(6000d, 10_000d), P(c.B.DurationP50Ms, c.B.DurationP95Ms));
        Assert.Equal(P(3000d, 5000d), P(c.DurationP50DeltaMs, c.DurationP95DeltaMs));
        Assert.Equal((100d, 100d), (c.DurationP50DeltaPercent!.Value, c.DurationP95DeltaPercent!.Value));
        var steps = c.Steps!.ToDictionary(s => s.Name);
        Assert.Equal(["charge", "legacy", "notify"], steps.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("contract_changed", 5, 5), (steps["charge"].Change, steps["charge"].ARuns, steps["charge"].BRuns));
        Assert.Equal(("removed", 5, 0), (steps["legacy"].Change, steps["legacy"].ARuns, steps["legacy"].BRuns));
        Assert.Equal(("new", 0, 5), (steps["notify"].Change, steps["notify"].ARuns, steps["notify"].BRuns));

        // Version 1's detail expires; version 2's (about 30 hours old, horizon 7 days) stays.
        await ExpireAsync(w, f);
        var after = await Compare();
        Assert.Equal((5L, 5L), (after.A.Runs, after.B.Runs)); // the rows and times are kept
        Assert.Equal(P(3000d, 5000d), P(after.A.DurationP50Ms, after.A.DurationP95Ms));
        Assert.Equal(P(6000d, 10_000d), P(after.B.DurationP50Ms, after.B.DurationP95Ms));
        var left = after.Steps!.ToDictionary(s => s.Name);
        Assert.Equal(["charge", "notify"], left.Keys.Order(StringComparer.Ordinal)); // "legacy" can no longer be read from anywhere
        Assert.All(left.Values, s => Assert.Equal((0, 5), (s.ARuns, s.BRuns)));
    }

    [Fact]
    [Trait("Case", "WF39")]
    public async Task Compare_counts_each_run_once_and_sums_attempts_across_repeated_keys()
    {
        await using var f = await Start("wfan_keys");
        await using var w = AnalysisHost(f, new SuiteScripts());
        await w.StartAsync();
        var totals = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var run = (await Client(w).StartAsync(new AnalysisV1("keyed"), ct: Ct)).RunId.Value;
            await WaitState(w, run, "completed");
            var saved = (await Store(w).ReadRunAsync(run, Ct))!;
            Assert.Equal(2, saved.Steps.Count);
            Assert.Equal(4, saved.Attempts.Count);
            totals.Add(saved.Attempts.Sum(a => Math.Max(0, (a.EndedAt - a.StartedAt).TotalMilliseconds)));
        }

        var side = new WorkflowCompareSide(Version: 1);
        var comparison = await Session(w).CompareWorkflowsAsync(Admin, new WorkflowCompareQuery("test.analysis", side, side), Ct);
        var step = Assert.Single(comparison.Steps!);
        Assert.Equal(("charge", 5, 5), (step.Name, step.ARuns, step.BRuns));
        Assert.Equal(totals.Order().ElementAt(2), step.AP50Ms!.Value, 3);
        Assert.Equal(step.AP50Ms, step.BP50Ms);
    }

    // ------------------------------------------------------------------ WF42

    /// <summary>
    /// WF42: analyses taken while the run itself and other runs are being written. The run takes 25 sequential steps of at least 20 ms.
    /// While it runs every answer is provisional and its elapsed time never goes backwards; once it has finished the answer is final and
    /// the same on every later read. The active time of the finished run is checked against the stored history: the steps never overlap,
    /// so the union of their tries is exactly the sum of the stored attempts' durations.
    /// </summary>
    [Fact]
    [Trait("Case", "WF42")]
    public async Task Analysis_taken_while_the_run_and_others_are_written_stays_consistent_and_ends_final_and_equal_to_the_stored_history()
    {
        await using var f = await Start("wfan_conc");
        var scripts = new SuiteScripts();
        scripts.Scripts["busy"] = async (_, wf, _) =>
        {
            for (var i = 0; i < 25; i++)
            {
                await wf.StepAsync("s", async () =>
                {
                    await Task.Delay(20, CancellationToken.None);
                    return 1;
                }, key: i.ToString(CultureInfo.InvariantCulture));
            }

            return "done";
        };
        scripts.Scripts["quick"] = async (_, wf, _) => await wf.StepAsync("work", () => Task.FromResult("ok"));
        await using var w = Host(f, scripts, concurrency: 4);
        await w.StartAsync();
        var session = Session(w);
        var run = await Run(w, "busy", "busy-1");
        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 15; i++)
            {
                await Run(w, "quick", "other-" + i);
            }
        }, Ct);

        var seen = new List<(bool Provisional, double Elapsed, double Active)>();
        while ((await session.GetWorkflowAsync(Admin, run, Ct)).Run.State != "completed")
        {
            var a = await session.AnalyzeWorkflowAsync(Admin, run, cancellationToken: Ct);
            seen.Add((a.Provisional, a.ElapsedMs, a.ActiveMs));
            await Task.Delay(30, Ct);
        }

        await writer;
        Assert.True(seen.Count >= 3, $"only {seen.Count} analyses overlapped the writes");
        Assert.All(seen, s => Assert.True(s.Active <= s.Elapsed + 1, $"active {s.Active} > elapsed {s.Elapsed}"));
        var provisional = seen.Where(s => s.Provisional).Select(s => s.Elapsed).ToList();
        Assert.Equal(provisional.Order(), provisional); // an open run's elapsed time never goes backwards between reads

        var final = await session.AnalyzeWorkflowAsync(Admin, run, cancellationToken: Ct);
        var again = await session.AnalyzeWorkflowAsync(Admin, run, cancellationToken: Ct);
        Assert.False(final.Provisional);
        Assert.Equal((final.ElapsedMs, final.ActiveMs, final.QueueMs), (again.ElapsedMs, again.ActiveMs, again.QueueMs));
        var read = (await Store(w).ReadRunAsync(run, Ct))!;
        Assert.Equal(25, read.Attempts.Count);
        Assert.Equal(read.Attempts.Sum(a => (a.EndedAt - a.StartedAt).TotalMilliseconds), final.ActiveMs, 3);
        Assert.NotEmpty(read.Activations);
        Assert.All(read.Steps, step => Assert.NotNull(step.Result));
        foreach (var projection in new[] { WorkflowProjection.Comparison, WorkflowProjection.CriticalPath })
        {
            var sample = (await Store(w).ReadRunAsync(run, projection, Ct))!;
            Assert.Empty(sample.Input);
            Assert.Empty(sample.Result!);
            Assert.Equal(read.Steps.Select(s => s.StepId), sample.Steps.Select(s => s.StepId));
            Assert.All(sample.Steps, step => Assert.Null(step.Result));
            Assert.Equal(read.Attempts.Select(a => a.StepId), sample.Attempts.Select(a => a.StepId));
            Assert.Equal(projection == WorkflowProjection.CriticalPath ? read.Activations.Count : 0, sample.Activations.Count);
        }
    }

    /// <summary>
    /// WF42: a fan-out of 60 child workflows (more than the 50 child IDs one analysis tries) is analysed completely and within bounds: the
    /// critical path never adds up to more than the elapsed time and at most ten delays are ranked. Then every run is aged and pruned: the
    /// analysis of the pruned parent is refused with its documented answer (410 detail_expired), never an empty or shortened result, and the
    /// comparison still counts the runs.
    /// </summary>
    [Fact]
    [Trait("Case", "WF42")]
    public async Task A_fan_out_beyond_the_child_limit_is_analysed_within_bounds_and_a_pruned_run_is_refused_not_shortened()
    {
        await using var f = await Start("wfan_fan");
        var scripts = new SuiteScripts();
        scripts.Scripts["kid"] = async (input, wf, _) => await wf.StepAsync("work", () => Task.FromResult("k" + input.N));
        scripts.Scripts["fan"] = async (_, wf, _) =>
        {
            var kids = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => wf.RunWorkflowAsync("part-" + i, new SuiteWorkflow("kid", i))));
            return kids.Length.ToString(CultureInfo.InvariantCulture);
        };
        await using var w = Host(f, scripts, concurrency: 4);
        await w.StartAsync();
        var session = Session(w);
        var parent = await Run(w, "fan", "fan-1");
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, parent, Ct).GetAwaiter().GetResult().Run.State == "completed", TimeSpan.FromMinutes(5), "fan completed");
        var read = (await Store(w).ReadRunAsync(parent, Ct))!;
        Assert.Equal(60, read.Waits.Count(x => x.Kind == "workflow"));

        var timer = Stopwatch.StartNew();
        var a = await session.AnalyzeWorkflowAsync(Admin, parent, cancellationToken: Ct);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), $"analysis took {timer.Elapsed}");
        Assert.False(a.Provisional);
        Assert.NotEmpty(a.CriticalPath!);
        Assert.True(a.CriticalPath!.Sum(d => d.Ms) <= a.ElapsedMs + 1, $"path {a.CriticalPath!.Sum(d => d.Ms)} ms exceeds elapsed {a.ElapsedMs} ms");
        Assert.InRange(a.Delays.Count, 0, 10);

        // Pruning: every run ages past its horizon and the pass completes.
        var all = (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Limit: 200), Ct)).Items.Select(i => i.RunId).ToList();
        Assert.Equal(61, all.Count);
        await WorkflowManagementTestsBase.AgeRunsAsync(f, all, TimeSpan.FromDays(30));
        await ExpireAsync(w, f);
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() => session.AnalyzeWorkflowAsync(Admin, parent, cancellationToken: Ct));
        var counted = await session.CompareWorkflowsAsync(Admin, new WorkflowCompareQuery("test.suite", new WorkflowCompareSide(), new WorkflowCompareSide()), Ct);
        Assert.Equal(61L, counted.A.Runs);
        Assert.Empty(counted.Steps!); // nothing to align once every detail is gone
    }

    /// <summary>Every Runwick workflow measurement, from the moment it is created.</summary>
    sealed class Meters : IDisposable
    {
        readonly MeterListener _listener = new();

        public ConcurrentQueue<(string Name, double Value, Dictionary<string, string?> Tags)> Points { get; } = new();

        public Meters()
        {
            _listener.InstrumentPublished = (i, l) =>
            {
                if (i.Meter.Name == "Runwick" && i.Name.StartsWith("runwick.workflow.", StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(i);
                }
            };
            _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
            _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
            _listener.Start();
        }

        void Add(Instrument i, double v, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var d = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var t in tags)
            {
                d[t.Key] = t.Value?.ToString();
            }

            Points.Enqueue((i.Name, v, d));
        }

        public double Sum(string name, params (string Key, string Value)[] tags) =>
            Points.Where(p => p.Name == name && tags.All(t => p.Tags.GetValueOrDefault(t.Key) == t.Value)).Sum(p => p.Value);

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>
    /// WF42: with the instruments on, what is counted equals what the store holds, and replays count nothing twice. The workflow
    /// (own name, own step name) starts twice with one command ID, takes a signal twice (the second is a duplicate) and finishes after a
    /// second activation that replays its first step.
    ///   stored: 1 run, 2 activations (start, wake), 1 attempt of the step, 1 park, finished once
    ///   counted: started = 1 (the resend is "reused", not created), resumed(start) = 1, resumed(wake) = 1, parked = 1, ended(completed) = 1,
    ///            step attempts = 1 (the replay of the step in the wake activation records nothing)
    /// A pause sent twice under one command ID is applied once (one history row) and counted as "replayed" the second time. No label holds a
    /// run ID.
    /// </summary>
    [Fact]
    [Trait("Case", "WF42")]
    public async Task Replays_and_resends_emit_nothing_twice_and_every_count_equals_the_stored_history()
    {
        await using var f = await Start("wfan_emit");
        await using var w = AnalysisHost(f, new SuiteScripts());
        await w.StartAsync();
        var session = Session(w);
        using var meters = new Meters();
        const string Name = "test.analysis.emit";
        var start = new WorkflowStartRequest(Guid.CreateVersion7(), Name, JsonNode.Parse("""{"script":"emit"}"""), BusinessId: "emit-1");
        var created = await session.StartWorkflowAsync(Admin, start, Ct);
        var resent = await session.StartWorkflowAsync(Admin, start, Ct);
        Assert.Equal(("created", created.RunId), (created.Disposition, resent.RunId));
        Assert.NotEqual("created", resent.Disposition);
        await WaitState(w, created.RunId, "waiting");

        var signal = new WorkflowSignalRequest("go", "m-1", JsonValue.Create("x"));
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, created.RunId, signal, Ct)).Disposition);
        Assert.NotEqual("accepted", (await session.SignalWorkflowAsync(Admin, created.RunId, signal, Ct)).Disposition);
        await WaitState(w, created.RunId, "completed");

        var read = (await Store(w).ReadRunAsync(created.RunId, Ct))!;
        Assert.Equal(["start", "wake"], read.Activations.Select(a => a.Reason));
        Assert.Single(read.Attempts);
        Assert.Equal(1d, meters.Sum("runwick.workflow.started", ("runwick.workflow.name", Name), ("runwick.workflow.start_kind", "start")));
        Assert.Equal(1d, meters.Sum("runwick.workflow.resumed", ("runwick.workflow.name", Name), ("runwick.reason", "start")));
        Assert.Equal(1d, meters.Sum("runwick.workflow.resumed", ("runwick.workflow.name", Name), ("runwick.reason", "wake")));
        Assert.Equal(1d, meters.Sum("runwick.workflow.parked", ("runwick.workflow.name", Name)));
        await WorkerHost.WaitUntil(() => meters.Sum("runwick.workflow.ended", ("runwick.workflow.name", Name), ("runwick.outcome", "completed")) >= 1, Long, "ended counted");
        Assert.Equal(1d, meters.Sum("runwick.workflow.ended", ("runwick.workflow.name", Name)));
        Assert.Equal(1d, meters.Sum("runwick.workflow.step.attempts", ("runwick.workflow.step", "emit_once_step"), ("runwick.outcome", "succeeded")));

        // A pause sent twice under one command ID: one applied (one history row), the second counted as a replay.
        var second = await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), Name, JsonNode.Parse("""{"script":"emit"}"""),
            BusinessId: "emit-2"), Ct);
        await WaitState(w, second.RunId, "waiting");
        var detail = await session.GetWorkflowAsync(Admin, second.RunId, Ct);
        var pause = Command(detail);
        Assert.True((await session.ControlWorkflowAsync(Admin, second.RunId, "pause", pause, Ct)).Succeeded, "pause refused");
        Assert.True((await session.ControlWorkflowAsync(Admin, second.RunId, "pause", pause, Ct)).Succeeded, "pause refused");
        Assert.Single((await session.ListWorkflowHistoryAsync(Admin, second.RunId, cancellationToken: Ct)).Items, h => h.Operation.Contains("ause", StringComparison.Ordinal));
        Assert.True(meters.Sum("runwick.workflow.interventions", ("runwick.management.operation", "WorkflowPause"), ("runwick.result", "replayed")) >= 1,
            "no replayed WorkflowPause intervention counted");
        Assert.True(meters.Sum("runwick.workflow.interventions", ("runwick.management.operation", "WorkflowPause"), ("runwick.result", "applied")) >= 1,
            "no applied WorkflowPause intervention counted");

        // Bounded dimensions: no run ID in any label.
        foreach (var id in new[] { created.RunId, second.RunId })
        {
            Assert.DoesNotContain(meters.Points, p => p.Tags.Values.Any(v => v is not null && (v.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase)
                || v.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase))));
        }
    }

    // ------------------------------------------------------------------ WF44

    /// <summary>
    /// WF44 through the session: runs started with attributes are found by one attribute and by two, only a caller who may read their queue
    /// finds any, a value nobody has finds none, and a continuation (continue as new) carries the attributes to its successor, which the same
    /// lookup then finds too. Runs: r1 {tenant acme, region eu}, r2 {acme, us}, r3 {other, eu}, chain {tenant chain} continued once.
    /// </summary>
    [Fact]
    [Trait("Case", "WF44")]
    public async Task Attribute_lookup_by_one_and_two_attributes_finds_only_authorized_runs_and_follows_a_continuation()
    {
        await using var f = await Start("wfan_attr");
        var scripts = new SuiteScripts();
        scripts.Scripts["hold"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        scripts.Scripts["chain"] = async (input, wf, _) =>
        {
            if (input.N == 0)
            {
                await wf.ContinueAsNewAsync(new SuiteWorkflow("chain", 1));
            }

            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        await using var w = Host(f, scripts, concurrency: 2);
        await w.StartAsync();
        var session = Session(w);
        var r1 = await Run(w, "hold", "r1", new Dictionary<string, string> { ["tenant"] = "acme", ["region"] = "eu" });
        var r2 = await Run(w, "hold", "r2", new Dictionary<string, string> { ["tenant"] = "acme", ["region"] = "us" });
        var r3 = await Run(w, "hold", "r3", new Dictionary<string, string> { ["tenant"] = "other", ["region"] = "eu" });
        var chain = await Run(w, "chain", "chain-1", new Dictionary<string, string> { ["tenant"] = "chain" });
        await WaitState(w, chain, "continued");

        async Task<List<Guid>> Find(ManagementCaller caller, params (string Name, string Value)[] attributes) =>
            [.. (await session.LookupWorkflowsAsync(caller, new WorkflowLookupRequest(Attributes: attributes.ToDictionary(a => a.Name, a => a.Value)), Ct)).Items
                .Select(i => i.RunId).Order()];

        Assert.Equal(new[] { r1, r2 }.Order(), await Find(Admin, ("tenant", "acme")));
        Assert.Equal([r1], await Find(Admin, ("tenant", "acme"), ("region", "eu")));
        Assert.Equal(new[] { r1, r3 }.Order(), await Find(Admin, ("region", "eu")));
        Assert.Empty(await Find(Admin, ("tenant", "acme"), ("region", "asia")));
        Assert.Empty(await Find(Scoped("elsewhere", "other-queue"), ("tenant", "acme"))); // the runs are on "default"
        Assert.Equal(new[] { r1, r2 }.Order(), await Find(Scoped("here", "default"), ("tenant", "acme")));

        // The continuation: the successor holds the same attributes and the lookup finds both members of the chain.
        var successor = (await session.GetWorkflowAsync(Admin, chain, Ct)).Lineage.SuccessorRunId!.Value;
        Assert.Equal(new Dictionary<string, string> { ["tenant"] = "chain" }.OrderBy(a => a.Key), (await session.GetWorkflowAsync(Admin, successor, Ct)).Attributes.OrderBy(a => a.Key));
        Assert.Equal(new[] { chain, successor }.Order(), await Find(Admin, ("tenant", "chain")));
    }

    /// <summary>
    /// WF44, one million runs stored: the attribute lookup answers inside the management query budget (the call would raise
    /// query_budget_exceeded otherwise) and only from the attribute index. Runs only when RUNWICK_WF_MILLION=1 (the evidence run): it
    /// inserts 1,000,000 finished runs with 100,000 tenants of 10 runs each straight into the store, plus three real runs of tenant "needle".
    /// </summary>
    [Fact]
    [Trait("Case", "WF44")]
    public async Task Attribute_lookup_with_one_million_runs_stored_stays_inside_the_query_budget()
    {
        if (Environment.GetEnvironmentVariable("RUNWICK_WF_MILLION") != "1")
        {
            Assert.Skip("set RUNWICK_WF_MILLION=1 to run (evidence run only)");
        }

        await using var f = await Start("wfan_million");
        var scripts = new SuiteScripts();
        scripts.Scripts["hold"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts, concurrency: 2);
        await w.StartAsync();
        var session = Session(w);
        var needles = new[]
        {
            await Run(w, "hold", "n1", new Dictionary<string, string> { ["tenant"] = "needle", ["region"] = "eu" }),
            await Run(w, "hold", "n2", new Dictionary<string, string> { ["tenant"] = "needle", ["region"] = "us" }),
            await Run(w, "hold", "n3", new Dictionary<string, string> { ["tenant"] = "needle", ["region"] = "eu" }),
        };
        await SeedMillionAsync(f);

        async Task<(List<Guid> Ids, TimeSpan Took)> Find(params (string Name, string Value)[] attributes)
        {
            var timer = Stopwatch.StartNew();
            var page = await session.LookupWorkflowsAsync(Admin, new WorkflowLookupRequest(Attributes: attributes.ToDictionary(a => a.Name, a => a.Value)), Ct);
            return ([.. page.Items.Select(i => i.RunId)], timer.Elapsed);
        }

        var one = await Find(("tenant", "needle"));
        Assert.Equal(needles.Order(), one.Ids.Order());
        Assert.True(one.Took < TimeSpan.FromSeconds(2), $"one attribute took {one.Took}");
        var two = await Find(("tenant", "needle"), ("region", "eu"));
        Assert.Equal(2, two.Ids.Count);
        Assert.True(two.Took < TimeSpan.FromSeconds(2), $"two attributes took {two.Took}");
        var popular = await Find(("tenant", "tenant-7"));
        Assert.Equal(10, popular.Ids.Count);
        Assert.True(popular.Took < TimeSpan.FromSeconds(2), $"a populated tenant took {popular.Took}");

        var timer = Stopwatch.StartNew();
        var list = await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "completed", Limit: 50), Ct);
        Assert.Equal(50, list.Items.Count);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"the list took {timer.Elapsed}");
        if (Kind == StoreKind.Redis)
        {
            var filter = new Dictionary<string, string> { ["tenant"] = "tenant-7" };
            Assert.Equal(popular.Ids.Order(), (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Attributes: filter), Ct))
                .Items.Select(i => i.RunId).Order());
            Assert.Equal(10L, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(Attributes: filter), Ct)).Total);
            filter["region"] = "r7-0";
            Assert.Equal(5, (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Attributes: filter), Ct)).Items.Count);
            Assert.Equal(5L, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(Attributes: filter), Ct)).Total);
            var side = new WorkflowCompareSide(Version: 1);
            var compared = await session.CompareWorkflowsAsync(Admin, new WorkflowCompareQuery("test.million", side, side, Attributes: filter), Ct);
            Assert.Equal((5L, 5L), (compared.A.Runs, compared.B.Runs));
        }
    }

    static async Task SeedMillionAsync(DriverFixture f)
    {
        switch (f.Kind)
        {
            case StoreKind.Redis:
            {
                // Synthetic completed run rows as on SQL, not just index members.
                // Use a dedicated test server: these layout-4 hashes and indexes
                // need several GiB. Keep the pipeline bounded even with AOF always.
                var db = (await RedisServer.AdminAsync()).GetDatabase();
                var prefix = RedisServer.Key(f.Application, "wf:");
                const string Cell = "12:test.million1:17:default9:completed-";
                var done = DateTimeOffset.UtcNow.AddDays(-1);
                var completed = done.UtcTicks.ToString("D19", CultureInfo.InvariantCulture);
                var doc = new JsonObject
                {
                    ["Application"] = f.Application, ["Name"] = "test.million", ["Version"] = 1, ["Queue"] = "default",
                    ["State"] = "completed", ["Generation"] = 1, ["Revision"] = 1, ["Seq"] = 1,
                    ["CompletedAt"] = done, ["UpdatedAt"] = done,
                };
                await db.SortedSetAddAsync(prefix + "ix:cells", Cell, 0);
                const int Batch = 500;
                for (var start = 0; start < 1_000_000; start += Batch)
                {
                    Ct.ThrowIfCancellationRequested();
                    var writes = new List<Task>(2 * Batch + 4);
                    var attrs = new SortedSetEntry[2 * Batch];
                    var created = new SortedSetEntry[Batch];
                    var finished = new SortedSetEntry[Batch];
                    for (var i = 0; i < Batch; i++)
                    {
                        var n = start + i;
                        var id = Guid.NewGuid().ToString("N");
                        var at = done.AddSeconds(-n);
                        var tenant = "tenant-" + (n % 100_000).ToString(CultureInfo.InvariantCulture);
                        // 500 members per region, within the bounded intersection budget.
                        var region = FormattableString.Invariant($"r{n % 1000}-{n / 100_000 % 2}");
                        doc["BusinessId"] = "m-" + id;
                        doc["CreatedAt"] = at;
                        writes.Add(db.HashSetAsync(prefix + id, [new HashEntry("doc", doc.ToJsonString()), new HashEntry("cas", 1),
                            new HashEntry("input", "{}"), new HashEntry("queue", "default")]));
                        writes.Add(db.HashSetAsync(prefix + id + ":a", [new HashEntry("tenant", tenant), new HashEntry("region", region)]));
                        attrs[2 * i] = new SortedSetEntry($"6:tenant{tenant.Length}:{tenant}{id}", 0);
                        attrs[2 * i + 1] = new SortedSetEntry($"6:region{region.Length}:{region}{id}", 0);
                        created[i] = new SortedSetEntry((DateTimeOffset.MaxValue.UtcTicks - at.UtcTicks).ToString("D19", CultureInfo.InvariantCulture) + "|" + id, 0);
                        finished[i] = new SortedSetEntry(completed + "|" + id, 0);
                    }

                    writes.Add(db.SortedSetAddAsync(prefix + "attrs", attrs));
                    writes.Add(db.SortedSetAddAsync(prefix + "ix:c", created));
                    writes.Add(db.SortedSetAddAsync(prefix + "ix:k:" + Cell, created));
                    writes.Add(db.SortedSetAddAsync(prefix + "ix:done", finished));
                    await Task.WhenAll(writes);
                }

                Assert.Equal(1_000_000L, await db.SortedSetLengthAsync(prefix + "ix:k:" + Cell));
                break;
            }

            case StoreKind.Sqlite:
            {
                using var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False");
                conn.Open();
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var sql in new[]
                {
                    """
                    PRAGMA busy_timeout = 600000;
                    WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000000)
                    INSERT INTO runwick_wf_runs (run_id, application, name, version, queue, business_id, state, revision, activation_seq, input, created_at,
                        updated_at, completed_at, chain_depth, generation)
                    SELECT randomblob(16), @app, 'test.million', 1, 'default', 'm-' || i, 'completed', 1, 0, x'', @now - 86400000 - i * 1000, @now,
                        @now - 86400000, 0, 1 FROM n
                    """,
                    """
                    INSERT INTO runwick_wf_attributes (run_id, name, value)
                    SELECT run_id, 'tenant', 'tenant-' || (CAST(substr(business_id, 3) AS INTEGER) % 100000) FROM runwick_wf_runs WHERE name = 'test.million'
                    """,
                    """
                    INSERT INTO runwick_wf_attributes (run_id, name, value)
                    SELECT run_id, 'region', CASE WHEN CAST(substr(business_id, 3) AS INTEGER) % 2 = 0 THEN 'eu' ELSE 'us' END FROM runwick_wf_runs WHERE name = 'test.million'
                    """,
                    "ANALYZE",
                })
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandTimeout = 900;
                    cmd.CommandText = sql;
                    if (sql.Contains("@app", StringComparison.Ordinal))
                    {
                        cmd.Parameters.AddWithValue("@app", f.Application);
                        cmd.Parameters.AddWithValue("@now", now);
                    }

                    cmd.ExecuteNonQuery();
                }

                break;
            }

            default:
            {
                await using var conn = new NpgsqlConnection(f.AdminConnectionString);
                await conn.OpenAsync();
                foreach (var sql in new[]
                {
                    """
                    INSERT INTO runwick.wf_runs (run_id, application, name, version, queue, business_id, state, revision, activation_seq, input, created_at,
                        updated_at, completed_at, chain_depth, generation)
                    SELECT gen_random_uuid(), @app, 'test.million', 1, 'default', 'm-' || g, 'completed', 1, 0, ''::bytea,
                        now() - interval '1 day' - g * interval '1 second', now(), now() - interval '1 day', 0, 1
                    FROM generate_series(1, 1000000) AS g
                    """,
                    """
                    INSERT INTO runwick.wf_attributes (run_id, name, value)
                    SELECT run_id, 'tenant', 'tenant-' || (substr(business_id, 3)::int % 100000) FROM runwick.wf_runs WHERE name = 'test.million' AND application = @app
                    """,
                    """
                    INSERT INTO runwick.wf_attributes (run_id, name, value)
                    SELECT run_id, 'region', CASE WHEN substr(business_id, 3)::int % 2 = 0 THEN 'eu' ELSE 'us' END FROM runwick.wf_runs
                    WHERE name = 'test.million' AND application = @app
                    """,
                    "ANALYZE runwick.wf_runs",
                    "ANALYZE runwick.wf_attributes",
                })
                {
                    await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 900 };
                    if (sql.Contains("@app", StringComparison.Ordinal))
                    {
                        cmd.Parameters.AddWithValue("app", f.Application);
                    }

                    await cmd.ExecuteNonQueryAsync();
                }

                break;
            }
        }
    }

    // ------------------------------------------------------------------ WF13

    /// <summary>
    /// WF13: one retention pass over runs in every kind of state. Open runs keep their whole detail (waiting, paused, needing attention); so
    /// does a continued run while its successor is open, and a child while its parent is open. Finished runs (completed, cancelled) expire.
    /// Then every open run is closed and the next pass expires all of them, the chain and the child included.
    /// </summary>
    [Fact]
    [Trait("Case", "WF13")]
    public async Task One_retention_pass_over_every_run_state_keeps_what_is_open_or_linked_to_an_open_run_and_then_expires_everything_once_closed()
    {
        await using var f = await Start("wfan_ret");
        var scripts = new SuiteScripts();
        scripts.Scripts["done"] = async (_, wf, _) => await wf.StepAsync("work", () => Task.FromResult("ok"));
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        scripts.Scripts["stuck"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult("ch"));
            await wf.StepAsync("ship", () => Task.FromException<string>(new PermanentJobFailureException("no_stock", "out of stock")));
            return "never";
        };
        scripts.Scripts["chain"] = async (input, wf, _) =>
        {
            if (input.N == 0)
            {
                await wf.ContinueAsNewAsync(new SuiteWorkflow("chain", 1));
            }

            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        scripts.Scripts["kid"] = async (_, wf, _) => await wf.StepAsync("work", () => Task.FromResult("k"));
        scripts.Scripts["parent"] = async (_, wf, _) => await wf.RunWorkflowAsync("kid", new SuiteWorkflow("kid")) + (await wf.WaitForEventAsync<string>("go")).Value;
        await using var w = Host(f, scripts, concurrency: 3);
        await w.StartAsync();
        var (session, client) = (Session(w), Client(w));

        var done = await Run(w, "done", "done");
        var cancelled = await Run(w, "wait", "cancelled");
        var waiting = await Run(w, "wait", "waiting");
        var paused = await Run(w, "wait", "paused");
        var stuck = await Run(w, "stuck", "stuck");
        var chain = await Run(w, "chain", "chain");
        var parent = await Run(w, "parent", "parent");
        await WaitState(w, done, "completed");
        await WaitState(w, cancelled, "waiting");
        await WaitState(w, waiting, "waiting");
        await WaitState(w, paused, "waiting");
        await WaitState(w, stuck, "needs_attention");
        await WaitState(w, chain, "continued");
        await WaitState(w, parent, "waiting");
        Assert.True(await client.CancelAsync(new WorkflowRunId(cancelled), Ct));
        await WaitState(w, cancelled, "cancelled");
        Assert.True((await session.ControlWorkflowAsync(Admin, paused, "pause", Command(await session.GetWorkflowAsync(Admin, paused, Ct)), Ct)).Succeeded);
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, paused, Ct).GetAwaiter().GetResult().Run.Paused, Long, "paused");
        var successor = (await session.GetWorkflowAsync(Admin, chain, Ct)).Lineage.SuccessorRunId!.Value;
        await WaitState(w, successor, "waiting");
        var kid = (await Store(w).ReadRunAsync(parent, Ct))!.Waits.Single(x => x.Kind == "workflow").ChildId!.Value;
        await WaitState(w, kid, "completed");

        var everything = new[] { done, cancelled, waiting, paused, stuck, chain, parent, successor, kid };
        await WorkflowManagementTestsBase.AgeRunsAsync(f, everything, TimeSpan.FromDays(30));
        await ExpireAsync(w, f);
        async Task<bool> Expired(Guid run) => (await session.GetWorkflowAsync(Admin, run, Ct)).Run.DetailExpired;
        Assert.True(await Expired(done));
        Assert.True(await Expired(cancelled));
        foreach (var kept in new[] { waiting, paused, stuck, chain, parent, successor, kid })
        {
            Assert.False(await Expired(kept), $"run {kept} lost its detail while it, or the run it belongs to, was open");
            await session.ListWorkflowStepsAsync(Admin, kept, cancellationToken: Ct); // and it reads (no 410)
        }

        // Close every open run, age them again and pass again: now nothing is left with detail.
        var control = (await session.GetWorkflowAsync(Admin, paused, Ct));
        Assert.True((await session.ControlWorkflowAsync(Admin, paused, "resume", Command(control), Ct)).Succeeded);
        var n = 0;
        foreach (var run in new[] { waiting, paused, successor, parent })
        {
            await client.SignalAsync(new WorkflowRunId(run), "go", "x", "m-" + n++, ct: Ct);
        }

        Assert.True((await session.ControlWorkflowAsync(Admin, stuck, "cancel", Command(await session.GetWorkflowAsync(Admin, stuck, Ct)), Ct)).Succeeded);
        foreach (var run in new[] { waiting, paused, successor, parent })
        {
            await WaitState(w, run, "completed");
        }

        await WaitState(w, stuck, "cancelled");
        await WorkflowManagementTestsBase.AgeRunsAsync(f, everything, TimeSpan.FromDays(30));
        await ExpireAsync(w, f);
        await ExpireAsync(w, f); // a second pass: a member kept for its open successor or parent, met before they expired, is met again
        foreach (var run in everything)
        {
            Assert.True(await Expired(run), $"run {run} kept its detail after everything closed and aged");
        }
    }

    /// <summary>
    /// WF13: what proves a start survives the pruning of the run's detail. After the run's detail expired, the same start (same business ID
    /// and input) still answers the same run and does not create another; a start with a changed input is still refused as a conflict; a
    /// start sent through the session with its command ID again returns the first run. The audit rows of a reveal and of operator
    /// commands are still there after every relevant cleanup class has run.
    /// </summary>
    [Fact]
    [Trait("Case", "WF13")]
    [Trait("Case", "WF03")]
    public async Task Start_receipts_and_business_bindings_survive_detail_expiry_and_the_audit_is_kept()
    {
        await using var f = await Start("wfan_bind");
        var scripts = new SuiteScripts();
        scripts.Scripts["done"] = async (_, wf, _) => await wf.StepAsync("work", () => Task.FromResult("ok"));
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts, concurrency: 2);
        await w.StartAsync();
        var (session, client) = (Session(w), Client(w));

        var first = await client.StartAsync(new SuiteWorkflow("done"), new WorkflowStartOptions { BusinessId = "bind-1" }, Ct);
        Assert.True(first.Created);
        var viaSession = new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite", JsonNode.Parse("""{"script":"done","n":2}"""), BusinessId: "bind-2");
        var second = await session.StartWorkflowAsync(Admin, viaSession, Ct);
        await WaitState(w, first.RunId.Value, "completed");
        await WaitState(w, second.RunId, "completed");
        await session.RevealWorkflowAsync(Admin, first.RunId.Value, false, new WorkflowRevealRequest("result", Reason: "check"), Ct);
        var open = await Run(w, "wait", "open-run");
        await WaitState(w, open, "waiting");
        Assert.True((await session.ControlWorkflowAsync(Admin, open, "pause", Command(await session.GetWorkflowAsync(Admin, open, Ct)), Ct)).Succeeded);

        await WorkflowManagementTestsBase.AgeRunsAsync(f, [first.RunId.Value, second.RunId], TimeSpan.FromDays(30));
        await ExpireAsync(w, f);
        Assert.True((await session.GetWorkflowAsync(Admin, first.RunId.Value, Ct)).Run.DetailExpired);
        Assert.True((await session.GetWorkflowAsync(Admin, second.RunId, Ct)).Run.DetailExpired);

        // The proof of the start outlives the detail.
        var again = await client.StartAsync(new SuiteWorkflow("done"), new WorkflowStartOptions { BusinessId = "bind-1" }, Ct);
        Assert.Equal((false, first.RunId), (again.Created, again.RunId));
        var changed = await Assert.ThrowsAsync<WorkflowException>(() => client.StartAsync(new SuiteWorkflow("done", 5), new WorkflowStartOptions { BusinessId = "bind-1" }, Ct));
        Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, changed.Code);
        var resent = await session.StartWorkflowAsync(Admin, viaSession, Ct);
        Assert.Equal((second.RunId, "reused"), (resent.RunId, resent.Disposition));
        Assert.Equal(2L, (await Store(w).CountRunsAsync(new WorkflowRunFilter(null, Name: "test.suite"), Ct)).Where(c => c.State == "completed").Sum(c => c.Runs));

        // The audit is kept after every class that could touch it has run.
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        foreach (var recordClass in new[] { RecordClasses.JobDetailCompleted, RecordClasses.ReceiptsDurable, RecordClasses.ManagementAudit })
        {
            Assert.NotEqual("failed", (await retention.RunCleanupBatchAsync(f.Application, recordClass, new CleanupLimits(500, 1 << 20, TimeSpan.FromSeconds(10)), Ct)).Status);
        }

        // Management starts use binding-lifetime proof, not a short-lived
        // storage_commands receipt. Check both matching and changed requests
        // after running ordinary receipt cleanup, through a fresh client.
        await using var reader = Host(f, scripts, "start-retry");
        var replay = await Session(reader).StartWorkflowAsync(Admin, viaSession, Ct);
        Assert.Equal((second.RunId, "reused"), (replay.RunId, replay.Disposition));
        var conflict = await Assert.ThrowsAsync<ManagementConflictException>(() =>
            Session(reader).StartWorkflowAsync(Admin, viaSession with { BusinessId = "different" }, Ct));
        Assert.Equal(RunwickErrorCodes.CommandConflict, conflict.Code);

        var audit = await session.GetAuditStatsAsync(Admin, cancellationToken: Ct);
        Assert.Contains(audit.Operations, o => o.Operation == "RevealPayload" && o.Count >= 1);
        Assert.Contains(audit.Operations, o => o.Operation == "WorkflowPause" && o.Count >= 1);
        Assert.Contains((await session.ListWorkflowHistoryAsync(Admin, open, cancellationToken: Ct)).Items, h => h.Operation.Contains("ause", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("prune-first")]
    [InlineData("rerun-first")]
    [InlineData("race")]
    [Trait("Case", "WF13")]
    public async Task A_rerun_racing_pruning_either_keeps_the_prefix_or_refuses_the_expired_generation(string order)
    {
        await using var f = await Start("wfan_cut");
        var scripts = new SuiteScripts();
        scripts.Scripts["cut"] = async (_, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => Task.FromResult(scripts.Hit("charge")));
            var ship = await wf.StepAsync("ship", () => Task.FromResult(scripts.Hit("ship")));
            return $"{charge}:{ship}";
        };
        Guid run;
        await using (var seed = Host(f, scripts))
        {
            await seed.StartAsync();
            run = await Run(seed, "cut", "cut-1");
            await WaitState(seed, run, "completed");
        }

        // No background cleanup and no consumer of generation two until the race is decided.
        await using var cleaner = Host(f, scripts, "cleaner");
        await using var writer = Host(f, scripts, "operator");
        var session = Session(writer);
        var before = await session.GetWorkflowAsync(Admin, run, Ct);
        var ship = (await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items.Single(s => s.Name == "ship");
        var request = Command(before) with { Reason = "repeat shipment", StepId = ship.StepId, Acknowledge = true };
        await WorkflowManagementTestsBase.AgeRunsAsync(f, [run], TimeSpan.FromDays(30));

        async Task<bool> Rerun()
        {
            try
            {
                var result = await session.ControlWorkflowAsync(Admin, run, "rerun", request, Ct);
                Assert.True(result.Succeeded, result.Code);
                return true;
            }
            catch (ManagementDetailExpiredException)
            {
                return false;
            }
        }

        if (order == "prune-first")
        {
            await ExpireAsync(cleaner, f);
        }

        var rerun = Rerun();
        if (order == "rerun-first")
        {
            Assert.True(await rerun);
        }

        await Task.WhenAll(rerun, ExpireAsync(cleaner, f));
        var applied = await rerun;
        var after = await session.GetWorkflowAsync(Admin, run, Ct);
        Assert.Equal(!applied, after.Run.DetailExpired);
        Assert.Equal(applied ? 2 : 1, after.Run.Generation);
        Assert.Equal((1, 1), (scripts.Count("charge"), scripts.Count("ship")));
        if (!applied)
        {
            Assert.Equal("completed", after.Run.State);
            Assert.False(await Rerun());
            Assert.Empty((await Store(writer).ReadRunAsync(run, Ct))!.Steps);
            return;
        }

        Assert.NotEqual("prune-first", order);
        Assert.True((await session.ControlWorkflowAsync(Admin, run, "rerun", request, Ct)).Replayed);
        Assert.Equal("charge", Assert.Single((await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items).Name);
        await writer.StartAsync();
        var outcome = await Client(writer).WaitForResultAsync<string>(new WorkflowRunId(run), Ct).WaitAsync(Long, Ct);
        Assert.Equal("1:2", outcome.Value);
        Assert.Equal((1, 2), (scripts.Count("charge"), scripts.Count("ship")));
    }

    /// <summary>
    /// WF13: a reveal racing the retention batches that expire the run. Whenever the reveal answers, it shows the exact stored value
    /// ("ok") or says the detail has expired (410); never anything else, and every value shown has its audit row. After the pass the answer is
    /// always "expired".
    /// </summary>
    [Fact]
    [Trait("Case", "WF13")]
    public async Task A_reveal_racing_the_retention_batches_shows_the_exact_value_or_says_expired_and_every_shown_value_is_audited()
    {
        await using var f = await Start("wfan_race");
        var scripts = new SuiteScripts();
        scripts.Scripts["big"] = async (_, wf, _) =>
        {
            for (var i = 0; i < 30; i++)
            {
                await wf.StepAsync("big", () => Task.FromResult(new string('b', 32 * 1024)), key: i.ToString(CultureInfo.InvariantCulture));
            }

            return "ok";
        };
        await using var w = Host(f, scripts, concurrency: 2);
        await w.StartAsync();
        var session = Session(w);
        var run = await Run(w, "big", "race-1");
        await WaitState(w, run, "completed");
        await WorkflowManagementTestsBase.AgeRunsAsync(f, [run], TimeSpan.FromDays(30));

        var request = new WorkflowRevealRequest("result", Reason: "race");
        var before = await session.RevealWorkflowAsync(Admin, run, false, request, Ct);
        Assert.Equal("ok", before.Value!.GetValue<string>());
        var shown = 1;
        // A reveal can start before expiry and finish after the last batch.
        // Keep reading until this same reader sees the transition.
        async Task RevealUntilExpired()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(Long);
            while (true)
            {
                try
                {
                    var r = await session.RevealWorkflowAsync(Admin, run, false, request, timeout.Token);
                    Assert.Equal("ok", r.Value!.GetValue<string>());
                    shown++;
                }
                catch (ManagementDetailExpiredException)
                {
                    return;
                }

                await Task.Delay(5, timeout.Token);
            }
        }

        await Task.WhenAll(RevealUntilExpired(), ExpireAsync(w, f, new CleanupLimits(10, 100 * 1024, TimeSpan.FromSeconds(10))));
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() => session.RevealWorkflowAsync(Admin, run, false, new WorkflowRevealRequest("result", Reason: "after"), Ct));
        var audited = (await session.GetAuditStatsAsync(Admin, cancellationToken: Ct)).Operations.Where(o => o.Operation == "RevealPayload").Sum(o => o.Count);
        Assert.True(audited >= shown, $"{shown} values shown but {audited} audit rows");
    }

    // ------------------------------------------------------------------ WF31

    /// <summary>
    /// WF31: last progress stays where it was while the lease is renewed. A step body holds the run "running" through at least two lease
    /// renewals (the engine's own "renewed" events); in that time the run's revision, its last update, its steps and its history do not change.
    /// </summary>
    [Fact]
    [Trait("Case", "WF31")]
    public async Task Lease_renewals_without_step_progress_leave_the_runs_last_progress_unchanged()
    {
        await using var f = await Start("wfan_lease");
        var scripts = new SuiteScripts();
        var inStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["slow"] = async (_, wf, _) =>
        {
            await wf.StepAsync("first", () => Task.FromResult(1));
            await wf.StepAsync("slow", async () =>
            {
                inStep.TrySetResult();
                await release.Task;
                return 2;
            });
            return "ok";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var run = await Run(w, "slow", "slow-1");
        await inStep.Task.WaitAsync(Long);
        await WaitState(w, run, "running");

        var before = await session.GetWorkflowAsync(Admin, run, Ct);
        var stepsBefore = (await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items.Select(s => (s.StepId, s.State)).ToList();
        var historyBefore = (await session.ListWorkflowHistoryAsync(Admin, run, cancellationToken: Ct)).Items.Count;
        var renewed = w.Events.Count(e => e.Name == "renewed");
        await WorkerHost.WaitUntil(() => w.Events.Count(e => e.Name == "renewed") >= renewed + 2, Long, "two lease renewals");

        var after = await session.GetWorkflowAsync(Admin, run, Ct);
        Assert.Equal("running", after.Run.State);
        Assert.Equal((before.Run.Revision, before.Run.UpdatedAt, before.Run.Generation), (after.Run.Revision, after.Run.UpdatedAt, after.Run.Generation));
        Assert.Equal(stepsBefore, (await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items.Select(s => (s.StepId, s.State)).ToList());
        Assert.Equal(historyBefore, (await session.ListWorkflowHistoryAsync(Admin, run, cancellationToken: Ct)).Items.Count);
        release.SetResult();
        await WaitState(w, run, "completed");
    }

    /// <summary>
    /// WF31: a stalled wake scanner. A run sleeping on a 10-minute timer has its wait's due time moved five minutes into the past while no
    /// worker runs and its timer job is cancelled (the wake is lost; a healthy timer would keep its own time). The operator's views still call it "waiting", and list and stats call it overdue (more than one
    /// minute past due); once a worker starts, its recovery wakes the run, it completes, and the overdue count falls back to 0.
    /// </summary>
    [Fact]
    [Trait("Case", "WF31")]
    public async Task A_wake_that_stalls_is_shown_as_overdue_while_the_run_still_reads_as_waiting_and_clears_when_a_worker_wakes_it()
    {
        await using var f = await Start("wfan_stall");
        var scripts = new SuiteScripts();
        scripts.Scripts["nap"] = async (_, wf, _) =>
        {
            await wf.SleepAsync("nap", TimeSpan.FromMinutes(10));
            return "awake";
        };
        Guid run;
        await using (var first = Host(f, scripts))
        {
            await first.StartAsync();
            run = await Run(first, "nap", "nap-1");
            await WaitState(first, run, "waiting");
        }

        var ago = TimeSpan.FromMinutes(5);
        await (f.Kind == StoreKind.Sqlite
            ? TextAsync(f, "UPDATE runwick.wf_waits SET due_at = @d WHERE run_id = @r AND due_at IS NOT NULL", ("d", (DateTimeOffset.UtcNow - ago).ToUnixTimeMilliseconds()), ("r", run))
            : TextAsync(f, "UPDATE runwick.wf_waits SET due_at = now() - @ago WHERE run_id = @r AND due_at IS NOT NULL", ("ago", ago), ("r", run)));

        await using var second = Host(f, scripts);
        var session = Session(second);

        // The wake is lost: the wait is due and its timer job is gone (a healthy timer would fire at its own time; recovery repairs only this case, 24 §11).
        var control = second.Services.GetRequiredService<IJobControl>();
        foreach (var row in await TextAsync(f, """
            SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j
            WHERE j.state = 'pending' AND j.job_id = (SELECT timer_job FROM runwick.wf_waits WHERE run_id = @r)
            """, ("r", run)))
        {
            var parts = row.Split('|');
            Assert.Equal("cancelled", (await control.CancelAsync(new JobTarget(new JobId(Guid.Parse(parts[0])), int.Parse(parts[1], CultureInfo.InvariantCulture),
                long.Parse(parts[2], CultureInfo.InvariantCulture)), new ManagementActor("test", null, "test"), "test")).Effect);
        }

        var stalled = Assert.Single((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Overdue: true), Ct)).Items);
        Assert.Equal((run, "waiting"), (stalled.RunId, stalled.State));
        Assert.True(stalled.DueAt < DateTimeOffset.UtcNow.AddMinutes(-4), $"due {stalled.DueAt}");
        Assert.Equal(1L, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(), Ct)).Overdue);

        await second.StartAsync(); // a worker's recovery finds the lost wake
        await WaitState(second, run, "completed");
        Assert.Empty((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Overdue: true), Ct)).Items);
        Assert.Equal(0L, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(), Ct)).Overdue);
    }

    /// <summary>
    /// WF31: a saturated queue. One execution slot is held by a run whose step is blocked; three more runs are started. The views tell the
    /// two states apart: the first is "running", the other three are "ready" (queued; nothing of theirs has run), and the stats count them
    /// per state with an age for the oldest queued run. When the slot frees all four complete.
    /// </summary>
    [Fact]
    [Trait("Case", "WF31")]
    public async Task A_saturated_queue_shows_the_running_run_apart_from_the_queued_ones()
    {
        await using var f = await Start("wfan_sat");
        var scripts = new SuiteScripts();
        var inStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["block"] = async (_, wf, _) => await wf.StepAsync("block", async () =>
        {
            inStep.TrySetResult();
            await release.Task;
            return "b";
        });
        scripts.Scripts["quick"] = async (_, wf, _) => await wf.StepAsync("work", () => Task.FromResult("q"));
        await using var w = Host(f, scripts, concurrency: 1);
        await w.StartAsync();
        var session = Session(w);
        var blocker = await Run(w, "block", "blocker");
        await inStep.Task.WaitAsync(Long);
        await WaitState(w, blocker, "running");
        var queued = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            queued.Add(await Run(w, "quick", "queued-" + i));
        }

        await Task.Delay(500, Ct); // time for the queued runs to age and for any wrong claim to show
        Assert.Equal([blocker], (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "running"), Ct)).Items.Select(i => i.RunId));
        Assert.Equal(queued.Order(), (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "ready"), Ct)).Items.Select(i => i.RunId).Order());
        var stats = await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(), Ct);
        Assert.Equal(1L, stats.Cells.Where(c => c.State == "running").Sum(c => c.Runs));
        var ready = Assert.Single(stats.Cells, c => c.State == "ready");
        Assert.Equal(3L, ready.Runs);
        Assert.True(ready.OldestAgeSeconds >= 0.4, $"oldest queued run is {ready.OldestAgeSeconds} s old");
        Assert.All(queued, id => Assert.Empty(Store(w).ReadRunAsync(id, Ct).GetAwaiter().GetResult()!.Steps));

        release.SetResult();
        foreach (var run in queued.Append(blocker))
        {
            await WaitState(w, run, "completed");
        }
    }

    /// <summary>
    /// WF31: a detail that expires while an operator is paging through it. The first page of steps is read, the retention pass marks the run
    /// (while its records are still being deleted in chunks), and the next page, asked for with the first page's cursor, is refused with the
    /// documented 410 detail_expired: never an empty page, never a shorter list.
    /// </summary>
    [Fact]
    [Trait("Case", "WF31")]
    public async Task A_detail_that_expires_between_two_pages_is_refused_explicitly_on_the_second()
    {
        await using var f = await Start("wfan_page");
        var scripts = new SuiteScripts();
        scripts.Scripts["many"] = async (_, wf, _) =>
        {
            for (var i = 0; i < 12; i++)
            {
                await wf.StepAsync("big", () => Task.FromResult(new string('b', 32 * 1024)), key: i.ToString(CultureInfo.InvariantCulture));
            }

            return "ok";
        };
        await using var w = Host(f, scripts, concurrency: 1);
        await w.StartAsync();
        var session = Session(w);
        var run = await Run(w, "many", "many-1");
        await WaitState(w, run, "completed");
        var page1 = await session.ListWorkflowStepsAsync(Admin, run, 5, cancellationToken: Ct);
        Assert.Equal(5, page1.Items.Count);
        Assert.NotNull(page1.Next);
        var page2 = await session.ListWorkflowStepsAsync(Admin, run, 5, page1.Next, Ct);
        Assert.Equal(5, page2.Items.Count);
        Assert.Empty(page1.Items.Select(s => s.StepId).Intersect(page2.Items.Select(s => s.StepId))); // no overlap before the expiry

        await WorkflowManagementTestsBase.AgeRunsAsync(f, [run], TimeSpan.FromDays(30));
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(3, 64 * 1024, TimeSpan.FromSeconds(10));
        Assert.False((await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).PassComplete); // marked, records remain
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() => session.ListWorkflowStepsAsync(Admin, run, 5, page2.Next, Ct));
        await ExpireAsync(w, f, limits);
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() => session.ListWorkflowStepsAsync(Admin, run, 5, page2.Next, Ct));
        Assert.Equal(0L, await WorkflowManagementTestsBase.RecordsLeftAsync(f, run));
    }
}

/// <summary>
/// WF42: PostgreSQL waits on a table lock, Redis exhausts its index budget and SQLite interrupts a long-running statement.
/// </summary>
public abstract class WorkflowQueryBudgetTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class Squeeze(Func<Task> release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(release());
    }

    async Task<IAsyncDisposable> ForceAsync(DriverFixture f)
    {
        if (Kind == StoreKind.Postgres)
        {
            var conn = new NpgsqlConnection(f.AdminConnectionString);
            await conn.OpenAsync(Ct);
            var tx = await conn.BeginTransactionAsync(Ct);
            await using (var cmd = new NpgsqlCommand("LOCK TABLE runwick.wf_runs IN ACCESS EXCLUSIVE MODE", conn, tx))
            {
                await cmd.ExecuteNonQueryAsync(Ct);
            }

            return new Squeeze(async () =>
            {
                await tx.RollbackAsync(CancellationToken.None);
                await conn.DisposeAsync();
            });
        }

        if (Kind == StoreKind.Sqlite)
        {
            // A WAL writer cannot block a reader. Make the same list query do
            // real work inside SQLite so its sqlite3_interrupt timer must fire.
            void Execute(string sql)
            {
                using var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }

            Execute("""
                BEGIN;
                ALTER TABLE runwick_wf_waits RENAME TO saved_waits;
                CREATE VIEW runwick_wf_waits AS SELECT * FROM saved_waits WHERE
                    (WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 100000000)
                     SELECT max(i) FROM n) > 0;
                COMMIT;
                """);
            return new Squeeze(() =>
            {
                Execute("BEGIN; DROP VIEW runwick_wf_waits; ALTER TABLE saved_waits RENAME TO runwick_wf_waits; COMMIT;");
                return Task.CompletedTask;
            });
        }

        // Redis: 20,001 more members in the created-order index than one read may walk, none of them a stored run.
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var key = RedisServer.Key(f.Application, "wf:ix:c");
        var junk = Enumerable.Range(0, 20_001).Select(i => "0000000000000000001|" + Guid.NewGuid().ToString("N")).ToArray();
        for (var i = 0; i < junk.Length; i += 5000)
        {
            await db.SortedSetAddAsync(key, [.. junk.Skip(i).Take(5000).Select(m => new SortedSetEntry(m, 0))]);
        }

        return new Squeeze(async () => await db.SortedSetRemoveAsync(key, [.. junk.Select(m => (RedisValue)m)]));
    }

    /// <summary>
    /// WF42: a read that cannot finish inside its budget is refused as a whole with <c>query_budget_exceeded</c> (503), never answered with
    /// fewer rows. Three waiting runs are listed by open wait kind; with the store held up the list is refused (within seconds); once released
    /// the same list returns all three.
    /// </summary>
    [Fact]
    [Trait("Case", "WF42")]
    public async Task A_forced_query_timeout_is_refused_as_a_whole_and_the_same_read_answers_in_full_after()
    {
        await using var f = await DriverFixture.StartAsync("wfan_budget_" + Guid.NewGuid().ToString("N")[..8], Kind);
        var scripts = new SuiteScripts();
        scripts.Scripts["hold"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = WorkflowSuite.Host(f, scripts);
        await w.StartAsync();
        var session = w.Services.GetRequiredService<IManagementSession>();
        var runs = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            runs.Add((await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite", JsonNode.Parse("""{"script":"hold"}"""),
                BusinessId: "hold-" + i), Ct)).RunId);
        }

        foreach (var run in runs)
        {
            await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().Run.State == "waiting", WorkflowSuite.Long, "waiting");
        }

        // No recovery worker should query the temporary SQLite fixture.
        await w.StopAsync();
        await using var reader = WorkflowSuite.Host(f, scripts, "reader");
        session = reader.Services.GetRequiredService<IManagementSession>();
        var query = new WorkflowListQuery(WaitKind: "event");
        Assert.Equal(runs.Order(), (await session.ListWorkflowsAsync(Admin, query, Ct)).Items.Select(i => i.RunId).Order());

        await using (await ForceAsync(f))
        {
            var timer = Stopwatch.StartNew();
            var refused = await Assert.ThrowsAsync<ManagementQueryBudgetException>(() => session.ListWorkflowsAsync(Admin, query, Ct));
            Assert.Equal("query_budget_exceeded", refused.Code);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), $"the refusal took {timer.Elapsed}");
        }

        Assert.Equal(runs.Order(), (await session.ListWorkflowsAsync(Admin, query, Ct)).Items.Select(i => i.RunId).Order());
    }
}
