using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using Runwick.Protocol;
using Runwick.Serialization;

namespace Runwick.Postgres.Store;

internal sealed partial class PgStore
{
    // Direct calls use dispatch_v4 and can publish a wake after commit, also for a delayed job that is its lane's earliest. Staged
    // calls use dispatch_v5: dispatch_v3's transactional wake for due jobs, plus one for a created delayed job that is its lane's
    // earliest. The outbox, management and schedule paths keep rw_dispatch_core_v3's transactional wake for due jobs; outbox and
    // management hand their created delayed jobs to the same post-commit pump as direct calls (a scheduled job is never delayed,
    // 13 §3.2) (04 §7.2). A direct call of one plain job (CanGroup) uses dispatch_one_v1 instead, with its COMMIT in the same round
    // trip (04 Changes 2026-12-05, lean single add). A direct DispatchMany/1 uses dispatch_many_v1, its items sent by binary COPY
    // (04 Changes 2026-12-06, bulk add by binary COPY).

    public async Task<StoreReply<DispatchResult>> DispatchAsync(StoreCommand<DispatchRequest> command, CancellationToken ct)
    {
        var plain = CanGroup(command);
        var reply = await runner.CallAsync(DispatchOp(command),
            plain ? DispatchOneCall(command.Body.Item) : DispatchCall([command.Body.Item], many: false, continueOnConflict: false),
            MapDispatch, ct, commitInTrip: plain).ConfigureAwait(false);
        if (reply.Status == StoreStatus.Applied && !reply.Replayed)
        {
            Wake(command.Application, command.Body.Item, reply.Value, PgTime.Ms(reply.DecidedAt), null);
        }

        return reply;
    }

    public async Task<StoreReply<DispatchBatchResult>> DispatchManyAsync(StoreCommand<DispatchBatchRequest> command, CancellationToken ct)
    {
        var items = command.Body.Items;
        var reply = await runner.CallAsync(DispatchManyOp(command), DispatchRowsCall(items, command.Body.ContinueOnConflict),
            MapDispatchMany, ct).ConfigureAwait(false);
        if (reply.Status == StoreStatus.Applied && !reply.Replayed && reply.Value is { } value)
        {
            var decidedMs = PgTime.Ms(reply.DecidedAt);
            HashSet<string> queues = new(StringComparer.Ordinal);
            foreach (var outcome in value.Items)
            {
                Wake(command.Application, items[outcome.Ordinal], outcome.Result, decidedMs, queues);
            }
        }

        return reply;
    }

    /// <summary>
    /// After a committed, non-replayed creation: a due job wakes its queue (once per queue per batch); a delayed one is handed to the
    /// pump, which wakes its queue only if it is then the earliest not-yet-due job of its lane.
    /// </summary>
    void Wake(string application, DispatchItem item, DispatchResult? result, long decidedMs, HashSet<string>? queues)
    {
        if (result?.Disposition != DispatchDisposition.Created)
        {
            return;
        }

        if (item.Intent.NotBeforeMs is { } notBefore && notBefore > decidedMs)
        {
            sources.WakeDelayed(application, item.Intent.Queue, item.Intent.Priority, notBefore, result.JobId);
        }
        else if (queues?.Add(item.Intent.Queue) != false)
        {
            sources.WakeDispatch(application, item.Intent.Queue);
        }
    }

    /// <summary>
    /// After a committed, non-replayed command whose SQL wakes only due jobs (outbox, management): each created delayed
    /// job goes to the pump, which wakes its queue only if the job is then the earliest not-yet-due job of its lane.
    /// </summary>
    void WakeCreatedDelayed(string application, IEnumerable<DispatchItem> created, DateTimeOffset decidedAt)
    {
        var decidedMs = PgTime.Ms(decidedAt);
        foreach (var item in created)
        {
            if (item.Intent.NotBeforeMs is { } notBefore && notBefore > decidedMs)
            {
                sources.WakeDelayed(application, item.Intent.Queue, item.Intent.Priority, notBefore, item.Intent.ProposedJobId);
            }
        }
    }

    /// <summary>Dispatch/1 on a caller-owned transaction (01 §15, 04 §6.1).</summary>
    public Task<StoreReply<DispatchResult>> StageDispatchAsync(NpgsqlTransaction transaction, StoreCommand<DispatchRequest> command, CancellationToken ct) =>
        runner.StageCallAsync(transaction, DispatchOp(command), DispatchCall([command.Body.Item], many: false, continueOnConflict: false, staged: true),
            MapDispatch, ct);

