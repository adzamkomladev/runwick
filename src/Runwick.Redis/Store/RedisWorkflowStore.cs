using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Runwick.Dispatching;
using Runwick.Protocol;
using Runwick.Worker;
using Runwick.Workflows;
using StackExchange.Redis;

namespace Runwick.Redis.Store;

/// <summary>
/// Workflow storage on Redis (24 §16, layout 4). Redis has no caller transaction, so every transition is decided by this class on
/// what one read script returned (<c>wf_read.lua</c>, at one revision, with the server clock) and written by one commit script
/// (<c>wf_commit.lua</c>) that first checks guards (each run's <c>cas</c> counter, the <c>owner</c> field as the ownership fence, the
/// bindings and child links it read) and then, all or nothing, finishes the current activation job (with its Finish/1 receipt, so the
/// worker sees a staged completion), creates the new jobs through the dispatch core and writes the workflow keys. A commit whose guard
/// fails changes nothing and the transition is read and decided again: a signal and a park of the same run therefore serialize as
/// they do under PostgreSQL's row lock (24 §2.2). The decision logic is <c>PgWorkflowStore</c>'s, step for step.
/// </summary>
internal sealed partial class RedisWorkflowStore(RedisStore store, RxRunner runner, Hosting.RunwickRuntime runtime, DispatchPreparer preparer,
    TimeProvider time) : IWorkflowStore
{
    // ------------------------------------------------------------------ keys (22 §3.1, layout 4): all under the application's prefix

    const string Bindings = "wf:bind", StartCommands = "wf:startcmd", Kids = "wf:kids", AttrIndex = "wf:attrs";

    static string Hex(Guid g) => RxClient.Hex(g);

    static string RunKey(Guid id) => "wf:" + Hex(id);

    static string Sub(Guid id, char part) => "wf:" + Hex(id) + ":" + part;

    /// <summary>A lexical range's two bounds as one <c>wf_read</c> argument: the first bound's UTF-8 length, a newline, then both bounds.</summary>
    static string Lex(string lo, string hi) => Encoding.UTF8.GetByteCount(lo).ToString(CultureInfo.InvariantCulture) + "\n" + lo + hi;

    static string BindField(string name, string business) => Encoding.UTF8.GetByteCount(name).ToString(CultureInfo.InvariantCulture) + ":" + name + business;

    /// <summary>Attribute index member: length-prefixed name and value, then the run, so a (name, value) prefix selects exactly its runs.</summary>
    static string AttrPrefix(string name, string value) =>
        Encoding.UTF8.GetByteCount(name).ToString(CultureInfo.InvariantCulture) + ":" + name + Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture) + ":" + value;

    // Source-generated: a host that turns reflection-based JSON off (trimming, AOT) must still store and read its runs.
    internal static string Enc<T>(T value) => JsonSerializer.Serialize(value, typeof(T), RedisWorkflowJson.Default);

    internal static T Dec<T>(RedisValue value) => (T)JsonSerializer.Deserialize((string)value!, typeof(T), RedisWorkflowJson.Default)!;

    string App => runtime.Registry.Application;

    static bool Terminal(string state) => state is "completed" or "failed" or "cancelled" or "timed_out" or "continued";

    /// <summary>Terminal, or compensating a terminal run (24 §13.6): no signal, cancel or deadline acts on it.</summary>
    static bool Closed(WfRunDoc run) => Terminal(run.State) || (run.Compensating && run.PriorState is { } prior && Terminal(prior));

    // ------------------------------------------------------------------ one transition: read, decide, commit (retry on a changed read)

    /// <summary>
    /// A run's parts. <see cref="Meta"/> is what a claim reads (24 §2.2): records without their values, the pending messages, the attempt
    /// bases. <see cref="Results"/> (hash <c>r</c>: step results, and wait results under <c>w:</c>) and <see cref="Consumed"/> (hash
    /// <c>c</c>: consumed messages and the message-ID index under <c>m:</c>) grow with the run's history and are read only where needed.
    /// </summary>
    [Flags]
    internal enum Parts { None = 0, Steps = 1, Attempts = 2, Waits = 4, Inbox = 8, Attrs = 16, Superseded = 32, Results = 64, Consumed = 128,
        PendingCount = 256, MessageIds = 512, Input = 1024, RunResult = 2048, Meta = Steps | Attempts | Waits | Inbox | Attrs | Superseded | Input }

    /// <summary>What one transition read and will write. Writes to a run's keys mark the run, whose <c>cas</c> then moves by one.</summary>
    internal sealed class Wx(CancellationToken ct)
    {
        public CancellationToken Ct { get; } = ct;

        public DateTimeOffset Now { get; set; }

        public bool HasNow { get; set; }

        public Dictionary<Guid, WfRun> Runs { get; } = [];

        public List<RedisValue> Guards { get; } = [];

        public List<RedisValue> Writes { get; } = [];

        public List<RedisValue> Items { get; } = [];

        public int GuardCount { get; set; }

        public int WriteCount { get; set; }

        public int ItemCount { get; set; }

        /// <summary>Complete the current activation job in this commit (the staged completion of 08 §8).</summary>
        public bool Finish { get; set; }

        /// <summary>
        /// The application is draining: a wake makes the run ready without staging its activation, so the fact (the message, the child's
        /// result, the reason) is kept and the recovery pass stages the activation once admission reopens (24 §11).
        /// </summary>
        public bool DeferWakes { get; set; }

        public bool HasWrites => WriteCount > 0 || ItemCount > 0 || Runs.Values.Any(r => r.Dirty);

        public void Guard(string key, string field, string expected)
        {
            Guards.Add(key);
            Guards.Add(field);
            Guards.Add(expected);
            GuardCount++;
        }

        public void Write(string op, string key, RedisValue a, RedisValue b)
        {
            Writes.Add(op);
            Writes.Add(key);
            Writes.Add(a);
            Writes.Add(b);
            WriteCount++;
        }

        public void HSet(string key, string field, RedisValue value) => Write("H", key, field, value);

        public void HDel(string key, string field) => Write("HD", key, field, RedisValue.EmptyString);

        public void ZAdd(string key, string member) => Write("Z", key, member, RedisValue.EmptyString);

        public void ZRem(string key, string member) => Write("ZR", key, member, RedisValue.EmptyString);

        /// <summary>Adds to a decimal hash field (absent = 0).</summary>
        public void HIncr(string key, string field, long by) => Write("I", key, field, by);

        /// <summary>The commit's admission gate when not the default (creation if it stages jobs, else settlement).</summary>
        public char? Gate { get; set; }

        /// <summary>A management audit row (16 §3) written by the commit with the command's own ID (<c>U.audit</c>).</summary>
        public void Audit(string action, JsonObject row) => Write("A", "wf:audit", action, RedisStore.Json(row));
    }

    /// <summary>The current activation's staged completion (08 §8.1): prepared once, recorded when the commit carrying it applied.</summary>
    sealed class Staging(IServiceProvider scope)
    {
        JobContextHolder? _holder;
        bool _done;

        public StoreCommand<FinishRequest>? Command { get; private set; }

        public StoreCommand<FinishRequest> Prepare()
        {
            if (Command is { } prepared)
            {
                return prepared;
            }

            _holder = scope.GetService(typeof(JobContextHolder)) as JobContextHolder;
            if (_holder is not { Entry: { } entry, Engine: { } engine })
            {
                throw new JobCompletionException(RunwickErrorCodes.NoActiveAttempt, "Transactional completion is available only inside a job attempt.");
            }

            return Command = engine.PrepareStagedCompletion(entry);
        }

        public void Recorded()
        {
            _done = true;
            _holder!.Engine!.RecordStagedCompletion(_holder.Entry!, Command!, static () => false); // the script is the transaction: already ended
        }

        public void Release(bool ownershipLost)
        {
            if (Command is null || _done)
            {
                return;
            }

            _done = true;
            _holder!.Engine!.AbandonStagedCompletion(_holder.Entry!, ownershipLost);
        }

        /// <summary>The prepared finish is no longer part of the transition (it was decided again without one): allow a later one.</summary>
        public void Reset()
        {
            if (Command is not null && !_done)
            {
                _holder!.Engine!.AbandonStagedCompletion(_holder.Entry!, ownershipLost: false);
                Command = null;
            }
        }
    }

    static readonly HashSet<string> JobRefusals = new(StringComparer.Ordinal)
    {
        "stale_lease", "ownership_mismatch", "lease_expired", "job_terminal", "job_not_found", "invalid_state",
    };

    /// <summary>
    /// Runs one transition: <paramref name="body"/> reads through its transition's helpers and records its writes; when it
    /// wrote anything the commit script applies it, and a commit refused because a guarded value moved runs the body again.
    /// </summary>
    async Task<T> Do<T>(string operation, Func<Wx, Task<T>> body, CancellationToken ct, IServiceProvider? attemptScope = null,
        RxLane lane = RxLane.Producer)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var staging = attemptScope is null ? null : new Staging(attemptScope);
        try
        {
            var deferWakes = false;
            for (var attempt = 0; ; attempt++)
            {
                var wx = new Wx(ct) { DeferWakes = deferWakes };
                var value = await body(wx).ConfigureAwait(false);
                if (!wx.Finish)
                {
                    staging?.Reset();
                }

                if (!wx.HasWrites && !wx.Finish)
                {
                    return value;
                }

                var finish = wx.Finish ? staging!.Prepare() : null;
                RxReply r;
                try
                {
                    // A transition that creates jobs (a start, a wake, a timer, a child) is new work: the creation gate, refused while
                    // draining and checking capabilities, as every dispatch (03 §10.2); settling the run's own state is allowed.
                    r = await CommitAsync(wx, new RxOp(App, Guid.CreateVersion7(), operation, DateTimeOffset.MaxValue, null, lane, wx.Gate ?? (wx.ItemCount > 0 ? 'c' : 'd')),
                        null, "{}", finish).ConfigureAwait(false);
                }
                catch (StoreOutcomeUnknownException) when (finish is not null)
                {
                    // Applied or not, recovery decides it: the worker resolves the finish's receipt (08 §8.2) instead of finishing again.
                    staging!.Recorded();
                    throw;
                }

                if (r.HasValue)
                {
                    if (finish is not null)
                    {
                        staging!.Recorded();
                    }

                    return value;
                }

                if (r.Code == "workflow_conflict")
                {
                    await BackoffAsync(attempt, ct).ConfigureAwait(false);
                    continue;
                }

                if (r.Code == "application_draining" && !deferWakes)
                {
                    // Decide again, keeping the wake without its activation (a finish too: the parent's wake); any other new job, a child
                    // or a successor, is still refused.
                    deferWakes = true;
                    continue;
                }

                if (finish is not null && r.Code is { } code && (JobRefusals.Contains(code) || code == RunwickErrorCodes.WorkflowOwnershipLost))
                {
                    if (code == RunwickErrorCodes.WorkflowOwnershipLost)
                    {
                        staging!.Release(ownershipLost: true);
                        throw Refused(r);
                    }

                    staging!.Release(ownershipLost: true);
                    throw new JobOwnershipLostException($"The attempt no longer owns its activation job ({code}).");
                }

                throw Refused(r);
            }
        }
        finally
        {
            staging?.Release(ownershipLost: false);
        }
    }

    static Exception Refused(RxReply r) => r.Code is "intent_too_large" or "intent_too_many_keys" or "intent_too_many_mutations"
        ? new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"The change is larger than one Redis command may write ({r.Code}, 22 §4.3).")
        : new WorkflowException(r.Code ?? "store_error", $"The Redis store refused the workflow change: {r.Status} {r.Code} {r.Detail}");

    static Task BackoffAsync(int attempt, CancellationToken ct) =>
        attempt < 2 ? Task.CompletedTask : Task.Delay(Math.Min(50, 1 << Math.Min(attempt, 5)) + Random.Shared.Next(5), ct);

    /// <summary>The commit script call (<c>wf_commit.lua</c>): the runs this transition changed, its guards, writes, jobs and finish.</summary>
    async Task<RxReply> CommitAsync(Wx wx, RxOp op, string? refusal, string result, StoreCommand<FinishRequest>? finish)
    {
        foreach (var run in wx.Runs.Values.Where(r => r.Dirty))
        {
            Reindex(wx, run); // the run's sorted index members move in the same script as its doc (24 §16.5)
            var key = RunKey(run.Id);
            wx.HSet(key, "doc", Enc(run.Doc));
            wx.HSet(key, "cas", (run.Cas + 1).ToString(CultureInfo.InvariantCulture));
            if (run.Doc.OwnerAttempt is { } owner)
            {
                wx.HSet(key, "owner", Hex(owner));
                wx.HSet(key, "ownerjob", Hex(run.Doc.OwnerJob!.Value)); // the job whose lease fences the owner's reads (wf_read O)
            }
            else if (run.Owner is not null)
            {
                wx.HDel(key, "owner");
                wx.HDel(key, "ownerjob");
            }
        }

        var storeId = runtime.StoreId;
        var args = new List<RedisValue>(16 + wx.Guards.Count + wx.Writes.Count + wx.Items.Count)
        {
            refusal ?? "", result,
            finish is null ? "" : RedisStore.Json(RedisStore.FinishBody(finish.Body)), RedisStore.Draw(),
            finish is null ? "" : Hex(finish.CommandId),
            finish is null ? "" : Convert.ToHexStringLower(store.FinishFingerprint(storeId, finish)),
            finish is null ? 0 : finish.NotAfter.ToUnixTimeMilliseconds(),
            Operations.RetentionClass(Operations.Finish), (long)Operations.RetentionFloor(Operations.Finish).TotalMilliseconds,
            wx.GuardCount,
        };
        args.AddRange(wx.Guards);
        args.Add(wx.WriteCount);
        args.AddRange(wx.Writes);
        args.Add(wx.ItemCount);
        args.AddRange(wx.Items);
        return await runner.WriteAsync(op, RxScript.Write("wf_commit"), [.. args], wx.Ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ reads

    /// <summary>One read script call (<c>wf_read.lua</c>); the first call of a transition fixes its decision time (the server clock).</summary>
    async Task<RedisResult[]> ReadAsync(Wx wx, List<(string Kind, string Key, string A, string B)> commands)
    {
        var args = new List<RedisValue>(1 + commands.Count * 4) { commands.Count };
        foreach (var (kind, key, a, b) in commands)
        {
            args.Add(kind);
            args.Add(key);
            args.Add(a);
            args.Add(b);
        }

        var reply = await runner.ReadAsync(App, RxScript.Read("wf_read"), RxLane.Producer, [.. args], wx.Ct).ConfigureAwait(false);
        switch ((string)reply[0]!)
        {
            case "OK":
                if (!wx.HasNow)
                {
                    // Microseconds of the server clock (TIME), so records written by successive transitions keep their order.
                    var micros = long.Parse((string)reply[1]!, CultureInfo.InvariantCulture);
                    wx.Now = DateTimeOffset.UnixEpoch.AddTicks(micros * 10);
                    wx.HasNow = true;
                }

                store.Seen(App, (string)reply[2]!); // the history check after a failover counts workflow reads too (22 §2.4)
                return reply[3..];
            case "CLOSED":
                throw new StoreNotAppliedException("application_maintenance");
            default:
                throw new StoreNotAppliedException((string?)reply[1] ?? "store_unavailable");
        }
    }

    static Dictionary<string, RedisValue> Hash(RedisResult r)
    {
        var a = (RedisResult[])r!;
        var map = new Dictionary<string, RedisValue>(a.Length / 2, StringComparer.Ordinal);
        for (var i = 0; i < a.Length; i += 2)
        {
            map[(string)a[i]!] = (RedisValue)a[i + 1];
        }

        return map;
    }

    /// <summary>
    /// Reads a run (and the parts asked for) once per transition and guards its <c>cas</c>: a commit after any other change to the run
    /// is refused. <paramref name="fields"/> are extra single fields read in the same script, returned in <see cref="WfRun.Fields"/>.
    /// </summary>
    Task<WfRun?> ReadRunAsync(Wx wx, Guid id, Parts parts, params (string Key, string Field)[] fields) =>
        ReadPartsAsync(wx, id, parts, null, fields);

    // Transitions that only close open waits need all of them for timer
    // reindexing, but no retirement witness or other closed history.
    Task<WfRun?> ReadOpenAsync(Wx wx, Guid id, Parts parts = Parts.None) =>
        ReadPartsAsync(wx, id, parts | Parts.Waits, string.Empty, []);

    async Task<WfRun?> ReadPartsAsync(Wx wx, Guid id, Parts parts, string? signalAddress, (string Key, string Field)[] fields)
    {
        if (wx.Runs.TryGetValue(id, out var known))
        {
            return known;
        }

        // Checkpoints and signals need the ownership and CAS fields, not another
        // copy of the input. Claims, forks and expiry explicitly request it.
        var fieldName = parts.HasFlag(Parts.Input) ? "input" : parts.HasFlag(Parts.RunResult) ? "result" : "";
        var commands = new List<(string, string, string, string)> { ("B", RunKey(id), fieldName, "") };
        var order = new List<char>();
        foreach (var (flag, part) in new[]
        {
            (Parts.Steps, 's'), (Parts.Attempts, 't'), (Parts.Waits, 'w'), (Parts.Inbox, 'i'), (Parts.Attrs, 'a'), (Parts.Superseded, 'b'),
            (Parts.Results, 'r'), (Parts.Consumed, 'c'),
        })
        {
            if (parts.HasFlag(flag))
            {
                // Claims need only the attempt number encoded in each field,
                // not the attempt's timing, error and resource usage document.
                commands.Add(part == 'w' && signalAddress is not null
                    ? ("V", Sub(id, part), signalAddress, "")
                    : (part == 't' ? "K" : "H", Sub(id, part), "", ""));
                order.Add(part);
            }
        }

        foreach (var (key, field) in fields)
        {
            commands.Add(("G", key, field, ""));
        }

        if (parts.HasFlag(Parts.MessageIds))
        {
            commands.Add(("K", Sub(id, 'c'), "", ""));
        }

        if (parts.HasFlag(Parts.PendingCount))
        {
            commands.Add(("D", Sub(id, 'i'), "", ""));
        }

        var a = await ReadAsync(wx, commands).ConfigureAwait(false);
        var head = Hash(a[0]);
        if (!head.TryGetValue("doc", out var doc))
        {
            wx.Guard(RunKey(id), "cas", "");
            return null;
        }

        var run = new WfRun(id, Dec<WfRunDoc>(doc), long.Parse((string)head["cas"]!, CultureInfo.InvariantCulture),
            head.TryGetValue("input", out var input) ? (byte[])input! : null, head.TryGetValue("owner", out var owner) ? (string?)owner : null);
        if (parts.HasFlag(Parts.RunResult))
        {
            run.Result = run.Doc.ReadResult(head.GetValueOrDefault("result"));
        }
        if (parts.HasFlag(Parts.MessageIds))
        {
            foreach (var field in (RedisResult[])a[order.Count + 1 + fields.Length]!)
            {
                var key = (string)field!;
                if (key.StartsWith("m:", StringComparison.Ordinal))
                {
                    run.MessageIds.Add(key[2..]);
                }
            }
        }

        if (parts.HasFlag(Parts.PendingCount))
        {
            run.PendingCount = (long)a[^1];
        }

        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] == 't')
            {
                foreach (var field in (RedisResult[])a[i + 1]!)
                {
                    var key = (string)field!;
                    var bar = key.LastIndexOf('|');
                    var step = key[..bar];
                    var n = int.Parse(key.AsSpan(bar + 1), CultureInfo.InvariantCulture);
                    run.AttemptMax[step] = Math.Max(run.AttemptMax.GetValueOrDefault(step), n);
                }

                continue;
            }

            var map = Hash(a[i + 1]);
            switch (order[i])
            {
                case 's':
                    foreach (var (k, v) in map)
                    {
                        run.Steps[k] = Dec<WfStep>(v);
                    }

                    break;
                case 'w':
                    foreach (var (k, v) in map)
                    {
                        run.Waits[k] = Dec<WfWait>(v);
                    }

                    break;
                case 'i' or 'c':
                    foreach (var (k, v) in map)
                    {
                        if (!k.StartsWith("m:", StringComparison.Ordinal))
                        {
                            var m = Dec<WfMessage>(v);
                            run.Inbox[m.Seq] = m;
                        }
                    }

                    break;
                case 'a':
                    foreach (var (k, v) in map)
                    {
                        run.Attributes[k] = (string)v!;
                    }

                    break;
                case 'b':
                    foreach (var (k, v) in map)
                    {
                        run.Bases[k] = int.Parse((string)v!, CultureInfo.InvariantCulture);
                    }

                    break;
                case 'r':
                    foreach (var (k, v) in map)
                    {
                        if (k.StartsWith("w:", StringComparison.Ordinal))
                        {
                            if (run.Waits.TryGetValue(k[2..], out var w))
                            {
                                w.Result = v;
                            }
                        }
                        else if (run.Steps.TryGetValue(k, out var st))
                        {
                            run.Steps[k] = st with { Result = v };
                        }
                    }

                    break;
            }
        }

        for (var i = 0; i < fields.Length; i++)
        {
            run.Fields[fields[i].Key + "\n" + fields[i].Field] = (RedisValue)a[order.Count + 1 + i];
        }

        run.Indexed = IndexMembers(run);
        wx.Runs[id] = run;
        wx.Guard(RunKey(id), "cas", run.Cas.ToString(CultureInfo.InvariantCulture));
        return run;
    }

    /// <summary>One field of a shared key (a binding, a child link), guarded: the commit is refused if it changed meanwhile.</summary>
    async Task<string?> FieldAsync(Wx wx, string key, string field)
    {
        var a = await ReadAsync(wx, [("G", key, field, "")]).ConfigureAwait(false);
        var value = a[0].IsNull ? null : (string?)a[0];
        wx.Guard(key, field, value ?? "");
        return value;
    }

    /// <summary>Job hash fields (not guarded: the recovery pass rechecks them in the transition that acts, as PostgreSQL does).</summary>
    async Task<string?[]> JobFieldsAsync(Wx wx, IReadOnlyList<(Guid Job, string Field)> fields)
    {
        if (fields.Count == 0)
        {
            return [];
        }

        var a = await ReadAsync(wx, [.. fields.Select(f => ("G", "job:" + Hex(f.Job), f.Field, ""))]).ConfigureAwait(false);
        return [.. a.Select(r => r.IsNull ? null : (string?)r)];
    }

    static void Touch(WfRun run) => run.Dirty = true;

    // ------------------------------------------------------------------ shared transition steps (as PgWorkflowStore)

    /// <summary>Stages a job through the dispatch core of the commit; returns its ID.</summary>
    Guid Stage(Wx wx, IQueueJob job, DispatchOptions? options)
    {
        var prepared = preparer.Prepare(runtime.StoreId, job, options);
        RedisStore.AddItemArgs(wx.Items, new DispatchItem(prepared.Intent, prepared.Scopes, prepared.Digests) { Rates = preparer.RatesFor(prepared.Intent) });
        wx.ItemCount++;
        return prepared.Intent.ProposedJobId;
    }

    /// <summary>Stages an activation whose payload version is the workflow version's capability number (24 §10).</summary>
    Guid StageActivation(Wx wx, Guid runId, long seq, WfRunDoc run, string? waitId, DateTimeOffset? notBefore, bool deadline = false) =>
        Stage(wx, new WorkflowActivation(runId, seq, waitId, deadline) { Capability = WorkflowValues.Capability(run.Name, run.Version) },
            new DispatchOptions { Queue = run.Queue, NotBefore = notBefore });

    /// <summary>
    /// Makes the run ready with a new activation (a wake, an abandonment or a repair; <paramref name="bump"/> fences older jobs). A paused
    /// run is made ready without an activation, which resume stages (24 §13.1), unless <paramref name="force"/>.
    /// </summary>
    void Ready(Wx wx, WfRun run, bool bump, bool force = false)
    {
        var d = run.Doc;
        var seq = bump ? d.Seq + 1 : d.Seq;
        d.ActivationJob = (d.PausedAt is not null && d.AbandonReason is null && !force) || wx.DeferWakes ? null : StageActivation(wx, run.Id, seq, d, null, null);
        d.State = "ready";
        d.Seq = seq;
        d.OwnerAttempt = null;
        d.OwnerJob = null;
        d.Revision++;
        d.UpdatedAt = wx.Now;
        Touch(run);
    }

    /// <summary>Inserts a run with its first activation and, when it has a deadline, the deadline activation (24 §8).</summary>
    WfRun InsertRun(Wx wx, NewRun run, Guid? parentRun, string? parentWait, Guid? predecessor, int depth, Guid? source = null, string? sourceKind = null,
        string? sourceStep = null)
    {
        var doc = new WfRunDoc
        {
            Application = run.Application, Name = run.Name, Version = run.Version, Queue = run.Queue, BusinessId = run.BusinessId, State = "ready",
            Revision = 1, Seq = 1, CreatedAt = wx.Now, UpdatedAt = wx.Now, DeadlineAt = run.Timeout is { } t ? wx.Now + t : null, ParentRun = parentRun,
            ParentWait = parentWait, PredecessorRun = predecessor, ChainDepth = depth, Generation = 1, SourceRun = source, SourceKind = sourceKind,
            SourceStep = sourceStep, TraceParent = run.TraceParent,
        };
        doc.ActivationJob = StageActivation(wx, run.RunId, 1, doc, null, null);
        var created = new WfRun(run.RunId, doc, 0, run.Input, null) { Dirty = true };
        wx.Runs[run.RunId] = created;
        wx.Guard(RunKey(run.RunId), "cas", "");
        wx.HSet(RunKey(run.RunId), "input", run.Input);
        wx.HSet(RunKey(run.RunId), "queue", run.Queue); // immutable and small: what a queue-scoped audit read checks without the doc (24 §17.2)
        SaveAttributes(wx, created, run.Attributes ?? new Dictionary<string, string>());
        if (doc.DeadlineAt is { } deadline)
        {
            StageActivation(wx, run.RunId, 0, doc, null, deadline, deadline: true);
        }

        return created;
    }

    void SaveAttributes(Wx wx, WfRun run, IReadOnlyDictionary<string, string> attributes)
    {
        foreach (var (name, value) in attributes)
        {
            if (run.Attributes.TryGetValue(name, out var old))
            {
                if (old == value)
                {
                    continue;
                }

                wx.ZRem(AttrIndex, AttrPrefix(name, old) + Hex(run.Id));
            }

            run.Attributes[name] = value;
            wx.HSet(Sub(run.Id, 'a'), name, value);
            wx.ZAdd(AttrIndex, AttrPrefix(name, value) + Hex(run.Id));
            Touch(run);
        }
    }

    void PutStep(Wx wx, WfRun run, WfStep step)
    {
        // A result lives in r (a patch marker's stays inline: replay reads it with the records); the record keeps only that it has one.
        if (step.Kind != "patch" && step.Result is { } result)
        {
            wx.HSet(Sub(run.Id, 'r'), step.StepId, result);
            step = step with { HasResult = true };
        }

        run.Steps[step.StepId] = step;
        wx.HSet(Sub(run.Id, 's'), step.StepId, Enc(step.Kind == "patch" ? step : step with { Result = null }));
        Touch(run);
    }

    void PutWait(Wx wx, WfRun run, WfWait wait)
    {
        // The earliest open due time while the run waits: the overdue index (24 §19.2); cleared when the run stops waiting.
        if (wait.State == "open" && wait.DueAt is { } due && (run.Doc.NextDueAt is not { } next || due < next))
        {
            run.Doc.NextDueAt = due;
        }

        if (wait.Result is { } result)
        {
            wx.HSet(Sub(run.Id, 'r'), "w:" + wait.WaitId, result);
            wait = wait with { HasResult = true };
        }

        run.Waits[wait.WaitId] = wait;
        wx.HSet(Sub(run.Id, 'w'), wait.WaitId, Enc(wait with { Result = null }));
        Touch(run);
    }

    /// <summary>A pending message lives in i, which a claim reads; once consumed it moves to c, which only history reads.</summary>
    void PutMessage(Wx wx, WfRun run, WfMessage message)
    {
        run.Doc.InboxSeq = Math.Max(run.Doc.InboxSeq, message.Seq);
        run.Inbox[message.Seq] = message;
        var seq = message.Seq.ToString(CultureInfo.InvariantCulture);
        if (message.ConsumedBy is null)
        {
            wx.HSet(Sub(run.Id, 'i'), seq, Enc(message));
        }
        else
        {
            wx.HSet(Sub(run.Id, 'c'), seq, Enc(message));
            wx.HDel(Sub(run.Id, 'i'), seq);
        }

        Touch(run);
    }

    /// <summary>A wait resolved outside an activation: the next fresh claim reports it once as one that woke the run (24 §19.4).</summary>
    static void Woke(WfRun run, string waitId)
    {
        (run.Doc.Woke ??= []).Add(waitId);
        Touch(run);
    }

    /// <summary>The ownership fence (24 §2.3): this attempt owns the running run; the commit checks the <c>owner</c> field again.</summary>
    static WfRun Fence(Wx wx, WfRun? run, Guid runId, Guid attemptId)
    {
        if (run is null || run.Doc.State != "running" || run.Doc.OwnerAttempt != attemptId)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attemptId} no longer owns workflow run {runId}.");
        }

        wx.Guard(RunKey(runId), "owner", Hex(attemptId));
        wx.Guard("job:" + Hex(run.Doc.OwnerJob!.Value), "@live", Hex(attemptId)); // and its job's lease (24 §2.3)
        run.Doc.Revision++;
        run.Doc.UpdatedAt = wx.Now;
        Touch(run);
        return run;
    }

    static bool Due(Wx wx, WfRunDoc run) => run.DeadlineAt is { } d && d <= wx.Now && !Closed(run); // never on a closed run (24 §8, §13.5)

    // ------------------------------------------------------------------ start and claim

    public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct) => Do("WorkflowStart", wx => Start(wx, run), ct);

    async Task<WorkflowStart> Start(Wx wx, NewRun run)
    {
        if (run.CommandId is { } command)
        {
            if (await FieldAsync(wx, StartCommands, Hex(command)).ConfigureAwait(false) is { } stored)
            {
                var receipt = Dec<WfStartCommand>(stored);
                StartCommand.Check(run, receipt.Name, receipt.BusinessId, receipt.Digest);
            }
            else
            {
                wx.HSet(StartCommands, Hex(command), Enc(new WfStartCommand(run.Name, run.BusinessId, run.InputDigest, wx.Now)));
            }
        }

        if (await FieldAsync(wx, Bindings, BindField(run.Name, run.BusinessId)).ConfigureAwait(false) is { } bound)
        {
            var binding = Dec<WfBinding>(bound);
            return binding.Digest.AsSpan().SequenceEqual(run.InputDigest)
                ? new WorkflowStart(new WorkflowRunId(binding.RunId), false)
                : throw new WorkflowException(RunwickErrorCodes.WorkflowStartConflict,
                    $"Business ID '{run.BusinessId}' of workflow {run.Name} is bound to run {binding.RunId} with a different input.");
        }

        Bind(wx, run);
        InsertRun(wx, run, null, null, null, 0);
        return new WorkflowStart(new WorkflowRunId(run.RunId), true);
    }

    static void Bind(Wx wx, NewRun run) =>
        wx.HSet(Bindings, BindField(run.Name, run.BusinessId), Enc(new WfBinding(run.RunId, run.InputDigest, wx.Now)));

    public async Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
        Func<string, int, bool> supported, CancellationToken ct)
    {
        try
        {
            return await Claim(runId, activationSeq, waitId, jobId, attemptId, supported, ct).ConfigureAwait(false);
        }
        catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowOwnershipLost)
        {
            return null; // the job's lease moved on between the read and the commit: this attempt claims nothing
        }
    }

    Task<RunSnapshot?> Claim(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
        Func<string, int, bool> supported, CancellationToken ct) => Do<RunSnapshot?>("WorkflowClaim", async wx =>
    {
        // Read the job in the same script as the run and its decision clock.
        // The commit still checks @live against the then-current lease.
        var jobKey = "job:" + Hex(jobId);
        var run = await ReadRunAsync(wx, runId, Parts.Meta, (jobKey, "state"), (jobKey, "attempt"), (jobKey, "lease")).ConfigureAwait(false);
        if (run is null || run.Doc.Seq != activationSeq)
        {
            return null;
        }

        var d = run.Doc;
        var retake = d.State == "running" && d.OwnerJob == jobId;
        if (!retake && waitId is null && d.State != "ready")
        {
            return null;
        }

        // Only the job's current, leased attempt claims: an attempt that stalled past its lease never takes the run back (24 §2.3).
        // Decided on the job's fields and checked again by the commit (the @live guard).
        if (run.Fields[jobKey + "\nstate"] != "running" || run.Fields[jobKey + "\nattempt"] != Hex(attemptId)
            || !long.TryParse((string?)run.Fields[jobKey + "\nlease"], CultureInfo.InvariantCulture, out var lease)
            || lease <= wx.Now.ToUnixTimeMilliseconds())
        {
            return null;
        }

        wx.Guard(jobKey, "@live", Hex(attemptId));

        var eligible = d.UpdatedAt; // a wake's store time; a timer's due time below (24 §19.4)
        if (!retake && waitId is not null)
        {
            if (d.State != "waiting" || !run.Waits.TryGetValue(waitId, out var fired) || fired.State != "open")
            {
                return null;
            }

            eligible = fired.DueAt ?? wx.Now;

            fired.State = fired.Kind is "sleep" or "retry" ? "resolved" : "timed_out";
            fired.ResolvedAt = wx.Now;
            PutWait(wx, run, fired);

            // A group that timed out retires its open members: later deliveries to them are refused (24 §7.2).
            foreach (var member in run.Waits.Values.Where(w => w.GroupId == waitId && w.State == "open").ToList())
            {
                member.State = "retired";
                member.ResolvedAt = wx.Now;
                PutWait(wx, run, member);
            }
        }

        // A due whole-run deadline is latched here, before the snapshot: the activation runs the cleanup, never new effects (24 §8).
        if (d.AbandonReason is null && Due(wx, d))
        {
            d.AbandonReason = "timed_out";
            if (!d.Compensating)
            {
                RetireWaits(wx, run); // a compensation's own waits stay open: it finishes first (EndCompensation retires the rest)
            }

            Touch(run);
        }

        if (!supported(d.Name, d.Version))
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowVersionUnsupported, $"This worker has no handler for workflow {d.Name} version {d.Version}.");
        }

        if (d.PausedAt is not null && d.AbandonReason is null && !retake)
        {
            // Paused (24 §13.1): the wake or due timer is held as a ready run without an activation; resume stages one. A timer that fired
            // is kept as a wait that woke the run, so the claim after resume reports it (24 §19.4).
            if (waitId is not null)
            {
                Woke(run, waitId);
            }

            d.State = "ready";
            d.ActivationJob = null;
            d.OwnerAttempt = null;
            d.OwnerJob = null;
            d.Revision++;
            d.UpdatedAt = wx.Now;
            Touch(run);
            return null;
        }

        d.State = "running";
        d.OwnerAttempt = attemptId;
        d.OwnerJob = jobId;
        d.Revision++;
        d.UpdatedAt = wx.Now;
        Touch(run);
        var snapshot = Snapshot(run) with { LoadedAt = wx.Now };
        if (retake)
        {
            return snapshot;
        }

        var reason = waitId is not null ? "timer" : activationSeq == 1 ? "start" : "wake";
        wx.HSet(Sub(runId, 'v'), activationSeq.ToString(CultureInfo.InvariantCulture),
            Enc(new WorkflowActivationRow(activationSeq, eligible, wx.Now, reason, waitId)));
        string[] woke = [.. (d.Woke ?? []).Concat(waitId is null ? [] : [waitId]).Distinct(StringComparer.Ordinal)];
        d.Woke = null; // reported by this claim only (24 §19.4)
        return snapshot with { Activation = new ActivationTiming(activationSeq, eligible, wx.Now, reason) { Woke = woke } };
    }, ct, lane: RxLane.Settlement);

    /// <summary>
    /// Retires every open wait when a run is abandoned (24 §8): its normal waits never answer again, so a later message reaches only
    /// the cleanup's own waits, and their timers end as no-ops.
    /// </summary>
    void RetireWaits(Wx wx, WfRun run)
    {
        foreach (var w in run.Waits.Values.Where(w => w.State == "open").ToList())
        {
            w.State = "retired";
            w.ResolvedAt = wx.Now;
            PutWait(wx, run, w);
        }
    }

    public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct) => Do("WorkflowLoad", async wx =>
        Snapshot(Fence(wx, await ReadRunAsync(wx, runId, Parts.Meta).ConfigureAwait(false), runId, attemptId)) with { LoadedAt = wx.Now }, ct,
        lane: RxLane.Settlement);

    /// <summary>
    /// Values replay asks for (24 §2.2), in one read with the ownership fence: the owner field still names this attempt and its job still
    /// runs it under an unexpired lease (24 §2.3).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, byte[]>> ReadValuesAsync(Guid runId, Guid attemptId, string source, IReadOnlyCollection<string> ids,
        CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var list = ids.ToList();
        var (key, prefix) = source switch
        {
            "step" => (Sub(runId, 'r'), ""),
            "wait" => (Sub(runId, 'r'), "w:"),
            "message" => (Sub(runId, 'w'), ""),
            _ => throw new ArgumentOutOfRangeException(nameof(source)),
        };
        var a = await ReadAsync(wx, [("O", RunKey(runId), Hex(attemptId), ""), .. list.Select(id => ("G", key, prefix + id, ""))]).ConfigureAwait(false);
        if ((long)a[0] != 1)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attemptId} no longer owns workflow run {runId}.");
        }

        var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (source != "message")
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!a[i + 1].IsNull)
                {
                    found[list[i]] = (byte[])a[i + 1]!;
                }
            }

            return found;
        }

        // A consumed message: the wait names its message ID, the index its sequence number, c the message (both are immutable once consumed).
        var waits = list.Select((id, i) => (Id: id, Wait: a[i + 1].IsNull ? null : Dec<WfWait>((RedisValue)a[i + 1]))).Where(x => x.Wait?.MessageId is not null).ToList();
        var seqs = await ReadAsync(wx, [.. waits.Select(x => ("G", Sub(runId, 'c'), "m:" + x.Wait!.MessageId, ""))]).ConfigureAwait(false);
        var docs = await ReadAsync(wx, [("O", RunKey(runId), Hex(attemptId), ""), .. seqs.Select(q => ("G", Sub(runId, 'c'), q.IsNull ? "-" : (string)q!, ""))])
            .ConfigureAwait(false);
        if ((long)docs[0] != 1)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attemptId} no longer owns workflow run {runId}.");
        }

        for (var i = 0; i < waits.Count; i++)
        {
            if (!docs[i + 1].IsNull && Dec<WfMessage>((RedisValue)docs[i + 1]) is { } m && m.ConsumedBy == waits[i].Id)
            {
                found[waits[i].Id] = m.Payload;
            }
        }

        return found;
    }

    static RunSnapshot Snapshot(WfRun run)
    {
        var d = run.Doc;
        var steps = run.Steps.Values.Select(s => s.ToSaved()).ToList();
        return new RunSnapshot(run.Id, d.Name, d.Version, run.Input, steps, new Dictionary<string, int>(run.AttemptMax, StringComparer.Ordinal),
            [.. run.Waits.Values.Select(w => w.ToRecord())],
            [.. run.Inbox.Values.Where(m => m.ConsumedBy is null)
                .Select(m => new InboxMessage(m.Seq, m.EventName, m.MessageId, m.Payload, m.ConsumedBy, m.CorrelationId, m.AcceptedAt))])
        {
            StopBefore = d.StopBefore, AbandonReason = d.AbandonReason,
            DeadlineAt = d.DeadlineAt,
            ChainDepth = d.ChainDepth,
            Generation = d.Generation,
            Application = d.Application,
            AttemptBase = new Dictionary<string, int>(run.Bases, StringComparer.Ordinal),
            Attributes = new Dictionary<string, string>(run.Attributes, StringComparer.Ordinal),
            Compensation = d.Compensating ? d.CompensationSteps?.Select(id => steps.Single(s => s.StepId == id && s.Kind == "step")).ToList() : null,
            CreatedAt = d.CreatedAt,
            Queue = d.Queue,
            TraceParent = d.TraceParent,
        };
    }

    // ------------------------------------------------------------------ steps, waits, park

    public Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
        IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null, long attributeSeq = 0, StepStop? stop = null) => Do("WorkflowSaveStep", async wx =>
    {
        // A retry only needs to know whether its own wait already exists.
        // A resolved or retired retry must not be reopened on resubmission.
        var saved = (Sub(runId, 's'), stepId);
        var run = Fence(wx, await ReadRunAsync(wx, runId, Parts.Attrs,
            retry is null ? [saved] : [saved, (Sub(runId, 'w'), retry.WaitId)]).ConfigureAwait(false), runId, attemptId);
        stop?.Observe(run.Doc.Revision, run.Doc.StopBefore);
        var had = run.Fields[Sub(runId, 's') + "\n" + stepId];
        if (step is not null && (had.IsNull || Dec<WfStep>(had).State == "pending")) // a pending effect is replaced by its final save (24 §2.5)
        {
            PutStep(wx, run, WfStep.From(step, run.Doc.Generation, attempts.Count > 0 ? attempts[0].StartedAt : wx.Now, wx.Now));
        }

        foreach (var a in attempts)
        {
            wx.HSet(Sub(runId, 't'), stepId + "|" + a.Attempt.ToString(CultureInfo.InvariantCulture), Enc(a)); // immutable rows: rewriting one is harmless
        }

        if (retry is not null && run.Fields[Sub(runId, 'w') + "\n" + retry.WaitId].IsNull)
        {
            var wait = WfWait.From(retry, wx.Now);
            PutWait(wx, run, WorkflowContext.RetireHandlerRetry(retry, run.Doc.AbandonReason)
                ? wait with { State = "retired", ResolvedAt = wx.Now } : wait);
        }

        // The attributes go only when no newer snapshot of this attempt is stored (24 §15.2); the commit's cas guard on the run doc
        // makes this decision atomic with the write (a doc changed since the read is workflow_conflict, decided again).
        if (run.Doc.AttrAttempt != attemptId || run.Doc.AttrSeq <= attributeSeq)
        {
            (run.Doc.AttrAttempt, run.Doc.AttrSeq) = (attemptId, attributeSeq);
            SaveAttributes(wx, run, attributes);
        }

        return true;
    }, ct, lane: RxLane.Settlement);

    public Task RetirePendingAsync(Guid runId, Guid attemptId, string stepId, CancellationToken ct) => Do("WorkflowSaveStep", async wx =>
    {
        var run = Fence(wx, await ReadRunAsync(wx, runId, Parts.None, (Sub(runId, 's'), stepId)).ConfigureAwait(false), runId, attemptId);
        var had = run.Fields[Sub(runId, 's') + "\n" + stepId];
        if (!had.IsNull && Dec<WfStep>(had).State == "pending")
        {
            run.Steps.Remove(stepId);
            wx.HDel(Sub(runId, 's'), stepId);
        }

        return true;
    }, ct, lane: RxLane.Settlement);

    /// <summary>Writes a closed wait (inserting it, or closing it while open) and consumes its inbox message.</summary>
    void ResolveWait(Wx wx, WfRun run, WaitRecord wait)
    {
        if (run.Waits.TryGetValue(wait.WaitId, out var existing))
        {
            if (existing.State == "open")
            {
                existing.State = wait.State;
                existing.MessageId = wait.MessageId;
                existing.ResolvedAt = wx.Now;
                PutWait(wx, run, existing);
            }
        }
        else
        {
            PutWait(wx, run, WfWait.From(wait, wx.Now) with { ResolvedAt = wx.Now });
        }

        if (wait.Seq is { } seq && run.Inbox.TryGetValue(seq, out var message) && message.ConsumedBy is null)
        {
            message.ConsumedBy = wait.WaitId;
            PutMessage(wx, run, message);
        }
    }

    public Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct) => Do("WorkflowResolveWait", async wx =>
    {
        var run = Fence(wx, await ReadRunAsync(wx, runId, Parts.Waits | Parts.Inbox).ConfigureAwait(false), runId, attemptId);
        foreach (var wait in waits)
        {
            ResolveWait(wx, run, wait);
        }

        return true;
    }, ct, lane: RxLane.Settlement);

    public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false, string? stopBefore = null) => Do("WorkflowPark", async wx =>
    {
        var run = Fence(wx, await ReadRunAsync(wx, runId, Parts.Waits | Parts.Inbox | Parts.Attrs).ConfigureAwait(false), runId, attemptId);
        if (!cleanup && (run.Doc.AbandonReason is not null || LatchIfDue(wx, run)))
        {
            return false; // abandoned (or due) while running: the activation reloads and runs the cleanup instead of parking (24 §8)
        }

        SaveAttributes(wx, run, attributes);

        if (stopBefore is not null && run.Doc.StopBefore != stopBefore)
        {
            return false;
        }

        // Answered while the run was running (24 §2.2): a wait closed by a finished child, or a message for an open address.
        // Nothing is parked; the activation calls the handler again, where the wait replays.
        var open = waits.Where(w => w.State == "open").ToList();
        if (open.Any(w => run.Waits.TryGetValue(w.WaitId, out var stored) && stored.State != "open"))
        {
            return false;
        }

        var consuming = waits.Where(w => w.Seq is not null).Select(w => w.Seq!.Value).ToHashSet();
        foreach (var wait in open.Where(w => w.Kind is "event" or "read" or "member"))
        {
            if (run.Inbox.Values.Any(m => m.EventName == wait.EventName && m.CorrelationId == wait.CorrelationId && m.ConsumedBy is null
                && !consuming.Contains(m.Seq) && (wait.DueAt is null || m.AcceptedAt < wait.DueAt)))
            {
                return false;
            }
        }

        foreach (var wait in waits)
        {
            if (wait.State != "open")
            {
                ResolveWait(wx, run, wait); // an all-group member matched before the park
                continue;
            }

            if (run.Waits.ContainsKey(wait.WaitId))
            {
                continue;
            }

            var stored = WfWait.From(wait, wx.Now) with { State = "open", MessageId = null, Result = null, ErrorCode = null, ErrorMessage = null };
            if (wait.Child is NewRun childRun)
            {
                // The child is created with its link in this commit (24 §9): exactly one child per wait.
                if (await FieldAsync(wx, Bindings, BindField(childRun.Name, childRun.BusinessId)).ConfigureAwait(false) is not null)
                {
                    throw new WorkflowException(RunwickErrorCodes.WorkflowStartConflict, $"Business ID '{childRun.BusinessId}' of workflow {childRun.Name} is already bound.");
                }

                Bind(wx, childRun);
                InsertRun(wx, childRun, runId, wait.WaitId, null, 0);
                stored = stored with { ChildId = childRun.RunId };
            }
            else if (wait.Child is IQueueJob job)
            {
                var child = Stage(wx, job, null);
                wx.Guard(Kids, Hex(child), "");
                wx.HSet(Kids, Hex(child), Hex(runId) + "|" + wait.WaitId);
                stored = stored with { ChildId = child };
            }

            PutWait(wx, run, stored);
        }

        var d = run.Doc;
        d.State = stopBefore is null ? "waiting" : "ready";
        if (stopBefore is not null)
        {
            d.PausedAt = wx.Now;
            d.ActivationJob = null;
        }

        d.Seq++;
        d.OwnerAttempt = null;
        d.OwnerJob = null;
        foreach (var wait in open.Where(w => w.DueAt is not null && w.Kind != "member"))
        {
            // The timer's job is recorded on the wait, so recovery can tell a lost timer (24 §11).
            var timer = StageActivation(wx, runId, d.Seq, d, wait.WaitId, wait.DueAt);
            if (run.Waits.TryGetValue(wait.WaitId, out var stored))
            {
                PutWait(wx, run, stored with { TimerJob = timer });
            }
        }

        // The overdue index from every open wait, stored before or now (a replayed wait keeps its due time, 24 §19.2).
        d.NextDueAt = run.Waits.Values.Where(w => w.State == "open" && w.DueAt is not null).Min(w => w.DueAt);
        wx.Finish = true;
        return true;
    }, ct, attemptScope, RxLane.Settlement);

    // ------------------------------------------------------------------ finish, continue

    /// <summary>Answers a parent's child wait and wakes the parent when it is parked (24 §9).</summary>
    async Task AnswerParentAsync(Wx wx, Guid parentRun, string waitId, byte[]? result, string? code, string? message)
    {
        if (await ReadOpenAsync(wx, parentRun).ConfigureAwait(false) is not { } parent)
        {
            return;
        }

        if (!parent.Waits.TryGetValue(waitId, out var wait) || wait.State != "open")
        {
            return;
        }

        wait.State = "resolved";
        wait.Result = result;
        wait.ErrorCode = code;
        wait.ErrorMessage = message;
        wait.ResolvedAt = wx.Now;
        PutWait(wx, parent, wait);
        Woke(parent, waitId);
        if (parent.Doc.State == "waiting")
        {
            Ready(wx, parent, bump: false);
        }
    }

    public Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
        IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct,
        string? cleanupState = null, string? cleanupError = null) => Do("WorkflowFinish", async wx =>
    {
        var run = Fence(wx, await ReadOpenAsync(wx, runId, Parts.Attrs).ConfigureAwait(false), runId, attemptId);
        if (LatchIfDue(wx, run))
        {
            return false; // a due deadline wins over a result that arrives after it (24 §8)
        }

        var d = run.Doc;
        if (d.AbandonReason is not null && state != d.AbandonReason)
        {
            return false; // cancelled or timed out meanwhile: a late result cannot replace the reason (24 §8); the caller runs the cleanup
        }

        d.State = state;
        SetRunResult(wx, run, result);
        d.ErrorCode = errorCode;
        d.ErrorMessage = errorMessage;
        d.OwnerAttempt = null;
        d.OwnerJob = null;
        d.CompletedAt = state != "needs_attention" ? wx.Now : null;
        d.CleanupState = cleanupState;
        d.CleanupError = cleanupError;
        SaveAttributes(wx, run, attributes);
        if (Terminal(state) && d.ParentRun is { } parent)
        {
            await AnswerParentAsync(wx, parent, d.ParentWait!, state == "completed" ? result : null, state == "completed" ? null : errorCode,
                state == "completed" ? null : $"Child run {runId} ended {state}: {errorMessage}").ConfigureAwait(false);
        }

        wx.Finish = true;
        return true;
    }, ct, attemptScope, RxLane.Settlement);

    public Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => Do("WorkflowContinue", async wx =>
    {
        var run = Fence(wx, await ReadOpenAsync(wx, runId, Parts.Inbox | Parts.MessageIds | Parts.Attrs).ConfigureAwait(false), runId, attemptId);
        var d = run.Doc;
        if (d.AbandonReason is not null || LatchIfDue(wx, run))
        {
            return false;
        }

        // The successor keeps the business ID and the parent link; the binding moves; unconsumed messages move once, in order.
        var successor = next with { BusinessId = d.BusinessId };
        var created = InsertRun(wx, successor, d.ParentRun, d.ParentWait, runId, d.ChainDepth + 1);
        var field = BindField(d.Name, d.BusinessId);
        if (await FieldAsync(wx, Bindings, field).ConfigureAwait(false) is { } bound && Dec<WfBinding>(bound) is { } binding && binding.RunId == runId)
        {
            wx.HSet(Bindings, field, Enc(binding with { RunId = successor.RunId }));
        }

        var seq = 0L;
        foreach (var m in run.Inbox.Values.Where(m => m.ConsumedBy is null).ToList())
        {
            seq++;
            var moved = m with { Seq = seq, ConsumedBy = null };
            PutMessage(wx, created, moved);
            wx.HSet(Sub(successor.RunId, 'c'), "m:" + m.MessageId, seq.ToString(CultureInfo.InvariantCulture));
            m.ConsumedBy = "continued";
            PutMessage(wx, run, m);
        }

        // Every other message ID of the chain stays a duplicate for the successor (24 §9): a resend after a lost reply is not delivered
        // again. 0 marks an ID with no message in this member.
        var carried = run.Inbox.Values.Where(m => m.ConsumedBy == "continued").Select(m => m.MessageId).ToHashSet(StringComparer.Ordinal);
        foreach (var id in run.MessageIds.Where(id => !carried.Contains(id)))
        {
            wx.HSet(Sub(successor.RunId, 'c'), "m:" + id, "0");
        }

        SaveAttributes(wx, run, attributes);
        SaveAttributes(wx, created, run.Attributes);
        d.State = "continued";
        d.SuccessorRun = successor.RunId;
        d.OwnerAttempt = null;
        d.OwnerJob = null;
        d.CompletedAt = wx.Now;
        wx.Finish = true;
        return true;
    }, ct, attemptScope, RxLane.Settlement);

    // ------------------------------------------------------------------ signals and abandonment

    public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload, CancellationToken ct,
        string? waitId = null, long? expectedRevision = null, Func<string, bool>? accepts = null) =>
        Do<SignalDisposition?>("WorkflowSignal", async wx =>
    {
        // All open waits are needed to resolve groups and remove timer indexes.
        // One closed witness suffices for retirement. Distinguish null from empty.
        var prefix = AttrPrefix(eventName, correlationId is null ? "0" : "1" + correlationId);
        if (await ReadPartsAsync(wx, runId, Parts.Waits | Parts.PendingCount, prefix, [(Sub(runId, 'c'), "m:" + messageId)])
            .ConfigureAwait(false) is not { } run)
        {
            return null;
        }

        // Checked first, so the resend of a stored message gets the same answer after its run closed.
        if (!run.Fields[Sub(runId, 'c') + "\n" + "m:" + messageId].IsNull)
        {
            return SignalDisposition.Duplicate;
        }

        // Each continuation inherits all prior IDs. The business binding points
        // directly to the tail, including IDs accepted after this member closed.
        if (run.Doc.SuccessorRun is not null
            && await FieldAsync(wx, Bindings, BindField(run.Doc.Name, run.Doc.BusinessId)).ConfigureAwait(false) is { } binding
            && await FieldAsync(wx, Sub(Dec<WfBinding>(binding).RunId, 'c'), "m:" + messageId).ConfigureAwait(false) is not null)
        {
            return SignalDisposition.Duplicate;
        }

        if (Closed(run.Doc))
        {
            return SignalDisposition.RunClosed;
        }

        // A closed group member or correlated wait retires its address unless a new wait reopened it (24 §7.3).
        var address = run.Waits.Values.Where(w => w.Kind is "event" or "read" or "member" && w.EventName == eventName && w.CorrelationId == correlationId).ToList();

        var wait = address.Where(w => w.State == "open" && (w.DueAt is null || w.DueAt > wx.Now) && (waitId is null || w.WaitId == waitId))
            .OrderBy(w => w.CreatedAt).ThenBy(w => w.WaitId, StringComparer.Ordinal).FirstOrDefault();
        IWorkflowStore.CheckSignalBinding(waitId, expectedRevision, run.Doc.State, run.Doc.Revision, wait?.WaitId);
        if (!address.Any(w => w.State == "open") && address.Any(w => w.State != "open" && (w.Kind == "member" || w.CorrelationId is not null)))
        {
            return SignalDisposition.Retired;
        }

        if (accepts is not null && wait?.EventType is { } type && !accepts(type))
        {
            throw new WorkflowException(IWorkflowStore.SignalTypeMismatch, $"The payload does not bind to the declared type of event '{eventName}'.");
        }

        if ((run.Doc.State != "waiting" || wait is null) && run.PendingCount >= WorkflowValues.MaxPendingSignals)
        {
            return SignalDisposition.InboxFull;
        }

        var seq = run.Doc.InboxSeq + 1;
        PutMessage(wx, run, new WfMessage
        {
            Seq = seq, MessageId = messageId, EventName = eventName, CorrelationId = correlationId, Payload = payload, AcceptedAt = wx.Now,
        });
        wx.HSet(Sub(runId, 'c'), "m:" + messageId, seq.ToString(CultureInfo.InvariantCulture));
        if (run.Doc.State != "waiting" || wait is null)
        {
            return SignalDisposition.Accepted; // a running owner consumes it before it parks; a ready run reads it on replay
        }

        ResolveWait(wx, run, new WaitRecord(wait.WaitId, wait.Kind, eventName, null, "resolved", messageId, correlationId, wait.GroupId, Seq: seq));
        if (wait.GroupId is { } group)
        {
            // Any resolves on its first member and retires the rest; all resolves only when no member is open (no partial wake).
            if (!run.Waits.TryGetValue(group, out var g) || g.State != "open"
                || (g.Kind != "any" && run.Waits.Values.Any(m => m.GroupId == group && m.State == "open")))
            {
                return SignalDisposition.Accepted;
            }

            g.State = "resolved";
            g.ResolvedAt = wx.Now;
            PutWait(wx, run, g);
            foreach (var member in run.Waits.Values.Where(m => m.GroupId == group && m.State == "open").ToList())
            {
                member.State = "retired";
                member.ResolvedAt = wx.Now;
                PutWait(wx, run, member);
            }
        }

        Woke(run, wait.GroupId ?? wait.WaitId);
        Ready(wx, run, bump: false);
        return SignalDisposition.Accepted;
    }, ct);

    public Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct) => Do<bool?>("WorkflowAbandon", async wx =>
    {
        if (await ReadOpenAsync(wx, runId).ConfigureAwait(false) is not { } run)
        {
            return null;
        }

        if (Closed(run.Doc))
        {
            return false;
        }

        if (run.Doc.AbandonReason is not null)
        {
            return true; // the first accepted reason stands
        }

        if (whenDue && !Due(wx, run.Doc))
        {
            // The store clock is still short of the deadline: the deadline activation retries.
            throw new WorkflowException(RunwickErrorCodes.WorkflowTimedOut, $"The deadline of workflow run {runId} is not due yet.");
        }

        Abandon(wx, run, reason);
        return true;
    }, ct);

    /// <summary>Latches <c>timed_out</c> when the store clock has passed the deadline and no reason is latched yet.</summary>
    bool LatchIfDue(Wx wx, WfRun run)
    {
        if (run.Doc.AbandonReason is not null || !Due(wx, run.Doc))
        {
            return false;
        }

        Abandon(wx, run, "timed_out");
        return true;
    }

    /// <summary>Latches the reason; a parked run is woken for its cleanup, a running owner finds it when it polls.</summary>
    void Abandon(Wx wx, WfRun run, string reason)
    {
        var d = run.Doc;
        var (state, paused) = (d.State, d.PausedAt is not null);
        d.AbandonReason = reason;
        d.Revision++;
        d.UpdatedAt = wx.Now;
        Touch(run);
        if (!d.Compensating)
        {
            RetireWaits(wx, run); // during a compensation EndCompensation retires them (24 §8, §13.5)
        }

        if (state is "waiting" or "needs_attention" || (state == "ready" && paused))
        {
            Ready(wx, run, bump: state != "waiting", force: true); // only park already advanced the sequence
        }
    }

    public async Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct)
    {
        // The poll reads the run row only; latching a due deadline (which retires the open waits) reads them in its own transition.
        var reason = await Do("WorkflowAbandonReason", async wx => await ReadRunAsync(wx, runId, Parts.None).ConfigureAwait(false) is { Doc.State: "running" } run
            ? run.Doc.AbandonReason ?? (Due(wx, run.Doc) ? "" : null)
            : null, ct, lane: RxLane.Settlement).ConfigureAwait(false);
        if (reason != "")
        {
            return reason;
        }

        return await Do("WorkflowAbandonReason", async wx =>
        {
            if (await ReadOpenAsync(wx, runId).ConfigureAwait(false) is not { Doc.State: "running" } run)
            {
                return null;
            }

            LatchIfDue(wx, run);
            return run.Doc.AbandonReason;
        }, ct, lane: RxLane.Settlement).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ recovery pass (24 §11)

    // A sweep's end (the highest active run, the due-time cutoff) is fixed when it begins and kept across its pages (24 §11): runs
    // and timers arriving during it wait for the next sweep, so a steady stream of them cannot keep a cursor from wrapping back.
    string _sweep = "", _sweepEnd = "", _kids = "", _kidsEnd = "", _timers = "-", _timersEnd = "";

    // COUNT on HSCAN is a hint: a compact hash can return every field even
    // when page == 1. Both sweeps use a hard limit and a fixed high-water mark.
    async Task<RedisResult[]> SweepAsync(Wx probe, string index, string after, string end, int page)
    {
        if (end == "")
        {
            return [];
        }

        return (RedisResult[])(await ReadAsync(probe, [("Y", index, Lex(after == "" ? "-" : "(" + after, "[" + end), page.ToString(CultureInfo.InvariantCulture))])
            .ConfigureAwait(false))[0]!;
    }

    async Task<string> LastAsync(Wx probe, string index) =>
        ((RedisResult[])(await ReadAsync(probe, [("W", index, Lex("-", "+"), "1")]).ConfigureAwait(false))[0]!) is [var last] ? (string)last! : "";

    static bool Finished(string? state) => state is null or "succeeded" or "failed" or "cancelled";

    public async Task<int> RepairAsync(int page, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var repaired = 0;

        // Finished child jobs (24 §9): deliver the outcome to the parent once; the link is consumed with the delivery.
        var probe = new Wx(ct);
        if (_kids == "")
        {
            _kidsEnd = await LastAsync(probe, Kids + ":ix").ConfigureAwait(false);
        }

        var children = await SweepAsync(probe, Kids + ":ix", _kids, _kidsEnd, page).ConfigureAwait(false);
        _kids = children.Length == page ? (string)children[^1]! : "";
        RedisResult[] values = children.Length == 0 ? [] :
            await ReadAsync(probe, [.. children.Select(id => ("G", Kids, (string)id!, ""))]).ConfigureAwait(false);
        var links = values.Select((v, i) => (Job: Guid.ParseExact((string)children[i]!, "N"), Link: (string?)v))
            .Where(x => x.Link is not null).ToList();
        var states = await JobFieldsAsync(probe, [.. links.Select(l => (l.Job, "state"))]).ConfigureAwait(false);
        for (var i = 0; i < links.Count; i++)
        {
            var (job, link) = links[i];
            if (link is null || !Finished(states[i]))
            {
                continue;
            }

            var bar = link.IndexOf('|', StringComparison.Ordinal);
            var (run, wait) = (Guid.ParseExact(link[..bar], "N"), link[(bar + 1)..]);
            repaired += await Do("WorkflowRepair", async wx =>
            {
                if (await FieldAsync(wx, Kids, Hex(job)).ConfigureAwait(false) != link)
                {
                    return 0;
                }

                // The outcome is read again and guarded (its revision): a child retried since the page was read is not finished, and
                // one retried before the commit refuses it (24 §11).
                var f = await JobFieldsAsync(wx, [(job, "state"), (job, "reason"), (job, "rev")]).ConfigureAwait(false);
                wx.Guard("job:" + Hex(job), "rev", f[2] ?? "");
                if (!Finished(f[0]))
                {
                    return 0;
                }

                wx.HDel(Kids, Hex(job));
                await AnswerParentAsync(wx, run, wait, null, f[0] == "succeeded" ? null : RunwickErrorCodes.WorkflowChildFailed,
                    f[0] == "succeeded" ? null : $"Child job {job} ended {f[0] ?? "missing"} ({f[1] ?? "pruned"}).").ConfigureAwait(false);
                return 1;
            }, ct, lane: RxLane.Background).ConfigureAwait(false);
        }

        // Due deadlines nobody latched (the deadline index, read up to now), then one page of the ready/running index in key order
        // (a run whose activation job is gone). Neither read touches parked or finished runs (24 §16.5).
        var due = (RedisResult[])(await ReadAsync(probe, [("Y", IxDeadline, Lex("-", "(" + T19(probe.Now.AddTicks(1))), page.ToString(CultureInfo.InvariantCulture))])
            .ConfigureAwait(false))[0]!;
        if (_sweep == "")
        {
            _sweepEnd = await LastAsync(probe, IxActive).ConfigureAwait(false);
        }

        var sweep = await SweepAsync(probe, IxActive, _sweep, _sweepEnd, page).ConfigureAwait(false);
        _sweep = sweep.Length == page ? (string)sweep[^1]! : ""; // past the last page the next pass starts again
        var ids = due.Select(m => ((string)m!)[20..]).Concat(sweep.Select(m => (string)m!)).Distinct(StringComparer.Ordinal).ToList();
        var docs = (await ReadAsync(probe, [.. ids.Select(id => ("G", "wf:" + id, "doc", ""))]).ConfigureAwait(false))
            .Select((r, i) => (Id: Guid.ParseExact(ids[i], "N"), Doc: r.IsNull ? null : Dec<WfRunDoc>((RedisValue)r)))
            .Where(x => x.Doc is { State: "ready" or "running" or "waiting" or "needs_attention" }).ToList();
        var jobs = docs.Select(x => x.Doc!.State switch { "ready" => x.Doc.ActivationJob, "running" => x.Doc.OwnerJob, _ => null }).ToList();
        var jobStates = await JobFieldsAsync(probe, [.. jobs.Where(j => j is not null).Select(j => (j!.Value, "state"))]).ConfigureAwait(false);
        var k = 0;
        for (var i = 0; i < docs.Count; i++)
        {
            var d = docs[i].Doc!;
            var jobState = jobs[i] is null ? null : jobStates[k++];
            var overdue = d.AbandonReason is null && d.DeadlineAt <= probe.Now && !Closed(d);
            var orphan = d.State is "ready" or "running" && Finished(jobState) && !(d.State == "ready" && d.PausedAt is not null && d.AbandonReason is null);
            if (!overdue && !orphan)
            {
                continue;
            }

            var id = docs[i].Id;
            repaired += await Do("WorkflowRepair", async wx =>
            {
                // A compensation of a finished run is active work (24 §13.6): only a genuinely terminal run is past repair.
                if (await ReadOpenAsync(wx, id).ConfigureAwait(false) is not { } run || Terminal(run.Doc.State))
                {
                    return 0;
                }

                var r = run.Doc;
                if (!Closed(r) && r.AbandonReason is null && Due(wx, r))
                {
                    Abandon(wx, run, "timed_out");
                    return 1;
                }

                var job = r.State switch { "ready" => r.ActivationJob, "running" => r.OwnerJob, _ => null };
                if (r.State is not ("ready" or "running") || (r.State == "ready" && r.PausedAt is not null && r.AbandonReason is null)
                    || (job is { } j && !Finished((await JobFieldsAsync(wx, [(j, "state")]).ConfigureAwait(false))[0])))
                {
                    return 0;
                }

                Ready(wx, run, bump: true);
                return 1;
            }, ct, lane: RxLane.Background).ConfigureAwait(false);
        }

        // The overdue gauge has a single entry per run. Recovery instead
        // pages by wait so a fan-out cannot exhaust the page in one commit.
        if (_timers == "-")
        {
            _timersEnd = "(" + T19(probe.Now.AddTicks(1));
        }

        var parked = (RedisResult[])(await ReadAsync(probe, [("Y", IxTimers, Lex(_timers, _timersEnd), page.ToString(CultureInfo.InvariantCulture))])
            .ConfigureAwait(false))[0]!;
        _timers = parked.Length == page ? "(" + (string)parked[^1]! : "-";
        foreach (var member in parked.Select(m => (string)m!))
        {
            var id = Guid.ParseExact(member.AsSpan(20, 32), "N");
            var waitId = member[53..];
            var key = Sub(id, 'w');
            repaired += await Do("WorkflowRepair", async wx =>
            {
                if (await ReadRunAsync(wx, id, Parts.None, (key, waitId)).ConfigureAwait(false) is not { Doc.State: "waiting" } run
                    || run.Fields[key + "\n" + waitId] is not { IsNull: false } field
                    || Dec<WfWait>(field) is not { State: "open", Kind: not "member" } wait || wait.DueAt != FromT19(member))
                {
                    return 0;
                }

                if (wait.TimerJob is { } timer)
                {
                    var fields = await JobFieldsAsync(wx, [(timer, "state"), (timer, "rev")]).ConfigureAwait(false);
                    if (!Finished(fields[0]))
                    {
                        return 0;
                    }

                    wx.Guard("job:" + Hex(timer), "rev", fields[1] ?? "");
                }

                PutWait(wx, run, wait with { TimerJob = StageActivation(wx, id, run.Doc.Seq, run.Doc, waitId, wait.DueAt) });
                return 1;
            }, ct, lane: RxLane.Background).ConfigureAwait(false);
        }

        return repaired;
    }

    static void SetRunResult(Wx wx, WfRun run, byte[]? result)
    {
        var d = run.Doc;
        if (result is not null)
        {
            wx.HSet(RunKey(run.Id), "result", result);
        }
        else if (d.ResultBytes is not null)
        {
            wx.HDel(RunKey(run.Id), "result");
        }

        d.Result = null;
        d.ResultBytes = result?.Length;
    }

    public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct) => Do<RunRow?>("WorkflowGet", async wx =>
        await ReadRunAsync(wx, runId, Parts.RunResult).ConfigureAwait(false) is { } run && run.Doc.Application == App ? Row(run) : null, ct);

    static RunRow Row(WfRun run)
    {
        var d = run.Doc;
        return new RunRow(run.Id, d.Name, d.Version, d.BusinessId, d.PriorState ?? d.State, run.Result, d.ErrorCode, d.ErrorMessage, d.CreatedAt, d.UpdatedAt,
            d.CompletedAt, d.CleanupState, d.SuccessorRun)
        {
            Revision = d.Revision, Generation = d.Generation, Paused = d.PausedAt is not null, CompensationState = d.CompensationState,
            DetailExpiredAt = d.DetailExpiredAt,
        };
    }
}

