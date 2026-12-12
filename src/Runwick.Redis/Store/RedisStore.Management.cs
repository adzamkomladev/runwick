using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Runwick.Management;
using Runwick.Protocol;
using StackExchange.Redis;

namespace Runwick.Redis.Store;

/// <summary>
/// Management reads and RecordDisclosure/1 (16 §2, §3, §6; 22 §7.2). Reads are keyset pages from the <c>idx:created*</c> indexes
/// and the aggregate hashes in one read script; a page that would examine more than 5,000 entries is a statement timeout,
/// which the management session reports as <c>query_budget_exceeded</c>.
/// </summary>
internal sealed partial class RedisStore : IManagementQueryStore
{
    /// <summary>One management read script call: OK with the rows after the first three elements, or the matching exception.</summary>
    async Task<RedisResult[]> ManagementReplyAsync(string application, string sub, RedisValue[] args, CancellationToken ct)
    {
        await EnsureStoreIdAsync(application, ct).ConfigureAwait(false);
        var a = await runner.ReadAsync(application, RxScript.Read(sub == "events" ? "events" : "mread"), RxLane.Background,
            sub == "events" ? args : [sub, .. args], ct).ConfigureAwait(false);
        switch ((string)a[0]!)
        {
            case "OK":
                Seen(application, (string)a[1]!);
                return a;
            case "BUDGET":
                throw new StoreNotAppliedException("statement_timeout");
            case "CLOSED":
                throw new StoreNotAppliedException("store_maintenance");
            default:
                throw new StoreNotAppliedException((string)a[1]!);
        }
    }

    async Task<StoreRead<T>> ManagementReadAsync<T>(string application, string sub, RedisValue[] args, Func<RedisResult[], T> parse, CancellationToken ct)
    {
        var a = await ManagementReplyAsync(application, sub, args, ct).ConfigureAwait(false);
        return new StoreRead<T>(parse(a), At(a[2]));
    }

    static IEnumerable<JsonObject> Rows(RedisResult[] a) => a.Skip(3).Select(r => JsonNode.Parse((string)r!)!.AsObject());

    static string QueuesArg(IReadOnlyList<string>? queues) => queues is null ? "" : Json(new JsonArray([.. queues.Select(q => (JsonNode?)q)]));

    static DateTimeOffset MsTime(JsonNode? n) => DateTimeOffset.FromUnixTimeMilliseconds(n!.GetValue<long>());

    static DateTimeOffset? MsTimeN(JsonNode? n) => n is null ? null : MsTime(n);