    /// <summary>DispatchMany/1 on a caller-owned transaction.</summary>
    public Task<StoreReply<DispatchBatchResult>> StageDispatchManyAsync(NpgsqlTransaction transaction, StoreCommand<DispatchBatchRequest> command, CancellationToken ct) =>
        runner.StageCallAsync(transaction, DispatchManyOp(command), DispatchCall(command.Body.Items, many: true, command.Body.ContinueOnConflict, staged: true),
            MapDispatchMany, ct);

    PgOp DispatchOp(StoreCommand<DispatchRequest> command) =>
        Op(command.Application, command.CommandId, Operations.Dispatch, command.NotAfter, command.Body.CommandFingerprint, PgLane.Producer, command.Body.StoreId);

    PgOp DispatchManyOp(StoreCommand<DispatchBatchRequest> command) =>
        Op(command.Application, command.CommandId, Operations.DispatchMany, command.NotAfter, command.Body.CommandFingerprint, PgLane.Producer, command.Body.StoreId);

    static PgCall DispatchCall(IReadOnlyList<DispatchItem> items, bool many, bool continueOnConflict, bool staged = false)
    {
        var call = new PgCall(staged ? "dispatch_v5" : "dispatch_v4").P("p_many", many).P("p_continue", continueOnConflict);
        foreach (var (name, value, type) in DispatchArgs(items))
        {
            call.P(name, value, type);
        }

        return call;
    }

    /// <summary>
    /// The bulk-add staging table (04 Changes 2026-12-06): one per work-pool connection, created when the connection opens. Its
    /// columns are the arrays of rw_dispatch_core_v4 plus the ordinal; ON COMMIT DELETE ROWS empties it at every commit, and a
    /// rollback discards the rows it received.
    /// </summary>
    internal const string DispatchRowsTableSql = """
        CREATE TEMP TABLE rw_dispatch_rows (
            ord integer, job_id uuid, job_name text, payload_version integer, profile_id text, profile_version integer, queue text,
            priority text, not_before_ms bigint, active_key text, window_key text, window_ms bigint, business bytea, policy bytea,
            payload bytea, headers jsonb, max_executions integer, max_unstarted integer, timeout bigint, retry jsonb, unstarted jsonb,
            scopes jsonb, rates jsonb) ON COMMIT DELETE ROWS
        """;

    const string DispatchRowsCopySql = """
        COPY pg_temp.rw_dispatch_rows (ord, job_id, job_name, payload_version, profile_id, profile_version, queue, priority,
            not_before_ms, active_key, window_key, window_ms, business, policy, payload, headers, max_executions, max_unstarted,
            timeout, retry, unstarted, scopes, rates) FROM STDIN (FORMAT BINARY)
        """;

    /// <summary>Driver-owned DispatchMany/1: dispatch_many_v1, its items sent by binary COPY instead of array arguments.</summary>
    static PgCall DispatchRowsCall(IReadOnlyList<DispatchItem> items, bool continueOnConflict) =>
        new PgCall("dispatch_many_v1").P("p_continue", continueOnConflict).P("p_invalid", InvalidDispatch(items))
            .Rows(DispatchRowsCopySql, (import, ct) => WriteRowsAsync(import, items, ct));

