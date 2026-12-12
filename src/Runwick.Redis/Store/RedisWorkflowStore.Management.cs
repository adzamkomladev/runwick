using System.Globalization;
using System.Text.Json.Nodes;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using StackExchange.Redis;

namespace Runwick.Redis.Store;

/// <summary>
/// Management reads of workflow runs (24 §17) on Redis: read scripts only (<c>wf_read.lua</c>), nothing guarded or written. The
/// disclosure audit and detail expiry are commits (<c>wf_commit.lua</c>) like every transition.
/// </summary>
internal sealed partial class RedisWorkflowStore
{
    const int ScanPage = 500;

    // shortcut: Redis keeps no run index by time, queue or state, so lists, counts and retention scan wf:runs; past this many runs a
    // read answers query_budget_exceeded. A sorted (created_at) index per application would bound it like the SQL stores' indexes.
    internal const int MaxScannedRuns = 20_000;

    static WorkflowRunHead HeadOf(Guid id, WfRunDoc d) => new(id, d.Name, d.Version, d.Queue, d.BusinessId, d.PriorState ?? d.State, d.Revision,
        d.Generation, d.PausedAt is not null, d.ErrorCode, d.AbandonReason, d.CleanupState, d.CompensationState, d.CreatedAt, d.UpdatedAt, d.CompletedAt,
        d.DeadlineAt, d.DetailExpiredAt, d.ParentRun, d.PredecessorRun, d.SuccessorRun, d.SourceRun, d.SourceKind, d.SourceStep, d.ChainDepth);

    /// <summary>The docs of the given runs (or of every run of this application), in one read per page.</summary>
    async Task<List<(Guid Id, WfRunDoc Doc)>> DocsAsync(Wx wx, IReadOnlyList<Guid>? ids)
    {
        var found = new List<(Guid, WfRunDoc)>();
        async Task Load(IReadOnlyList<Guid> page)
        {
            var docs = await ReadAsync(wx, [.. page.Select(id => ("G", RunKey(id), "doc", ""))]).ConfigureAwait(false);
            for (var i = 0; i < page.Count; i++)
            {
                if (!docs[i].IsNull && Dec<WfRunDoc>((RedisValue)docs[i]) is { } d && d.Application == App)
                {
                    found.Add((page[i], d));
                }
            }
        }

        if (ids is not null)
        {
            foreach (var chunk in ids.Distinct().Chunk(ScanPage))
            {
                await Load(chunk).ConfigureAwait(false);
            }

            return found;
        }

        var from = "";
        var scanned = 0;
        while (true)
        {
            var members = (RedisResult[])(await ReadAsync(wx, [("L", Runs, from, ScanPage.ToString(CultureInfo.InvariantCulture))]).ConfigureAwait(false))[0]!;
            if (members.Length == 0)
            {
                return found;
            }

            scanned += members.Length;
            if (scanned > MaxScannedRuns)
            {
                throw new StoreNotAppliedException("statement_timeout");
            }

            from = (string)members[^1]!;
            await Load([.. members.Select(m => Guid.ParseExact((string)m!, "N"))]).ConfigureAwait(false);
        }
    }

    async Task<List<WorkflowRunHead>> MatchAsync(WorkflowRunFilter f, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var heads = (await DocsAsync(wx, f.RunIds).ConfigureAwait(false)).Select(x => HeadOf(x.Id, x.Doc)).Where(h =>
            (f.Queues is null || f.Queues.Contains(h.Queue, StringComparer.Ordinal)) && (f.Queue is null || h.Queue == f.Queue)
            && (f.Name is null || h.Name == f.Name) && (f.Version is null || h.Version == f.Version) && (f.State is null || h.State == f.State)
            && (f.AttentionCode is null || h.ErrorCode == f.AttentionCode) && (f.From is null || h.CreatedAt >= f.From) && (f.To is null || h.CreatedAt <= f.To))
            .ToList();
        if (f.WaitKind is { } kind && heads.Count > 0)
        {
            var open = new HashSet<Guid>();
            foreach (var chunk in heads.Chunk(100))
            {
                var waits = await ReadAsync(wx, [.. chunk.Select(h => ("H", Sub(h.RunId, 'w'), "", ""))]).ConfigureAwait(false);
                for (var i = 0; i < chunk.Length; i++)
                {
                    if (Hash(waits[i]).Values.Select(v => Dec<WfWait>(v)).Any(w => w.State == "open" && w.Kind == kind))
                    {
                        open.Add(chunk[i].RunId);
                    }
                }
            }

            heads.RemoveAll(h => !open.Contains(h.RunId));
        }

        return heads;
    }

