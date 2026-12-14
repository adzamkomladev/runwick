using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using StackExchange.Redis;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WorkflowComparison))]
[JsonSerializable(typeof(WorkflowAnalysis))]
internal sealed partial class ComparisonJson : JsonSerializerContext;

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

        if (input.Script == "branch")
        {
            await wf.StepAsync("charge", async () =>
            {
                await Task.Delay(20, cancellationToken);
                return "c";
            });
        }
        else
        {
            await wf.StepAsync("charge", () => Task.FromResult("c"));
        }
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

/// <summary>Hand-calculated WF39 scenarios shared by provider and management transport tests.</summary>
public abstract partial class WorkflowAnalysisTestsBase
{
    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static IManagementSession Session(WorkerHost w) => w.Services.GetRequiredService<IManagementSession>();

    static WorkerHost AnalysisHost(DriverFixture f, SuiteScripts scripts, int concurrency = 2) => Host(f, scripts, concurrency: concurrency, more: r =>
    {
        r.AddWorkflow<AnalysisV1, AnalysisHandler>();
        r.AddWorkflow<AnalysisV2, AnalysisHandler>();
        r.AddWorkflow<AnalysisEmit, AnalysisEmitHandler>();
    });

    static async Task WaitState(WorkerHost w, Guid run, string state) =>
        await WorkerHost.WaitUntil(() => Session(w).GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().Run.State == state, Long, $"run {run} {state}");

    static (double?, double?) P(double? a, double? b) => (a, b);

    static ManagementCaller Scoped(string subject, string queue) => new(new ManagementActor(subject + "@example.test", null, "test"),
        [new ManagementGrant(ManagementPermissions.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { queue })]);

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

