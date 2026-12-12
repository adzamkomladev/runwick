using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

/// <summary>
/// Workflows B5 on every store (24 §17): the management session's workflow reads, commands with audit, the activation-job refusal,
/// explicit workflow grants, audited reveals and detail retention (410).
/// </summary>
public abstract class WorkflowManagementTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    // Every job permission, no workflow permission: job grants never reach workflows.
    static readonly ManagementCaller JobsOnly = new(new ManagementActor("jobs@example.test", null, "test"),
        [.. ManagementPermissions.All.Where(p => p.StartsWith("Jobs.", StringComparison.Ordinal)).Select(p => new ManagementGrant(p))]);

    static readonly ManagementCaller ReadOnly = new(new ManagementActor("viewer@example.test", null, "test"),
        [new ManagementGrant(ManagementPermissions.WorkflowsRead)]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static IManagementSession Session(WorkerHost w) => w.Services.GetRequiredService<IManagementSession>();

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static async Task WaitState(WorkerHost w, Guid run, string state) =>
        await WorkerHost.WaitUntil(() => Session(w).GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().Run.State == state, Long, $"run {run} {state}");

    static WorkflowControlRequest Command(WorkflowDetail d, string? reason = null) =>
        new(Guid.CreateVersion7(), d.Run.Revision, d.Run.Generation, reason);

    [Fact]
    [Trait("Case", "WF-MGMT-01")]
    public async Task Session_reads_commands_and_reveals_a_run_with_audit_and_explicit_grants()
    {
        await using var f = await Start("wfmgmt");
        var scripts = new SuiteScripts();
        scripts.Scripts["order"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => Task.FromResult("ch-" + input.N));
            var approval = await wf.WaitForEventAsync<string>("approval");
            return charge + ":" + approval.Value;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);

        // Start through the session: the same command ID reuses the run.
        var startId = Guid.CreateVersion7();
        var start = new WorkflowStartRequest(startId, "test.suite", JsonNode.Parse("""{"script":"order","n":7}"""), BusinessId: "order-7");
        var started = await session.StartWorkflowAsync(Admin, start, Ct);
        Assert.Equal("created", started.Disposition);
        Assert.Equal(started.RunId, (await session.StartWorkflowAsync(Admin, start, Ct)).RunId);
        var run = started.RunId;
        await WaitState(w, run, "waiting");

        // Reads: types, list, stats, detail, steps, lookup; no business values in any of them.
        Assert.Contains(await session.ListWorkflowTypesAsync(Admin, Ct), t => t.Name == "test.suite" && t.Registered && t.ActiveRuns == 1);
        Assert.Equal([run], (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Name: "test.suite"), Ct)).Items.Select(i => i.RunId));
        Assert.Equal([run], (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(WaitKind: "event"), Ct)).Items.Select(i => i.RunId));
        Assert.Empty((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "completed"), Ct)).Items);
        Assert.Equal(1, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(Name: "test.suite"), Ct)).Total);
        var detail = await session.GetWorkflowAsync(Admin, run, Ct);
        Assert.Equal(("waiting", "order-7"), (detail.Run.State, detail.BusinessId));
        Assert.Contains("pause", detail.AllowedActions);
        Assert.Equal("event", Assert.Single(detail.OpenWaits).Kind);
        var step = Assert.Single((await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items);
        Assert.Equal(("charge", "succeeded", "System.String"), (step.Name, step.State, step.ResultType));
        Assert.Equal([run], (await session.LookupWorkflowsAsync(Admin, new WorkflowLookupRequest("test.suite", "order-7"), Ct)).Items.Select(i => i.RunId));
        Assert.NotNull(await session.AnalyzeWorkflowAsync(Admin, run, cancellationToken: Ct));

        // Grants: job permissions never reach a workflow; read alone cannot pause; a stale revision is a stable code.
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.GetWorkflowAsync(JobsOnly, run, Ct));
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.ControlWorkflowAsync(ReadOnly, run, "pause", Command(detail), Ct));
        var stale = await session.ControlWorkflowAsync(Admin, run, "pause", Command(detail) with { ExpectedRevision = detail.Run.Revision - 1 }, Ct);
        Assert.Equal((false, "stale_revision"), (stale.Succeeded, stale.Code));

        // Pause then resume: each command writes history and a management audit row with its own command ID.
        var pauseId = Guid.CreateVersion7();
        var paused = await session.ControlWorkflowAsync(Admin, run, "pause", Command(detail, "maintenance") with { CommandId = pauseId }, Ct);
        Assert.True(paused.Succeeded, paused.Code);
        Assert.True((await session.ControlWorkflowAsync(Admin, run, "pause", Command(detail, "maintenance") with { CommandId = pauseId }, Ct)).Replayed);
        detail = await session.GetWorkflowAsync(Admin, run, Ct);
        Assert.True(detail.Run.Paused);
        Assert.True((await session.ControlWorkflowAsync(Admin, run, "resume", Command(detail), Ct)).Succeeded);
        Assert.Equal(["WorkflowPause", "WorkflowResume"],
            (await session.ListWorkflowHistoryAsync(Admin, run, cancellationToken: Ct)).Items.Select(h => h.Operation));
        var audit = (await session.ListAuditAsync(Admin, new AuditQuery("workflow", run.ToString("D")), Ct)).Items;
        var pauseRow = Assert.Single(audit, a => a.Operation == "WorkflowPause");
        Assert.Equal((pauseId, "maintenance"), (pauseRow.CommandId, pauseRow.Reason));
        Assert.Contains(audit, a => a.Operation == "WorkflowResume");

        // The activation job refuses the generic job controls and points at the workflow controls.
        var activation = (await session.ListJobsAsync(Admin, new JobListQuery(JobName: WorkflowActivation.Name), Ct)).Items[0];
        var refused = await session.RetryJobAsync(Admin, activation.JobId,
            new JobControlRequest(Guid.CreateVersion7(), activation.Generation, activation.Revision), Ct);
        Assert.Equal("workflow_activation_job", refused.Code);
        var conflict = await Assert.ThrowsAsync<ManagementConflictException>(() => session.RevealPayloadAsync(Admin, activation.JobId, cancellationToken: Ct));
        Assert.Equal("workflow_activation_job", conflict.Code);

        // Signal, then reveal: the audit row exists before the value comes back; a payload grant does not reveal errors.
        var signal = await session.SignalWorkflowAsync(Admin, null, new WorkflowSignalRequest("approval", "m-1", JsonValue.Create("yes"), Name: "test.suite",
            BusinessId: "order-7"), Ct);
        Assert.Equal(run, signal.RunId);
        await WaitState(w, run, "completed");
        var revealed = await session.RevealWorkflowAsync(Admin, run, false, new WorkflowRevealRequest("result", Reason: "support"), Ct);
        Assert.Equal("ch-7:yes", revealed.Value!.GetValue<string>());
        Assert.Contains((await session.ListAuditAsync(Admin, new AuditQuery("workflow", run.ToString("D")), Ct)).Items,
            a => a.Operation == "RevealPayload" && a.Details["target"]?.GetValue<string>() == "result");
        var payloadOnly = new ManagementCaller(Admin.Actor, [new ManagementGrant(ManagementPermissions.WorkflowsRead), new ManagementGrant(ManagementPermissions.WorkflowsReadPayload)]);
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.RevealWorkflowAsync(payloadOnly, run, true, new WorkflowRevealRequest("error"), Ct));
    }

    [Fact]
    [Trait("Case", "WF-MGMT-02")]
    public async Task Supply_result_binds_to_the_steps_type_and_bulk_returns_what_was_applied()
    {
        await using var f = await Start("wfmgmt_supply");
        var scripts = new SuiteScripts();
        scripts.Scripts["quote"] = async (_, wf, _) =>
        {
            var quote = await wf.StepAsync<int>("quote", () => throw new InvalidOperationException("pricing down"));
            return "quote " + quote;
        };
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts, maxExecutions: 1);
        await w.StartAsync();
        var session = Session(w);
        var run = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"quote"}""")), Ct)).RunId;
        await WaitState(w, run, "needs_attention");
        var detail = await session.GetWorkflowAsync(Admin, run, Ct);
        var quote = Assert.Single((await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items).StepId;

        // The value binds to int (the step's recorded type, runwick.json v1) or the command is rejected; a reason is required.
        await Assert.ThrowsAsync<ManagementValidationException>(() => session.ControlWorkflowAsync(Admin, run, "supply-result",
            Command(detail) with { StepId = quote, Value = JsonValue.Create(42) }, Ct));
        var mismatch = await Assert.ThrowsAsync<ManagementValidationException>(() => session.ControlWorkflowAsync(Admin, run, "supply-result",
            Command(detail, "manual quote") with { StepId = quote, Value = JsonValue.Create("forty-two") }, Ct));
        Assert.Equal("workflow_result_type_mismatch", mismatch.Code);
        Assert.True((await session.ControlWorkflowAsync(Admin, run, "supply-result",
            Command(detail, "manual quote") with { StepId = quote, Value = JsonValue.Create(42) }, Ct)).Succeeded);
        await WaitState(w, run, "completed");

        // Bulk under a cancelled token: nothing is attempted, and the answer still lists every item.
        var waiting = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            waiting.Add((await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
                JsonNode.Parse("""{"script":"wait"}""")), Ct)).RunId);
        }

        foreach (var r in waiting)
        {
            await WaitState(w, r, "waiting");
        }

        var items = new List<WorkflowBulkTarget>();
        foreach (var r in waiting)
        {
            items.Add(new WorkflowBulkTarget(r, "pause", Guid.CreateVersion7(), (await session.GetWorkflowAsync(Admin, r, Ct)).Run.Revision));
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var none = await Registered(w).BulkAsync([.. items.Select(i => new WorkflowBulkItem(i.Action,
            new WorkflowCommand(i.CommandId, i.RunId, i.ExpectedRevision, new ControlActor("ops", null, "test", null))))], cancelled.Token);
        Assert.All(none, r => Assert.Equal("not_attempted", r.Error?.Code));
        var applied = await session.BulkWorkflowsAsync(Admin, items, "drain", Ct);
        Assert.All(applied, r => Assert.Equal("applied", r.Status));
    }

    [Fact]
    [Trait("Case", "WF-MGMT-04")]
    public async Task Dashboard_reads_carry_due_times_group_counts_signal_types_series_step_alignment_and_activation_links()
    {
        await using var f = await Start("wfmgmt_dash");
        var scripts = new SuiteScripts();
        scripts.Scripts["pair"] = async (_, wf, _) =>
        {
            var both = await wf.WaitForAllAsync("pair", [EventSpec.For<string>("left"), EventSpec.For<string>("right")]);
            var count = await wf.WaitForEventAsync<int>("count", TimeSpan.FromDays(1));
            return both.Value!.Get<string>("left") + count.Value;
        };
        scripts.Scripts["quick"] = async (input, wf, _) => await wf.StepAsync("work", () => Task.FromResult("done-" + input.N));
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var run = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"pair"}""")), Ct)).RunId;
        await WaitState(w, run, "waiting");

        // A group wait says how many members it has and how many have their message (24 §18.5).
        var group = Assert.Single((await session.GetWorkflowAsync(Admin, run, Ct)).OpenWaits, x => x.Kind == "all");
        Assert.Equal((2, 0), (group.Members, group.Received));
        await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("left", "m-left", JsonValue.Create("L")), Ct);
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().OpenWaits
            .Any(x => x is { Kind: "all", Received: 1 }), Long, "one member received");

        // The next wait declares int: a payload that does not bind is refused before it is stored, as supply-result is (24 §17.4).
        await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("right", "m-right", JsonValue.Create("R")), Ct);
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().OpenWaits.Any(x => x.EventName == "count"),
            Long, "count wait open");
        var mismatch = await Assert.ThrowsAsync<ManagementValidationException>(() =>
            session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("count", "m-bad", JsonValue.Create("seven")), Ct));
        Assert.Equal("workflow_signal_type_mismatch", mismatch.Code);

        // The waiting run carries its earliest due time; the overdue filter is the store's, by that time (24 §18.2).
        var summary = Assert.Single((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "waiting"), Ct)).Items);
        Assert.True(summary.DueAt > DateTimeOffset.UtcNow.AddHours(23));
        Assert.Empty((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Overdue: true), Ct)).Items);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        Assert.Equal([run], (await store.ListRunsAsync(new WorkflowRunFilter(null, DueBefore: DateTimeOffset.UtcNow.AddDays(2)), null, 10, Ct)).Select(h => h.RunId));
        Assert.Equal(0, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(), Ct)).Overdue);
        await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("count", "m-good", JsonValue.Create(7)), Ct);
        await WaitState(w, run, "completed");

        // Completed runs for the outcome series and the step alignment.
        for (var i = 0; i < 5; i++)
        {
            var quick = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
                JsonNode.Parse($$"""{"script":"quick","n":{{i}}}""")), Ct)).RunId;
            await WaitState(w, quick, "completed");
        }

        var now = DateTimeOffset.UtcNow;
        var series = (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(From: now.AddHours(-1), To: now.AddMinutes(1),
            Bucket: TimeSpan.FromMinutes(10)), Ct)).Series!;
        Assert.Equal(6, series.Where(b => b.State == "completed").Sum(b => b.Runs));
        Assert.All(series, b => Assert.InRange(b.At, now.AddHours(-1), now.AddMinutes(1)));
        await Assert.ThrowsAsync<ManagementValidationException>(() => session.GetWorkflowStatsAsync(Admin,
            new WorkflowStatsQuery(From: now.AddDays(-30), To: now, Bucket: TimeSpan.FromMinutes(1)), Ct));
        var compare = await session.CompareWorkflowsAsync(Admin, new WorkflowCompareQuery("test.suite", new WorkflowCompareSide(), new WorkflowCompareSide()), Ct);
        var work = Assert.Single(compare.Steps!, s => s.Name == "work");
        Assert.Equal(("same", 5, 5), (work.Change, work.ARuns, work.BRuns));

        // An activation job links to its run for a caller who can read workflows, and the default job list leaves activations out in the store.
        var activation = (await session.ListJobsAsync(Admin, new JobListQuery(JobName: WorkflowActivation.Name), Ct)).Items[^1];
        Assert.NotNull((await session.GetJobAsync(Admin, activation.JobId, Ct)).WorkflowRunId);
        Assert.Null((await session.GetJobAsync(JobsOnly, activation.JobId, Ct)).WorkflowRunId);
        Assert.DoesNotContain((await session.ListJobsAsync(Admin, new JobListQuery(HideActivations: true), Ct)).Items, j => j.JobName == WorkflowActivation.Name);

        // Audit figures leave workflow rows out (commands and reveals alike) for a caller without Workflows.Read (24 §18.1).
        await session.RevealWorkflowAsync(Admin, run, false, new WorkflowRevealRequest("result", Reason: "check"), Ct);
        var auditor = new ManagementCaller(new ManagementActor("audit@example.test", null, "test"), [new ManagementGrant(ManagementPermissions.AuditRead)]);
        Assert.Contains((await session.GetAuditStatsAsync(Admin, cancellationToken: Ct)).Operations, o => o.Operation == "RevealPayload");
        var hidden = await session.GetAuditStatsAsync(auditor, cancellationToken: Ct);
        Assert.Equal(0, hidden.Total);
        Assert.Empty(hidden.Actors);
    }

    static WorkflowControl Registered(WorkerHost w) => (WorkflowControl)w.Services.GetRequiredService<IWorkflowControl>();

    [Fact]
    [Trait("Case", "WF-MGMT-03")]
    public async Task Retention_expires_finished_run_detail_and_keeps_open_runs()
    {
        await using var f = await Start("wfmgmt_ret");
        var scripts = new SuiteScripts();
        scripts.Scripts["done"] = async (_, wf, _) => await wf.StepAsync("work", () => Task.FromResult("ok"));
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        async Task<Guid> Run(string script) => (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse($$"""{"script":"{{script}}"}""")), Ct)).RunId;
        var done = await Run("done");
        var open = await Run("wait");
        await WaitState(w, done, "completed");
        await WaitState(w, open, "waiting");

        await AgeRunsAsync(f, [done, open], TimeSpan.FromDays(30));
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        for (var i = 0; i < 20; i++)
        {
            var r = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(500, 1 << 20, TimeSpan.FromSeconds(10)), Ct);
            Assert.Equal("done", r.Status);
            if (r.PassComplete)
            {
                break;
            }
        }

        // The finished run keeps its identity and state; its values and records are gone (410). The open run is untouched.
        var expired = await session.GetWorkflowAsync(Admin, done, Ct);
        Assert.Equal("completed", expired.Run.State);
        Assert.True(expired.Run.DetailExpired);
        var gone = await Assert.ThrowsAsync<WorkflowException>(() => Client(w).WaitForResultAsync<string>(new WorkflowRunId(done), Ct));
        Assert.Equal("detail_expired", gone.Code); // the result is gone: never a default value (24 §17.6)
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() => session.ListWorkflowStepsAsync(Admin, done, cancellationToken: Ct));
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() => session.RevealWorkflowAsync(Admin, done, false, new WorkflowRevealRequest("input"), Ct));
        Assert.False((await session.GetWorkflowAsync(Admin, open, Ct)).Run.DetailExpired);
        await session.ListWorkflowHistoryAsync(Admin, open, cancellationToken: Ct);
    }

    /// <summary>Moves runs' creation and finish times into the past, as a store would see them after that long.</summary>
    static async Task AgeRunsAsync(DriverFixture f, IReadOnlyList<Guid> runs, TimeSpan by)
    {
        switch (f.Kind)
        {
            case StoreKind.Redis:
                var db = (await RedisServer.AdminAsync()).GetDatabase();
                foreach (var run in runs)
                {
                    var key = RedisServer.Key(f.Application, "wf:" + run.ToString("N"));
                    var doc = JsonNode.Parse((string)(await db.HashGetAsync(key, "doc"))!)!.AsObject();
                    foreach (var field in new[] { "CreatedAt", "CompletedAt" })
                    {
                        if (doc[field] is { } v && v.GetValueKind() == System.Text.Json.JsonValueKind.String)
                        {
                            doc[field] = DateTimeOffset.Parse(v.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).Subtract(by);
                        }
                    }

                    await db.HashSetAsync(key, "doc", doc.ToJsonString());

                    // The retention index (24 §19.7) holds the completion time too: move the run's member with it.
                    var done = RedisServer.Key(f.Application, "wf:ix:done");
                    foreach (var member in (await db.SortedSetRangeByValueAsync(done)).Where(m => ((string)m!).EndsWith("|" + run.ToString("N"), StringComparison.Ordinal)))
                    {
                        var ticks = long.Parse(((string)member!)[..19], System.Globalization.CultureInfo.InvariantCulture) - by.Ticks;
                        await db.SortedSetRemoveAsync(done, member);
                        await db.SortedSetAddAsync(done, ticks.ToString("D19", System.Globalization.CultureInfo.InvariantCulture) + "|" + run.ToString("N"), 0);
                    }
                }

                break;
            case StoreKind.Sqlite:
                using (var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "UPDATE runwick_wf_runs SET created_at = created_at - @by, completed_at = completed_at - @by";
                    cmd.Parameters.AddWithValue("@by", (long)by.TotalMilliseconds);
                    cmd.ExecuteNonQuery();
                }

                break;
            default:
                await f.ExecAsync("UPDATE runwick.wf_runs SET created_at = created_at - @by, completed_at = completed_at - @by", ("by", by));
                break;
        }
    }
}