    /// <summary>One row per item in ordinal order (1-based), the same values <see cref="DispatchArgs"/> sends as arrays.</summary>
    static async Task WriteRowsAsync(NpgsqlBinaryImporter import, IReadOnlyList<DispatchItem> items, CancellationToken ct)
    {
        for (var o = 0; o < items.Count; o++)
        {
            var item = items[o];
            var i = item.Intent;
            await import.StartRowAsync(ct).ConfigureAwait(false);
            await Col(o + 1, NpgsqlDbType.Integer).ConfigureAwait(false);
            await Col(i.ProposedJobId, NpgsqlDbType.Uuid).ConfigureAwait(false);
            await Col(i.JobName, NpgsqlDbType.Text).ConfigureAwait(false);
            await Col(i.PayloadVersion, NpgsqlDbType.Integer).ConfigureAwait(false);
            await Col(i.SerializerProfileId, NpgsqlDbType.Text).ConfigureAwait(false);
            await Col(i.SerializerProfileVersion, NpgsqlDbType.Integer).ConfigureAwait(false);
            await Col(i.Queue, NpgsqlDbType.Text).ConfigureAwait(false);
            await Col(i.Priority, NpgsqlDbType.Text).ConfigureAwait(false);
            await Col(i.NotBeforeMs, NpgsqlDbType.Bigint).ConfigureAwait(false);
            await Col(i.ActiveKey, NpgsqlDbType.Text).ConfigureAwait(false);
            await Col(i.WindowKey, NpgsqlDbType.Text).ConfigureAwait(false);
            await Col(i.WindowMs, NpgsqlDbType.Bigint).ConfigureAwait(false);
            await Col(item.Digests.Business, NpgsqlDbType.Bytea).ConfigureAwait(false);
            await Col(item.Digests.Policy, NpgsqlDbType.Bytea).ConfigureAwait(false);
            await Col(i.PayloadUtf8, NpgsqlDbType.Bytea).ConfigureAwait(false);
            await Col(Headers(item), NpgsqlDbType.Jsonb).ConfigureAwait(false);
            await Col(i.Policy.MaxExecutions, NpgsqlDbType.Integer).ConfigureAwait(false);
            await Col(i.Policy.MaxConsecutiveUnstartedAbandonments, NpgsqlDbType.Integer).ConfigureAwait(false);
            await Col(i.Policy.ExecutionTimeoutMs, NpgsqlDbType.Bigint).ConfigureAwait(false);
            await Col(PolicyJson(i.Policy.Retry).ToJsonString(), NpgsqlDbType.Jsonb).ConfigureAwait(false);
            await Col(PolicyJson(i.Policy.UnstartedRetry).ToJsonString(), NpgsqlDbType.Jsonb).ConfigureAwait(false);
            await Col(ScopesJson(item), NpgsqlDbType.Jsonb).ConfigureAwait(false);
            await Col(RatesJson(item), NpgsqlDbType.Jsonb).ConfigureAwait(false);
        }

        Task Col(object? value, NpgsqlDbType type) => value is null ? import.WriteNullAsync(ct) : import.WriteAsync(value, type, ct);
    }

    /// <summary>dispatch_one_v1: one plain job as scalar arguments.</summary>
    static PgCall DispatchOneCall(DispatchItem item)
    {
        var intent = item.Intent;
        var policy = intent.Policy;
        return new PgCall("dispatch_one_v1").P("p_invalid", InvalidDispatch([item]))
            .P("p_job_id", intent.ProposedJobId).P("p_job_name", intent.JobName).P("p_payload_version", intent.PayloadVersion)
            .P("p_profile_id", intent.SerializerProfileId).P("p_profile_version", intent.SerializerProfileVersion)
            .P("p_queue", intent.Queue).P("p_priority", intent.Priority).P("p_not_before_ms", intent.NotBeforeMs)
            .Bytes("p_payload", intent.PayloadUtf8).P("p_headers", Headers(item), NpgsqlDbType.Jsonb)
            .P("p_max_executions", policy.MaxExecutions).P("p_max_unstarted", policy.MaxConsecutiveUnstartedAbandonments)
            .P("p_timeout", policy.ExecutionTimeoutMs)
            .P("p_retry", PolicyJson(policy.Retry).ToJsonString(), NpgsqlDbType.Jsonb)
            .P("p_unstarted", PolicyJson(policy.UnstartedRetry).ToJsonString(), NpgsqlDbType.Jsonb);
    }

    static StoreReply<DispatchResult> MapDispatch(PgRow row) =>
        row.HasValue ? row.Applied(ReceiptCodec.ReadDispatch(row.Result!)) : row.Reject<DispatchResult>();

    static StoreReply<DispatchBatchResult> MapDispatchMany(PgRow row) =>
        row.HasValue ? row.Applied(ReceiptCodec.ReadDispatchMany(row.Result!)) : row.Reject<DispatchBatchResult>();

    /// <summary>A rejection, or the per-item results in ordinal order.</summary>
    sealed record DispatchOutcome(IReadOnlyList<DispatchBatchItemResult> Items, (StoreStatus Status, StoreError Error)? Rejection);