    public async Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit,
        CancellationToken ct)
    {
        var heads = await MatchAsync(filter, ct).ConfigureAwait(false);
        return [.. heads.Where(h => after is not { } a || h.CreatedAt < a.CreatedAt || (h.CreatedAt == a.CreatedAt && h.RunId.CompareTo(a.RunId) < 0))
            .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.RunId).Take(limit)];
    }

    public async Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct) =>
        [.. (await MatchAsync(filter, ct).ConfigureAwait(false)).GroupBy(h => (h.Name, h.Version, h.Queue, h.State, h.ErrorCode))
            .Select(g => new WorkflowCountCell(g.Key.Name, g.Key.Version, g.Key.Queue, g.Key.State, g.Key.ErrorCode, g.Count(), g.Min(h => h.CreatedAt)))];

    public async Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var a = await ReadAsync(wx, [("H", RunKey(runId), "", ""), .. "stwiaxh".Select(p => ("H", Sub(runId, p), "", ""))]).ConfigureAwait(false);
        var head = Hash(a[0]);
        if (!head.TryGetValue("doc", out var docValue) || Dec<WfRunDoc>(docValue) is not { } d || d.Application != App)
        {
            return null;
        }

        var steps = Hash(a[1]).Values.Select(v => Dec<WfStep>(v)).Select(s => new WorkflowStepRow(s.StepId, s.Ordinal, s.Kind, s.Name, s.Key, s.Occurrence,
            s.State, s.Result, s.ErrorCode, s.ErrorMessage, s.Attempts, s.Generation, s.CreatedAt, s.CompletedAt, s.ResultType))
            .OrderBy(s => s.Ordinal).ThenBy(s => s.StepId, StringComparer.Ordinal).ToList();
        var attempts = Hash(a[2]).Select(kv => (Step: kv.Key[..kv.Key.LastIndexOf('|')], Attempt: Dec<StepAttempt>(kv.Value)))
            .Select(x => new WorkflowAttemptRow(x.Step, x.Attempt.Attempt, x.Attempt.StartedAt, x.Attempt.EndedAt, x.Attempt.Outcome, x.Attempt.ErrorCode))
            .OrderBy(x => x.StartedAt).ThenBy(x => x.StepId, StringComparer.Ordinal).ThenBy(x => x.Attempt).ToList();
        var waits = Hash(a[3]).Values.Select(v => Dec<WfWait>(v)).Select(w => new WorkflowWaitRow(w.WaitId, w.Kind, w.EventName, w.DueAt, w.State, w.ChildId,
            w.Result, w.ErrorCode, w.ErrorMessage, w.CreatedAt, w.ResolvedAt, w.GroupId)).OrderBy(w => w.CreatedAt).ThenBy(w => w.WaitId, StringComparer.Ordinal)
            .ToList();
        var inbox = Hash(a[4]).Where(kv => !kv.Key.StartsWith("m:", StringComparison.Ordinal)).Select(kv => Dec<WfMessage>(kv.Value))
            .Select(m => new WorkflowInboxRow(m.Seq, m.EventName, m.MessageId, m.Payload, m.AcceptedAt, m.ConsumedBy)).OrderBy(m => m.Seq).ToList();
        var attributes = Hash(a[5]).ToDictionary(kv => kv.Key, kv => (string)kv.Value!, StringComparer.Ordinal);
        var superseded = Hash(a[6]).Select(kv =>
        {
            var x = Dec<WfSuperseded>(kv.Value);
            var data = JsonNode.Parse(x.Data);
            return new WorkflowSupersededRow(Guid.ParseExact(kv.Key[..32], "N"), x.Kind, x.RecordId, x.Generation, (string?)data?["Name"], (string?)data?["State"],
                x.Attempts, x.SupersededAt);
        }).OrderBy(x => x.SupersededAt).ThenBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.RecordId, StringComparer.Ordinal).ToList();
        var history = Hash(a[7]).Select(kv =>
        {
            var o = JsonNode.Parse((string)kv.Value!)!.AsObject();
            return new WorkflowHistoryRow(Guid.ParseExact(kv.Key, "N"), (string)o["operation"]!, (string)o["actorSubject"]!, (string?)o["actorDisplay"],
                (string)o["actorScheme"]!, (string?)o["reason"], (long)o["expectedRevision"]!, (long)o["resultingRevision"]!, (int)o["generation"]!,
                o["details"]?.ToJsonString() ?? "{}", DateTimeOffset.Parse((string)o["occurredAt"]!, CultureInfo.InvariantCulture));
        }).OrderBy(h => h.ResultingRevision).ThenBy(h => h.CommandId).ToList();
        return new WorkflowRunRead(HeadOf(runId, d), head.TryGetValue("input", out var input) ? (byte[])input! : [], d.Result, d.ErrorMessage, d.CleanupError,
            d.CompensationError, attributes, steps, attempts, waits, inbox, superseded, history, wx.Now);
    }

    public async Task<Guid?> FindByBusinessIdAsync(string name, string businessId, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var a = await ReadAsync(new Wx(ct), [("G", Bindings, BindField(name, businessId), "")]).ConfigureAwait(false);
        return a[0].IsNull ? null : Dec<WfBinding>((RedisValue)a[0]).RunId;
    }

    public Task<string> AuditDisclosureAsync(Guid commandId, Guid runId, string operation, string target, ControlActor actor, CancellationToken ct)
    {
        if (RedisStore.ControlValidateActor(actor) is { } invalid)
        {
            throw new ArgumentException(invalid, nameof(actor));
        }

        // The run's cas guards the commit: a detail expiry in between refuses it and the decision is made again (MGMT-09).
        return Do("WorkflowDisclosure", async wx =>
        {
            if (await ReadRunAsync(wx, runId, Parts.None).ConfigureAwait(false) is not { } run || run.Doc.Application != App)
            {
                return "not_found";
            }

            if (run.Doc.DetailExpiredAt is not null)
            {
                return "detail_expired";
            }

            wx.Audit(operation, new JsonObject
            {
                ["actor"] = new JsonObject { ["subject"] = actor.Subject, ["display"] = actor.Display, ["scheme"] = actor.Scheme, ["reason"] = actor.Reason },
                ["targetKind"] = "workflow", ["targetId"] = runId.ToString("D"), ["details"] = new JsonObject { ["target"] = target },
            });
            return "disclosed";
        }, ct, lane: RxLane.Background);
    }

    /// <summary>
    /// Workflow detail expiry (24 §17.6), run from the job detail retention classes (<see cref="RedisStore"/> calls it after their
    /// batch): as the SQL stores, the oldest finished runs past the class horizon lose their values and records; the run's doc,
    /// attributes and binding stay. Each run is its own guarded commit.
    /// </summary>
    internal async Task<int> ExpireDetailAsync(bool completed, int rows, CancellationToken ct)
    {
        var policy = (await store.GetRetentionAsync(App, ct).ConfigureAwait(false)).Value.Policy.Policy;
        if ((completed ? policy.CompletedDetail : policy.FailedDetail) is not { } horizon)
        {
            return 0;
        }

        string[] states = completed ? ["completed", "cancelled", "continued"] : ["failed", "timed_out"];
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var all = (await DocsAsync(wx, null).ConfigureAwait(false)).ToDictionary(x => x.Id, x => x.Doc);
        var cutoff = wx.Now - horizon;
        bool Eligible(WfRunDoc d) => d.DetailExpiredAt is null && d.CompletedAt is { } at && at < cutoff && states.Contains(d.State) && d.PausedAt is null
            && !d.Compensating && (d.ParentRun is not { } p || !all.TryGetValue(p, out var parent) || parent.CompletedAt is not null)
            && (d.SuccessorRun is not { } s || (all.TryGetValue(s, out var next) && next.DetailExpiredAt is not null));
        var expired = 0;
        foreach (var (id, _) in all.Where(x => Eligible(x.Value)).OrderBy(x => x.Value.CompletedAt).Take(rows))
        {
            expired += await Do("WorkflowExpireDetail", async t =>
            {
                if (await ReadRunAsync(t, id, Parts.None).ConfigureAwait(false) is not { } run || !Eligible(run.Doc))
                {
                    return 0;
                }

                var d = run.Doc;
                (d.Result, d.ErrorMessage, d.CleanupError, d.CompensationError, d.CompensationSteps, d.DetailExpiredAt) = (null, null, null, null, null, t.Now);
                Touch(run);
                t.HSet(RunKey(id), "input", Array.Empty<byte>());
                foreach (var part in "stwixh")
                {
                    t.Write("D", Sub(id, part), RedisValue.EmptyString, RedisValue.EmptyString);
                }

                return 1;
            }, ct, lane: RxLane.Background).ConfigureAwait(false);
        }

        return expired;
    }
}
