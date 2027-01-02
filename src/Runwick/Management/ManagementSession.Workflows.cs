using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Serialization;
using Runwick.Workflows;
using P = Runwick.Management.ManagementPermissions;

namespace Runwick.Management;

/// <summary>
/// Workflow management (24 §17): reads, commands, previews and reveals under <c>Workflows.*</c> grants. A run is visible when
/// <c>Workflows.Read</c> covers its queue (else 404, never confirming the ID); an action then needs its own grant on that queue
/// (else 403). Commands go through <see cref="IWorkflowControl"/>, whose store writes the effect, receipt, history and audit
/// row in one transaction.
/// </summary>
internal sealed partial class ManagementSession
{
    public const int MaxCompareSample = 1_000, MaxBaselineSample = 200;

    /// <summary>Attribute pairs a list, stats or compare filter may name (24 §14.4): each is one probe of the attribute index.</summary>
    public const int MaxAttributeFilters = 2;
    static readonly string[] RunStates = ["ready", "running", "waiting", "needs_attention", "completed", "failed", "cancelled", "timed_out", "continued"];
    static readonly string[] ClosedStates = ["completed", "failed", "cancelled", "timed_out", "continued"];
    static readonly string[] WaitKinds = ["event", "read", "sleep", "retry", "any", "all", "member", "job", "workflow"];
    static readonly string[] Actions = ["pause", "resume", "cancel", "wake", "retry", "supply-result", "rerun", "fork", "edit-and-rerun", "compensate"];
    static readonly WorkflowRegistry NoWorkflows = new([]);
    WorkflowControl? _control;

    async Task<IDisposable> AdmitWorkflowAsync(CancellationToken ct) =>
        await admission.TryEnterAsync(ct).ConfigureAwait(false)
            ?? throw new ManagementUnavailableException("busy", "Local producer admission is full.");

    IWorkflowStore Wf => services?.GetService(typeof(IWorkflowStore)) as IWorkflowStore
        ?? throw new ManagementUnavailableException(RunwickErrorCodes.WorkflowsUnsupported, "The configured store has no workflow support.");

    WorkflowRegistry Registered => services?.GetService(typeof(WorkflowRegistry)) as WorkflowRegistry ?? NoWorkflows;

    // A management-only host (no AddWorkflow) still controls runs: the store does the work, the registry only adds type checks.
    IWorkflowControl Control => services?.GetService(typeof(IWorkflowControl)) as IWorkflowControl
        ?? (_control ??= new WorkflowControl(Registered, runtime.Registry, services!, time));

    /// <summary>Fork and edit-and-rerun make their run on this host's activation queue (<see cref="WorkflowControl"/>), whatever the source's queue.</summary>
    string DestinationQueue => runtime.Registry.ByType(typeof(WorkflowActivation))?.Queue ?? "";

    /// <summary>
    /// <c>Workflows.Start</c> on the queue the new run of a fork or edit-and-rerun lands on (24 §17.1), else 403; a host without an
    /// activation queue has nowhere to put it (400 <c>workflow_not_registered</c>).
    /// </summary>
    void RequireStartOnDestination(ManagementCaller caller)
    {
        if (DestinationQueue.Length == 0)
        {
            throw new ManagementValidationException(RunwickErrorCodes.WorkflowNotRegistered, "This host runs no workflows: the new run would have no queue.");
        }

        if (!Covers(caller, P.WorkflowsStart, DestinationQueue))
        {
            throw new ManagementDeniedException(P.WorkflowsStart);
        }
    }

    static string Permission(string action) => action switch
    {
        "pause" => P.WorkflowsPause, "resume" => P.WorkflowsResume, "cancel" => P.WorkflowsCancel, "wake" => P.WorkflowsWake,
        "retry" => P.WorkflowsRetry, "supply-result" => P.WorkflowsSupplyResult, "rerun" => P.WorkflowsRerun, "fork" => P.WorkflowsFork,
        "edit-and-rerun" => P.WorkflowsEditAndRerun, "compensate" => P.WorkflowsCompensate,
        _ => throw new ManagementValidationException("invalid_request", $"Unknown workflow action '{action}'."),
    };

    static string Ticks(DateTimeOffset t) => t.UtcTicks.ToString(CultureInfo.InvariantCulture);

    static DateTimeOffset FromTicks(string s) => new(long.Parse(s, CultureInfo.InvariantCulture), TimeSpan.Zero);