    /// <summary>
    /// The validation bounds of 03 I-6. They depend on the request alone, so the client computes them; the function
    /// reports them after the gates and the receipt, before any write, as the statement path did.
    /// </summary>
    static string? InvalidDispatch(IReadOnlyList<DispatchItem> items)
    {
        foreach (var item in items)
        {
            var p = item.Intent.Policy;
            if (p.MaxExecutions is < 1 or > 100 || p.MaxConsecutiveUnstartedAbandonments is < 1 or > 100
                || p.ExecutionTimeoutMs is < 1 or > 2_592_000_000 || item.Scopes.Count > 8 || item.Intent.RateScopes.Count > 8
                || item.Rates.Count != item.Intent.RateScopes.Count
                || item.Rates.Any(r => r.Limit is < 1 or > 100_000 || r.WindowMs is < 1_000 or > 86_400_000)
                || !ValidRetry(p.Retry) || !ValidRetry(p.UnstartedRetry))
            {
                return "policy or scope bounds";
            }
        }

        return null;
    }

    /// <summary>The items of rw_dispatch_core_v3 and rw_dispatch_core_v4 as parallel arrays in ordinal order (every path but
    /// driver-owned DispatchMany/1, which sends the same values by COPY: <see cref="WriteRowsAsync"/>).</summary>
    static IEnumerable<(string Name, object? Value, NpgsqlDbType Type)> DispatchArgs(IReadOnlyList<DispatchItem> items)
    {
        const NpgsqlDbType A = NpgsqlDbType.Array;
        yield return ("p_invalid", InvalidDispatch(items), NpgsqlDbType.Text);
        yield return ("p_job_ids", MapItems(items, static i => i.Intent.ProposedJobId), A | NpgsqlDbType.Uuid);
        yield return ("p_job_names", MapItems(items, static i => i.Intent.JobName), A | NpgsqlDbType.Text);
        yield return ("p_payload_versions", MapItems(items, static i => i.Intent.PayloadVersion), A | NpgsqlDbType.Integer);
        yield return ("p_profile_ids", MapItems(items, static i => i.Intent.SerializerProfileId), A | NpgsqlDbType.Text);
        yield return ("p_profile_versions", MapItems(items, static i => i.Intent.SerializerProfileVersion), A | NpgsqlDbType.Integer);
        yield return ("p_queues", MapItems(items, static i => i.Intent.Queue), A | NpgsqlDbType.Text);
        yield return ("p_priorities", MapItems(items, static i => i.Intent.Priority), A | NpgsqlDbType.Text);
        yield return ("p_not_before_ms", MapItems(items, static i => i.Intent.NotBeforeMs), A | NpgsqlDbType.Bigint);
        yield return ("p_active_keys", MapItems(items, static i => i.Intent.ActiveKey), A | NpgsqlDbType.Text);
        yield return ("p_window_keys", MapItems(items, static i => i.Intent.WindowKey), A | NpgsqlDbType.Text);
        yield return ("p_window_ms", MapItems(items, static i => i.Intent.WindowMs), A | NpgsqlDbType.Bigint);
        yield return ("p_business", MapItems(items, static i => i.Digests.Business), A | NpgsqlDbType.Bytea);
        yield return ("p_policy", MapItems(items, static i => i.Digests.Policy), A | NpgsqlDbType.Bytea);
        yield return ("p_payloads", MapItems(items, static i => i.Intent.PayloadUtf8), A | NpgsqlDbType.Bytea);
        yield return ("p_headers", MapItems(items, Headers), A | NpgsqlDbType.Jsonb);
        yield return ("p_max_executions", MapItems(items, static i => i.Intent.Policy.MaxExecutions), A | NpgsqlDbType.Integer);
        yield return ("p_max_unstarted", MapItems(items, static i => i.Intent.Policy.MaxConsecutiveUnstartedAbandonments), A | NpgsqlDbType.Integer);
        yield return ("p_timeouts", MapItems(items, static i => i.Intent.Policy.ExecutionTimeoutMs), A | NpgsqlDbType.Bigint);
        yield return ("p_retry", MapItems(items, static i => PolicyJson(i.Intent.Policy.Retry).ToJsonString()), A | NpgsqlDbType.Jsonb);
        yield return ("p_unstarted", MapItems(items, static i => PolicyJson(i.Intent.Policy.UnstartedRetry).ToJsonString()), A | NpgsqlDbType.Jsonb);
        yield return ("p_scopes", MapItems(items, ScopesJson), A | NpgsqlDbType.Jsonb);
        yield return ("p_rates", MapItems(items, RatesJson), A | NpgsqlDbType.Jsonb);
    }

