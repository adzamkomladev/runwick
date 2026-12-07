using System.Globalization;
using System.Text.Json.Nodes;
using Runwick.Protocol;
using Runwick.Worker;
using StackExchange.Redis;

namespace Runwick.Redis.Store;

/// <summary>An immutable payload row returned with a reservation (the job's payload, headers and creation time).</summary>
internal sealed record RxPayload(byte[] Payload, string Headers, DateTimeOffset CreatedAt);

/// <summary>A decided script reply (22 §4.1): the fields of the PostgreSQL reply row, plus payload rows.</summary>
internal sealed class RxReply
{
    public required string Status { get; init; }

    public required bool HasValue { get; init; }

    public bool Replayed { get; init; }

    public string? Code { get; init; }

    public string? Detail { get; init; }

    public DateTimeOffset Decided { get; init; }

    JsonObject? _result;

    /// <summary>The result document, parsed from <see cref="ResultText"/> on first use.</summary>
    public JsonObject? Result
    {
        get => _result ??= ResultText is { } json ? JsonNode.Parse(json)!.AsObject() : null;
        init => _result = value;
    }

    /// <summary>The result JSON as the script sent it; a reader that needs a few fields can skip the document.</summary>
    public string? ResultText { get; init; }

    public FinishedMany? FinishedMany { get; init; }

    public Guid? Conflict { get; init; }

    public Guid? Blocked { get; init; }

    public DateTimeOffset? ResumeAt { get; init; }

    public Guid? ResumeJob { get; init; }

    public Dictionary<Guid, RxPayload> Payloads { get; } = [];

    public StoreStatus StoreStatus => Enum.Parse<StoreStatus>(Status);

    static string? S(RedisResult r) => r.IsNull ? null : (string?)r is { Length: > 0 } s ? s : null;

    static Guid? G(RedisResult r) => S(r) is { } s ? Guid.Parse(s) : null;

    public static DateTimeOffset T(string ms) => DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(ms, CultureInfo.InvariantCulture));

    /// <summary>Parses <c>R status effect replayed code detail decided result conflict blocked resumeAt resumeJob [n (id payload headers created)*]</c>.</summary>
    public static RxReply Parse(RedisResult[] a, int at = 1, bool finishMany = false)
    {
        var result = a[at + 6];
        var finished = finishMany && (byte[]?)result is { Length: > 0 } utf8 ? FinishedManyReplyReader.TryRead(utf8) : null;
        var reply = new RxReply
        {
            Status = (string)a[at]!,
            HasValue = (string)a[at + 1]! == "A",
            Replayed = (string)a[at + 2]! == "1",
            Code = S(a[at + 3]),
            Detail = S(a[at + 4]),
            Decided = S(a[at + 5]) is { } d ? T(d) : default,
            ResultText = finished is null ? S(result) : null,
            FinishedMany = finished,
            Conflict = G(a[at + 7]),
            Blocked = G(a[at + 8]),
            ResumeAt = S(a[at + 9]) is { } r ? T(r) : null,
            ResumeJob = G(a[at + 10]),
        };
        var i = at + 11;
        if (a.Length > i)
        {
            var n = (int)a[i++];
            for (var k = 0; k < n; k++, i += 4)
            {
                reply.Payloads[Guid.Parse((string)a[i]!)] = new RxPayload((byte[])a[i + 1]!, (string)a[i + 2]!, T((string)a[i + 3]!));
            }
        }

        return reply;
    }

    /// <summary>One item row of a grouped reply: the fields of a script reply as an array of strings (R status effect replayed code detail decided result conflict blocked resumeAt resumeJob).</summary>
    public static RxReply FromRow(JsonArray row) => new()
    {
        Status = (string)row[1]!,
        HasValue = (string)row[2]! == "A",
        Replayed = (string)row[3]! == "1",
        Code = Text(row[4]),
        Detail = Text(row[5]),
        Decided = Text(row[6]) is { } d ? T(d) : default,
        Result = Text(row[7]) is { } json ? JsonNode.Parse(json)!.AsObject() : null,
        Conflict = Text(row[8]) is { } c ? Guid.Parse(c) : null,
        Blocked = Text(row[9]) is { } b ? Guid.Parse(b) : null,
        ResumeAt = Text(row[10]) is { } r ? T(r) : null,
        ResumeJob = Text(row[11]) is { } j ? Guid.Parse(j) : null,
    };

    static string? Text(JsonNode? n) => n?.GetValue<string>() is { Length: > 0 } s ? s : null;

    public StoreReply<T> Reject<T>() where T : class =>
        StoreReply<T>.NoEffect(StoreStatus, new StoreError(Code ?? "invariant_fault", null, Conflict, Blocked,
            ResumeJob is { } j ? new CandidateCursor(ResumeAt!.Value, j) : null,
            Detail is { Length: > 0 } d && d[0] == (char)91 ? RedisStore.DashIds(d).ToJsonString() : Detail), Decided);

    public StoreReply<T> Applied<T>(T? value) where T : class =>
        new(StoreStatus, StoreEffect.Applied, Replayed, value, Code is null ? null : new StoreError(Code, Detail: Detail), Decided);

    public override string ToString() => $"{Status}/{(HasValue ? "Applied" : "NoEffect")} {Code}";
}