// ------------------------------------------------------------------ stored records (JSON values of the layout-4 hashes, 22 §3.1)

/// <summary>A run as one transition sees it: the <c>doc</c> field of <c>wf:&lt;run&gt;</c> and the parts it read.</summary>
internal sealed class WfRun(Guid id, WfRunDoc doc, long cas, byte[]? input, string? owner)
{
    public long PendingCount { get; set; }

    public Guid Id { get; } = id;

    public WfRunDoc Doc { get; } = doc;

    public long Cas { get; } = cas;

    public byte[] Input => input ?? throw new InvalidOperationException("The workflow input was not loaded.");

    public byte[]? Result { get; set; }

    /// <summary>The stored owner field (the fence the commit script checks).</summary>
    public string? Owner { get; } = owner;

    public bool Dirty { get; set; }

    public Dictionary<string, WfStep> Steps { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, WfWait> Waits { get; } = new(StringComparer.Ordinal);

    public SortedDictionary<long, WfMessage> Inbox { get; } = [];

    public List<string> MessageIds { get; } = [];

    public Dictionary<string, string> Attributes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> AttemptMax { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> Bases { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, RedisValue> Fields { get; } = new(StringComparer.Ordinal);

    /// <summary>The index members (key, newline, member) the run had when read; empty for a run this transition creates.</summary>
    public HashSet<(string Key, string Member)> Indexed { get; set; } = [];
}

/// <summary>The run row (24 §5 <c>wf_runs</c> columns; the input is the separate <c>input</c> field).</summary>
internal sealed class WfRunDoc
{
    public string Application { get; set; } = "";

    public string Name { get; set; } = "";

    public int Version { get; set; }

    public string Queue { get; set; } = "";

    public string BusinessId { get; set; } = "";

    public string State { get; set; } = "";

    public long Revision { get; set; }

    public long Seq { get; set; }

    public Guid? OwnerAttempt { get; set; }

    public Guid? OwnerJob { get; set; }

    public Guid? ActivationJob { get; set; }

    // Older development stores embedded the result in every list and metadata read.
    public byte[]? Result { get; set; }

    public int? ResultBytes { get; set; }

    public byte[]? ReadResult(RedisValue field)
    {
        if (ResultBytes is not { } length)
        {
            return Result;
        }

        return (byte[]?)field is { } bytes && bytes.Length == length
            ? bytes : throw new InvalidOperationException("The stored workflow result is missing or incomplete.");
    }

    public string? ErrorCode { get; set; }

    public string? ErrorMessage { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset? DeadlineAt { get; set; }

    public string? AbandonReason { get; set; }

    public string? CleanupState { get; set; }

    public string? CleanupError { get; set; }

    public Guid? ParentRun { get; set; }

    public string? ParentWait { get; set; }

    public Guid? PredecessorRun { get; set; }

    public Guid? SuccessorRun { get; set; }

    public int ChainDepth { get; set; }

    public int Generation { get; set; }

    public string? StopBefore { get; set; }

    public DateTimeOffset? PausedAt { get; set; }

    public Guid? SourceRun { get; set; }

    public string? SourceKind { get; set; }

    public string? SourceStep { get; set; }

    public string? CompensationState { get; set; }

    public List<string>? CompensationSteps { get; set; }

    public string? CompensationError { get; set; }

    public string? PriorState { get; set; }

    /// <summary>When retention removed the run's values and records (24 §17.6); the run itself stays.</summary>
    public DateTimeOffset? DetailExpiredAt { get; set; }

    /// <summary>The start's W3C traceparent (24 §19.3).</summary>
    public string? TraceParent { get; set; }

    /// <summary>The earliest open due time while the run is <c>waiting</c> (the overdue index, 24 §19.2); null otherwise.</summary>
    public DateTimeOffset? NextDueAt { get; set; }

    /// <summary>The highest inbox sequence number used, so a signal appends without reading the inbox.</summary>
    public long InboxSeq { get; set; }

    /// <summary>Waits resolved outside an activation since the last fresh claim, which reports them (24 §19.4).</summary>
    public List<string>? Woke { get; set; }

    /// <summary>The attempt and number of the attribute snapshot a step checkpoint last wrote (24 §15.2, SQL <c>attr_attempt</c>, <c>attr_seq</c>).</summary>
    public Guid? AttrAttempt { get; set; }

    public long AttrSeq { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Compensating => CompensationState == "requested";
}

internal sealed record WfStep(string StepId, int Ordinal, string Kind, string Name, string? Key, int Occurrence, byte[] Digest, string State,
    byte[]? Result, string? ErrorCode, string? ErrorMessage, int Attempts, int Generation, DateTimeOffset CreatedAt, DateTimeOffset CompletedAt)
{
    /// <summary>The declared result type's name (24 §17.4), so a supplied result binds to it.</summary>
    public string? ResultType { get; init; }

    /// <summary>Recorded dependencies (24 §19.8); null when not recorded.</summary>
    public IReadOnlyList<string>? DependsOn { get; init; }

    /// <summary>The run a fork copied this result from (24 §13.5): its effect is the source's, so this run never undoes it.</summary>
    public Guid? InheritedFrom { get; init; }

    /// <summary>The result is stored in the run's <c>r</c> hash (24 §2.2); <see cref="Result"/> is null until that is read.</summary>
    public bool HasResult { get; init; }

    public static WfStep From(SavedStep s, int generation, DateTimeOffset created, DateTimeOffset completed) =>
        new(s.StepId, s.Ordinal, s.Kind, s.Name, s.Key, s.Occurrence, s.Digest, s.State, s.Result, s.ErrorCode, s.ErrorMessage, s.Attempts, generation, created, completed)
        {
            ResultType = s.ResultType,
            DependsOn = s.DependsOn,
        };

    public SavedStep ToSaved() =>
        new(StepId, Ordinal, Kind, Name, Key, Occurrence, Digest, State, Result, ErrorCode, ErrorMessage, Attempts)
        {
            Generation = Generation, ResultType = ResultType, DependsOn = DependsOn, Deferred = Result is null && HasResult,
        };
}

internal sealed record WfWait
{
    public string WaitId { get; init; } = "";

    public string Kind { get; init; } = "";

    public string? EventName { get; init; }

    public DateTimeOffset? DueAt { get; init; }

    public string State { get; set; } = "";

    public string? MessageId { get; set; }

    public string? CorrelationId { get; init; }

    public string? GroupId { get; init; }

    public Guid? ChildId { get; init; }

    public byte[]? Result { get; set; }

    public string? ErrorCode { get; set; }

    public string? ErrorMessage { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ResolvedAt { get; set; }

    public string? EventType { get; init; }

    public string? ReplayScope { get; init; }

    public IReadOnlyList<string>? DependsOn { get; init; }

    /// <summary>The semantic digest compared on replay (24 §2.4); null when none was recorded.</summary>
    public byte[]? Digest { get; init; }
    /// <summary>The job of the wait's timer activation, so recovery can tell a lost timer (24 §11).</summary>
    public Guid? TimerJob { get; init; }

    /// <summary>The result is stored in the run's <c>r</c> hash under <c>w:</c> (24 §2.2); <see cref="Result"/> is null until that is read.</summary>
    public bool HasResult { get; init; }

    public static WfWait From(WaitRecord w, DateTimeOffset now) => new()
    {
        WaitId = w.WaitId, Kind = w.Kind, EventName = w.EventName, DueAt = w.DueAt, State = w.State, MessageId = w.MessageId, CorrelationId = w.CorrelationId,
        GroupId = w.GroupId, ChildId = w.ChildId, Result = w.Result, ErrorCode = w.ErrorCode, ErrorMessage = w.ErrorMessage, CreatedAt = now,
        EventType = w.EventType, DependsOn = w.DependsOn, Digest = w.Digest, ReplayScope = w.ReplayScope,
    };

    public WaitRecord ToRecord() => new(WaitId, Kind, EventName, DueAt, State, MessageId, CorrelationId, GroupId, ChildId, Result, ErrorCode, ErrorMessage)
    {
        CreatedAt = CreatedAt,
        ResolvedAt = ResolvedAt,
        ReplayScope = ReplayScope,
        DependsOn = DependsOn,
        Digest = Digest,
        Deferred = Result is null && HasResult,
    };
}

internal sealed record WfMessage
{
    public long Seq { get; init; }

    public string MessageId { get; init; } = "";

    public string EventName { get; init; } = "";

    public string? CorrelationId { get; init; }

    public byte[] Payload { get; init; } = [];

    public DateTimeOffset AcceptedAt { get; init; }

    public string? ConsumedBy { get; set; }
}

internal sealed record WfBinding(Guid RunId, byte[] Digest, DateTimeOffset CreatedAt);

/// <summary>A management start's command ID bound to the request it named (24 §14.1).</summary>
internal sealed record WfStartCommand(string Name, string BusinessId, byte[] Digest, DateTimeOffset CreatedAt);

/// <summary>A superseded step or wait (24 §13): the whole record as it was, keyed by the command that replaced it.</summary>
internal sealed record WfSuperseded(string Kind, string RecordId, int Generation, int? Attempts, string Data, DateTimeOffset SupersededAt);

[System.Text.Json.Serialization.JsonSourceGenerationOptions(DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
[System.Text.Json.Serialization.JsonSerializable(typeof(WfRunDoc))]
[System.Text.Json.Serialization.JsonSerializable(typeof(WfStep))]
[System.Text.Json.Serialization.JsonSerializable(typeof(WfWait))]
[System.Text.Json.Serialization.JsonSerializable(typeof(WfMessage))]
[System.Text.Json.Serialization.JsonSerializable(typeof(WfBinding))]
[System.Text.Json.Serialization.JsonSerializable(typeof(WfStartCommand))]
[System.Text.Json.Serialization.JsonSerializable(typeof(WfSuperseded))]
[System.Text.Json.Serialization.JsonSerializable(typeof(StepAttempt))]
[System.Text.Json.Serialization.JsonSerializable(typeof(WorkflowActivationRow))]
internal sealed partial class RedisWorkflowJson : System.Text.Json.Serialization.JsonSerializerContext;
