using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Dispatching;
using Runwick.Harness.Engine;
using Runwick.Harness.Faults;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Protocol;
using Runwick.Redis.Store;
using Runwick.ReferenceModel;
using Runwick.Scheduling;
using Runwick.Scheduling.Evaluation;

namespace Runwick.Contract.Tests;

/// <summary>The job every schedule contract case materializes.</summary>
public sealed record ScheduleTickJob(string Name) : IQueueJob;

/// <summary>Records what scheduled handlers saw in <c>IJobContext.Schedule</c>.</summary>
public sealed class ScheduleTickProbe
{
    public ConcurrentQueue<(string Name, JobScheduleInfo? Schedule)> Seen { get; } = new();
}

public sealed class ScheduleTickHandler(ScheduleTickProbe probe, IJobContext context) : IJobHandler<ScheduleTickJob>
{
    public Task HandleAsync(ScheduleTickJob job, CancellationToken cancellationToken)
    {
        probe.Seen.Enqueue((job.Name, context.Schedule));
        return Task.CompletedTask;
    }
}

/// <summary>
/// Schedules on both stores (13 §6, 20 §7): SCH-01 … SCH-05, SCHED-09/10/12/13/15, the template tuple (PGX-02 schedule half),
/// CMD-01/02/03 on the schedule controls, ISO-01, evaluation failure and revalidation, catch-up resolution, and the hosted
/// scheduler end to end. Ported from Runwick.Postgres.Tests ScheduleStoreTests; admin SQL is written once against
/// PostgreSQL names and mapped to the SQLite tables (<c>runwick.x</c> → <c>runwick_x</c>, instants as epoch ms).
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "SP-019")]
public sealed class ScheduleContractTests
{
    static readonly ControlActor Actor = new("user:ops", null, "host", "schedules");

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static void Register(RunwickBuilder r) => r.AddJob<ScheduleTickJob>().Named("test.tick").ToQueue("default");

    static string Q(DriverFixture f, string sql) => f.Kind == StoreKind.Sqlite ? sql.Replace("runwick.", "runwick_", StringComparison.Ordinal) : sql;

    /// <summary>An instant as the store's admin SQL binds it (epoch ms for SQLite and Redis).</summary>
    static object At(DriverFixture f, DateTimeOffset t) => f.Kind == StoreKind.Postgres ? t : t.ToUnixTimeMilliseconds();

    /// <summary>Redis answers the same fixed statements from its keys (<see cref="RedisAdmin"/>).</summary>
    static Task<long> Count(DriverFixture f, string sql, params (string, object)[] p) =>
        f.Kind == StoreKind.Redis ? RedisAdmin.CountAsync(f, sql, p) : f.CountAsync(Q(f, sql), p);

    static Task Exec(DriverFixture f, string sql, params (string, object)[] p) =>
        f.Kind == StoreKind.Redis ? RedisAdmin.ExecAsync(f, sql, p) : f.ExecAsync(Q(f, sql), p);

    /// <summary>Cases that arm store fault points or barriers (PostgreSQL and SQLite); Redis covers them with the write-prefix cases (REDIS-01).</summary>
    public static TheoryData<StoreKind> FaultKinds => [.. CoreContractTests.Kinds.Select(k => (StoreKind)k.Data).Where(k => k != StoreKind.Redis)];

    public static TheoryData<StoreKind> PostgresKind => [.. CoreContractTests.Kinds.Select(row => row.Data).Where(k => k == StoreKind.Postgres)];

    static Task<long> Jobs(DriverFixture f, string? application = null) =>
        Count(f, "SELECT count(*) FROM runwick.jobs WHERE application = @a", ("a", application ?? f.Application));

    static Task<long> Occurrences(DriverFixture f, string kind = "scheduled") =>
        Count(f, "SELECT count(*) FROM runwick.schedule_occurrences WHERE occurrence_kind = @kind", ("kind", kind));

    static IScheduleStore Store(TestClient c) => c.Services.GetRequiredService<IScheduleStore>();

    /// <summary>Activates capability <c>scheduler</c> with admin SQL (setup only: SQLite has no rate-control store yet).</summary>
    static Task ActivateAsync(DriverFixture f, string application) => f.Kind == StoreKind.Redis ? RedisAdmin.Activate(application, "scheduler") : Exec(f, f.Kind == StoreKind.Sqlite
        ? "UPDATE runwick.application_controls SET required_capabilities = json_set(required_capabilities, '$.scheduler', 1), revision = revision + 1 WHERE application = @a"
        : "UPDATE runwick.application_controls SET required_capabilities = required_capabilities || '{\"scheduler\":1}'::jsonb, revision = revision + 1 WHERE application = @a",
        ("a", application));