/// <summary>
/// Runs one write (22 §4.1–§4.4): the script call, then pending-intent recovery and the same-command resend while the
/// operation budget lasts. A pending intent that cannot be finished surfaces as <c>store_recovering</c>.
/// </summary>
internal sealed class RxRunner(RxClient client, TimeProvider time, IFaultInjector? faults = null)
{
    const int RecoveryBatch = 100;
    static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(5);
    int _recovering;

    public RxClient Client => client;

    public Guid? StoreId { get; set; }

    /// <summary>Set by the profile check (22 §2.3); admission calls are not sent while it is non-null.</summary>
    public string? ProfileFailure { get; set; }

    /// <summary>Set by the history check (22 §2.4); every call is refused until the process restarts.</summary>
    public string? HistoryFailure { get; set; }

    /// <summary>Script calls that answered Recovering (tests).</summary>
    public long RecoveringReplies;

    public Task<RxReply> WriteAsync(RxOp op, RxScript script, RedisValue[] args, CancellationToken ct) =>
        Telemetry.Telemetry.MeasureStorage(op.Operation, (int)op.Lane, () => WriteCoreAsync(op, script, args, ct), r => Runwick.Worker.WorkerEngine.Snake(r.Status)); // 18 §3.1

    /// <summary>
    /// Test seam (22 §12): the script has answered, so its effect is durable (AOF always) and the reply is about to go back to the caller.
    /// An injected reply loss is the unknown outcome a caller sees when the connection dies after the script ran.
    /// </summary>
    async Task AfterCommitAsync(RxOp op, CancellationToken ct)
    {
        if (faults is null)
        {
            return;
        }

        try
        {
            await faults.OnAsync(new FaultContext(FaultPoint.AfterCommitBeforeReply, op.Operation, op.CommandId, op.Application), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InjectedReplyLossException || ex.InnerException is IOException) // the harness drops a reply with a wrapped connection reset
        {
            throw new StoreOutcomeUnknownException("commit_outcome_unknown", op.CommandId, op.Operation);
        }
    }

    async Task<RxReply> WriteCoreAsync(RxOp op, RxScript script, RedisValue[] args, CancellationToken ct)
    {
        if (HistoryFailure is { } h)
        {
            throw new StoreIncompatibleException(h);
        }

        if (ProfileFailure is not null && op.Lane is RxLane.Admission or RxLane.Producer && op.Gate == 'c')
        {
            throw new StoreNotAppliedException("store_profile_mismatch");
        }

        var storeId = StoreId ?? throw new InvalidOperationException("Describe has not run yet.");
        var meta = RxClient.Meta(op.Application);
        var deadline = op.NotAfter == DateTimeOffset.MaxValue ? time.GetUtcNow() + DefaultBudget : op.NotAfter;
        while (true)
        {
            var a = await client.EvalAsync(op.Lane, script, meta, client.Frame(op, storeId, args), op, ct).ConfigureAwait(false);
            switch ((string)a[0]!)
            {
                case "R":
                    var parsed = RxReply.Parse(a, finishMany: op.Operation == Operations.FinishMany);
                    await AfterCommitAsync(op, ct).ConfigureAwait(false);
                    return parsed;
                case "E":
                    // A Lua error before the intent: nothing was written.
                    return new RxReply { Status = nameof(StoreStatus.InvariantFault), HasValue = false, Code = "script_error", Detail = (string?)a[1] };
                case "RECOVERING":
                    if (!await RecoveredAsync(op.Application, op.Lane, deadline, ct).ConfigureAwait(false))
                    {
                        throw new StoreOutcomeUnknownException("store_recovering", op.CommandId, op.Operation);
                    }

                    continue;
                case "P":
                    // Our own intent is larger than one call: finish it in batches, then resend to read the receipt.
                    var published = await RecoverOwnAsync(op, ct).ConfigureAwait(false);
                    if (published is not null && !op.HasReceipt)
                    {
                        return published;
                    }

                    continue;
                default:
                    throw new StoreOutcomeUnknownException("commit_outcome_unknown", op.CommandId, op.Operation);
            }
        }
    }

    async Task<RxReply?> RecoverOwnAsync(RxOp op, CancellationToken ct)
    {
        var meta = RxClient.Meta(op.Application);
        for (var i = 0; i < 64; i++)
        {
            var a = await RecoveryCallAsync(meta, RxClient.Hex(op.CommandId), op.Lane, ct).ConfigureAwait(false);
            switch ((string)a[0]!)
            {
                case "MORE":
                    continue;
                case "PUBLISHED":
                    return RxReply.Parse(a, 3, finishMany: op.Operation == Operations.FinishMany);
                case "STUCK":
                    StartBackgroundRecovery(op.Application);
                    throw new StoreOutcomeUnknownException("store_recovering", op.CommandId, op.Operation);
                default:
                    return null;
            }
        }

        throw new StoreOutcomeUnknownException("store_recovering", op.CommandId, op.Operation);
    }

    async Task<RedisResult[]> RecoveryCallAsync(RedisKey meta, string expected, RxLane lane, CancellationToken ct) =>
        await client.EvalAsync(lane, RxScript.Write("recovery"), meta, [client.FailAfter, expected, RecoveryBatch], null, ct).ConfigureAwait(false);

    /// <summary>Finishes whatever intent is pending (22 §4.2); false when it cannot be finished now.</summary>
    public async Task<bool> RecoverAsync(string application, string expected, RxLane lane, CancellationToken ct)
    {
        var meta = RxClient.Meta(application);
        for (var i = 0; i < 64; i++)
        {
            RedisResult[] a;
            try
            {
                a = await RecoveryCallAsync(meta, expected, lane, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is StoreNotAppliedException or StoreOutcomeUnknownException)
            {
                return false;
            }

            switch ((string)a[0]!)
            {
                case "MORE":
                    continue;
                case "STUCK":
                    return false;
                default:
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// After a Recovering answer (22 §4.2): true when the pending intent was finished and the budget lasts, so the call is resent.
    /// Another writer's intent that publishes is progress, not a failure, however often it happens; only a recovery that cannot
    /// finish the intent, or the end of the budget, ends the call with <c>store_recovering</c>.
    /// </summary>
    public async Task<bool> RecoveredAsync(string application, RxLane lane, DateTimeOffset deadline, CancellationToken ct)
    {
        Interlocked.Increment(ref RecoveringReplies);
        if (time.GetUtcNow() < deadline && await RecoverAsync(application, "", lane, ct).ConfigureAwait(false))
        {
            return true;
        }

        StartBackgroundRecovery(application);
        return false;
    }

    /// <summary>The deadline of a call without a NotAfter of its own (reads, resolution).</summary>
    public DateTimeOffset Budget() => time.GetUtcNow() + DefaultBudget;

    /// <summary>The background class retries recovery every second (06 F-7 backoff after failures) while anything saw Recovering.</summary>
    void StartBackgroundRecovery(string application)
    {
        if (Interlocked.Exchange(ref _recovering, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var delay = TimeSpan.FromSeconds(1);
            try
            {
                while (!await RecoverAsync(application, "", RxLane.Background, CancellationToken.None).ConfigureAwait(false))
                {
                    await Task.Delay(delay, time).ConfigureAwait(false);
                    delay = TimeSpan.FromMilliseconds(Math.Min(30_000, delay.TotalMilliseconds * 2));
                }
            }
            finally
            {
                Interlocked.Exchange(ref _recovering, 0);
            }
        });
    }

    /// <summary>A read script (22 §4.6): Recovering runs recovery and retries; otherwise the raw reply.</summary>
    public async Task<RedisResult[]> ReadAsync(string application, RxScript script, RxLane lane, RedisValue[] args, CancellationToken ct)
    {
        if (HistoryFailure is { } h)
        {
            throw new StoreIncompatibleException(h);
        }

        var meta = RxClient.Meta(application);
        var deadline = Budget();
        while (true)
        {
            var a = await client.EvalAsync(lane, script, meta, RxClient.ReadFrame(StoreId, args), null, ct).ConfigureAwait(false);
            var kind = (string)a[0]!;
            if (kind == "RECOVERING")
            {
                if (await RecoveredAsync(application, lane, deadline, ct).ConfigureAwait(false))
                {
                    continue;
                }

                throw new StoreNotAppliedException("store_recovering");
            }

            if (kind == "NONE" && (string)a[1]! is "store_identity_mismatch" or "schema_incompatible")
            {
                throw new StoreIncompatibleException((string)a[1]!);
            }

            return a;
        }
    }
}