    static WorkflowComparison CheckComparison(WorkflowComparison expected, JsonNode result)
    {
        var type = ComparisonJson.Default.WorkflowComparison;
        var actual = Assert.IsType<WorkflowComparison>(result.Deserialize(type));
        // Observation clocks differ. Compare the complete typed model,
        // including the drill-down filter, notes and step alignment.
        Assert.NotEqual(default, actual.ObservedAt);
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected, type),
            JsonSerializer.SerializeToNode(actual with { ObservedAt = expected.ObservedAt }, type)), result.ToJsonString());
        return actual;
    }

    internal static async Task CheckBaselineAsync(DriverFixture f, Func<Guid, Task<JsonNode>> read)
    {
        await using var w = AnalysisHost(f, new SuiteScripts());
        await w.StartAsync();
        var client = Client(w);
        var target = (await client.StartAsync(new AnalysisV1("keyed"), ct: Ct)).RunId.Value;
        await WaitState(w, target, "completed");
        var other = (await client.StartAsync(new AnalysisV2("quick"), ct: Ct)).RunId.Value;
        await WaitState(w, other, "completed");
        var waiting = (await client.StartAsync(new AnalysisV1("wait"), ct: Ct)).RunId.Value;
        await WaitState(w, waiting, "waiting");
        var saved = (await w.Services.GetRequiredService<IWorkflowStore>().ReadRunAsync(target, Ct))!;
        Assert.Equal(4, saved.Attempts.Count);
        var active = saved.Attempts.Sum(a => (a.EndedAt - a.StartedAt).TotalMilliseconds);
        var backoff = saved.Attempts.GroupBy(a => a.StepId).Sum(g => (g.Max(a => a.StartedAt) - g.Min(a => a.EndedAt)).TotalMilliseconds);

        // The target's own duration, the other version and the open run
        // must not push the four-run baseline past the publication threshold.
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        for (var i = 1; i <= 5; i++)
        {
            var peer = (await client.StartAsync(new AnalysisV1("quick"), ct: Ct)).RunId.Value;
            await WaitState(w, peer, "completed");
            await AnalysisPlant.SetTimesAsync(f, peer, yesterday.AddMinutes(i), yesterday.AddMinutes(i).AddSeconds(i));
            if (i < 4)
            {
                continue;
            }

            var expected = await Session(w).AnalyzeWorkflowAsync(Admin, target, baseline: true, cancellationToken: Ct);
            Assert.Equal(i, expected.BaselineRuns);
            Assert.Equal(i == 5 ? 3000d : (double?)null, expected.BaselineP50Ms);
            Assert.False(expected.Provisional);
            Assert.Equal(active, expected.ActiveMs, 3);
            Assert.Equal(backoff, expected.BackoffMs, 3);
            Assert.NotEmpty(expected.CriticalPath!);
            var type = ComparisonJson.Default.WorkflowAnalysis;
            var actual = Assert.IsType<WorkflowAnalysis>((await read(target)).Deserialize(type));
            Assert.NotEqual(default, actual.ObservedAt);
            Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected, type),
                JsonSerializer.SerializeToNode(actual with { ObservedAt = expected.ObservedAt }, type)));
        }
    }

    internal static async Task CheckPeriodsAsync(DriverFixture f, Func<string, string, string, string, Task<JsonNode>>? read = null)
    {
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
        async Task<WorkflowComparison> Compare(WorkflowCompareSide a, WorkflowCompareSide b, ManagementCaller? caller = null)
        {
            var expected = await session.CompareWorkflowsAsync(caller ?? Admin, new WorkflowCompareQuery("test.analysis", a, b), Ct);
            if (read is null || caller is not null)
            {
                return expected;
            }

            static string Iso(DateTimeOffset? t) => t!.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            return CheckComparison(expected, await read(Iso(a.From), Iso(a.To), Iso(b.From), Iso(b.To)));
        }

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

        // A fork at legacy retains charge, but the source owns its entire cost.
        // Use five distinct sources so both medians must be published.
        var sources = day0.AddDays(17);
        var forks = sources.AddDays(1);
        var charges = new List<double>();
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        for (var i = 0; i < 5; i++)
        {
            var source = await Begin("source-" + i, "branch");
            await WaitState(w, source, "completed");
            var saved = (await store.ReadRunAsync(source, Ct))!;
            var charge = Assert.Single(saved.Steps, s => s.Name == "charge");
            var attempt = Assert.Single(saved.Attempts, a => a.StepId == charge.StepId);
            charges.Add((attempt.EndedAt - attempt.StartedAt).TotalMilliseconds);
            var request = new WorkflowControlRequest(Guid.CreateVersion7(), saved.Head.Revision, saved.Head.Generation, "compare fork")
            {
                StepId = Assert.Single(saved.Steps, s => s.Name == "legacy").StepId,
                Acknowledge = true,
                BusinessId = "fork-" + i,
            };
            var result = await session.ControlWorkflowAsync(Admin, source, "fork", request, Ct);
            Assert.True(result.Succeeded, result.Code);
            var fork = result.NewRunId!.Value;
            await WaitState(w, fork, "completed");
            var branch = (await store.ReadRunAsync(fork, Ct))!;
            Assert.NotNull(Assert.Single(branch.Steps, s => s.Name == "charge").InheritedFrom);
            Assert.Equal(Assert.Single(branch.Steps, s => s.Name == "legacy").StepId, Assert.Single(branch.Attempts).StepId);
            await AnalysisPlant.SetTimesAsync(f, source, sources.AddHours(i + 1), sources.AddHours(i + 1).AddSeconds(2));
            await AnalysisPlant.SetTimesAsync(f, fork, forks.AddHours(i + 1), forks.AddHours(i + 1).AddSeconds(1));
        }

        var inherited = Assert.Single((await Compare(Day(sources), Day(forks))).Steps!, s => s.Name == "charge");
        Assert.Equal(("same", 5, 5), (inherited.Change, inherited.ARuns, inherited.BRuns));
        Assert.True(charges.Min() > 0);
        Assert.Equal(charges.Order().ElementAt(2), inherited.AP50Ms!.Value, 6);
        Assert.Equal(0d, inherited.BP50Ms);
    }

    internal static async Task CheckVersionsAsync(DriverFixture f, Func<Task<JsonNode>>? read = null)
    {
        await using var w = AnalysisHost(f, new SuiteScripts());
        await w.StartAsync();
        var (session, client) = (Session(w), Client(w));
        var old = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-60), TimeSpan.Zero);
        var recent = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-1), TimeSpan.Zero).AddHours(1);
        var pairs = new List<(Guid One, Guid Two)>();
        for (var i = 0; i < 5; i++)
        {
            var one = (await client.StartAsync(new AnalysisV1("quick"), new WorkflowStartOptions { BusinessId = "v1-" + i }, Ct)).RunId.Value;
            var two = (await client.StartAsync(new AnalysisV2("quick"), new WorkflowStartOptions { BusinessId = "v2-" + i }, Ct)).RunId.Value;
            await WaitState(w, one, "completed");
            await WaitState(w, two, "completed");
            pairs.Add((one, two));
        }

        // Only the explicit retention pass below may expire the planted v1 runs.
        await w.StopAsync();
        for (var i = 0; i < pairs.Count; i++)
        {
            var (one, two) = pairs[i];
            await AnalysisPlant.SetTimesAsync(f, one, old.AddHours(1).AddMinutes(10 * i), old.AddHours(1).AddMinutes(10 * i).AddSeconds(i + 1));
            await AnalysisPlant.SetTimesAsync(f, two, recent.AddMinutes(10 * i), recent.AddMinutes(10 * i).AddSeconds(2 * (i + 1)));
        }

        async Task<WorkflowComparison> Compare()
        {
            var expected = await session.CompareWorkflowsAsync(Admin,
                new WorkflowCompareQuery("test.analysis", new WorkflowCompareSide(Version: 1), new WorkflowCompareSide(Version: 2)), Ct);
            return read is null ? expected : CheckComparison(expected, await read());
        }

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
}