    static async Task<(DriverFixture F, TestClient C)> OpenAsync(StoreKind kind, string name, bool activate = true)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], kind);
        var c = await f.OpenClient(configure: Register);
        if (activate)
        {
            await ActivateAsync(f, c.Application);
        }

        return (f, c);
    }

    static ScheduleDefinitionRecord Definition(TestClient c, string key, Action<ScheduleDeclaration>? configure = null)
    {
        var declaration = new ScheduleDeclaration(key, new ScheduleTickJob(key)) { Cron = "* * * * *" };
        configure?.Invoke(declaration);
        return ScheduleCompiler.Compile(declaration, c.Services.GetRequiredService<DispatchPreparer>(), TzdbArtifact.Pinned);
    }

    static Task<StoreReply<ScheduleRegistration>> RegisterAsync(TestClient c, string key, Action<ScheduleDeclaration>? configure = null)
        => RegisterDefinitionAsync(c, key, Definition(c, key, configure));

    static async Task<StoreReply<ScheduleRegistration>> RegisterDefinitionAsync(TestClient c, string key, ScheduleDefinitionRecord definition)
    {
        var cutoff = await Store(c).StoreNowAsync(Ct);
        var first = definition.Kind == ScheduleOperations.OneTime
            ? definition.DueAt
            : ScheduleRecurrence.For(definition, TzdbArtifact.Pinned, FrozenBudgetClock.Instance)(cutoff)?.At;
        return await Store(c).RegisterScheduleAsync(c.Command(new RegisterScheduleRequest(key, definition, cutoff, first)), Ct);
    }

    /// <summary>Moves the cursor back so exactly <paramref name="minutes"/> whole-minute occurrences are missed.</summary>
    static Task RewindAsync(DriverFixture f, string key, int minutes)
    {
        var now = DateTimeOffset.UtcNow;
        var minute = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        return Exec(f, """
            UPDATE runwick.schedules SET evaluated_through = @through, next_due_at = @next, scan_after_at = @scan WHERE schedule_key = @key
            """, ("through", At(f, minute.AddMinutes(-minutes))), ("next", At(f, minute.AddMinutes(1 - minutes))),
            ("scan", At(f, now.AddSeconds(-1))), ("key", key));
    }

    static async Task<ScheduleSnapshot> ReadAsync(TestClient c, string key) =>
        await Store(c).ReadScheduleAsync(c.Application, key, Ct) ?? throw new InvalidOperationException("no schedule");

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(PostgresKind))]
    [Trait("Case", "S3")]
    public async Task A_schedule_group_rolls_back_one_item_after_mutation_and_replays_another_after_lost_commit_reply(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schgroup");
        await using var _ = f;
        var store = Store(c);
        var grouped = Assert.IsAssignableFrom<IScheduleGroupStore>(store);
        var due = (await store.StoreNowAsync(Ct)).AddSeconds(-1);
        string[] additionalKeys = ["extra-a", "extra-b", "extra-c", "extra-d", "extra-e", "extra-f"];
        string[] keys = ["fresh", "occupied", .. additionalKeys];
        foreach (var key in keys)
        {
            Assert.Equal(StoreStatus.Applied, (await RegisterAsync(c, key, declaration =>
            {
                declaration.Cron = null;
                declaration.DueAt = due;
            })).Status);
        }

        var (occupied, _, occupiedPlan) = await PlanAsync(c, "occupied");
        Assert.NotNull(occupiedPlan);
        Assert.Equal(StoreStatus.Applied, (await store.MaterializeOccurrencesAsync(c.Command(occupiedPlan), Ct)).Status);
        // Restore the old cursor but leave the existing occurrence. The second insert fails after dispatch writes.
        await Exec(f, """
            UPDATE runwick.schedules
            SET cursor_revision = @revision, evaluated_through = NULL, next_due_at = @due, scan_after_at = @due
            WHERE schedule_id = @id
            """, ("revision", occupied.CursorRevision), ("due", due), ("id", occupied.ScheduleId));

        var (_, _, freshPlan) = await PlanAsync(c, "fresh");
        Assert.NotNull(freshPlan);
        Assert.True(ScheduleBounds.CanGroup(occupied.Definition, occupiedPlan));
        var fresh = c.Command(freshPlan);
        var conflicting = c.Command(occupiedPlan with
        {
            Occurrences = [occupiedPlan.Occurrences[0] with { ProposedJobId = Guid.CreateVersion7() }],
        });
        var commands = new List<StoreCommand<MaterializeRequest>> { fresh, conflicting };
        foreach (var key in additionalKeys)
        {
            commands.Add(c.Command((await PlanAsync(c, key)).Plan!));
        }

        Assert.Equal(8, commands.Count);
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(fresh.CommandId));
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => grouped.MaterializeGroupAsync(commands, Ct));

        var replay = await grouped.MaterializeGroupAsync(commands, Ct);
        Assert.True(replay.Value!.Grouped);
        Assert.True(replay.Value.Outcomes[0].Replayed);
        Assert.Equal(freshPlan.Occurrences[0].ProposedJobId, Assert.Single(replay.Value.Outcomes[0].Value!.Occurrences).JobId);
        Assert.Equal("occurrence_exists", replay.Value.Outcomes[1].Error?.Code);
        Assert.All(replay.Value.Outcomes.Skip(2), item =>
        {
            Assert.Equal(StoreStatus.Applied, item.Status);
            Assert.True(item.Replayed);
        });
        Assert.Equal(8, await Jobs(f));
        Assert.Equal(8, await Occurrences(f));
        Assert.Equal(0, await Count(f, "SELECT count(*) FROM runwick.storage_commands WHERE command_id = @id", ("id", conflicting.CommandId)));
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(PostgresKind))]
    [Trait("Case", "S3")]
    public async Task Overlapping_schedule_groups_preserve_each_commands_identity_and_deadline(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schgroupoverlap");
        await using var _ = f;
        var store = Store(c);
        var grouped = Assert.IsAssignableFrom<IScheduleGroupStore>(store);
        var now = await store.StoreNowAsync(Ct);
        foreach (var key in new[] { "left", "shared", "right", "expired" })
        {
            Assert.Equal(StoreStatus.Applied, (await RegisterAsync(c, key, declaration =>
            {
                declaration.Cron = null;
                declaration.DueAt = now.AddSeconds(-1);
            })).Status);
        }

        var left = c.Command((await PlanAsync(c, "left")).Plan!);
        var shared = c.Command((await PlanAsync(c, "shared")).Plan!);
        var right = c.Command((await PlanAsync(c, "right")).Plan!);
        var expired = c.Command((await PlanAsync(c, "expired")).Plan!) with { NotAfter = now.AddSeconds(-1) };
        var replies = await Task.WhenAll(
            grouped.MaterializeGroupAsync([left, shared, expired], Ct),
            grouped.MaterializeGroupAsync([shared, right], Ct));

        Assert.All(replies, reply => Assert.True(reply.Value!.Grouped));
        var leftReply = replies[0].Value!.Outcomes;
        var rightReply = replies[1].Value!.Outcomes;
        Assert.Equal(StoreStatus.Applied, leftReply[0].Status);
        Assert.Equal(StoreStatus.Applied, rightReply[1].Status);
        Assert.Equal(StoreStatus.CommandExpired, leftReply[2].Status);
        Assert.Equal(StoreStatus.Applied, leftReply[1].Status);
        Assert.Equal(StoreStatus.Applied, rightReply[0].Status);
        Assert.Equal(Assert.Single(leftReply[1].Value!.Occurrences), Assert.Single(rightReply[0].Value!.Occurrences));
        Assert.NotEqual(leftReply[1].Replayed, rightReply[0].Replayed);
        var singleReplay = await store.MaterializeOccurrencesAsync(shared, Ct);
        Assert.True(singleReplay.Replayed);
        Assert.Equal(shared.Body.Occurrences[0].ProposedJobId, Assert.Single(singleReplay.Value!.Occurrences).JobId);
        Assert.Equal(3, await Jobs(f));
        Assert.Equal(3, await Occurrences(f));
        Assert.Equal(0, await Count(f, "SELECT count(*) FROM runwick.storage_commands WHERE command_id = @id", ("id", expired.CommandId)));
    }

    /// <summary>Registers one-time schedules due a second ago and returns one grouped command per key.</summary>
    static async Task<List<StoreCommand<MaterializeRequest>>> DueCommandsAsync(TestClient c, params string[] keys)
    {
        var due = (await Store(c).StoreNowAsync(Ct)).AddSeconds(-1);
        var commands = new List<StoreCommand<MaterializeRequest>>();
        foreach (var key in keys)
        {
            Assert.Equal(StoreStatus.Applied, (await RegisterAsync(c, key, declaration =>
            {
                declaration.Cron = null;
                declaration.DueAt = due;
            })).Status);
            commands.Add(c.Command((await PlanAsync(c, key)).Plan!));
        }

        return commands;
    }

    /// <summary>
    /// Takes version 2 of the group function away, so a group that does not finish in the set path of version 3 fails
    /// (0026). The fixture's database is its own.
    /// </summary>
    static Task SetVersionTwoAsync(DriverFixture f, bool present) => Exec(f, present
        ? "ALTER FUNCTION runwick.materialize_schedule_group_v2_off RENAME TO materialize_schedule_group_v2"
        : "ALTER FUNCTION runwick.materialize_schedule_group_v2 RENAME TO materialize_schedule_group_v2_off");

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(PostgresKind))]
    [Trait("Case", "S3")]
    public async Task A_clean_schedule_group_is_written_in_one_pass_and_replays_exactly_after_a_lost_reply(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schgroupset");
        await using var _ = f;
        var grouped = Assert.IsAssignableFrom<IScheduleGroupStore>(Store(c));
        var commands = await DueCommandsAsync(c, "s1", "s2", "s3", "s4", "s5", "s6", "s7", "s8");
        // A single-command materialization of the same shape, to compare rows with.
        var single = await DueCommandsAsync(c, "single");
        Assert.Equal(StoreStatus.Applied, (await Store(c).MaterializeOccurrencesAsync(single[0], Ct)).Status);

        await SetVersionTwoAsync(f, present: false);
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(commands[0].CommandId));
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => grouped.MaterializeGroupAsync(commands, Ct));
        await SetVersionTwoAsync(f, present: true);

        // Every plan committed in the set path: one job, one occurrence, a decided receipt and two events each.
        Assert.Equal(9, await Jobs(f));
        Assert.Equal(9, await Occurrences(f));
        Assert.Equal(9, await Count(f, "SELECT count(*) FROM runwick.storage_commands WHERE operation = 'MaterializeOccurrences' AND status = 'Applied'"));
        Assert.Equal(9, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'schedule_materialized'"));
        Assert.Equal(9, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'dispatched'"));
        Assert.Equal(9, await Count(f, "SELECT count(*) FROM runwick.schedules WHERE cursor_revision = 2 AND evaluated_through IS NOT NULL"));
        // Each plan's dispatched event directly precedes its materialized event, as version 2 writes them.
        Assert.Equal(9, await Count(f, """
            SELECT count(*) FROM runwick.queue_events AS d
            JOIN runwick.queue_events AS m ON m.command_id = d.command_id AND m.event_kind = 'schedule_materialized'
            WHERE d.event_kind = 'dispatched' AND m.event_id = (SELECT min(x.event_id) FROM runwick.queue_events AS x WHERE x.event_id > d.event_id)
            """));
        // Rows have the shape of the single-command path: same receipt result keys, same event details apart from identities.
        Assert.Equal(8, await Count(f, """
            SELECT count(*) FROM runwick.storage_commands AS g, runwick.storage_commands AS s
            WHERE g.operation = 'MaterializeOccurrences' AND s.command_id = @single AND g.command_id <> s.command_id
              AND (SELECT array_agg(k ORDER BY k) FROM jsonb_object_keys(g.result) AS k) = (SELECT array_agg(k ORDER BY k) FROM jsonb_object_keys(s.result) AS k)
              AND g.result -> 'occurrences' -> 0 -> 'kind' = s.result -> 'occurrences' -> 0 -> 'kind'
              AND g.result -> 'occurrences' -> 0 -> 'disposition' = s.result -> 'occurrences' -> 0 -> 'disposition'
              AND g.result -> 'cursorRevision' = s.result -> 'cursorRevision'
              AND g.retain_until - g.not_after = s.retain_until - s.not_after
            """, ("single", single[0].CommandId)));
        Assert.Equal(8, await Count(f, """
            SELECT count(*) FROM runwick.queue_events AS g, runwick.queue_events AS s
            WHERE g.event_kind = s.event_kind AND s.command_id = @single AND g.command_id <> s.command_id
              AND g.details - 'scheduleId' - 'scheduleKey' - 'cutoff' = s.details - 'scheduleId' - 'scheduleKey' - 'cutoff'
              AND g.actor_id IS NOT DISTINCT FROM s.actor_id AND g.attempt_id IS NULL
              AND g.event_kind = 'schedule_materialized'
            """, ("single", single[0].CommandId)));
        Assert.Equal(8, await Count(f, """
            SELECT count(*) FROM runwick.queue_events AS g, runwick.queue_events AS s
            WHERE g.event_kind = 'dispatched' AND s.event_kind = 'dispatched' AND s.command_id = @single AND g.command_id <> s.command_id
              AND g.details = s.details AND g.actor_id IS NOT DISTINCT FROM s.actor_id
            """, ("single", single[0].CommandId)));
        Assert.Equal(8, await Count(f, """
            SELECT count(*) FROM runwick.jobs AS g JOIN runwick.job_generations AS gg USING (application, job_id)
            JOIN runwick.job_payloads AS gp USING (application, job_id), runwick.jobs AS s
            JOIN runwick.job_generations AS sg USING (application, job_id) JOIN runwick.job_payloads AS sp USING (application, job_id)
            WHERE s.job_id = @job AND g.job_id <> s.job_id
              AND (g.state, g.queue, g.priority, g.eligible_at = g.created_at, gg.created_reason, gg.max_executions, gp.headers - 'schedule')
                = (s.state, s.queue, s.priority, s.eligible_at = s.created_at, sg.created_reason, sg.max_executions, sp.headers - 'schedule')
            """, ("job", single[0].Body.Occurrences[0].ProposedJobId)));

        // Resending the group replays every plan with its original job; nothing new is written.
        var replay = await grouped.MaterializeGroupAsync(commands, Ct);
        Assert.True(replay.Value!.Grouped);
        for (var i = 0; i < commands.Count; i++)
        {
            var outcome = replay.Value.Outcomes[i];
            Assert.Equal(StoreStatus.Applied, outcome.Status);
            Assert.True(outcome.Replayed);
            Assert.Equal(commands[i].Body.Occurrences[0].ProposedJobId, Assert.Single(outcome.Value!.Occurrences).JobId);
        }

        var alone = await Store(c).MaterializeOccurrencesAsync(commands[3], Ct);
        Assert.True(alone.Replayed);
        Assert.Equal(commands[3].Body.Occurrences[0].ProposedJobId, Assert.Single(alone.Value!.Occurrences).JobId);
        Assert.Equal(9, await Jobs(f));
        Assert.Equal(9, await Occurrences(f));
        Assert.Equal(18, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind IN ('dispatched', 'schedule_materialized')"));
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(PostgresKind))]
    [Trait("Case", "S3")]
    public async Task The_set_path_refuses_a_stale_or_paused_plan_and_applies_the_rest_of_the_group(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schgroupstale");
        await using var _ = f;
        var grouped = Assert.IsAssignableFrom<IScheduleGroupStore>(Store(c));
        var commands = await DueCommandsAsync(c, "a", "stale", "paused", "b");
        // An edit after planning moves the control revision; a pause sets the flag. Both plans must be refused.
        await Exec(f, "UPDATE runwick.schedules SET control_revision = control_revision + 1 WHERE schedule_key = 'stale'");
        await Exec(f, "UPDATE runwick.schedules SET paused = true WHERE schedule_key = 'paused'");

        await SetVersionTwoAsync(f, present: false);
        var reply = await grouped.MaterializeGroupAsync(commands, Ct);
        await SetVersionTwoAsync(f, present: true);

        Assert.True(reply.Value?.Grouped == true, $"{reply.Status} {reply.Error?.Code} {reply.Error?.Detail}");
        Assert.NotNull(reply.Value);
        var outcomes = reply.Value.Outcomes;
        Assert.Equal(StoreStatus.Applied, outcomes[0].Status);
        Assert.Equal("revision_conflict", outcomes[1].Error?.Code);
        Assert.Equal("schedule_paused", outcomes[2].Error?.Code);
        Assert.Equal(StoreStatus.Applied, outcomes[3].Status);
        Assert.Equal(2, await Jobs(f));
        Assert.Equal(2, await Occurrences(f));
        // A refused plan leaves no receipt, so the same command can be resent once the schedule allows it.
        Assert.Equal(0, await Count(f, "SELECT count(*) FROM runwick.storage_commands WHERE command_id IN (@s, @p)",
            ("s", commands[1].CommandId), ("p", commands[2].CommandId)));
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.schedules WHERE schedule_key = 'stale' AND cursor_revision = 1 AND evaluated_through IS NULL"));
        await Exec(f, "UPDATE runwick.schedules SET paused = false WHERE schedule_key = 'paused'");
        var resent = await Store(c).MaterializeOccurrencesAsync(commands[2], Ct);
        Assert.Equal(StoreStatus.Applied, resent.Status);
        Assert.False(resent.Replayed);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(PostgresKind))]
    [Trait("Case", "S3")]
    public async Task A_set_path_failure_after_its_writes_leaves_nothing_and_version_two_decides_each_plan(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schgrouproll");
        await using var _ = f;
        var grouped = Assert.IsAssignableFrom<IScheduleGroupStore>(Store(c));
        var commands = await DueCommandsAsync(c, "a", "b", "c");
        // An occurrence row the plan for b does not know about: the set path writes jobs, payloads and generations for all
        // three, then finds the conflict on the occurrence insert and must undo everything, receipts included.
        var b = commands[1].Body;
        await Exec(f, """
            INSERT INTO runwick.schedule_occurrences (application, schedule_id, occurrence_kind, occurrence_key, scheduled_at,
                definition_revision, job_id, disposition, coalesced, materialized_at, command_id)
            SELECT application, schedule_id, 'scheduled', @key, @at, definition_revision, NULL, 'skipped', false, now(), gen_random_uuid()
            FROM runwick.schedules WHERE schedule_key = 'b'
            """, ("key", ScheduleOperations.OccurrenceKey(b.Occurrences[0].ScheduledAt)), ("at", b.Occurrences[0].ScheduledAt));

        var reply = await grouped.MaterializeGroupAsync(commands, Ct);

        Assert.True(reply.Value!.Grouped);
        Assert.Equal(StoreStatus.Applied, reply.Value.Outcomes[0].Status);
        Assert.Equal("occurrence_exists", reply.Value.Outcomes[1].Error?.Code);
        Assert.Equal(StoreStatus.Applied, reply.Value.Outcomes[2].Status);
        Assert.Equal(2, await Jobs(f));
        Assert.Equal(0, await Count(f, "SELECT count(*) FROM runwick.jobs WHERE job_id = @j", ("j", b.Occurrences[0].ProposedJobId)));
        Assert.Equal(0, await Count(f, "SELECT count(*) FROM runwick.job_payloads WHERE job_id = @j", ("j", b.Occurrences[0].ProposedJobId)));
        Assert.Equal(2, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'dispatched'"));
        Assert.Equal(2, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'schedule_materialized'"));
        Assert.Equal(2, await Count(f, "SELECT count(*) FROM runwick.storage_commands WHERE operation = 'MaterializeOccurrences'"));
    }

    static async Task<(ScheduleSnapshot Snapshot, DateTimeOffset Cutoff, MaterializeRequest? Plan)> PlanAsync(TestClient c, string key)
    {
        var s = await ReadAsync(c, key);
        var t = await Store(c).StoreNowAsync(Ct);
        return (s, t, SchedulePlanner.Plan(s, t, ScheduleRecurrence.For(s.Definition, TzdbArtifact.Pinned, FrozenBudgetClock.Instance), Guid.CreateVersion7));
    }

    /// <summary>The planner's wall-clock budget is not under test here (as ScheduleStoreTests).</summary>
    sealed class FrozenBudgetClock : TimeProvider
    {
        public static readonly FrozenBudgetClock Instance = new();

        public override long GetTimestamp() => 0;
    }

    static Task<StoreReply<ScheduleMaterialization>> SendAsync(TestClient c, MaterializeRequest plan, Guid? id = null) =>
        Store(c).MaterializeOccurrencesAsync(c.Command(plan, id), Ct);

    static long MissedMinutes(ScheduleSnapshot s, DateTimeOffset t) =>
        (long)(new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, TimeSpan.Zero) - s.EvaluatedThrough!.Value).TotalMinutes;

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCHED-13")]
    public async Task Registration_is_gated_seeds_once_and_reports_drift(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schreg", activate: false);
        await using var _ = f;
        var gated = await RegisterAsync(c, "nightly");
        Assert.Equal((StoreStatus.UnsupportedVersion, "scheduler_not_active"), (gated.Status, gated.Error!.Code));
        Assert.Equal(0, await Count(f, "SELECT count(*) FROM runwick.schedules"));

        await ActivateAsync(f, c.Application);
        Assert.Equal("created", (await RegisterAsync(c, "nightly")).Value!.Outcome);
        Assert.Equal("same", (await RegisterAsync(c, "nightly")).Value!.Outcome);
        var drift = await RegisterAsync(c, "nightly", d => d.Cron = "*/5 * * * *");
        Assert.Equal(("drift", 1L), (drift.Value!.Outcome, drift.Value.DefinitionRevision));

        var s = await ReadAsync(c, "nightly");
        Assert.True(s.NextDueAt > s.EvaluatedThrough, "the first occurrence is strictly after the registration cutoff");
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.schedule_definitions"));
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'schedule_registered'"));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCH-01")]
    public async Task Competing_materializations_of_one_plan_create_one_set_of_jobs(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "sch01");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        await RewindAsync(f, "tick", 1);
        var (s, t, a) = await PlanAsync(c, "tick");
        var b = SchedulePlanner.Plan(s, t, ScheduleRecurrence.For(s.Definition, TzdbArtifact.Pinned, TimeProvider.System), Guid.CreateVersion7)!;

        var replies = await Task.WhenAll(SendAsync(c, a!), SendAsync(c, b));
        Assert.Single(replies, r => r.Status == StoreStatus.Applied);
        Assert.Single(replies, r => (r.Status, r.Error?.Code) == (StoreStatus.VersionConflict, "revision_conflict"));
        var winner = replies.Single(r => r.Status == StoreStatus.Applied).Value!;
        Assert.Equal(winner.Occurrences.Count, await Jobs(f));
        Assert.Equal(winner.Occurrences.Count, await Occurrences(f));
        Assert.Equal(s.CursorRevision + 1, (await ReadAsync(c, "tick")).CursorRevision);
    }

    [Theory]
    [MemberData(nameof(FaultPoints))]
    [Trait("Case", "SCH-02")]
    public async Task A_fault_inside_materialization_leaves_nothing(StoreKind kind, string point)
    {
        var (f, c) = await OpenAsync(kind, "sch02");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        await RewindAsync(f, "tick", 2);
        var (before, _, plan) = await PlanAsync(c, "tick");
        var id = Guid.CreateVersion7();

        if (kind == StoreKind.Redis)
        {
            // Redis has no store fault points (22 §12); its seam cuts the stored intent after n writes. There is no rollback to observe: the intent is
            // finished whole by the next command, so the cut leaves nothing visible until then and exactly one set of effects after it.
            var redis = c.Services.GetRequiredService<RedisStore>();
            var command = c.Command(plan!, id);   // one command: its deadline is part of the fingerprint, so the resend must carry the same one
            redis.Runner.Client.FailAfter = int.Parse(point["FailAfter".Length..], System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => Store(c).MaterializeOccurrencesAsync(command, Ct));
            }
            finally
            {
                redis.Runner.Client.FailAfter = 0;
            }

            var done = await Store(c).MaterializeOccurrencesAsync(command, Ct);
            Assert.Equal(StoreStatus.Applied, done.Status);
            Assert.Equal(plan!.Occurrences.Count, await Jobs(f));
            Assert.Equal(plan.Occurrences.Count, await Occurrences(f));
            Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.storage_commands WHERE command_id = @c", ("c", id)));
            Assert.Equal(before.CursorRevision + 1, (await ReadAsync(c, "tick")).CursorRevision);
            Assert.Empty(SnapshotInvariants.Violations((await f.ReadCommittedSnapshot()).Model));
        }
        else
        {
            f.ArmFault(Enum.Parse<FaultPoint>(point), FaultSpec.Throw(), FaultTarget.Command(id));

            await Assert.ThrowsAnyAsync<Exception>(() => SendAsync(c, plan!, id));

            Assert.Equal(0, await Jobs(f));
            Assert.Equal(0, await Occurrences(f));
            Assert.Equal(0, await Count(f, "SELECT count(*) FROM runwick.storage_commands WHERE command_id = @c", ("c", id)));
            var after = await ReadAsync(c, "tick");
            Assert.Equal((before.CursorRevision, before.EvaluatedThrough, before.NextDueAt), (after.CursorRevision, after.EvaluatedThrough, after.NextDueAt));
        }
    }

    /// <summary>The fault points of PostgreSQL and SQLite, and for Redis the write-prefix cuts that stand in for them.</summary>
    public static TheoryData<StoreKind, string> FaultPoints =>
        [.. FaultKinds.SelectMany(k => new[] { nameof(FaultPoint.AfterMutation), nameof(FaultPoint.BeforeCommit) }
            .Select(p => ((StoreKind)k.Data, p))),
         .. CoreContractTests.Kinds.Select(k => (StoreKind)k.Data).Where(k => k == StoreKind.Redis)
            .SelectMany(k => new[] { "FailAfter1", "FailAfter3" }.Select(p => (k, p)))];

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCH-03")]
    public async Task Pause_racing_materialization_has_one_serial_outcome(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "sch03");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        await RewindAsync(f, "tick", 1);
        var (s, _, plan) = await PlanAsync(c, "tick");

        // Materialize holds the lock (row lock or write lock); the pause waits on it and applies after. Redis has no store fault points and no
        // locks: its scripts run one at a time, so the server is paused, materialize and pause queue in that order, and the unpause runs them in it.
        var id = Guid.CreateVersion7();
        StoreReply<ScheduleMaterialization> materialized;
        StoreReply<ScheduleState> paused;
        if (kind == StoreKind.Redis)
        {
            var materialize = SendAsync(c, plan!, id);
            var pause = Store(c).SetScheduleStateAsync(c.Command(new ScheduleStateRequest("tick", true, null, s.ControlRevision, Actor)), Ct);
            materialized = await materialize;
            paused = await pause;
        }
        else
        {
            var barrier = f.ArmFault(FaultPoint.AfterLocksBeforeFreshTime, FaultSpec.Barrier, FaultTarget.Command(id));
            var materialize = SendAsync(c, plan!, id);
            await DriverFixture.WaitAtBarrier(barrier);
            var pause = Store(c).SetScheduleStateAsync(c.Command(new ScheduleStateRequest("tick", true, null, s.ControlRevision, Actor)), Ct);
            DriverFixture.ReleaseBarrier(barrier);
            materialized = await materialize;
            paused = await pause;
        }

        // One serial outcome: the jobs exist and the pause followed, or (Redis only, where no lock orders the two) the plan was rejected because the
        // pause came first. The pause itself is applied either way.
        Assert.Equal(StoreStatus.Applied, paused.Status);
        long expectedJobs = plan!.Occurrences.Count;
        if (kind == StoreKind.Redis && materialized.Status != StoreStatus.Applied)
        {
            Assert.Contains(materialized.Error!.Code, new[] { "schedule_paused", "revision_conflict" });
            expectedJobs = 0;
        }
        else
        {
            Assert.Equal(StoreStatus.Applied, materialized.Status);
        }

        Assert.Equal(expectedJobs, await Jobs(f));

        // The other order: a plan made before the pause is rejected, never applied on a paused row.
        await RewindAsync(f, "tick", 1);
        var stale = (await PlanAsync(c, "tick")).Plan;
        var rejected = await SendAsync(c, stale!);
        Assert.Equal((StoreStatus.InvalidState, "schedule_paused"), (rejected.Status, rejected.Error!.Code));
        Assert.Equal(expectedJobs, await Jobs(f));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCH-04")]
    public async Task Catch_up_runs_in_batches_under_a_fixed_cutoff(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "sch04");
        await using var _ = f;
        await RegisterAsync(c, "tick", d => d.Misfire = MisfirePolicy.CatchUp);
        await RewindAsync(f, "tick", 70);
        var (first, t0, _) = await PlanAsync(c, "tick");
        var missed = MissedMinutes(first, t0);

        var sizes = new List<int>();
        DateTimeOffset? cutoff = null;
        for (var pass = 0; pass < 10; pass++)
        {
            var (s, _, plan) = await PlanAsync(c, "tick");
            if (plan is null || plan.Occurrences.Count == 0 && s.Episode is null && sizes.Count > 0)
            {
                break;
            }

            Assert.Equal(StoreStatus.Applied, (await SendAsync(c, plan)).Status);
            sizes.Add(plan.Occurrences.Count);
            var after = await ReadAsync(c, "tick");
            if (after.Episode is not { } e)
            {
                break;
            }

            cutoff ??= e.Cutoff;
            Assert.Equal(cutoff, e.Cutoff);
            Assert.Equal(plan.Occurrences[^1].ScheduledAt, after.EvaluatedThrough);
        }

        Assert.Equal(new[] { 32, 32 }, sizes.Take(2));
        Assert.True(sizes.Sum() >= missed);
        Assert.Equal(sizes.Sum(), await Jobs(f));
        Assert.Null((await ReadAsync(c, "tick")).Episode);
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCH-05")]
    public async Task Pruned_history_never_redispatches_below_the_high_water_mark(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "sch05");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        await RewindAsync(f, "tick", 1);
        var (_, _, plan) = await PlanAsync(c, "tick");
        Assert.Equal(StoreStatus.Applied, (await SendAsync(c, plan!)).Status);
        await Exec(f, "DELETE FROM runwick.schedule_occurrences");

        var after = await ReadAsync(c, "tick");
        var replay = plan! with
        {
            ExpectedCursorRevision = after.CursorRevision,
            Occurrences = [.. plan.Occurrences.Select(o => o with { ProposedJobId = Guid.CreateVersion7() })],
            After = plan.After with { EvaluatedThrough = after.EvaluatedThrough },
        };
        var rejected = await SendAsync(c, replay);
        Assert.Equal((StoreStatus.InvariantFault, "occurrence_below_high_water"), (rejected.Status, rejected.Error!.Code));
        Assert.Equal(plan.Occurrences.Count, await Jobs(f));
    }

    public static TheoryData<StoreKind, MisfirePolicy> Misfires =>
        [.. CoreContractTests.Kinds.SelectMany(k => new[] { MisfirePolicy.Skip, MisfirePolicy.RunOnce, MisfirePolicy.CatchUp }
            .Select(p => ((StoreKind)k.Data, p)))];

    [Theory]
    [MemberData(nameof(Misfires))]
    [Trait("Case", "WF12")]
    public async Task Workflow_starts_follow_misfire_policy_and_manual_trigger_identity(StoreKind kind, MisfirePolicy policy)
    {
        var (f, c) = await OpenAsync(kind, "wfschedule");
        await using var _ = f;
        var scripts = new SuiteScripts();
        scripts.Scripts["quick"] = (input, _, _) => Task.FromResult("q" + input.N);
        await using var w = WorkflowSuite.Host(f, scripts);
        // Drive materialization explicitly: no scheduler can add a minute while the worker drains.
        var declaration = new ScheduleDeclaration("starts", WorkflowStartIntent.For(new SuiteWorkflow("quick", 5)))
        {
            Cron = "* * * * *", Misfire = policy, Grace = TimeSpan.Zero,
        };
        var definition = ScheduleCompiler.Compile(declaration, w.Services.GetRequiredService<DispatchPreparer>(), TzdbArtifact.Pinned);
        Assert.Equal(StoreStatus.Applied, (await RegisterDefinitionAsync(c, "starts", definition)).Status);
        await RewindAsync(f, "starts", 4);
        var (snapshot, cutoff, plan) = await PlanAsync(c, "starts");
        var command = c.Command(plan!);
        var sent = await Store(c).MaterializeOccurrencesAsync(command, Ct);
        Assert.Equal(StoreStatus.Applied, sent.Status);
        Assert.True((await Store(c).MaterializeOccurrencesAsync(command, Ct)).Replayed);
        var expected = sent.Value!.Occurrences.Where(o => o.JobId.HasValue).Select(o => o.JobId!.Value.ToString("D")).ToList();
        Assert.Equal(policy switch { MisfirePolicy.Skip => 0, MisfirePolicy.RunOnce => 1, _ => MissedMinutes(snapshot, cutoff) }, expected.Count);

        var trigger = Guid.CreateVersion7();
        async Task<Guid> TriggerAsync()
        {
            var request = new TriggerScheduleRequest("starts", 1, trigger, Guid.CreateVersion7(), Actor);
            var reply = await Store(c).TriggerScheduleAsync(c.Command(request), Ct);
            return Assert.Single(reply.Value!.Occurrences).JobId!.Value;
        }

        var manual = await TriggerAsync();
        Assert.Equal(manual, await TriggerAsync());
        expected.Add(manual.ToString("D"));
        Assert.Equal(expected.Count, await Jobs(f));
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => WorkflowSql.CountAsync(f,
            "SELECT count(*) FROM runwick.wf_runs WHERE state = 'completed'").GetAwaiter().GetResult() == expected.Count,
            TimeSpan.FromSeconds(60), "one completed run per scheduled or manual job");
        Assert.Equal(expected.Order(StringComparer.Ordinal), await WorkflowSql.TextAsync(f,
            "SELECT business_id FROM runwick.wf_runs ORDER BY business_id"));
    }

    [Theory]
    [MemberData(nameof(Misfires))]
    [Trait("Case", "SCHED-09")]
    public async Task Misfire_policies_cover_the_missed_range(StoreKind kind, MisfirePolicy policy)
    {
        var (f, c) = await OpenAsync(kind, "sched09");
        await using var _ = f;
        await RegisterAsync(c, "tick", d => d.Misfire = policy);
        await RewindAsync(f, "tick", 10);
        var (s, t, plan) = await PlanAsync(c, "tick");
        var missed = MissedMinutes(s, t);
        Assert.Equal(StoreStatus.Applied, (await SendAsync(c, plan!)).Status);

        Assert.Equal(policy switch { MisfirePolicy.Skip => 0, MisfirePolicy.RunOnce => 1, _ => missed }, await Jobs(f));
        var after = await ReadAsync(c, "tick");
        Assert.Null(after.Episode);
        Assert.Equal(t, after.EvaluatedThrough);
        Assert.True(after.NextDueAt > t && after.NextDueAt <= t.AddMinutes(1));
        if (policy == MisfirePolicy.RunOnce)
        {
            Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.schedule_occurrences WHERE occurrence_key = @k AND covered_through = @t",
                ("k", ScheduleOperations.OccurrenceKey(s.NextDueAt!.Value)), ("t", At(f, t))));
        }

        Assert.Equal(policy == MisfirePolicy.CatchUp ? 0 : 1, await Count(f, "SELECT count(*) FROM runwick.schedule_audit_ranges"));
    }

    public static TheoryData<StoreKind, int, bool> Limits =>
        [.. CoreContractTests.Kinds.SelectMany(k => new[] { ((StoreKind)k.Data, 0, false), ((StoreKind)k.Data, 1, true) })];

    [Theory]
    [MemberData(nameof(Limits))]
    [Trait("Case", "SCHED-10")]
    public async Task An_episode_of_exactly_the_limit_completes_and_one_more_needs_review(StoreKind kind, int extra, bool review)
    {
        var (f, c) = await OpenAsync(kind, "sched10");
        await using var _ = f;
        await RegisterAsync(c, "tick", d => d.Misfire = MisfirePolicy.CatchUp);
        await RewindAsync(f, "tick", 40 + extra);
        var (s0, t0, _) = await PlanAsync(c, "tick");
        var limit = (int)MissedMinutes(s0, t0) - extra;
        await Exec(f, "UPDATE runwick.schedule_definitions SET max_episode_jobs = @limit", ("limit", limit));

        for (var pass = 0; pass < 5; pass++)
        {
            var (s, _, plan) = await PlanAsync(c, "tick");
            if (s.NeedsReview || plan is null || (pass > 0 && s.Episode is null))
            {
                break;
            }

            Assert.Equal(StoreStatus.Applied, (await SendAsync(c, plan)).Status);
        }

        var after = await ReadAsync(c, "tick");
        Assert.Equal(limit, await Jobs(f));
        Assert.Equal(review, after.NeedsReview);
        Assert.Equal(review ? "catch_up_limit" : null, after.ReviewReason);
        Assert.Equal(review, after.Episode is not null);
        if (!review)
        {
            return;
        }

        // ResolveCatchUp (13 §6.6): skip closes the episode with one audit range and clears the review.
        var resolved = await Store(c).ResolveCatchUpAsync(c.Command(new ResolveCatchUpRequest("tick", after.Episode!.Id, "skip", 0,
            after.Episode.Cutoff.AddMinutes(1), Guid.CreateVersion7(), Actor)), Ct);
        Assert.Equal(StoreStatus.Applied, resolved.Status);
        var closed = await ReadAsync(c, "tick");
        Assert.Equal((false, (ScheduleEpisode?)null, after.CursorRevision + 1), (closed.NeedsReview, closed.Episode, closed.CursorRevision));
        Assert.True(closed.EvaluatedThrough >= after.Episode.Cutoff);
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.schedule_audit_ranges WHERE reason = 'catch_up_skipped'"));
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.management_audit WHERE operation = 'ResolveCatchUp'"));
    }

    [Theory]
    [MemberData(nameof(FaultKinds))]
    [Trait("Case", "SCHED-12")]
    public async Task A_lost_materialization_reply_keeps_the_same_command(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "sched12");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        await RewindAsync(f, "tick", 1);
        var (_, _, plan) = await PlanAsync(c, "tick");
        var command = c.Command(plan!);
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(command.CommandId));

        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => Store(c).MaterializeOccurrencesAsync(command, Ct));
        var resent = await Store(c).MaterializeOccurrencesAsync(command, Ct);

        Assert.True(resent.Replayed);
        Assert.Equal(plan!.Occurrences.Select(o => (Guid?)o.ProposedJobId), resent.Value!.Occurrences.Select(o => o.JobId));
        Assert.Equal(plan.Occurrences.Count, await Jobs(f));
        var conflict = await Store(c).MaterializeOccurrencesAsync(c.Command(plan with { Cutoff = plan.Cutoff.AddMilliseconds(1) }, command.CommandId), Ct);
        Assert.Equal(StoreStatus.CommandConflict, conflict.Status);
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCHED-13")]
    public async Task An_edit_cuts_over_forward_and_never_rewinds(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "sched13");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        await RewindAsync(f, "tick", 1);
        Assert.Equal(StoreStatus.Applied, (await SendAsync(c, (await PlanAsync(c, "tick")).Plan!)).Status);
        await RewindAsync(f, "tick", 1);
        var (before, _, stale) = await PlanAsync(c, "tick");

        var edited = Definition(c, "tick", d => d.Cron = "*/5 * * * *");
        var cutoff = await Store(c).StoreNowAsync(Ct);
        var first = ScheduleRecurrence.For(edited, TzdbArtifact.Pinned, TimeProvider.System)(cutoff)!.Value.At;
        var update = await Store(c).UpdateScheduleAsync(c.Command(new UpdateScheduleRequest("tick", edited, before.DefinitionRevision, cutoff, first, Actor)), Ct);
        Assert.Equal(("updated", 2L), (update.Value!.Outcome, update.Value.DefinitionRevision));

        var after = await ReadAsync(c, "tick");
        Assert.True(after.EvaluatedThrough >= before.EvaluatedThrough);
        Assert.Equal(first, after.NextDueAt);
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.schedule_audit_ranges WHERE reason = 'skipped_by_edit'"));
        if (stale is { Occurrences.Count: > 0 })
        {
            Assert.Equal(StoreStatus.VersionConflict, (await SendAsync(c, stale)).Status);
        }

        var same = await Store(c).UpdateScheduleAsync(c.Command(new UpdateScheduleRequest("tick", edited, 2, cutoff, first, Actor)), Ct);
        Assert.Equal((StoreStatus.InvalidState, "no_change"), (same.Status, same.Error!.Code));
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.management_audit WHERE operation = 'UpdateSchedule'"));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCHED-15")]
    public async Task Manual_triggers_are_idempotent_and_ignore_the_cursor(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "sched15");
        await using var _ = f;
        await RegisterAsync(c, "tick", d => d.Overlap = ScheduleOverlap.Serialize);
        var s = await ReadAsync(c, "tick");
        Assert.Equal(StoreStatus.Applied, (await Store(c).SetScheduleStateAsync(
            c.Command(new ScheduleStateRequest("tick", true, null, s.ControlRevision, Actor)), Ct)).Status);

        var triggerId = Guid.CreateVersion7();
        var first = await Store(c).TriggerScheduleAsync(c.Command(new TriggerScheduleRequest("tick", 1, triggerId, Guid.CreateVersion7(), Actor)), Ct);
        var second = await Store(c).TriggerScheduleAsync(c.Command(new TriggerScheduleRequest("tick", 1, triggerId, Guid.CreateVersion7(), Actor)), Ct);
        Assert.Equal(StoreStatus.Applied, first.Status);
        Assert.Equal(first.Value!.Occurrences[0].JobId, second.Value!.Occurrences[0].JobId);
        Assert.Equal(1, await Jobs(f));
        Assert.Equal(1, await Occurrences(f, "manual"));

        var after = await ReadAsync(c, "tick");
        Assert.Equal((s.CursorRevision, s.EvaluatedThrough, true), (after.CursorRevision, after.EvaluatedThrough, after.Paused));
        Assert.Equal(1, await Count(f, """
            SELECT count(*) FROM runwick.job_concurrency_requirements AS r
            JOIN runwick.concurrency_scopes AS s USING (application, scope_id)
            WHERE s.scope_kind = 'schedule' AND s.scope_key = @id AND s.capacity = 1
            """, ("id", s.ScheduleId.ToString("D"))));

        // Resume is refused while a catch-up episode is unresolved.
        await Exec(f, "UPDATE runwick.schedules SET episode_id = @e, episode_cutoff = @t, episode_emitted = 0, episode_limit = 10",
            ("e", Guid.NewGuid()), ("t", At(f, DateTimeOffset.UtcNow)));
        var resume = await Store(c).SetScheduleStateAsync(
            c.Command(new ScheduleStateRequest("tick", false, ScheduleOperations.ResumeSkipPaused, after.ControlRevision, Actor)), Ct);
        Assert.Equal((StoreStatus.InvalidState, "episode_unresolved"), (resume.Status, resume.Error!.Code));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "PGX-02")]
    public async Task Scheduled_jobs_carry_the_template_profile_tuple(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "pgx02s");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        await RewindAsync(f, "tick", 1);
        Assert.Equal(StoreStatus.Applied, (await SendAsync(c, (await PlanAsync(c, "tick")).Plan!)).Status);

        Assert.Equal(0, await Count(f, """
            SELECT count(*) FROM runwick.jobs AS j
            JOIN runwick.schedule_occurrences AS o ON o.application = j.application AND o.job_id = j.job_id
            JOIN runwick.schedules AS s ON s.application = o.application AND s.schedule_id = o.schedule_id
            JOIN runwick.schedule_definitions AS d
              ON d.application = s.application AND d.schedule_id = s.schedule_id AND d.revision = s.definition_revision
            WHERE (j.job_name, j.payload_version, j.serializer_profile_id, j.serializer_profile_version)
               <> (d.job_name, d.payload_version, d.serializer_profile_id, d.serializer_profile_version)
            """));
        Assert.Equal(await Jobs(f), await Count(f, "SELECT count(*) FROM runwick.job_generations WHERE created_reason = 'scheduled'"));
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'schedule_materialized'"));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "CMD-01")]
    [Trait("Case", "CMD-02")]
    [Trait("Case", "CMD-03")]
    public async Task Schedule_controls_follow_the_receipt_protocol(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schcmd");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        var s = await ReadAsync(c, "tick");

        // CMD-01: one command, concurrent and sequential sends, applies once.
        var pause = c.Command(new ScheduleStateRequest("tick", true, null, s.ControlRevision, Actor));
        var replies = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Store(c).SetScheduleStateAsync(pause, Ct)));
        Assert.All(replies, r => Assert.Equal(StoreStatus.Applied, r.Status));
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.management_audit WHERE operation = 'SetScheduleState'"));

        // CMD-02: same ID, changed body.
        var changed = await Store(c).SetScheduleStateAsync(pause with { Body = pause.Body with { Actor = Actor with { Reason = "other" } } }, Ct);
        Assert.Equal(StoreStatus.CommandConflict, changed.Status);

        // CMD-03: lost reply, then the same command resolves to the committed result.
        var resume = c.Command(new ScheduleStateRequest("tick", false, ScheduleOperations.MisfireRunOnce, s.ControlRevision + 1, Actor));
        if (kind != StoreKind.Redis)
        {
            f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(resume.CommandId));
            await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => Store(c).SetScheduleStateAsync(resume, Ct));
        }
        else
        {
            // No store fault points on Redis (its lost-reply cases are REDIS-01): a plain first send, then the resend below replays.
            Assert.Equal(StoreStatus.Applied, (await Store(c).SetScheduleStateAsync(resume, Ct)).Status);
        }

        var resolved = await Store(c).SetScheduleStateAsync(resume, Ct);
        Assert.True(resolved.Replayed);
        Assert.False(resolved.Value!.Paused);
        Assert.Equal(ScheduleOperations.MisfireRunOnce, (await ReadAsync(c, "tick")).ResumePolicy);

        // Stale revision and no-change are rejections: no audit, no receipt.
        var stale = await Store(c).SetScheduleStateAsync(c.Command(new ScheduleStateRequest("tick", true, null, s.ControlRevision, Actor)), Ct);
        Assert.Equal(StoreStatus.VersionConflict, stale.Status);
        Assert.Equal(2, await Count(f, "SELECT count(*) FROM runwick.management_audit WHERE operation = 'SetScheduleState'"));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "S4")]
    public async Task An_empty_head_read_reports_the_first_eligible_persisted_scan(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schnext");
        await using var _ = f;
        var store = Store(c);
        var now = await store.StoreNowAsync(Ct);
        var early = now.AddHours(1);
        var late = now.AddHours(2);
        foreach (var (key, dueAt) in new[] { ("early", early), ("late", late) })
        {
            var definition = Definition(c, key, d =>
            {
                d.Cron = null;
                d.DueAt = dueAt;
            });
            Assert.Equal(StoreStatus.Applied, (await store.RegisterScheduleAsync(
                c.Command(new RegisterScheduleRequest(key, definition, now, dueAt)), Ct)).Status);
        }

        var head = await store.ReadDueSchedulesAsync(c.Application, ScheduleBounds.DueReadLimit, Ct);
        Assert.Empty(head.Schedules);
        Assert.Equal(early, head.NextScanAfterAt);

        var continuation = new DueSchedulePageCursor(now, Guid.Empty, now);
        var tail = await store.ReadDueSchedulesAsync(c.Application, ScheduleBounds.DueReadLimit, Ct, continuation);
        Assert.Empty(tail.Schedules);
        Assert.Null(tail.NextScanAfterAt);

        var pause = c.Command(new ScheduleStateRequest("early", true, null, 1, Actor));
        Assert.Equal(StoreStatus.Applied, (await store.SetScheduleStateAsync(pause, Ct)).Status);
        var afterPause = await store.ReadDueSchedulesAsync(c.Application, ScheduleBounds.DueReadLimit, Ct);
        Assert.Empty(afterPause.Schedules);
        Assert.Equal(late, afterPause.NextScanAfterAt);
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "P-06s")]
    public async Task A_due_page_cursor_reaches_tied_rows_after_its_anchor_is_removed(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schpage");
        await using var _ = f;
        var store = Store(c);
        var now = await store.StoreNowAsync(Ct);
        var dueAt = now.AddSeconds(-1);
        for (var i = 0; i < 4; i++)
        {
            var key = $"tied-{i}";
            var definition = Definition(c, key, d =>
            {
                d.Cron = null;
                d.DueAt = dueAt;
            });
            Assert.Equal(StoreStatus.Applied, (await store.RegisterScheduleAsync(
                c.Command(new RegisterScheduleRequest(key, definition, now, dueAt)), Ct)).Status);
        }

        var all = await store.ReadDueSchedulesAsync(c.Application, ScheduleBounds.DueReadLimit, Ct);
        Assert.Equal(4, all.Schedules.Count);
        Assert.All(all.Schedules, s => Assert.Equal(dueAt, s.ScanAfterAt));
        var page = await store.ReadDueSchedulesAsync(c.Application, 2, Ct);
        Assert.Equal(all.Schedules.Take(2).Select(s => s.ScheduleId), page.Schedules.Select(s => s.ScheduleId));
        var anchor = page.Schedules[^1];
        var cursor = new DueSchedulePageCursor(anchor.ScanAfterAt, anchor.ScheduleId, page.ObservedAt);
        var pause = c.Command(new ScheduleStateRequest(anchor.Key, true, null, anchor.ControlRevision, Actor));
        Assert.Equal(StoreStatus.Applied, (await store.SetScheduleStateAsync(pause, Ct)).Status);

        var next = await store.ReadDueSchedulesAsync(c.Application, 2, Ct, cursor);
        Assert.Equal(all.Schedules.Skip(2).Select(s => s.ScheduleId), next.Schedules.Select(s => s.ScheduleId));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCHED-11")]
    public async Task An_evaluation_failure_needs_review_until_revalidated(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schrev");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        var s = await ReadAsync(c, "tick");

        var failed = await Store(c).RecordEvaluationFailureAsync(c.Command(new EvaluationFailureRequest(s.ScheduleId, 1, "profile_missing", "x", Actor)), Ct);
        Assert.Equal((StoreStatus.Applied, true), (failed.Status, failed.Value!.NeedsReview));
        var again = await Store(c).RecordEvaluationFailureAsync(c.Command(new EvaluationFailureRequest(s.ScheduleId, 1, "profile_missing", null, Actor)), Ct);
        Assert.Equal((StoreStatus.InvalidState, "no_change"), (again.Status, again.Error!.Code));
        Assert.Empty((await Store(c).ReadDueSchedulesAsync(c.Application, 32, Ct)).Schedules);

        var stale = await Store(c).RevalidateScheduleAsync(c.Command(new RevalidateScheduleRequest("tick", 2, Actor)), Ct);
        Assert.Equal(StoreStatus.VersionConflict, stale.Status);
        var revalidated = await Store(c).RevalidateScheduleAsync(c.Command(new RevalidateScheduleRequest("tick", 1, Actor)), Ct);
        Assert.Equal((StoreStatus.Applied, false), (revalidated.Status, revalidated.Value!.NeedsReview));
        var after = await ReadAsync(c, "tick");
        Assert.Equal((false, (string?)null, s.CursorRevision), (after.NeedsReview, after.ReviewReason, after.CursorRevision));
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'schedule_needs_review'"));
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'schedule_revalidated'"));
        Assert.Equal(2, await Count(f, """
            SELECT count(*) FROM runwick.management_audit WHERE operation IN ('RecordScheduleEvaluationFailure', 'RevalidateSchedule')
            """));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "ISO-01")]
    public async Task The_same_schedule_key_in_two_applications_never_interacts(StoreKind kind)
    {
        var (f, a) = await OpenAsync(kind, "schiso");
        await using var _ = f;
        var b = await f.OpenClient(configure: Register, application: f.Application + "_b");
        await ActivateAsync(f, b.Application);
        await RegisterAsync(a, "tick");
        await RegisterAsync(b, "tick");
        await RewindAsync(f, "tick", 1);

        Assert.Equal(StoreStatus.Applied, (await SendAsync(a, (await PlanAsync(a, "tick")).Plan!)).Status);
        var sa = await ReadAsync(a, "tick");
        var sb = await ReadAsync(b, "tick");
        Assert.NotEqual(sa.ScheduleId, sb.ScheduleId);
        Assert.Equal((2L, 1L), (sa.CursorRevision, sb.CursorRevision));
        Assert.Equal(0, await Jobs(f, b.Application));
        Assert.True(await Jobs(f, a.Application) >= 1);
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCHED-09")]
    public async Task The_hosted_scheduler_seeds_materializes_and_jobs_see_their_occurrence(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schhost");
        await using var _ = f;
        var probe = new ScheduleTickProbe();
        await using var w = WorkerHost.Create(f.ClientConnectionString("sched"), f.Application, f.Faults,
            services: sc => sc.AddSingleton(probe),
            configure: r =>
            {
                Register(r);
                r.AddHandler<ScheduleTickJob, ScheduleTickHandler>();
                r.AddSchedule("tick", new ScheduleTickJob("tick")).Cron("* * * * *");
                r.AddScheduler(o =>
                {
                    o.PollInterval = TimeSpan.FromMilliseconds(200);
                    o.IdlePollInterval = TimeSpan.FromSeconds(1);
                });
            });
        await w.StartAsync();
        var seeded = await ReadAsync(c, "tick");
        Assert.Equal(1L, seeded.DefinitionRevision);
        Assert.True(seeded.NextDueAt > seeded.EvaluatedThrough);

        // Ten missed minutes (run-once default) become one job covering through the cutoff, and its handler sees it.
        static bool CoversMissedRange((string Name, JobScheduleInfo? Schedule) seen) =>
            seen.Schedule is { } info && info.CoveredUntil - info.ScheduledAt >= TimeSpan.FromMinutes(9);

        await RewindAsync(f, "tick", 10);
        await WorkerHost.WaitUntil(() => probe.Seen.Any(CoversMissedRange), TimeSpan.FromSeconds(60), "the run-once job covers the missed range");
        var (name, info) = probe.Seen.First(CoversMissedRange);
        Assert.Equal("tick", name);
        Assert.NotNull(info);
        Assert.Equal("tick", info.ScheduleName);
        Assert.True(Interlocked.Read(ref w.Services.GetRequiredService<SchedulerService>().Materializations) >= 1);
        await w.StopAsync(Ct);
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'schedule_registered'"));
        Assert.Equal(await Occurrences(f), await Count(f, "SELECT count(*) FROM runwick.job_generations WHERE created_reason = 'scheduled'"));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCHD-01")]
    public async Task Schedule_detail_shows_the_definition_and_the_newest_occurrences_with_their_job_state(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schd01");
        await using var _ = f;
        await RegisterAsync(c, "tick");
        await RewindAsync(f, "tick", 2);
        Assert.Equal(StoreStatus.Applied, (await SendAsync(c, (await PlanAsync(c, "tick")).Plan!)).Status);
        var trigger = await Store(c).TriggerScheduleAsync(c.Command(new TriggerScheduleRequest("tick", 1, Guid.CreateVersion7(), Guid.CreateVersion7(), Actor)), Ct);
        Assert.Equal(StoreStatus.Applied, trigger.Status);

        var session = c.Services.GetRequiredService<Runwick.Management.IManagementSession>();
        var admin = new Runwick.Management.ManagementCaller(new("admin", null, "test"),
            [.. Runwick.Management.ManagementPermissions.All.Select(p => new Runwick.Management.ManagementGrant(p))]);
        var detail = await session.GetScheduleAsync(admin, "tick", cancellationToken: Ct);
        Assert.Equal(("tick", 1L), (detail.Schedule.Key, detail.Schedule.DefinitionRevision));
        Assert.Equal((1L, "cron", "* * * * *", "test.tick", "default"),
            (detail.Definition.Revision, detail.Definition.Kind, detail.Definition.CronText, detail.Definition.JobName, detail.Definition.Queue));
        Assert.Equal(await Occurrences(f) + await Occurrences(f, "manual"), detail.Occurrences.Count);
        var manual = detail.Occurrences[0];
        Assert.Equal(("manual", null, trigger.Value!.Occurrences[0].JobId), (manual.Kind, manual.ScheduledAt, manual.JobId));
        Assert.Equal(detail.Schedule.LastMaterializedAt, manual.MaterializedAt);
        Assert.All(detail.Occurrences.Skip(1), o => Assert.Equal("scheduled", o.Kind));
        Assert.All(detail.Occurrences, o => Assert.Equal("pending", o.JobState));

        // Without Jobs.Read on the definition's queue the occurrences stay, their job states do not.
        var schedulesOnly = new Runwick.Management.ManagementCaller(new("viewer", null, "test"),
            [new Runwick.Management.ManagementGrant(Runwick.Management.ManagementPermissions.SchedulesRead)]);
        var hidden = await session.GetScheduleAsync(schedulesOnly, "tick", cancellationToken: Ct);
        Assert.Equal(detail.Occurrences.Count, hidden.Occurrences.Count);
        Assert.All(hidden.Occurrences, o => Assert.Null(o.JobState));

        Assert.Single((await session.GetScheduleAsync(admin, "tick", 1, Ct)).Occurrences);
        await Assert.ThrowsAsync<Runwick.Management.ManagementValidationException>(() => session.GetScheduleAsync(admin, "tick", 0, Ct));
        await Assert.ThrowsAsync<Runwick.Management.ManagementNotFoundException>(() => session.GetScheduleAsync(admin, "nope", cancellationToken: Ct));
        await Assert.ThrowsAsync<Runwick.Management.ManagementDeniedException>(() => session.GetScheduleAsync(
            new Runwick.Management.ManagementCaller(new("none", null, "test"), []), "tick", cancellationToken: Ct));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "SCHD-02")]
    public async Task Schedule_stats_count_exactly_and_a_scheduled_job_name_is_a_job_type(StoreKind kind)
    {
        var (f, c) = await OpenAsync(kind, "schd02");
        await using var _ = f;
        await RegisterAsync(c, "tick", d => d.Misfire = MisfirePolicy.Skip);
        await RegisterAsync(c, "tock");
        var admin = new Runwick.Management.ManagementCaller(new("admin", null, "test"),
            [.. Runwick.Management.ManagementPermissions.All.Select(p => new Runwick.Management.ManagementGrant(p))]);

        // A host that does not register test.tick still lists it, from the schedules, with no stored job yet.
        var other = await f.OpenClient(configure: r => Runwick.Harness.Jobs.TestJobs.Register(r));
        var types = await other.Services.GetRequiredService<Runwick.Management.IManagementSession>().ListJobTypesAsync(admin, Ct);
        var tick = types.Single(t => t.Name == "test.tick");
        Assert.Equal((false, null, false), (tick.Registered, tick.Definition, tick.SeenInStore));
        Assert.Equal(["tick", "tock"], tick.Schedules);

        await RewindAsync(f, "tick", 10);
        Assert.Equal(StoreStatus.Applied, (await SendAsync(c, (await PlanAsync(c, "tick")).Plan!)).Status);
        Assert.Equal(StoreStatus.Applied, (await Store(c).TriggerScheduleAsync(c.Command(new TriggerScheduleRequest("tock", 1, Guid.CreateVersion7(),
            Guid.CreateVersion7(), Actor)), Ct)).Status);
        var pause = await Store(c).SetScheduleStateAsync(c.Command(new ScheduleStateRequest("tock", true, null, 1, Actor)), Ct);
        Assert.Equal(StoreStatus.Applied, pause.Status);

        var session = c.Services.GetRequiredService<Runwick.Management.IManagementSession>();
        var stats = await session.GetScheduleStatsAsync(admin, cancellationToken: Ct);
        Assert.Equal((2L, 1L, 0L), (stats.Total, stats.Paused, stats.NeedsReview));
        Assert.Equal((await ReadAsync(c, "tick")).NextDueAt, stats.NextDueAt);
        Assert.Equal(await Occurrences(f) + await Occurrences(f, "manual"), stats.Occurrences.Values.Sum());
        Assert.Equal((1L, 1L), (await Jobs(f), stats.Occurrences.GetValueOrDefault("created")));
        Assert.Equal(1L, stats.Misfires);
        Assert.Equal(1, await Count(f, "SELECT count(*) FROM runwick.schedule_audit_ranges"));

        // The range is [from, to): one ending before now sees no occurrence, while the counts of schedules stay.
        var past = await session.GetScheduleStatsAsync(admin, stats.From - TimeSpan.FromDays(1), stats.From, Ct);
        Assert.Equal((2L, 0L, 0L), (past.Total, past.Occurrences.Values.Sum(), past.Misfires));
        Assert.True((await other.Services.GetRequiredService<Runwick.Management.IManagementSession>().ListJobTypesAsync(admin, Ct))
            .Single(t => t.Name == "test.tick").SeenInStore);
        await Assert.ThrowsAsync<Runwick.Management.ManagementDeniedException>(() => session.GetScheduleStatsAsync(
            new Runwick.Management.ManagementCaller(new("none", null, "test"), []), cancellationToken: Ct));
        await Assert.ThrowsAsync<Runwick.Management.ManagementValidationException>(() => session.GetScheduleStatsAsync(admin, stats.To, stats.From, Ct));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "WAKE-01")]
    public async Task A_materialized_occurrence_wakes_its_queue_once_and_never_on_replay(StoreKind kind)
    {
        // A schedule template refuses NotBefore and an occurrence is materialized once it is due, so its job is always due now
        // and wakes its queue like a due direct dispatch (05 §7.2); a resent command replays without a wake.
        var (f, c) = await OpenAsync(kind, "schwake");
        await using var _ = f;
        await using var wakes = await WakeProbe.StartAsync(c);
        var due = (await Store(c).StoreNowAsync(Ct)).AddSeconds(-1);
        Assert.Equal(StoreStatus.Applied, (await RegisterAsync(c, "once", d =>
        {
            d.Cron = null;
            d.DueAt = due;
        })).Status);
        var (_, _, plan) = await PlanAsync(c, "once");
        var command = c.Command(plan!);
        var first = await Store(c).MaterializeOccurrencesAsync(command, Ct);
        Assert.Equal("created", Assert.Single(first.Value!.Occurrences).Disposition);
        await wakes.ExpectAsync(1);
        Assert.True((await Store(c).MaterializeOccurrencesAsync(command, Ct)).Replayed);
        await wakes.ExpectAsync(1);
    }
}