    /// <summary>Of <paramref name="ids"/>, the runs under <paramref name="queues"/> (a caller's <c>Workflows.Read</c>), in one read.</summary>
    async Task<HashSet<Guid>> VisibleRunsAsync(IReadOnlyList<string>? queues, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : (await Read(() => Wf.ListRunsAsync(Filter(queues, ids: [.. ids]), null, ids.Count, ct), ct).ConfigureAwait(false))
            .Select(r => r.RunId).ToHashSet();

    static WorkflowSummary Summary(WorkflowRunHead h) => new(h.RunId, h.Name, h.Version, h.Queue, h.State, h.Revision, h.Generation, h.Paused, h.ErrorCode,
        h.AbandonReason, h.CleanupState, h.CompensationState, h.CreatedAt, h.UpdatedAt, h.CompletedAt, h.DetailExpiredAt is not null, h.DueAt);

    static WorkflowRunFilter Filter(IReadOnlyList<string>? queues, string? queue = null, string? name = null, int? version = null, string? state = null,
        string? waitKind = null, string? code = null, DateTimeOffset? from = null, DateTimeOffset? to = null, IReadOnlyList<Guid>? ids = null,
        DateTimeOffset? dueBefore = null, IReadOnlyDictionary<string, string>? attributes = null)
    {
        if (state is not null && !RunStates.Contains(state))
        {
            throw new ManagementValidationException("invalid_request", "Unknown workflow state.");
        }

        return waitKind is not null && !WaitKinds.Contains(waitKind)
            ? throw new ManagementValidationException("invalid_request", "Unknown wait kind.")
            : new WorkflowRunFilter(queues, queue, name, version, state, waitKind, code, from, to, ids, dueBefore, AttributeFilter(attributes));
    }

    /// <summary>A list, stats or compare attribute filter: none when empty, else 1 to <see cref="MaxAttributeFilters"/> pairs checked as lookup checks them.</summary>
    static IReadOnlyDictionary<string, string>? AttributeFilter(IReadOnlyDictionary<string, string>? attributes)
    {
        if (attributes is not { Count: > 0 })
        {
            return null;
        }

        if (attributes.Count > MaxAttributeFilters)
        {
            throw new ManagementValidationException("invalid_request", $"Filter by at most {MaxAttributeFilters} attributes.");
        }

        try
        {
            WorkflowValues.CheckAttributes(attributes);
        }
        catch (Exception ex) when (ex is ArgumentException or WorkflowException)
        {
            throw new ManagementValidationException("invalid_request", ex.Message);
        }

        return attributes;
    }

    /// <summary>What a list cursor is sealed to for an attribute filter: a hash, so no attribute value travels in a cursor.</summary>
    static string AttributeSeal(IReadOnlyDictionary<string, string>? attributes) => attributes is null ? "" : Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            attributes.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key + "\0" + a.Value)))));

    /// <summary>The run's row if <c>Workflows.Read</c> covers its queue (else 404), and <paramref name="permission"/> too (else 403).</summary>
    async Task<WorkflowRunHead> HeadAsync(ManagementCaller caller, Guid runId, CancellationToken ct, params string[] permission)
    {
        var queues = Require(caller, P.WorkflowsRead);
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var rows = await Read(() => Wf.ListRunsAsync(Filter(queues, ids: [runId]), null, 1, ct), ct).ConfigureAwait(false);
        var head = (rows.Count > 0 ? rows[0] : null)
            ?? throw new ManagementNotFoundException(RunwickErrorCodes.WorkflowNotFound, "Not found.");
        foreach (var p in permission)
        {
            if (!Covers(caller, p, head.Queue))
            {
                throw new ManagementDeniedException(p);
            }
        }

        return head;
    }

    // For a scoped reader, make both a missing ID and a hidden ID stop at
    // the filtered head lookup. Never load a hidden run's variable-size
    // history just to discard it. Still check the returned snapshot below.
    async Task PrepareHistoryReadAsync(ManagementCaller caller, IReadOnlyList<string>? queues, Guid runId, CancellationToken ct)
    {
        if (queues is null)
        {
            await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await HeadAsync(caller, runId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A management read of a run's history (whole run or a page), measured as a history read (24 §19).</summary>
    async Task<T?> HistoryRead<T>(Func<Task<T?>> read, Func<T, long> bytes, CancellationToken ct) where T : class
    {
        var started = time.GetTimestamp();
        T? got;
        try
        {
            got = await Read(read, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            WorkflowTelemetry.HistoryRead("management", "error", 0, time.GetElapsedTime(started));
            throw;
        }

        WorkflowTelemetry.HistoryRead("management", got is null ? "not_found" : "ok", got is null ? 0 : bytes(got), time.GetElapsedTime(started));
        return got;
    }

    /// <summary>
    /// Read a visible run; <paramref name="detail"/> refuses a run whose detail retention removed (410).
    /// </summary>
    async Task<WorkflowRunRead> RunAsync(ManagementCaller caller, Guid runId, bool detail, CancellationToken ct,
        WorkflowProjection projection = WorkflowProjection.Metadata)
    {
        var queues = Require(caller, P.WorkflowsRead);
        await PrepareHistoryReadAsync(caller, queues, runId, ct).ConfigureAwait(false);
        var run = await HistoryRead(() => Wf.ReadRunAsync(runId, projection, ct), WorkflowTelemetry.Bytes, ct)
            .ConfigureAwait(false);
        if (run is null || (queues is not null && !queues.Contains(run.Head.Queue, StringComparer.Ordinal)))
        {
            throw new ManagementNotFoundException(RunwickErrorCodes.WorkflowNotFound, "Not found.");
        }

        if (run.Head.DetailExpiredAt is null)
        {
            return run;
        }

        // A purge spans batches. Counts and durations must not reveal which
        // records happened to survive the last batch.
        return detail ? throw new ManagementDetailExpiredException(runId, workflow: true)
            : run with { Steps = [], Attempts = [], Waits = [], Superseded = [] };
    }

    // ------------------------------------------------------------------ reads

    public async Task<IReadOnlyList<WorkflowTypeSummary>> ListWorkflowTypesAsync(ManagementCaller caller, CancellationToken cancellationToken = default)
    {
        var queues = Require(caller, P.WorkflowsRead);
        await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var cells = await Read(() => Wf.CountRunsAsync(Filter(queues), cancellationToken), cancellationToken).ConfigureAwait(false);
        var queue = runtime.Registry.ByType(typeof(WorkflowActivation))?.Queue;
        var registered = queue is not null && (queues is null || queues.Contains(queue, StringComparer.Ordinal)) ? Registered.All : [];
        var stored = cells.GroupBy(c => (c.Name, c.Version)).ToDictionary(g => g.Key, g => (Runs: g.Sum(c => c.Runs),
            Active: g.Where(c => !ClosedStates.Contains(c.State)).Sum(c => c.Runs), Queue: g.First().Queue));
        // A stored-only version has no input type here: nothing that builds an input (start, edit and rerun) is offered for it.
        string[] storedActions = [.. Actions.Where(a => a != "edit-and-rerun")];
        return
        [
            .. registered.Select(d => new WorkflowTypeSummary(d.Name, d.Version, queue, true, Registered.Newest(d.Name) == d,
                stored.GetValueOrDefault((d.Name, d.Version)).Active, stored.GetValueOrDefault((d.Name, d.Version)).Runs, ["start", .. Actions],
                [.. d.Undoable.Order(StringComparer.Ordinal)])),
            .. stored.Where(s => !registered.Any(d => d.Name == s.Key.Name && d.Version == s.Key.Version)).OrderBy(s => s.Key.Name, StringComparer.Ordinal)
                .ThenBy(s => s.Key.Version)
                .Select(s => new WorkflowTypeSummary(s.Key.Name, s.Key.Version, s.Value.Queue, false, false, s.Value.Active, s.Value.Runs, storedActions, [])),
        ];
    }

    public async Task<ManagementPage<WorkflowSummary>> ListWorkflowsAsync(ManagementCaller caller, WorkflowListQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var queues = Require(caller, P.WorkflowsRead);
        var limit = PageSize(query.Limit);
        // Overdue: waiting with an open wait more than the gauges' grace past due (24 §19.2), so a wake on its way is not reported.
        var filter = Filter(queues, query.Queue, query.Name, query.Version, query.State, query.WaitKind, query.AttentionCode, query.From, query.To,
            dueBefore: query.Overdue ? time.GetUtcNow() - WorkflowTelemetry.OverdueGrace : null, attributes: query.Attributes);
        var filters = string.Join('|', query.Queue, query.Name, query.Version, query.State, query.WaitKind, query.AttentionCode,
            query.From is { } f ? Ticks(f) : "", query.To is { } t ? Ticks(t) : "", query.Overdue ? "overdue" : "", AttributeSeal(filter.Attributes));
        var hash = ManagementCursors.QueueHash(queues);
        (DateTimeOffset, Guid)? after = null;
        if (query.Cursor is { } cursor)
        {
            var k = cursors.Open(cursor, "workflows", App, filters, hash);
            after = (FromTicks(k[0]), Guid.Parse(k[1]));
        }

        await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var rows = await Read(() => Wf.ListRunsAsync(filter, after, limit + 1, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new ManagementPage<WorkflowSummary>([.. rows.Take(limit).Select(Summary)], time.GetUtcNow(), rows.Count > limit
            ? cursors.Seal("workflows", App, filters, hash, [Ticks(rows[limit - 1].CreatedAt), rows[limit - 1].RunId.ToString("D")])
            : null);
    }

    public async Task<WorkflowStats> GetWorkflowStatsAsync(ManagementCaller caller, WorkflowStatsQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var queues = Require(caller, P.WorkflowsRead);
        await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var filter = Filter(queues, query.Queue, query.Name, query.Version, from: query.From, to: query.To, attributes: query.Attributes);
        var cells = await Read(() => Wf.CountRunsAsync(filter, cancellationToken), cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        long? overdue = null;
        if (query is { Name: null, Version: null, From: null, To: null } && filter.Attributes is null)
        {
            // The gauges' indexed sample (24 §19.2): application-wide per queue, narrowed here to the caller's queues.
            var sample = await Read(() => Wf.SampleAsync(WorkflowTelemetry.OverdueGrace, cancellationToken), cancellationToken).ConfigureAwait(false);
            overdue = sample.Overdue.Where(o => (queues is null || queues.Contains(o.Queue, StringComparer.Ordinal)) && (query.Queue is null || o.Queue == query.Queue))
                .Sum(o => o.Runs);
        }

        List<WorkflowStatsBucket>? series = null;
        if (query.Bucket is { } bucket)
        {
            if (query.From is not { } from || query.To is not { } to || bucket <= TimeSpan.Zero || to < from || (to - from) / bucket > 200)
            {
                throw new ManagementValidationException("invalid_request", "A bucketed series needs from, to and at most 200 buckets.");
            }

            var counts = await Read(() => Wf.CountBucketsAsync(filter, bucket, cancellationToken), cancellationToken).ConfigureAwait(false);
            series = [.. counts.OrderBy(c => c.Bucket).ThenBy(c => c.State, StringComparer.Ordinal).Select(c => new WorkflowStatsBucket(from + (bucket * c.Bucket), c.State, c.Runs))];
        }

        return new WorkflowStats([.. cells.OrderBy(c => c.Name, StringComparer.Ordinal).ThenBy(c => c.Version).ThenBy(c => c.Queue, StringComparer.Ordinal)
            .ThenBy(c => c.State, StringComparer.Ordinal).ThenBy(c => c.ErrorCode, StringComparer.Ordinal)
            .Select(c => new WorkflowStatsCell(c.Name, c.Version, c.Queue, c.State, c.ErrorCode, c.Runs, Math.Max(0, (now - c.OldestCreatedAt).TotalSeconds)))],
            cells.Sum(c => c.Runs), now, overdue, series);
    }

    public async Task<WorkflowComparison> CompareWorkflowsAsync(ManagementCaller caller, WorkflowCompareQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrEmpty(query.Name) || query.A is null || query.B is null)
        {
            throw new ManagementValidationException("invalid_request", "A comparison names a workflow and two sides.");
        }

        var queues = Require(caller, P.WorkflowsRead);
        await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var left = await FiguresAsync(queues, query, query.A, cancellationToken).ConfigureAwait(false);
        var right = query.A == query.B ? left : await FiguresAsync(queues, query, query.B, cancellationToken).ConfigureAwait(false);
        var (a, b) = (left.Figures, right.Figures);
        var notes = new List<string>();
        if (a.DurationP50Ms is null)
        {
            notes.Add("a_insufficient_samples");
        }

        if (b.DurationP50Ms is null)
        {
            notes.Add("b_insufficient_samples");
        }

        if (Math.Abs(a.Coverage - b.Coverage) > 0.1)
        {
            notes.Add("unequal_coverage"); // one side's durations come from a smaller share of its runs
        }

        static double? Percent(double? from, double? to) => from is { } f && to is { } t && f > 0 ? (t - f) / f * 100 : null;
        var first = await StepSampleAsync(left.Ids, cancellationToken).ConfigureAwait(false);
        var steps = Align(first, query.A == query.B ? first : await StepSampleAsync(right.Ids, cancellationToken).ConfigureAwait(false));
        return new WorkflowComparison(query.Name, a, b, b.CompletionRate - a.CompletionRate, b.DurationP50Ms - a.DurationP50Ms,
            b.DurationP95Ms - a.DurationP95Ms, time.GetUtcNow(), Percent(a.DurationP50Ms, b.DurationP50Ms), Percent(a.DurationP95Ms, b.DurationP95Ms), notes,
            steps);
    }

    /// <summary>Completed runs per side whose steps and attempts a comparison reads to align them (24 §18.4).</summary>
    public const int MaxAlignRuns = 20;

    /// <summary>The steps of the side's newest completed runs that still keep their detail, at most <see cref="MaxAlignRuns"/>.</summary>
    async Task<IReadOnlyList<WorkflowAlignmentSample>> StepSampleAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length > 0 && Wf is IWorkflowAlignmentStore batch)
        {
            return await HistoryRead(async () => (IReadOnlyList<WorkflowAlignmentSample>?)await batch.ReadAlignmentAsync(ids, ct).ConfigureAwait(false),
                _ => 0, ct).ConfigureAwait(false) ?? [];
        }

        var samples = new List<WorkflowAlignmentSample>();
        foreach (var id in ids)
        {
            if (await HistoryRead(() => Wf.ReadRunAsync(id, WorkflowProjection.Comparison, ct), WorkflowTelemetry.Bytes, ct).ConfigureAwait(false)
                is { Head: { State: "completed", DetailExpiredAt: null } } run)
            {
                samples.AddRange(WorkflowAlignmentSample.From(run));
            }
        }

        return samples;
    }

    /// <summary>
    /// Aligns steps by stable logical path, kind and name (a keyed step's key is business data: its occurrences are grouped, never
    /// shown): how many sampled runs have it, the median of each run's summed try time in it, and whether it is new, removed or changed contract.
    /// </summary>
    internal static IReadOnlyList<WorkflowStepAlignment> Align(IEnumerable<WorkflowAlignmentSample> a, IEnumerable<WorkflowAlignmentSample> b)
    {
        static Dictionary<(string Kind, string Name), (int Runs, double[] Ms, HashSet<string> Types)> Side(IEnumerable<WorkflowAlignmentSample> samples) =>
            samples.GroupBy(s => (s.Kind, s.Name)).ToDictionary(g => g.Key, g =>
            {
                var totals = g.GroupBy(s => s.RunId).Select(run => run.Sum(s => s.AttemptMs)).Order().ToArray();
                return (totals.Length, totals, g.Select(s => s.ResultType).OfType<string>().ToHashSet(StringComparer.Ordinal));
            });
        var (sa, sb) = (Side(a), Side(b));
        return
        [
            .. sa.Keys.Union(sb.Keys).OrderBy(k => k.Name, StringComparer.Ordinal).ThenBy(k => k.Kind, StringComparer.Ordinal).Select(k =>
            {
                var (inA, inB) = (sa.TryGetValue(k, out var x), sb.TryGetValue(k, out var y));
                var change = !inA ? "new" : !inB ? "removed"
                    : x.Types.Count > 0 && y.Types.Count > 0 && !x.Types.SetEquals(y.Types) ? "contract_changed" : "same";
                return new WorkflowStepAlignment(k.Kind, k.Name, inA ? x.Runs : 0, inB ? y.Runs : 0, inA ? WorkflowAnalyzer.Percentile(x.Ms, 0.5) : null,
                    inB ? WorkflowAnalyzer.Percentile(y.Ms, 0.5) : null, change);
            }),
        ];
    }

    async Task<(WorkflowCompareFigures Figures, Guid[] Ids)> FiguresAsync(IReadOnlyList<string>? queues, WorkflowCompareQuery q, WorkflowCompareSide side,
        CancellationToken ct)
    {
        var filter = Filter(queues, q.Queue, q.Name, side.Version, q.State, from: side.From, to: side.To, attributes: q.Attributes);
        var sample = await Read(() => Wf.ListRunsAsync(filter, null, MaxCompareSample, ct), ct).ConfigureAwait(false);
        // A short page is the entire side. Counting it separately can mix
        // different populations and even report coverage greater than 100%.
        IReadOnlyList<WorkflowCountCell> cells = sample.Count < MaxCompareSample
            ? [.. sample.GroupBy(h => (h.Name, h.Version, h.Queue, h.State, h.ErrorCode))
                .Select(g => new WorkflowCountCell(g.Key.Name, g.Key.Version, g.Key.Queue, g.Key.State, g.Key.ErrorCode, g.Count(), g.Min(h => h.CreatedAt)))]
            : await Read(() => Wf.CountRunsAsync(filter, ct), ct).ConfigureAwait(false);
        var runs = cells.Sum(c => c.Runs);
        var completed = cells.Where(c => c.State == "completed").Sum(c => c.Runs);
        var heads = sample.Where(h => h.State == "completed").Take(MaxAlignRuns).ToArray();
        if (runs > sample.Count && heads.Length < Math.Min(completed, MaxAlignRuns))
        {
            // Older completed runs can fall outside the newest 1,000.
            heads = [.. await Read(() => Wf.ListRunsAsync(filter with { State = "completed" }, null, MaxAlignRuns, ct), ct).ConfigureAwait(false)];
        }

        var finished = cells.Where(c => ClosedStates.Contains(c.State) && c.State != "continued").Sum(c => c.Runs);
        var durations = sample.Where(r => r is { State: "completed", CompletedAt: not null })
            .Select(r => (r.CompletedAt!.Value - r.CreatedAt).TotalMilliseconds).Order().ToArray();
        // A full page still needs an independent indexed count. Refuse an
        // incompatible read rather than publishing impossible denominators.
        if (sample.Count > runs || durations.Length > completed || heads.Length > completed)
        {
            throw new ManagementUnavailableException("busy", "The comparison population changed during the read. Retry the comparison.");
        }

        var figures = new WorkflowCompareFigures(runs, sample.Count, runs == 0 ? 0 : (double)sample.Count / runs,
            cells.GroupBy(c => c.State).ToDictionary(g => g.Key, g => g.Sum(c => c.Runs), StringComparer.Ordinal),
            cells.Where(c => c.ErrorCode is not null).GroupBy(c => c.ErrorCode!).ToDictionary(g => g.Key, g => g.Sum(c => c.Runs), StringComparer.Ordinal),
            finished == 0 ? null : (double)completed / finished,
            WorkflowAnalyzer.Percentile(durations, 0.5), WorkflowAnalyzer.Percentile(durations, 0.95),
            new WorkflowListQuery(q.Queue, q.Name, side.Version, q.State, From: side.From, To: side.To, Attributes: filter.Attributes),
            cells.Where(c => !ClosedStates.Contains(c.State)).Sum(c => c.Runs), durations.Length);
        return (figures, heads.Where(h => h.DetailExpiredAt is null).Select(h => h.RunId).ToArray());
    }

    public async Task<WorkflowDetail> GetWorkflowAsync(ManagementCaller caller, Guid runId, CancellationToken cancellationToken = default)
    {
        // The run view polls this: the metadata read, never the run's values (24 §17.2).
        var run = await RunAsync(caller, runId, detail: false, cancellationToken).ConfigureAwait(false);
        var h = run.Head;
        var linked = new[] { h.ParentRunId, h.PredecessorRunId, h.SuccessorRunId, h.SourceRunId }.OfType<Guid>().Distinct().ToArray();
        var visible = await VisibleRunsAsync(Require(caller, P.WorkflowsRead), linked, cancellationToken).ConfigureAwait(false);
        Guid? Seen(Guid? id) => id is { } x && visible.Contains(x) ? x : null; // a linked run outside the caller's queues stays unconfirmed
        var lineage = new WorkflowLineage(Seen(h.ParentRunId), Seen(h.PredecessorRunId), Seen(h.SuccessorRunId), Seen(h.SourceRunId),
            h.SourceRunId is null ? null : h.SourceKind, Seen(h.SourceRunId) is null ? null : h.SourceStepId, h.ChainDepth);
        var end = h.CompletedAt ?? run.ObservedAt;
        var predecessors = run.Waits.Any(w => w.State == "open") ? StepDependencies(run) : null;
        var closed = ClosedStates.Contains(h.State);
        var stop = closed ? null : run.StopBefore;
        var recorded = h.DetailExpiredAt is null && run.StopBefore is { } target && run.Steps.Any(s => s.Kind == "step" && s.Name == target);
        var running = RunningSteps(run);
        // All stores return metadata in step page order. Keep the first
        // failure while counting, without fetching the step detail or paging.
        var failed = 0;
        WorkflowStepRow? first = null;
        foreach (var step in run.Steps)
        {
            if (step.State == "failed")
            {
                failed++;
                first ??= step;
            }
        }

        return new WorkflowDetail(Summary(h), h.BusinessId, h.DeadlineAt, h.DetailExpiredAt, Math.Max(0, (end - h.CreatedAt).TotalMilliseconds),
            run.Attempts.Sum(a => Math.Max(0, (a.EndedAt - a.StartedAt).TotalMilliseconds)), run.Steps.Count, failed,
            [.. run.Waits.Where(w => w.State == "open").Select(w => new WorkflowOpenWait(
                w.WaitId, w.Kind, w.EventName, w.DueAt, w.CreatedAt,
                w.Kind is "any" or "all" ? run.Waits.Count(m => m.GroupId == w.WaitId) : null,
                w.Kind is "any" or "all" ? run.Waits.Count(m => m.GroupId == w.WaitId && m.State == "resolved") : null)
                { DependsOn = predecessors?.Invoke(w.DependsOn) })],
            run.Attributes, lineage, run.Result is not null, run.ErrorMessage is not null, Allowed(caller, run), run.ObservedAt)
        {
            WaitHistory = WaitHistory(run),
            FirstFailedStep = h.State == "needs_attention" && h.DetailExpiredAt is null && first is not null
                ? new(first.StepId, first.Ordinal, first.Name, first.Key is not null, first.ErrorCode, first.Attempts) : null,
            StopBefore = stop,
            StopTargetStarted = stop is not null && (recorded || running.Values.Contains(stop, StringComparer.Ordinal)),
            StopTargetAtClose = closed && recorded ? run.StopBefore : null,
            RunningSteps = running,
        };
    }

    static IReadOnlyDictionary<string, string> RunningSteps(WorkflowRunRead run)
    {
        if (run.Head.State != "running" || run.Head.DetailExpiredAt is not null || run.RunningStepsJson is not { Length: > 0 } json)
        {
            return System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;
        }

        // A body may have committed between the renewal and this read. A pending record is still executing.
        var steps = JsonSerializer.Deserialize(json, Worker.WorkflowActivityJson.Default.Steps) ?? [];
        foreach (var saved in run.Steps)
        {
            if (saved.State != "pending")
            {
                steps.Remove(saved.StepId);
            }
        }

        return steps;
    }

    static WorkflowWaitHistory? WaitHistory(WorkflowRunRead run)
    {
        // Use the metadata already read for this poll. Fall back to the paged step graph for larger histories.
        if (run.Head.DetailExpiredAt is not null || run.Waits.Count is 0 or > 100 || run.Steps.Count > 100)
        {
            return null;
        }

        var closed = run.Waits.Where(w => w.Kind != "member" && w.State != "open").ToArray();
        if (closed.Length == 0)
        {
            return null;
        }

        var waitIds = closed.Select(w => w.WaitId).ToHashSet(StringComparer.Ordinal);
        var known = run.Steps.Select(s => s.StepId).Concat(waitIds).ToHashSet(StringComparer.Ordinal);
        var edges = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (id, deps) in run.Steps.Select(s => (s.StepId, s.DependsOn))
            .Concat(run.Waits.Where(w => w.State == "open").Select(w => (w.WaitId, w.DependsOn))))
        {
            if (deps is not null && deps.Any(waitIds.Contains))
            {
                edges[id] = [.. deps.Where(known.Contains)];
            }
        }

        return new WorkflowWaitHistory([.. closed.Select(w => new WorkflowClosedWait(w.WaitId, w.Kind, w.EventName, w.State,
            w.CreatedAt, w.ResolvedAt, w.DependsOn?.Where(known.Contains).ToArray()))], edges);
    }

    /// <summary>The actions the caller holds a grant for and the run's state admits now; the store still decides on submit.</summary>
    IReadOnlyList<string> Allowed(ManagementCaller caller, WorkflowRunRead run)
    {
        var h = run.Head;
        var closed = ClosedStates.Contains(h.State);
        var registered = Registered.Find(h.Name, h.Version);
        var kept = h.DetailExpiredAt is null; // an expired run's steps and input are gone or going (24 §17.6)
        return
        [
            .. Actions.Where(a => Covers(caller, Permission(a), h.Queue) && a switch
            {
                "pause" => !closed && !h.Paused && run.StopBefore is null,
                "resume" => WorkflowAction.CanResume(h.Paused, run.StopBefore, closed),
                "cancel" => !closed && h.AbandonReason is null,
                "wake" => h.State == "waiting" && run.Waits.Any(w => w is { State: "open", Kind: "sleep" }),
                "retry" or "supply-result" => h.State == "needs_attention" && run.Steps.Any(s => s.State == "failed"),
                "rerun" => kept && (closed || h.State == "needs_attention") && h.State != "continued" && run.Steps.Any(s => s.Kind == "step"),
                "fork" => kept && DestinationQueue.Length > 0 && Covers(caller, P.WorkflowsStart, DestinationQueue) && run.Steps.Any(s => s.Kind == "step"),
                "edit-and-rerun" => DestinationQueue.Length > 0 && Covers(caller, P.WorkflowsStart, DestinationQueue) && registered is not null && closed,
                // As the store admits it: a finished compensation does not stop a later one for the steps not yet undone.
                "compensate" => kept && registered is { Undoable.Count: > 0 } && Compensable(h.State) && h.CompensationState != "requested",
                _ => false,
            }),
        ];
    }

    /// <summary>The run states a compensation request is accepted in (the store's own check).</summary>
    static bool Compensable(string state) => state is "needs_attention" or "failed" or "completed" or "cancelled" or "timed_out";

    static WorkflowStepSummary Step(WorkflowStepRow s, int generation, Func<IReadOnlyList<string>?, IReadOnlyList<string>?> dependsOn) => new(s.StepId,
        s.Ordinal, s.Kind, s.Name, s.Key is not null, s.Occurrence, s.State, s.ErrorCode, s.Attempts, s.Generation, s.Generation < generation || s.InheritedFrom is not null,
        s.HasResult || s.Result is not null, s.ResultType, s.CreatedAt, s.CompletedAt, dependsOn(s.DependsOn));

    /// <summary>
    /// Recorded dependencies as step IDs (24 §19.8): a dependency on a wait, timer or child is followed through that wait's own recorded
    /// dependencies to the steps before it. IDs no longer in the run (superseded) are left out.
    /// </summary>
    static Func<IReadOnlyList<string>?, IReadOnlyList<string>?> StepDependencies(WorkflowRunRead run) =>
        StepDependencies(run.Steps.Select(s => s.StepId).ToHashSet(StringComparer.Ordinal),
            run.Waits.ToDictionary(w => w.WaitId, w => w.DependsOn, StringComparer.Ordinal));

    static Func<IReadOnlyList<string>?, IReadOnlyList<string>?> StepDependencies(HashSet<string> steps,
        IReadOnlyDictionary<string, IReadOnlyList<string>?> waits)
    {
        return recorded =>
        {
            if (recorded is null)
            {
                return null;
            }

            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>(recorded.Reverse());
            while (stack.TryPop(out var id))
            {
                if (!seen.Add(id))
                {
                    continue;
                }

                if (steps.Contains(id))
                {
                    found.Add(id);
                }
                else if (waits.TryGetValue(id, out var through) && through is not null)
                {
                    foreach (var d in through.Reverse())
                    {
                        stack.Push(d);
                    }
                }
            }

            return found;
        };
    }

    public async Task<ManagementPage<WorkflowStepSummary>> ListWorkflowStepsAsync(ManagementCaller caller, Guid runId, int? limit = null, string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var size = PageSize(limit);
        var queues = Require(caller, P.WorkflowsRead);
        var hash = ManagementCursors.QueueHash(queues);
        // A page belongs to one generation (the cursor's last key): after a rerun the old cursor is refused rather than mixing generations in one list.
        var filters = runId.ToString("D");
        (int, string)? after = null;
        string? generation = null;
        if (cursor is not null)
        {
            var k = cursors.Open(cursor, "workflow-steps", App, filters, hash);
            (after, generation) = ((int.Parse(k[0], CultureInfo.InvariantCulture), k[1]), k.Count > 2 ? k[2] : null);
        }

        await PrepareHistoryReadAsync(caller, queues, runId, cancellationToken).ConfigureAwait(false);
        // Paged in the store (24 §17.2): the page's steps without results, never the whole run.
        var page = Visible(await HistoryRead(() => Wf.ReadStepsAsync(runId, after, size + 1, cancellationToken), _ => 0, cancellationToken).ConfigureAwait(false),
            p => p.Head, queues, runId);
        var current = page.Head.Generation.ToString(CultureInfo.InvariantCulture);
        if (cursor is not null && generation != current)
        {
            throw new ManagementValidationException("invalid_cursor", "The cursor is invalid or expired.");
        }

        var dependsOn = StepDependencies(page.StepIds.ToHashSet(StringComparer.Ordinal), page.WaitDependencies);
        return new ManagementPage<WorkflowStepSummary>([.. page.Steps.Take(size).Select(s => Step(s, page.Head.Generation, dependsOn))], page.ObservedAt,
            page.Steps.Count > size
            ? cursors.Seal("workflow-steps", App, filters, hash,
                [page.Steps[size - 1].Ordinal.ToString(CultureInfo.InvariantCulture), page.Steps[size - 1].StepId, current])
            : null);
    }

    /// <summary>A paged read's run when the caller may see it (else 404) and its detail is kept (else 410).</summary>
    static T Visible<T>(T? page, Func<T, WorkflowRunHead> head, IReadOnlyList<string>? queues, Guid runId) where T : class
    {
        if (page is null || (queues is not null && !queues.Contains(head(page).Queue, StringComparer.Ordinal)))
        {
            throw new ManagementNotFoundException(RunwickErrorCodes.WorkflowNotFound, "Not found.");
        }

        return head(page).DetailExpiredAt is not null ? throw new ManagementDetailExpiredException(runId, workflow: true) : page;
    }

    public async Task<WorkflowStepDetail> GetWorkflowStepAsync(ManagementCaller caller, Guid runId, string stepId, CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(caller, runId, detail: true, cancellationToken, WorkflowProjection.StepDetail).ConfigureAwait(false);
        var step = run.Steps.FirstOrDefault(s => s.StepId == stepId) ?? throw new ManagementNotFoundException("workflow_step_not_found", "Not found.");
        // Only the step's own generation's tries (24 §18): try numbers carry on across generations, so a record an earlier generation
        // replaced marks where they end; its tries stay counted on that record.
        var earlier = run.Superseded.Where(s => s.RecordId == stepId && s.Generation < step.Generation).Max(s => s.Attempts) ?? 0;
        return new WorkflowStepDetail(Step(step, run.Head.Generation, StepDependencies(run)),
            [.. run.Attempts.Where(a => a.StepId == stepId && a.Attempt > earlier).OrderBy(a => a.Attempt).Select(a => new WorkflowStepAttempt(a.Attempt, a.StartedAt, a.EndedAt, a.Outcome, a.ErrorCode, a.Usage))],
            [.. run.Superseded.Where(s => s.RecordId == stepId).Select(s => new WorkflowSupersededRecord(s.CommandId, s.Kind, s.RecordId, s.Generation, s.State,
                s.Attempts, s.SupersededAt))],
            run.ObservedAt);
    }

    public async Task<ManagementPage<WorkflowHistoryEntry>> ListWorkflowHistoryAsync(ManagementCaller caller, Guid runId, int? limit = null,
        string? cursor = null, CancellationToken cancellationToken = default)
    {
        var size = PageSize(limit);
        var queues = Require(caller, P.WorkflowsRead);
        var hash = ManagementCursors.QueueHash(queues);
        var filters = runId.ToString("D");
        (long, Guid)? after = null;
        if (cursor is not null)
        {
            var k = cursors.Open(cursor, "workflow-history", App, filters, hash);
            after = (long.Parse(k[0], CultureInfo.InvariantCulture), Guid.Parse(k[1]));
        }

        await PrepareHistoryReadAsync(caller, queues, runId, cancellationToken).ConfigureAwait(false);
        var read = Visible(await HistoryRead(() => Wf.ReadHistoryAsync(runId, after, size + 1, cancellationToken), p => p.History.Sum(h => (long)h.Details.Length), cancellationToken)
            .ConfigureAwait(false),
            p => p.Head, queues, runId);
        var page = read.History;
        var entries = page.Take(size).Select(History).ToList();
        // A fork or edit's new run may be on a queue the reader cannot see: its ID is left out, never confirmed (24 §17.1).
        var seen = await VisibleRunsAsync(queues, [.. entries.Select(e => e.NewRunId).OfType<Guid>().Distinct()], cancellationToken)
            .ConfigureAwait(false);
        return new ManagementPage<WorkflowHistoryEntry>([.. entries.Select(e => e.NewRunId is { } n && !seen.Contains(n) ? e with { NewRunId = null } : e)],
            read.ObservedAt, page.Count > size
            ? cursors.Seal("workflow-history", App, filters, hash,
                [page[size - 1].ResultingRevision.ToString(CultureInfo.InvariantCulture), page[size - 1].CommandId.ToString("D")])
            : null);
    }

    static WorkflowHistoryEntry History(WorkflowHistoryRow h)
    {
        var details = JsonNode.Parse(h.Details) as JsonObject;
        return new WorkflowHistoryEntry(h.CommandId, h.Operation, h.ActorSubject, h.ActorDisplay, h.ExpectedRevision, h.ResultingRevision, h.Generation,
            (string?)details?["effect"], details?["newRunId"] is JsonValue n && Guid.TryParse((string?)n, out var id) ? id : null, h.OccurredAt);
    }

    public async Task<ManagementPage<WorkflowSummary>> LookupWorkflowsAsync(ManagementCaller caller, WorkflowLookupRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var queues = Require(caller, P.WorkflowsRead);
        var limit = PageSize(request.Limit);
        var byBusiness = request.Name is not null || request.BusinessId is not null;
        if (byBusiness == request.Attributes is { Count: > 0 } || (byBusiness && (request.Name is null || request.BusinessId is null)))
        {
            throw new ManagementValidationException("invalid_request", "Look up by name and business ID, or by attributes.");
        }

        await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<Guid> ids;
        if (byBusiness)
        {
            ids = await Read(() => Wf.FindByBusinessIdAsync(request.Name!, request.BusinessId!, cancellationToken), cancellationToken).ConfigureAwait(false)
                is { } id ? [id] : [];
        }
        else
        {
            try
            {
                WorkflowValues.CheckAttributes(request.Attributes);
            }
            catch (Exception ex) when (ex is ArgumentException or WorkflowException)
            {
                throw new ManagementValidationException("invalid_request", ex.Message);
            }

            // The queue filter is applied in the store before the limit, so hidden runs cannot crowd out visible ones.
            ids = await Read(() => Wf.FindByAttributesAsync(request.Attributes!, queues, limit, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        var rows = ids.Count == 0 ? [] : await Read(() => Wf.ListRunsAsync(Filter(queues, ids: ids), null, limit, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return new ManagementPage<WorkflowSummary>([.. rows.Select(Summary)], time.GetUtcNow(), null);
    }

    /// <summary>Child workflow runs one analysis reads (24 §19.6): beyond this the remaining children count as blocked intervals.</summary>
    public const int MaxAnalysisChildren = 50;

    public async Task<WorkflowAnalysis> AnalyzeWorkflowAsync(ManagementCaller caller, Guid runId, bool baseline = false,
        CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(caller, runId, detail: true, cancellationToken, WorkflowProjection.CriticalPath).ConfigureAwait(false);
        var h = run.Head;

        // Child workflows the caller may read, with their detail kept, breadth first: their own paths replace their blocked intervals.
        // At most MaxAnalysisChildren child IDs are tried, hidden and expired ones included; their rows say which are worth a full read.
        var queues = Require(caller, P.WorkflowsRead);
        var children = new Dictionary<Guid, WorkflowRunRead>();
        var tried = new HashSet<Guid>();
        var visible = new HashSet<Guid>(); // a child ID is named only when the caller may read that run; else its wait ID stands in
        var frontier = new List<(WorkflowRunRead Run, int Depth)> { (run, 0) };
        while (frontier.Count > 0 && tried.Count < MaxAnalysisChildren)
        {
            var next = new List<(WorkflowRunRead, int)>();
            foreach (var (parent, depth) in frontier.Where(f => f.Depth < WorkflowAnalyzer.MaxChildDepth))
            {
                var ids = new List<Guid>();
                foreach (var id in parent.Waits.Where(w => w.Kind == "workflow" && w.ChildId is not null).Select(w => w.ChildId!.Value))
                {
                    if (tried.Count >= MaxAnalysisChildren)
                    {
                        break;
                    }

                    if (tried.Add(id))
                    {
                        ids.Add(id);
                    }
                }

                if (ids.Count == 0)
                {
                    continue;
                }

                var heads = await Read(() => Wf.ListRunsAsync(Filter(queues, ids: ids), null, ids.Count, cancellationToken), cancellationToken).ConfigureAwait(false);
                visible.UnionWith(heads.Select(x => x.RunId));
                foreach (var head in heads.Where(x => x.DetailExpiredAt is null))
                {
                    if (await HistoryRead(() => Wf.ReadRunAsync(head.RunId, WorkflowProjection.CriticalPath, cancellationToken), WorkflowTelemetry.Bytes, cancellationToken)
                        .ConfigureAwait(false) is { Head.DetailExpiredAt: null } sub)
                    {
                        children[head.RunId] = sub;
                        next.Add((sub, depth + 1));
                    }
                }
            }

            frontier = next;
        }

        // A child job's ID is named for a caller whose Jobs.Read covers every queue (no per-job lookup); a child run's when it was read above.
        var jobsEverywhere = TryScope(caller, P.JobsRead, out var jobQueues) && jobQueues is null;
        var a = WorkflowAnalyzer.Analyze(run, id => children.GetValueOrDefault(id), (id, kind) => kind == "workflow" ? visible.Contains(id) : jobsEverywhere);
        double? baselineP50 = null;
        var baselineRuns = 0;
        if (baseline)
        {
            var sample = await Read(() => Wf.ListRunsAsync(Filter(queues, name: h.Name, version: h.Version, state: "completed"), null,
                MaxBaselineSample, cancellationToken), cancellationToken).ConfigureAwait(false);
            var durations = sample.Where(r => r.RunId != runId && r.CompletedAt is not null).Select(r => (r.CompletedAt!.Value - r.CreatedAt).TotalMilliseconds)
                .Order().ToArray();
            (baselineP50, baselineRuns) = (WorkflowAnalyzer.Percentile(durations, 0.5), durations.Length);
        }

        return new WorkflowAnalysis(runId, h.Generation, a.ElapsedMs, a.ActiveMs, a.WaitingMs, a.BackoffMs, a.OtherMs, a.Delays, a.Gaps, baselineP50,
            baselineRuns, run.ObservedAt, a.QueueMs, a.CriticalPath, a.Ties, a.Provisional);
    }

    // ------------------------------------------------------------------ previews

    public async Task<WorkflowRerunPreview> PreviewWorkflowRerunAsync(ManagementCaller caller, Guid runId, string stepId,
        CancellationToken cancellationToken = default)
    {
        await HeadAsync(caller, runId, cancellationToken, P.WorkflowsRerun).ConfigureAwait(false);
        return await CutAsync(caller, runId, stepId, fork: false, cancellationToken).ConfigureAwait(false);
    }

    async Task<WorkflowRerunPreview> CutAsync(ManagementCaller caller, Guid runId, string? stepId, bool fork, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(stepId))
        {
            throw new ManagementValidationException("invalid_request", "stepId is required.");
        }

        // The store plans a fork as the fork command does (every wait met again, no in-place blockers), so preview and command agree.
        var p = await Read(() => Control.PreviewRerunAsync(runId, stepId, fork, ct), ct).ConfigureAwait(false)
            ?? throw new ManagementNotFoundException("workflow_step_not_found", "Not found.");
        return new WorkflowRerunPreview(p.RunId, p.Revision, p.Generation, p.StepId, p.Inherited, p.Invalidated, p.FreshInput,
            await VisibleChildrenAsync(caller, p.ImpactedChildren, p.ChildJobs, ct).ConfigureAwait(false), p.Blockers);
    }

    /// <summary>Child job IDs a preview checks one by one for a caller whose <c>Jobs.Read</c> is queue-scoped; the rest are left out.</summary>
    public const int MaxPreviewJobLookups = 100;

    /// <summary>
    /// The child job and workflow IDs the caller may see (24 §17.1): a run under its <c>Workflows.Read</c> queues, a job under its
    /// <c>Jobs.Read</c> queues; anything else is left out, never confirmed.
    /// </summary>
    async Task<IReadOnlyList<string>> VisibleChildrenAsync(ManagementCaller caller, IReadOnlyList<string> children, IReadOnlyList<string> childJobs,
        CancellationToken ct)
    {
        if (children.Count == 0)
        {
            return children;
        }

        var jobs = childJobs.Select(Guid.Parse).ToHashSet();
        var visible = await VisibleRunsAsync(Require(caller, P.WorkflowsRead), [.. children.Select(Guid.Parse).Where(id => !jobs.Contains(id)).Distinct()], ct)
            .ConfigureAwait(false);
        if (TryScope(caller, P.JobsRead, out var jobQueues))
        {
            // shortcut: no batched job-queue read exists yet, so a queue-scoped reader gets at most MaxPreviewJobLookups child jobs checked.
            foreach (var id in jobQueues is null ? jobs : jobs.Take(MaxPreviewJobLookups))
            {
                if (jobQueues is null || (await Read(() => Store.QueueOfAsync(App, id, null, ct), ct).ConfigureAwait(false) is { } job
                    && jobQueues.Contains(job.Queue, StringComparer.Ordinal)))
                {
                    visible.Add(id);
                }
            }
        }

        return [.. children.Distinct(StringComparer.Ordinal).Where(c => visible.Contains(Guid.Parse(c)))];
    }

    public async Task<WorkflowPreview> PreviewWorkflowAsync(ManagementCaller caller, WorkflowPreviewRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        if (request.Action == "bulk" || request.Items is not null)
        {
            return new WorkflowPreview("bulk", null, null, null, null, [], null, null,
                await BulkPreviewAsync(caller, request.Items, cancellationToken).ConfigureAwait(false), now);
        }

        var permission = Permission(request.Action);
        var runId = request.RunId ?? throw new ManagementValidationException("invalid_request", "runId is required.");
        var head = await HeadAsync(caller, runId, cancellationToken, permission).ConfigureAwait(false);
        if (request.Action is "fork" or "edit-and-rerun")
        {
            RequireStartOnDestination(caller);
        }

        switch (request.Action)
        {
            case "rerun" or "fork":
            {
                var cut = await CutAsync(caller, runId, request.StepId, request.Action == "fork", cancellationToken).ConfigureAwait(false);
                return new WorkflowPreview(request.Action, runId, cut.Revision, cut.Generation, head.State, cut.Blockers, cut, null, null, now);
            }

            case "edit-and-rerun":
                return new WorkflowPreview(request.Action, runId, head.Revision, head.Generation, head.State,
                    Registered.Find(head.Name, head.Version) is null ? [RunwickErrorCodes.WorkflowNotRegistered] : [], null, null, null, now);

            case "compensate":
            {
                var run = await RunAsync(caller, runId, detail: false, cancellationToken).ConfigureAwait(false);
                head = run.Head;
                if (head.DetailExpiredAt is not null)
                {
                    return new WorkflowPreview(request.Action, runId, head.Revision, head.Generation, head.State, ["detail_expired"], null, [], null, now);
                }

                var undoable = Registered.Find(head.Name, head.Version)?.Undoable ?? [];
                // The store's target rules (24 §13.6): a succeeded or pending (its effect may have happened) registered step of this run,
                // not one a fork inherited (the source's effect) and not one already undone in this generation (an undo marker names
                // its target step and generation).
                var undone = run.Steps.Where(s => s.Kind == "undone").Select(s => (s.Name, s.Occurrence)).ToHashSet();
                bool Eligible(WorkflowStepRow s) => s is { Kind: "step", State: "succeeded" or "pending", InheritedFrom: null } && undoable.Contains(s.Name)
                    && !undone.Contains((s.StepId, s.Generation));
                var requested = request.Steps ?? [.. run.Steps.Where(Eligible).Select(s => s.StepId)];
                var targets = run.Steps.Where(s => requested.Contains(s.StepId) && Eligible(s)).OrderByDescending(s => s.Ordinal).Select(s => s.StepId).ToList();
                List<string> blockers = [.. requested.Except(targets).Select(s => "not_undoable:" + s)];
                if (undoable.Count == 0)
                {
                    blockers.Add(RunwickErrorCodes.WorkflowNotRegistered);
                }

                if (head.CompensationState == "requested")
                {
                    blockers.Add("compensation_in_progress");
                }
                else if (!Compensable(head.State))
                {
                    blockers.Add("run_not_quiescent");
                }

                return new WorkflowPreview(request.Action, runId, head.Revision, head.Generation, head.State, blockers, null, targets, null, now);
            }

            default:
                return new WorkflowPreview(request.Action, runId, head.Revision, head.Generation, head.State, [], null, null, null, now);
        }
    }

    async Task<IReadOnlyList<WorkflowPreviewItem>> BulkPreviewAsync(ManagementCaller caller, IReadOnlyList<WorkflowBulkTarget>? items, CancellationToken ct)
    {
        Bounded(caller, items);
        var queues = Require(caller, P.WorkflowsRead);
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var ids = items!.Select(i => i.RunId).Distinct().ToArray();
        var heads = (await Read(() => Wf.ListRunsAsync(Filter(queues, ids: ids), null, ids.Length, ct), ct).ConfigureAwait(false)).ToDictionary(h => h.RunId);
        var preview = new List<WorkflowPreviewItem>(items!.Count);
        var failedSteps = new Dictionary<Guid, List<string>?>(); // one read per run, however many items name it
        foreach (var i in items!)
        {
            if (!heads.TryGetValue(i.RunId, out var h))
            {
                preview.Add(new WorkflowPreviewItem(i.RunId, "not_found", null, null, null, []));
                continue;
            }

            // Bulk is granted per queue like every action (24 §17.1): Bulk on one queue does not reach runs on another.
            if (!Covers(caller, Permission(i.Action), h.Queue) || !Covers(caller, P.WorkflowsBulk, h.Queue))
            {
                preview.Add(new WorkflowPreviewItem(i.RunId, "forbidden", null, null, null, []));
                continue;
            }

            // Both expectations first, as the command checks them: a stale item reads nothing more.
            List<string> blockers = h.Revision != i.ExpectedRevision ? ["stale_revision"]
                : i.ExpectedGeneration is { } g && g != h.Generation ? ["stale_generation"] : [];
            var stepId = i.StepId;
            if (i.Action == "retry" && stepId is null && blockers.Count == 0)
            {
                // A retry names its failed step; the preview picks it when the run has exactly one, else the operator chooses on the run.
                // shortcut: one metadata read per distinct run (no values); a batched failed-steps query per store would read less.
                if (!failedSteps.TryGetValue(h.RunId, out var failed))
                {
                    failed = h.State == "needs_attention" && h.DetailExpiredAt is null
                        ? (await Read(() => Wf.ReadRunMetadataAsync(h.RunId, ct), ct).ConfigureAwait(false))?.Steps.Where(s => s is { Kind: "step", State: "failed" })
                            .Select(s => s.StepId).Take(2).ToList()
                        : null;
                    failedSteps[h.RunId] = failed;
                }

                stepId = failed is [var only] ? only : null;
                if (stepId is null)
                {
                    blockers.Add("step_required");
                }
            }

            preview.Add(new WorkflowPreviewItem(i.RunId, "visible", h.Revision, h.Generation, h.State, blockers) { StepId = stepId });
        }

        return preview;
    }

    static void Bounded(ManagementCaller caller, IReadOnlyList<WorkflowBulkTarget>? items)
    {
        Require(caller, P.WorkflowsBulk);
        if (items is null || items.Count is 0 or > MaxWorkflowBulkItems)
        {
            throw new ManagementValidationException("invalid_request", "A workflow bulk carries 1-200 items.");
        }

        if (items.Any(i => i.Action is not ("pause" or "resume" or "cancel" or "retry")))
        {
            throw new ManagementValidationException("invalid_request", "Bulk supports pause, resume, cancel and retry.");
        }
    }

    // ------------------------------------------------------------------ commands

    public async Task<WorkflowStartResult> StartWorkflowAsync(ManagementCaller caller, WorkflowStartRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var queue = runtime.Registry.ByType(typeof(WorkflowActivation))?.Queue;
        var definition = request.Version is { } v ? Registered.Find(request.Name, v) : Registered.Newest(request.Name);
        if (definition is null || queue is null)
        {
            throw new ManagementValidationException(RunwickErrorCodes.WorkflowNotRegistered, "The workflow is not registered on this host.");
        }

        if (!Covers(caller, P.WorkflowsStart, queue))
        {
            throw new ManagementDeniedException(P.WorkflowsStart);
        }

        if (request.CommandId == Guid.Empty)
        {
            throw new ManagementValidationException("invalid_request", "commandId is required.");
        }

        await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        NewRun run;
        using var span = WorkflowTelemetry.Scope(WorkflowTelemetry.StartSpan, definition.Name);
        try
        {
            var input = Bind(request.Input, definition.InputType);
            // Without a business ID the command ID stands in, so a resent start finds its run instead of making a second.
            run = Registered.NewRun(input, runtime.Registry, request.BusinessId ?? "cmd:" + request.CommandId.ToString("D"), null, request.Attributes, definition).Run
                with { CommandId = request.CommandId };
        }
        catch (Exception ex) when (ex is ArgumentException or WorkflowException)
        {
            throw new ManagementValidationException(ex is WorkflowException w ? w.Code : "invalid_request", ex.Message);
        }

        try
        {
            using var lease = await AdmitWorkflowAsync(cancellationToken).ConfigureAwait(false);
            var start = await Wf.StartAsync(run, cancellationToken).ConfigureAwait(false);
            if (start.Created)
            {
                WorkflowTelemetry.Started(run.Name, "start");
            }

            var revision = (await Wf.GetAsync(start.RunId.Value, cancellationToken).ConfigureAwait(false))?.Revision;
            return new WorkflowStartResult(start.RunId.Value, start.Created ? "created" : "reused", revision, queue);
        }
        catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowStartConflict)
        {
            throw new ManagementConflictException(ex.Code, "The business ID is bound to a run with different input.");
        }
        catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.CommandConflict)
        {
            throw new ManagementConflictException(ex.Code, "This command ID was used with another body.");
        }
        catch (StoreNotAppliedException ex)
        {
            throw new StoreUnavailableException($"The start was not applied ({ex.Code}).", ex);
        }
    }

    /// <summary>JSON bound to a registered type with runwick.json v1, the profile every run's values use; a mismatch is a 400.</summary>
    object Bind(JsonNode? json, Type type)
    {
        try
        {
            return JsonSerializer.Deserialize(json?.ToJsonString() ?? "null", Registered.Codec.Options.GetTypeInfo(type))
                ?? throw new ArgumentException("The input is null.");
        }
        catch (JsonException)
        {
            throw new ArgumentException($"The input does not bind to {type.Name}.");
        }
    }

    /// <summary>
    /// Whether the payload binds to a wait's declared payload type with the run serializer profile, as a supplied result must (24 §17.4).
    /// The store asks this in its signal transaction about the wait it would resolve, after its duplicate check; a type not loaded in
    /// this host does not bind.
    /// </summary>
    bool Binds(byte[] bytes, string type)
    {
        try
        {
            _ = JsonSerializer.Deserialize(bytes, Registered.Codec.Options.GetTypeInfo(
                Registered.Codec.ResolveType(type) ?? throw new JsonException($"{type} is not loaded here.")));
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The store asked about a payload type the session has not bound the payload to yet (never leaves the session).</summary>
    const string UnboundContract = "signal_contract_unbound";

    public async Task<WorkflowSignalResult> SignalWorkflowAsync(ManagementCaller caller, Guid? runId, WorkflowSignalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Identifiers.IsName(request.EventName ?? "") || !Identifiers.IsKey(request.MessageId ?? "")
            || (request.CorrelationId is not null && !Identifiers.IsKey(request.CorrelationId)))
        {
            throw new ManagementValidationException("invalid_request", "A signal needs a valid event name and message ID.");
        }

        var bytes = Encoding.UTF8.GetBytes(request.Payload?.ToJsonString() ?? "null");
        if (bytes.Length > WorkflowValues.MaxSignalBytes)
        {
            throw new ManagementValidationException("payload_too_large", "A signal payload is at most 64 KiB.");
        }

        var id = runId;
        if (id is null)
        {
            if (request.Name is null || request.BusinessId is null)
            {
                throw new ManagementValidationException("invalid_request", "Signal by business ID needs the workflow name and business ID.");
            }

            Require(caller, P.WorkflowsRead);
            await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
            id = await Read(() => Wf.FindByBusinessIdAsync(request.Name, request.BusinessId, cancellationToken), cancellationToken).ConfigureAwait(false)
                ?? throw new ManagementNotFoundException(RunwickErrorCodes.WorkflowNotFound, "Not found.");
        }

        await HeadAsync(caller, id.Value, cancellationToken, P.WorkflowsSignal).ConfigureAwait(false);
        SignalDisposition? disposition;
        try
        {
            using (WorkflowTelemetry.Scope(WorkflowTelemetry.SignalSpan, runId: id.Value))
            {
                // The wait binding (and the revision the caller saw) and the payload contract are decided in the store's signal
                // transaction (24 §17.4): a resend of a stored message is a duplicate before either is checked. Binding runs application
                // code (a payload constructor), so it never runs inside that transaction: the store reads the answer for the type it picks,
                // and for a type not bound yet the attempt stores nothing; the payload is bound to it here and the signal sent again.
                var binds = new Dictionary<string, bool>(StringComparer.Ordinal);
                while (true)
                {
                    string? unbound = null;
                    try
                    {
                        // Release before binding application types, which may reenter the producer.
                        using var lease = await AdmitWorkflowAsync(cancellationToken).ConfigureAwait(false);
                        disposition = await Wf.SignalAsync(id.Value, request.EventName!, request.CorrelationId, request.MessageId!, bytes, cancellationToken,
                            request.WaitId, request.WaitId is null ? null : request.ExpectedRevision,
                            type => binds.TryGetValue(type, out var ok) ? ok : throw new WorkflowException(UnboundContract, unbound = type)).ConfigureAwait(false);
                        break;
                    }
                    catch (WorkflowException ex) when (ex.Code == UnboundContract && unbound is not null)
                    {
                        binds[unbound] = Binds(bytes, unbound); // each pass binds a new type: the loop ends once the store picks a known one
                    }
                }
            }

            WorkflowTelemetry.Signal(disposition);
        }
        catch (WorkflowException ex) when (ex.Code == IWorkflowStore.SignalTypeMismatch)
        {
            WorkflowTelemetry.SignalRejected();
            throw new ManagementValidationException(ex.Code, ex.Message);
        }
        catch (WorkflowException ex)
        {
            WorkflowTelemetry.SignalRejected();
            throw new ManagementConflictException(ex.Code, ex.Message);
        }
        catch (StoreNotAppliedException ex)
        {
            throw new StoreUnavailableException($"The signal was not applied ({ex.Code}).", ex);
        }

        return disposition is { } d
            ? new WorkflowSignalResult(id.Value, request.MessageId!, d switch
            {
                SignalDisposition.Accepted => "accepted",
                SignalDisposition.Duplicate => "duplicate",
                SignalDisposition.RunClosed => "run_closed",
                SignalDisposition.InboxFull => "inbox_full",
                _ => "retired",
            })
            : throw new ManagementNotFoundException(RunwickErrorCodes.WorkflowNotFound, "Not found.");
    }

    public Task<WorkflowCommandResult> ControlWorkflowAsync(ManagementCaller caller, Guid runId, string action, WorkflowControlRequest request,
        CancellationToken cancellationToken = default) => ControlAsync(caller, runId, action, request, bulk: false, cancellationToken);

    /// <summary>One command; <paramref name="bulk"/> also needs <c>Workflows.Bulk</c> on the run's queue (24 §17.1).</summary>
    async Task<WorkflowCommandResult> ControlAsync(ManagementCaller caller, Guid runId, string action, WorkflowControlRequest request, bool bulk,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ManagementText.Reason(request.Reason);
        var permission = Permission(action);
        if (action is "rerun" or "fork" or "edit-and-rerun" or "compensate" && !request.Acknowledge)
        {
            throw new ManagementValidationException("acknowledgment_required", $"A {action} needs the preview acknowledged (acknowledge: true).");
        }

        if (action is "supply-result" or "rerun" or "compensate" && string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new ManagementValidationException("reason_required", $"A {action} needs a reason.");
        }

        if (request.StopBefore is { } target && (action != "pause" || bulk || !StepStop.IsValidTarget(target)))
        {
            throw new ManagementValidationException("invalid_request", "Choose a step name for a single pause request.");
        }

        if (action is "retry" or "supply-result" or "rerun" or "fork" && string.IsNullOrEmpty(request.StepId))
        {
            throw new ManagementValidationException("invalid_request", "stepId is required.");
        }

        string[] grants = bulk ? [permission, P.WorkflowsBulk] : [permission];
        var head = await HeadAsync(caller, runId, cancellationToken, grants).ConfigureAwait(false);
        if (action is "fork" or "edit-and-rerun")
        {
            RequireStartOnDestination(caller);
        }

        using var lease = await AdmitWorkflowAsync(cancellationToken).ConfigureAwait(false);
        var seed = await SeedAsync(request.CommandId, Operations.AdministrativeLifetime, cancellationToken).ConfigureAwait(false);
        var command = new WorkflowCommand(seed.CommandId, runId, request.ExpectedRevision, Actor(caller, request.Reason), request.ExpectedGeneration)
        {
            NotAfter = seed.NotAfter,
        };
        StoreReply<WorkflowControlResult> reply;
        try
        {
            reply = action switch
            {
                "pause" when request.StopBefore is { } name => await Control.StopBeforeAsync(command, name, cancellationToken).ConfigureAwait(false),
                "pause" => await Control.PauseAsync(command, cancellationToken).ConfigureAwait(false),
                "resume" => await Control.ResumeAsync(command, cancellationToken).ConfigureAwait(false),
                "cancel" => await Control.CancelAsync(command, cancellationToken).ConfigureAwait(false),
                "wake" => await Control.WakeAsync(command, request.WaitId ?? throw new ManagementValidationException("invalid_request", "waitId is required."),
                    cancellationToken).ConfigureAwait(false),
                "retry" => await Control.RetryStepAsync(command, request.StepId!, cancellationToken).ConfigureAwait(false),
                "supply-result" => await Control.SupplyResultAsync(command, request.StepId!, request.Value?.ToJsonString() ?? "null", cancellationToken)
                    .ConfigureAwait(false),
                "rerun" => await Control.RerunAsync(command, request.StepId!, cancellationToken).ConfigureAwait(false),
                "fork" => await Control.ForkAsync(command, request.StepId!, request.BusinessId, cancellationToken).ConfigureAwait(false),
                "edit-and-rerun" => await Control.EditAndRerunAsync(command, EditInput(head, request.Input), request.BusinessId, cancellationToken)
                    .ConfigureAwait(false),
                _ => await Control.CompensateAsync(command, request.Steps ?? [], cancellationToken).ConfigureAwait(false),
            };
        }
        catch (StoreOutcomeUnknownException ex)
        {
            throw new ControlOutcomeUnknownException(ex.CommandId, ex);
        }
        catch (StoreNotAppliedException ex)
        {
            throw new StoreUnavailableException($"The workflow command was not applied ({ex.Code}).", ex);
        }

        return Result(reply, runId, seed.CommandId, request.ExpectedGeneration);
    }

    object EditInput(WorkflowRunHead head, JsonNode? input)
    {
        var definition = Registered.Find(head.Name, head.Version)
            ?? throw new ManagementValidationException(RunwickErrorCodes.WorkflowNotRegistered, "The run's workflow version is not registered on this host.");
        try
        {
            return Bind(input, definition.InputType);
        }
        catch (ArgumentException ex)
        {
            throw new ManagementValidationException("invalid_input", ex.Message);
        }
    }

    /// <summary>A store reply as the API's answer (16 §4): not-found and invalid requests throw; state and position refusals are codes.</summary>
    static WorkflowCommandResult Result(StoreReply<WorkflowControlResult> reply, Guid runId, Guid commandId, int? expectedGeneration)
    {
        if (reply.Value is { } v)
        {
            return new WorkflowCommandResult(true, null, v.RunId, commandId, v.Revision, v.Generation, v.State, v.Effect, v.NewRunId, reply.Replayed);
        }

        var code = reply.Error?.Code ?? "rejected";
        switch (reply.Status)
        {
            case StoreStatus.NotFound when code == RunwickErrorCodes.WorkflowNotFound:
                throw new ManagementNotFoundException(code, "Not found.");
            case StoreStatus.NotFound:
                throw new ManagementNotFoundException(code, reply.Error?.Detail ?? "Not found.");
            case StoreStatus.InvalidRequest:
                throw new ManagementValidationException(code, reply.Error?.Detail ?? "The request is not valid.");
            case StoreStatus.InvalidState when code == "detail_expired":
                throw new ManagementDetailExpiredException(runId, workflow: true);
            case StoreStatus.CommandExpired:
                throw new StoreUnavailableException("The command expired before it applied.");
        }

        int? actualGeneration = reply.Error?.Detail is { } d && d.StartsWith("actual=", StringComparison.Ordinal)
            && int.TryParse(d[7..].Split('/')[0], CultureInfo.InvariantCulture, out var g) ? g : null;
        code = code switch
        {
            "revision_conflict" when actualGeneration is { } actual && expectedGeneration is { } expected && actual != expected => "stale_generation",
            "revision_conflict" => "stale_revision",
            _ => code,
        };
        return new WorkflowCommandResult(false, code, runId, commandId, reply.Error?.ActualRevision, actualGeneration, null, null, null, false);
    }

    public async Task<IReadOnlyList<WorkflowBulkResult>> BulkWorkflowsAsync(ManagementCaller caller, IReadOnlyList<WorkflowBulkTarget> items, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        Bounded(caller, items);
        ManagementText.Reason(reason);
        var results = new List<WorkflowBulkResult>(items.Count);
        foreach (var item in items)
        {
            // A cancelled request stops between items: what applied keeps its answer, the rest is not attempted (resend them by ID).
            if (cancellationToken.IsCancellationRequested)
            {
                results.Add(new WorkflowBulkResult(item.RunId, "not_attempted", "not_attempted", null));
                continue;
            }

            try
            {
                var r = await ControlAsync(caller, item.RunId, item.Action, new WorkflowControlRequest(item.CommandId, item.ExpectedRevision,
                    item.ExpectedGeneration, reason) { StepId = item.StepId }, bulk: true, cancellationToken).ConfigureAwait(false);
                results.Add(new WorkflowBulkResult(item.RunId, !r.Succeeded ? "rejected" : r.Effect is "cancel_requested" or "pause_requested" ? "accepted" : "applied",
                    r.Code, r));
            }
            catch (ManagementNotFoundException)
            {
                results.Add(new WorkflowBulkResult(item.RunId, "not_found", "not_found", null));
            }
            catch (ManagementDeniedException)
            {
                results.Add(new WorkflowBulkResult(item.RunId, "forbidden", "forbidden", null));
            }
            catch (ManagementValidationException ex)
            {
                results.Add(new WorkflowBulkResult(item.RunId, "rejected", ex.Code, null));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                results.Add(new WorkflowBulkResult(item.RunId, "unavailable", RunwickErrorCodes.OutcomeUnknown, null));
            }
            catch (RunwickException ex) when (ex is StoreUnavailableException or ControlOutcomeUnknownException or ManagementQueryBudgetException
                or ManagementUnavailableException)
            {
                results.Add(new WorkflowBulkResult(item.RunId, "unavailable", ex.Code, null));
            }
        }

        return results;
    }

    // ------------------------------------------------------------------ reveal (16 §3)

    public async Task<RevealedWorkflowValue> RevealWorkflowAsync(ManagementCaller caller, Guid runId, bool error, WorkflowRevealRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ManagementText.Reason(request.Reason);
        var target = request.Target switch
        {
            "input" or "result" or "event" when !error => request.Target,
            "error" or "cleanup" or "compensation" when error => request.Target,
            "step" => "step:" + (request.StepId ?? throw new ManagementValidationException("invalid_request", "stepId is required.")),
            "wait" => "wait:" + (request.WaitId ?? throw new ManagementValidationException("invalid_request", "waitId is required.")),
            _ => throw new ManagementValidationException("invalid_request", "Unknown reveal target."),
        };
        if (request.Target == "event")
        {
            target = "event:" + (request.Seq ?? throw new ManagementValidationException("invalid_request", "seq is required.")).ToString(CultureInfo.InvariantCulture);
        }

        var permission = error ? P.WorkflowsReadError : P.WorkflowsReadPayload;
        await HeadAsync(caller, runId, cancellationToken, permission).ConfigureAwait(false);
        var operation = error ? "RevealError" : "RevealPayload";
        string status;
        try
        {
            // The audit row first: if it does not commit, nothing is read and nothing is returned (MGMT-09).
            status = await Wf.AuditDisclosureAsync(Guid.CreateVersion7(), runId, operation, target, Actor(caller, request.Reason), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StoreNotAppliedException or StoreOutcomeUnknownException)
        {
            throw new StoreUnavailableException("The disclosure was not recorded.", ex);
        }

        switch (status)
        {
            case "not_found":
                throw new ManagementNotFoundException(RunwickErrorCodes.WorkflowNotFound, "Not found.");
            case "detail_expired":
                throw new ManagementDetailExpiredException(runId, workflow: true);
        }

        Telemetry.RunwickLog.ManagementDisclosure(runtime.Logger, operation, "workflow", runId, Guid.Empty);
        var run = await RunAsync(caller, runId, detail: true, cancellationToken, WorkflowProjection.Full).ConfigureAwait(false);
        byte[]? bytes = null;
        string? text = null;
        var found = true;
        switch (request.Target)
        {
            case "input": bytes = run.Input; break;
            case "result": bytes = run.Result; break;
            case "error": text = run.ErrorMessage; break;
            case "cleanup": text = run.CleanupError; break;
            case "compensation": text = run.CompensationError; break;
            case "event":
                var message = run.Inbox.FirstOrDefault(m => m.Seq == request.Seq);
                (found, bytes) = (message is not null, message?.Payload);
                break;
            case "step":
                var step = run.Steps.FirstOrDefault(s => s.StepId == request.StepId);
                (found, bytes, text) = (step is not null, error ? null : step?.Result, error ? step?.ErrorMessage : null);
                break;
            default:
                var wait = run.Waits.FirstOrDefault(w => w.WaitId == request.WaitId);
                (found, bytes, text) = (wait is not null, error ? null : wait?.Result, error ? wait?.ErrorMessage : null);
                break;
        }

        return found
            ? new RevealedWorkflowValue(runId, target, bytes is null ? null : JsonNode.Parse(bytes), text)
            : throw new ManagementNotFoundException("not_found", "Not found.");
    }
}