    static string FloorMs(DateTimeOffset t) => t.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    static string CeilMsOf(DateTimeOffset t) =>
        ((t.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond).ToString(CultureInfo.InvariantCulture);

    static JobSummary ReadSummary(JsonNode o) => new(
        Guid.Parse(o["id"]!.GetValue<string>()), o["name"]!.GetValue<string>(), o["pver"]!.GetValue<int>(), o["queue"]!.GetValue<string>(),
        o["priority"]!.GetValue<string>(), o["state"]!.GetValue<string>(), o["gen"]!.GetValue<int>(), o["rev"]!.GetValue<long>(),
        MsTime(o["created"]), MsTime(o["updated"]), MsTime(o["eligible"]), MsTimeN(o["terminalAt"]), o["reason"]?.GetValue<string>(),
        o["cancel"]!.GetValue<bool>(), o["xcount"]?.GetValue<long>() ?? 0, MsTimeN(o["detailExpiredAt"]));

    public Task<StoreRead<IReadOnlyList<JobSummary>>> ListJobsAsync(string application, IReadOnlyList<string>? queues, JobListFilter filter,
        (DateTimeOffset CreatedAt, Guid JobId)? after, int limit, CancellationToken ct) =>
        ManagementReadAsync<IReadOnlyList<JobSummary>>(application, "jobs",
            [QueuesArg(queues), filter.Queue ?? "", filter.State ?? "", filter.JobName ?? "", CeilMsOf(filter.From), FloorMs(filter.To),
                after is { } a ? FloorMs(a.CreatedAt) : "", after is { } b ? Hex(b.JobId) : "", limit, filter.ExcludeJobName ?? ""],
            r => [.. Rows(r).Select(ReadSummary)], ct);

    public async Task<StoreRead<JobDetail?>> GetJobAsync(string application, Guid jobId, CancellationToken ct) =>
        await ManagementReadAsync<JobDetail?>(application, "job", [Hex(jobId)], r =>
        {
            if (r.Length <= 3)
            {
                return null;
            }

            var o = JsonNode.Parse((string)r[3]!)!;
            var generations = o["generations"]!.AsArray().Select(g => new JobGenerationInfo(g!["generation"]!.GetValue<int>(), g["reason"]!.GetValue<string>(),
                g["by"]?.GetValue<string>(), MsTime(g["created"]), g["started"]?.GetValue<int>() ?? 0, g["max"]!.GetValue<int>())).ToList();
            var attempts = o["attempts"]!.AsArray().Select(x => new JobAttemptInfo(Guid.Parse(x!["id"]!.GetValue<string>()), x["generation"]!.GetValue<int>(),
                x["reservation"]!.GetValue<long>(), x["execution"]?.GetValue<int>(), Guid.Parse(x["worker"]!.GetValue<string>()), MsTime(x["reserved"]),
                MsTimeN(x["authorized"]), MsTimeN(x["finished"]), x["outcome"]?.GetValue<string>(), x["disposition"]?.GetValue<string>(),
                x["reason"]?.GetValue<string>(), x["errorCode"]?.GetValue<string>(), Runwick.Worker.ResourceUsageJson.Read(x["usage"]?.GetValue<string>()))).ToList();
            return new JobDetail(ReadSummary(o["job"]!), generations, attempts);
        }, ct).ConfigureAwait(false);

    public async Task<Guid?> ActivationRunAsync(string application, Guid jobId, CancellationToken ct) =>
        (await ManagementReadAsync(application, "actrun", [Hex(jobId)], r => r.Length > 3 && Guid.TryParse((string?)r[3], out var id) ? (Guid?)id : null, ct)
            .ConfigureAwait(false)).Value;

    public async Task<(string Queue, string JobName)?> QueueOfAsync(string application, Guid? jobId, Guid? attemptId, CancellationToken ct) =>
        (await ManagementReadAsync(application, "queueof", [jobId is { } j ? Hex(j) : "", attemptId is { } a ? Hex(a) : ""],
            r => r.Length > 4 ? ((string, string)?)((string)r[3]!, (string)r[4]!) : null, ct).ConfigureAwait(false)).Value;

    public async Task<DateTimeOffset?> CommandNotAfterAsync(string application, Guid commandId, CancellationToken ct) =>
        (await ManagementReadAsync(application, "notafter", [Hex(commandId)], r => r.Length > 3 ? (DateTimeOffset?)At(r[3]) : null, ct).ConfigureAwait(false)).Value;

    public Task<StoreRead<IReadOnlyList<QueueSummary>>> ListQueuesAsync(string application, IReadOnlyList<string>? queues, string? after, int limit,
        CancellationToken ct) =>
        ManagementReadAsync<IReadOnlyList<QueueSummary>>(application, "queues", [QueuesArg(queues), after ?? "", limit],
            r => [.. Rows(r).Select(o => new QueueSummary(o["name"]!.GetValue<string>(), o["row"]!["paused"]!.GetValue<bool>(), o["row"]!["revision"]!.GetValue<long>()))], ct);

    public Task<StoreRead<IReadOnlyList<WorkerSummary>>> ListWorkersAsync(string application, bool includeExpired,
        (DateTimeOffset HeartbeatAt, Guid InstanceId)? after, int limit, CancellationToken ct) =>
        ManagementReadAsync<IReadOnlyList<WorkerSummary>>(application, "workers",
            [includeExpired ? "1" : "0", after is { } a ? FloorMs(a.HeartbeatAt) : "", after is { } b ? Hex(b.InstanceId) : "", limit],
            r => [.. Rows(r).Select(o =>
            {
                var w = o["row"]!;
                return new WorkerSummary(Guid.Parse(o["id"]!.GetValue<string>()), w["host"]!.GetValue<string>(), w["pid"]!.GetValue<int>(),
                    w["build"]!.GetValue<string>(), w["status"]!.GetValue<string>(), w["subscriptions"]!.DeepClone(), w["pools"]!.DeepClone(),
                    MsTime(w["started"]), MsTime(w["heartbeat"]), MsTime(w["expires"]),
                    w["detail"]?.GetValue<string>() is { } detail ? JsonNode.Parse(detail) : null);
            })], ct);

    static readonly TimeSpan StatsBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Exact by scan, in pages of at most 1,000 index entries (one script each, so Redis serves other commands between pages): live jobs
    /// first (<c>idx:created:s:</c> of the four live states), then every job ended since From (<c>idx:terminal</c>), each as the stats row
    /// it stored when it ended. Jobs created in range are those two sets' jobs created in range, since a job created at or after From that
    /// has ended is in <c>idx:terminal</c> from From on; a job seen in both counts once, as ended. Each page is atomic; the whole read is
    /// bounded by <see cref="StatsBudget"/> and answers <c>statement_timeout</c> past it, never a partial figure.
    /// </summary>
    public async Task<StoreRead<JobStatsCells>> GetJobStatsAsync(string application, JobStatsFilter f, CancellationToken ct)
    {
        var deadline = time.GetUtcNow() + StatsBudget;
        var observed = time.GetUtcNow();
        var worker = f.Worker is { } w ? Hex(w) : "";
        string fromMs = FloorMs(f.From), toMs = FloorMs(f.To);

        // Live pending jobs that never began come back already counted per queue and name (mread.lua, jscan), not one row each.
        var aggregates = new List<JsonObject>();
        // The first page's clock is the instant the whole read describes: later pages sort ready from scheduled at it, and a job that
        // ended after it is not counted as ended (it was live then, possibly already counted from the live scan), so none counts twice.
        var asOfMs = "";
        async Task<List<StatsRow>> Scan(string sub, Func<string, string, RedisValue[]> args)
        {
            var rows = new List<StatsRow>();
            string afterScore = "", afterId = "";
            while (true)
            {
                if (time.GetUtcNow() > deadline)
                {
                    throw new StoreNotAppliedException("statement_timeout");
                }

                var read = await ManagementReadAsync(application, sub, args(afterScore, afterId), r => Rows(r).ToList(), ct).ConfigureAwait(false);
                if (asOfMs == "")
                {
                    observed = read.ObservedAt;
                    asOfMs = read.ObservedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
                }

                var page = read.Value;
                aggregates.AddRange(page.Where(j => j["agg"] is not null));
                page.RemoveAll(j => j["agg"] is not null);
                if (page.Count > 0 && page[^1]["more"] is not null)
                {
                    (afterScore, afterId) = (page[^1]["sc"]!.ToJsonString(), page[^1]["id"]!.GetValue<string>());
                    page.RemoveAt(page.Count - 1);
                    rows.AddRange(page.Select(j => StatsRow.Of(j, worker)));
                }
                else
                {
                    rows.AddRange(page.Select(j => StatsRow.Of(j, worker)));
                    return rows;
                }
            }
        }

        bool Keep(StatsRow j, bool byWorker = true) =>
            f.Allows(j.Queue) && (f.JobName is null || j.Name == f.JobName) && (!byWorker || f.Worker is null || j.Ran);

        var live = new List<StatsRow>();
        foreach (var state in (string[])["pending", "retrying", "reserved", "running"])
        {
            live.AddRange(await Scan("jscan", (sc, id) => ["idx:created:s:" + state, "-inf", "+inf", sc, id, worker, fromMs, toMs, f.Buckets, asOfMs]).ConfigureAwait(false));
        }

        var ended = (await Scan("escan", (sc, id) => [fromMs, sc, id]).ConfigureAwait(false))
            .Where(j => j.Terminal is null || j.Terminal <= observed.ToUnixTimeMilliseconds()).ToList();
        var created = ended.Concat(live).DistinctBy(j => j.Id, StringComparer.Ordinal).Where(j => j.Created is { } c && f.Contains(Ms(c)) && Keep(j));

        var now = observed;
        long fromAt = f.FromMs, toAt = f.To.ToUnixTimeMilliseconds();
        // Counted jobs become the same tuples a row each would have: a created job at the start of its bucket (the newest one at its real time
        // and id, which decides the "last created" figure), a ready job at the earliest eligible time (only the oldest is reported), a
        // scheduled one after now.
        var countedCreated = new List<(string Queue, string JobName, string State, DateTimeOffset CreatedAt, long ExecutionCount, Guid JobId)>();
        var countedLive = new List<(string Queue, string JobName, string Kind, DateTimeOffset EligibleAt)>();
        foreach (var a in aggregates)
        {
            string queue = a["q"]!.GetValue<string>(), name = a["n"]!.GetValue<string>();
            if (!f.Allows(queue) || (f.JobName is not null && name != f.JobName))
            {
                continue;
            }

            countedLive.AddRange(Enumerable.Repeat((queue, name, "pending", Ms(a["e"]?.GetValue<long>() ?? 0)), (int)a["r"]!.GetValue<long>()));
            countedLive.AddRange(Enumerable.Repeat((queue, name, "scheduled", observed.AddMilliseconds(1)), (int)a["s"]!.GetValue<long>()));
            foreach (var (bucket, count) in a["cr"]!.AsObject())
            {
                // The newest job is added below with its real time and id, so its bucket stands in for one job fewer.
                var stand = (int)count!.GetValue<long>() - (a["lb"]?.GetValue<string>() == bucket ? 1 : 0);
                countedCreated.AddRange(Enumerable.Repeat((queue, name, "pending", f.SliceStart(int.Parse(bucket)), 0L, Guid.Empty), stand));
            }

            if (a["li"] is { } li)
            {
                countedCreated.Add((queue, name, "pending", Ms(a["lc"]!.GetValue<long>()), 0L, Guid.ParseExact(li.GetValue<string>(), "N")));
            }
        }

        var cells = JobStatsCells.From(f,
            created.Select(j => (j.Queue, j.Name, j.State, Ms(j.Created!.Value), j.Executions, Guid.Parse(j.Id))).Concat(countedCreated),
            ended.Where(j => Keep(j) && j.Terminal is { } t && f.Contains(Ms(t)) && j.State is "succeeded" or "failed" or "cancelled")
                .Select(j => (j.Queue, j.Name, j.State, Ms(j.Terminal!.Value), j.Start is { } st ? (double?)(j.Terminal!.Value - st) : null)),
            live.Where(j => Keep(j)).Select(j =>
            {
                var eligible = Ms(j.Eligible!.Value);
                return (j.Queue, j.Name, j.State is "reserved" or "running" ? j.State : eligible <= now ? "pending" : "scheduled", eligible);
            }).Concat(countedLive),
            // A stored ended row keeps every error code with its attempt's finish time ("ef"): those that finished in range count.
            ended.Concat(live).Where(j => Keep(j, byWorker: false))
                .SelectMany(j => j.Errors ?? j.TimedErrors!.Where(e => e.At >= fromAt && e.At < toAt).Select(e => e.Code)));
        return new StoreRead<JobStatsCells>(cells, observed);

        static DateTimeOffset Ms(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    /// <summary>
    /// One job of a stats walk, read out of its JSON row once: a live <c>jscan</c> row carries the error codes already in range and by
    /// the worker filter (<see cref="Errors"/>), a stored ended row (<c>escan</c>) every code with its attempt's finish time, here only
    /// those by <c>worker</c> when it is given (<see cref="TimedErrors"/>), and the workers that ran an attempt.
    /// </summary>
    sealed record StatsRow(string Id, string Queue, string Name, string State, long? Created, long? Terminal, long? Eligible, long Executions,
        long? Start, bool Ran, string[]? Errors, (long At, string Code)[]? TimedErrors)
    {
        public static StatsRow Of(JsonObject j, string worker) => new(j["id"]!.GetValue<string>(), j["q"]!.GetValue<string>(), j["n"]!.GetValue<string>(),
            j["s"]!.GetValue<string>(), j["c"]?.GetValue<long>(), j["t"]?.GetValue<long>(), j["e"]?.GetValue<long>(), j["x"]?.GetValue<long>() ?? 0,
            j["st"]?.GetValue<long>(),
            j["w"] is JsonArray ws ? worker != "" && ws.Any(x => x!.GetValue<string>() == worker) : j["w"]?.GetValue<bool>() ?? false,
            j["err"] is JsonArray err ? [.. err.Select(e => e!.GetValue<string>())] : null,
            j["ef"] is JsonArray ef
                ? [.. ef.Where(e => worker == "" || e![2]!.GetValue<string>() == worker).Select(e => (e![0]!.GetValue<long>(), e[1]!.GetValue<string>()))]
                : null);
    }

    public async Task<StoreRead<JobNamesRead>> ListJobNamesAsync(string application, CancellationToken ct)
    {
        return await ManagementReadAsync(application, "jobnames", [], r =>
        {
            var o = Rows(r).Single();
            return new JobNamesRead(
                [.. o["names"]!.AsArray().Select(x => (x![1]!.GetValue<string>(), x[0]!.GetValue<string>()))],
                [.. o["schedules"]!.AsArray().Select(x => (x![0]!.GetValue<string>(), x[1]!.GetValue<string>(), x[2]!.GetValue<string>()))]);
        }, ct).ConfigureAwait(false);
    }

    public Task<StoreRead<ScheduleStats>> GetScheduleStatsAsync(string application, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        ManagementReadAsync(application, "sstats", [FloorMs(from), FloorMs(to)], r =>
        {
            var o = Rows(r).Single();
            return new ScheduleStats(from, to, o["total"]!.GetValue<long>(), o["paused"]!.GetValue<long>(), o["review"]!.GetValue<long>(), MsTimeN(o["next"]),
                o["occ"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<long>(), StringComparer.Ordinal), o["misfires"]!.GetValue<long>());
        }, ct);

    /// <summary>Pages of at most 5,000 audit rows, newest first, merged; bounded by <see cref="StatsBudget"/> like the job stats.</summary>
    public async Task<StoreRead<AuditStats>> GetAuditStatsAsync(string application, DateTimeOffset from, DateTimeOffset to, IReadOnlyList<string>? workflowQueues,
        CancellationToken ct)
    {
        var deadline = time.GetUtcNow() + StatsBudget;
        var ops = new Dictionary<string, long>(StringComparer.Ordinal);
        var actors = new Dictionary<string, long>(StringComparer.Ordinal);
        var before = "";
        while (true)
        {
            if (time.GetUtcNow() > deadline)
            {
                throw new StoreNotAppliedException("statement_timeout");
            }

            var read = await ManagementReadAsync(application, "astats", [FloorMs(from), FloorMs(to), before, QueuesArg(workflowQueues)], r => Rows(r).Single(), ct).ConfigureAwait(false);
            foreach (var (map, field) in ((Dictionary<string, long>, string)[])[(ops, "ops"), (actors, "actors")])
            {
                foreach (var p in read.Value[field]!.AsObject())
                {
                    map[p.Key] = map.GetValueOrDefault(p.Key) + p.Value!.GetValue<long>();
                }
            }

            if (read.Value["next"] is not { } next)
            {
                return new StoreRead<AuditStats>(new AuditStats(from, to, ops.Values.Sum(), [.. ops.Select(p => new AuditOperationCount(p.Key, p.Value))],
                    [.. actors.Select(p => new AuditActorCount(p.Key, p.Value))], null), read.ObservedAt);
            }

            // The next page starts at the row this one stopped before (exclusive bound is that row's successor).
            before = (long.Parse(next.GetValue<string>(), CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    public Task<StoreRead<ScheduleDetail?>> GetScheduleAsync(string application, string key, int limit, CancellationToken ct) =>
        ManagementReadAsync(application, "schedule", [key, limit], r =>
        {
            if (r.Length <= 4)
            {
                return null;
            }

            var s = JsonNode.Parse((string)r[3]!)!;
            var d = SchReadDefinition(JsonNode.Parse((string)r[4]!)!.AsObject());
            var revision = s["drev"]!.GetValue<long>();
            return (ScheduleDetail?)new ScheduleDetail(
                new ScheduleSummary(s["key"]!.GetValue<string>(), s["paused"]!.GetValue<bool>(), s["review"]!.GetValue<bool>(), revision,
                    s["crev"]!.GetValue<long>(), MsTimeN(s["next"]), MsTimeN(s["mat"])),
                new ScheduleDefinitionInfo(revision, d.Kind, d.CronText, d.CronDialect, d.ZoneId, d.DueAt, d.Template.JobName, d.Template.Queue,
                    d.MisfirePolicy, d.MisfireGraceMs, d.OverlapPolicy, d.GapPolicy, d.FoldPolicy, d.MaxBatch, d.MaxEpisodeJobs, d.MaxCatchUpAgeMs)
                {
                    Workflow = d.Template.JobName == WorkflowStartIntent.Name ? StartedWorkflow(d.Template.PayloadUtf8) : null,
                },
                [.. r.Skip(5).Select(x => JsonNode.Parse((string)x!)!).Select(o => new ScheduleOccurrenceInfo(o["kind"]!.GetValue<string>(),
                    o["key"]!.GetValue<string>(), MsTimeN(o["at"]), MsTime(o["mat"]), o["disp"]!.GetValue<string>(), o["coal"]!.GetValue<bool>(),
                    o["job"] is { } job ? Guid.Parse(job.GetValue<string>()) : null, o["state"]?.GetValue<string>()))]);
        }, ct);

    /// <summary>The workflow name of a start intent's payload; nothing else of it is read.</summary>
    static string? StartedWorkflow(byte[] payload)
    {
        try
        {
            return JsonNode.Parse(payload)?["workflow"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public Task<StoreRead<IReadOnlyList<ScopeSummary>>> ListScopesAsync(string application, string? kind, (string Kind, string Key)? after, int limit,
        CancellationToken ct) =>
        ManagementReadAsync<IReadOnlyList<ScopeSummary>>(application, "scopes", [kind ?? "", after?.Kind ?? "", after?.Key ?? "", limit],
            r => [.. Rows(r).Select(o =>
            {
                var s = o["row"]!;
                return new ScopeSummary(s["kind"]!.GetValue<string>(), s["key"]!.GetValue<string>(), s["capacity"]!.GetValue<int>(),
                    s["prev"]!.GetValue<long>(), o["live"]!.GetValue<int>());
            })], ct);

    // The schedule row is the one the schedule operations store in 'sched' (13); the script returns its summary fields.
    public Task<StoreRead<IReadOnlyList<ScheduleSummary>>> ListSchedulesAsync(string application, string? after, int limit, CancellationToken ct) =>
        ManagementReadAsync<IReadOnlyList<ScheduleSummary>>(application, "schedules", [after ?? "", limit],
            r => [.. Rows(r).Select(o => new ScheduleSummary(o["key"]!.GetValue<string>(), o["paused"]!.GetValue<bool>(), o["review"]!.GetValue<bool>(),
                o["drev"]!.GetValue<long>(), o["crev"]!.GetValue<long>(), MsTimeN(o["next"]), MsTimeN(o["mat"])))], ct);

    public Task<StoreRead<IReadOnlyList<AuditEntry>>> ListAuditAsync(string application, AuditFilter filter, long? after, int limit, CancellationToken ct) =>
        ManagementReadAsync<IReadOnlyList<AuditEntry>>(application, "audit",
            [filter.TargetKind ?? "", filter.TargetId ?? "", filter.From is { } f ? CeilMsOf(f) : "", filter.To is { } t ? FloorMs(t) : "",
                after?.ToString(CultureInfo.InvariantCulture) ?? "", limit, QueuesArg(filter.WorkflowQueues)],
            r => [.. Rows(r).Select(o => new AuditEntry(o["auditId"]!.GetValue<long>(), Guid.Parse(o["commandId"]!.GetValue<string>()), o["action"]!.GetValue<string>(),
                o["targetKind"]!.GetValue<string>(), o["targetId"]!.GetValue<string>(), o["subject"]!.GetValue<string>(), o["display"]?.GetValue<string>(),
                o["scheme"]!.GetValue<string>(), o["reason"]?.GetValue<string>(), o["expectedRevision"]?.GetValue<long>(), o["resultingRevision"]?.GetValue<long>(),
                o["details"]!.AsObject(), MsTime(o["at"])))], ct);

    public Task<StoreRead<IReadOnlyList<ScalingEventSummary>>> ListScalingEventsAsync(string application, ScalingEventFilter filter,
        (DateTimeOffset CreatedAt, Guid EventId)? after, int limit, CancellationToken ct) =>
        ManagementReadAsync<IReadOnlyList<ScalingEventSummary>>(application, "scaling",
            [filter.InstanceId is { } i ? Hex(i) : "", filter.Pool ?? "", CeilMsOf(filter.From), FloorMs(filter.To),
                after is { } a ? FloorMs(a.CreatedAt) : "", after is { } b ? Hex(b.EventId) : "", limit],
            r => [.. Rows(r).Select(o => new ScalingEventSummary(Guid.Parse(o["eventId"]!.GetValue<string>()), Guid.Parse(o["instanceId"]!.GetValue<string>()),
                o["pool"]!.GetValue<string>(), o["oldTarget"]!.GetValue<int>(), o["newTarget"]!.GetValue<int>(), o["desired"]?.GetValue<int>(),
                o["candidate"]?.GetValue<int>(), o["reason"]!.GetValue<string>(), MsTimeN(o["snapshotAt"]), MsTime(o["createdAt"])))], ct);

    // ------------------------------------------------------------------ RecordDisclosure/1 (16 §3)

    public async Task<StoreReply<Disclosure>> RecordDisclosureAsync(StoreCommand<DisclosureRequest> command, CancellationToken ct)
    {
        var r = command.Body;
        if (ControlValidateActor(r.Actor) is { } invalid)
        {
            return ControlInvalid<Disclosure>(invalid);
        }

        await EnsureStoreIdAsync(command.Application, ct).ConfigureAwait(false);
        var reply = await Write(Op(command.Application, command.CommandId, "RecordDisclosure", command.NotAfter, null, RxLane.Producer, 'd'), "disclosure", ct,
            r.Kind, Hex(r.TargetId), QueuesArg(r.Queues), ControlActorJson(r.Actor)).ConfigureAwait(false);
        if (!reply.HasValue)
        {
            return ControlReject<Disclosure>(reply);
        }

        var o = reply.Result!;
        var status = o["status"]!.GetValue<string>();
        static JsonNode? Parse(JsonNode? text) => text is null ? null : JsonNode.Parse(text.GetValue<string>());
        return reply.Applied(new Disclosure(status, o["jobId"] is { } id ? Guid.Parse(id.GetValue<string>()) : null,
            Parse(o["payload"]), Parse(o["headers"]), Parse(o["error"])));
    }
}