    static string ScopesJson(DispatchItem i) => new JsonArray([.. i.Scopes.Select(s => (JsonNode)new JsonObject
    {
        ["kind"] = s.Kind, ["key"] = s.Key, ["capacity"] = s.Capacity,
    })]).ToJsonString();

    static string RatesJson(DispatchItem i) => new JsonArray([.. i.Rates.Select(r => (JsonNode)new JsonObject
    {
        ["kind"] = r.Kind, ["key"] = r.Key, ["limit"] = r.Limit, ["windowMs"] = r.WindowMs,
    })]).ToJsonString();

    static T[] MapItems<T>(IReadOnlyList<DispatchItem> items, Func<DispatchItem, T> project)
    {
        var result = new T[items.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = project(items[i]);
        }

        return result;
    }

    /// <summary>
    /// Steps 2-10 of 04 §7.2 inside a statement-path transaction (the schedule operations that stay on statements): one
    /// statement that runs runwick.rw_dispatch_core_v3 with a transactional wake. Its writes count as one mutation step,
    /// and the decision time it read becomes this transaction's.
    /// </summary>
    async Task<DispatchOutcome> DispatchCoreAsync(PgTx tx, IReadOnlyList<DispatchItem> items, bool continueOnConflict,
        string createdReason = "initial")
    {
        var args = DispatchArgs(items).ToList();
        using var cmd = tx.Sql($"""
            SELECT c.p_now, (c.o_reject).status, (c.o_reject).code, (c.o_reject).detail, (c.o_reject).conflicting_job_id, c.o_items::text
            FROM runwick.rw_dispatch_core_v3(p_application => @application, p_command_id => @command_id, p_not_after => @not_after,
                p_continue => @continue, p_created_reason => @created_reason,
                {string.Join(", ", args.Select(a => $"{a.Name} => @{a.Name}"))},
                p_faults => NULL, p_steps => 0, p_now => NULL) AS c
            """).P("command_id", tx.Op.CommandId).P("not_after", tx.Op.NotAfter).P("continue", continueOnConflict).P("created_reason", createdReason);
        foreach (var (name, value, type) in args)
        {
            cmd.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
        }

        // The fresh-time point fires before the statement: the caller's own locks are held; the key locks are taken
        // inside the function, behind it (07 Changes 2026-11-02, PF-05).
        await tx.Fault(FaultPoint.AfterLocksBeforeFreshTime).ConfigureAwait(false);
        var row = (await tx.QueryAsync(cmd, r => (
            Now: PgTime.ReadNullable(r, 0), Status: r.IsDBNull(1) ? null : r.GetString(1), Code: r.IsDBNull(2) ? null : r.GetString(2),
            Detail: r.IsDBNull(3) ? null : r.GetString(3), Conflicting: r.IsDBNull(4) ? (Guid?)null : r.GetGuid(4),
            Items: r.IsDBNull(5) ? null : r.GetString(5)), mutation: true).ConfigureAwait(false))[0];
        if (row.Now is { } now)
        {
            tx.DecidedAt(now);
        }

        if (row.Status is { } status)
        {
            return new DispatchOutcome([], (Enum.Parse<StoreStatus>(status), new StoreError(row.Code!, ConflictingJobId: row.Conflicting, Detail: row.Detail)));
        }

        var results = ReceiptCodec.ReadDispatchMany(new JsonObject { ["items"] = JsonNode.Parse(row.Items!) }).Items;
        var created = results.Where(i => i.Result?.Disposition == DispatchDisposition.Created).Select(i => items[i.Ordinal]).ToList();
        var decidedAt = tx.Now;
        tx.AfterCommit.Add(() => WakeCreatedDelayed(tx.Application, created, decidedAt));
        return new DispatchOutcome(results, null);
    }

    static bool ValidRetry(RetryPolicy r) =>
        r.InitialDelayMs is >= 1 and <= 86_400_000 && r.MaximumDelayMs >= r.InitialDelayMs && r.MaximumDelayMs <= 86_400_000;

    /// <summary>
    /// The payload row's headers: the two metadata maps and, for a store-built scheduled job (13 §3.2), its occurrence.
    /// A manual trigger's occurrence is the decision time of the creating command, so it is sent as nulls and filled in
    /// by runwick.rw_dispatch_core_v3.
    /// </summary>
    static string Headers(DispatchItem item)
    {
        var intent = item.Intent;
        static JsonObject Map(IReadOnlyDictionary<string, string> m)
        {
            var o = new JsonObject();
            foreach (var key in m.Keys.Order(Internal.Utf8Order.Instance))
            {
                o[key] = m[key];
            }

            return o;
        }

        var headers = new JsonObject { ["business"] = Map(intent.BusinessMetadata), ["diagnostic"] = Map(intent.DiagnosticMetadata) };
        if (item.Schedule is { } s)
        {
            var manual = s.ScheduledAt == default;
            headers["schedule"] = new JsonObject
            {
                ["key"] = s.ScheduleName,
                ["scheduledAt"] = manual ? null : PgTime.Ms(s.ScheduledAt),
                ["coveredFrom"] = manual ? null : PgTime.Ms(s.CoveredFrom),
                ["coveredUntil"] = manual ? null : PgTime.Ms(s.CoveredUntil),
            };
        }

        return headers.ToJsonString();
    }

    // ------------------------------------------------------------------ ResolveCommand/1

    public Task<ReceiptResolution> ResolveCommandAsync(CommandIdentity command, CancellationToken ct) =>
        ResolveCoreAsync(command.Application, command.CommandId, command.Operation, command.Fingerprint, command.NotAfter, ct);

    public Task<ReceiptResolution> ResolveOperationAsync(string application, Guid commandId, DateTimeOffset notAfterBound, CancellationToken ct) =>
        ResolveCoreAsync(application, commandId, null, null, notAfterBound, ct);

    /// <summary>Joins the receipt row's lock queue, classifies (03 §8.6) and always rolls back.</summary>
    async Task<ReceiptResolution> ResolveCoreAsync(string application, Guid commandId, string? operation, byte[]? fingerprint, DateTimeOffset notAfter, CancellationToken ct)
    {
        ReceiptResolution? resolution = null;
        var op = new PgOp(application, commandId, "ResolveCommand", DateTimeOffset.MaxValue, null, PgLane.Producer, null);
        var reply = await runner.ExecuteAsync<ResolutionBox>(op, async tx =>
        {
            await tx.Fault(FaultPoint.DuringReceiptLookup).ConfigureAwait(false);
            ReceiptRow? found = null;
            foreach (var retentionClass in operation is null ? BothClasses : [Operations.RetentionClass(operation)])
            {
                found = await PgRunner.ReadReceiptAsync(tx, retentionClass).ConfigureAwait(false);
                if (found is not null)
                {
                    break;
                }
            }

            var now = await tx.ClockAsync().ConfigureAwait(false);
            if (found is { CodecVersion: not 1 } or { OperationVersion: not 1 })
            {
                // 23 §8: a receipt this binary cannot decode is never reported as not found, conflict or success.
                throw new StoreIncompatibleException($"Receipt codec {found.CodecVersion}/operation version {found.OperationVersion} is not supported by this binary.");
            }

            if (found is not null)
            {
                resolution = (operation is not null && (found.Operation != operation || !found.Fingerprint.AsSpan().SequenceEqual(fingerprint)))
                    ? new ReceiptResolution.Conflict()
                    : found.Result is null
                        ? new ReceiptResolution.NotObserved()
                        : new ReceiptResolution.Recorded(found.Operation, found.OperationVersion, found.Status!, found.DecidedAt!.Value,
                            System.Text.Json.JsonDocument.Parse(found.Result.ToJsonString()).RootElement.Clone());
            }
            else
            {
                var floor = operation is null ? TimeSpan.FromHours(24) : Operations.RetentionFloor(operation);
                resolution = now < notAfter ? new ReceiptResolution.NotObserved()
                    : now < notAfter + floor ? new ReceiptResolution.NotApplied()
                    : new ReceiptResolution.ExpiredUnknown();
            }

            return new PgOutcome<ResolutionBox>.Rollback(StoreReply<ResolutionBox>.NoEffect(StoreStatus.NoWork, new StoreError("resolved"), now));
        }, null, ct).ConfigureAwait(false);

        return resolution ?? throw new StoreIncompatibleException($"Receipt resolution failed: {reply}");
    }

    static readonly string[] BothClasses = [Operations.DurableClass, Operations.OwnershipClass];

    sealed record ResolutionBox;
}
