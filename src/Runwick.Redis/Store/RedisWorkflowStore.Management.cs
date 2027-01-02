using System.Globalization;
using System.Text;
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
    const int ScanPage = 200;

    /// <summary>
    /// The most index members one read walks before it answers <c>query_budget_exceeded</c> (as a SQL statement timeout would): a
    /// filter the indexes cannot answer (an open wait kind, a sparse attention code across a huge cell) is bounded, not unbounded.
    /// </summary>
    internal const int MaxScannedRuns = 20_000;

    // ------------------------------------------------------------------ bounded sorted indexes (24 §16.5), all lexical (score 0)
    //   wf:ix:c                       every run, newest first: inverted created ticks | run
    //   wf:ix:k:<cell>, wf:ix:cells   the same members per (name, version, queue, state, attention code) cell, and the cell registry
    //   wf:ix:act                     ready and running runs (the recovery sweep)
    //   wf:ix:dl                      open runs with an unlatched deadline: deadline ticks | run
    //   wf:ix:done                    finished runs whose detail is kept: completed ticks | run (retention)
    //   wf:ix:since:<queue>:<state>   ready and needs-attention runs: updated ticks | run (the oldest-age gauge)
    //   wf:ix:due                     waiting runs: earliest open due ticks | queue | run (the overdue gauge)
    //   wf:ix:timers                  individual timers of waiting runs: due ticks | run | wait (recovery)

    const string IxTimers = "wf:ix:timers";
    const string IxCreated = "wf:ix:c", IxCells = "wf:ix:cells", IxActive = "wf:ix:act", IxDeadline = "wf:ix:dl", IxDone = "wf:ix:done", IxDue = "wf:ix:due";

    static string IxCell(string cell) => "wf:ix:k:" + cell;

    static string IxSince(string queue, string state) => "wf:ix:since:" + queue + ":" + state;

    static string T19(DateTimeOffset t) => t.UtcTicks.ToString("D19", CultureInfo.InvariantCulture);

    static string Inv(DateTimeOffset t) => (DateTimeOffset.MaxValue.UtcTicks - t.UtcTicks).ToString("D19", CultureInfo.InvariantCulture);

    static DateTimeOffset FromT19(string member) => new(long.Parse(member.AsSpan(0, 19), CultureInfo.InvariantCulture), TimeSpan.Zero);

    static string Part(string? value) => value is null ? "-" : Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture) + ":" + value;

    static string Cell(WfRunDoc d) =>
        Part(d.Name) + Part(d.Version.ToString(CultureInfo.InvariantCulture)) + Part(d.Queue) + Part(d.PriorState ?? d.State) + Part(d.ErrorCode);

    /// <summary>The five parts of a cell: name, version, queue, state, attention code (null when none).</summary>
    static (string Name, int Version, string Queue, string State, string? Code) ParseCell(string cell)
    {
        var bytes = Encoding.UTF8.GetBytes(cell);
        var parts = new string?[5];
        var at = 0;
        for (var i = 0; i < 5; i++)
        {
            if (bytes[at] == (byte)'-')
            {
                at++;
                continue;
            }

            var colon = Array.IndexOf(bytes, (byte)':', at);
            var length = int.Parse(Encoding.UTF8.GetString(bytes, at, colon - at), CultureInfo.InvariantCulture);
            parts[i] = Encoding.UTF8.GetString(bytes, colon + 1, length);
            at = colon + 1 + length;
        }

        return (parts[0]!, int.Parse(parts[1]!, CultureInfo.InvariantCulture), parts[2]!, parts[3]!, parts[4]);
    }

    /// <summary>Every index member a run with this doc belongs to, as (key, member): a cell key may hold any character of an error code.</summary>
    static HashSet<(string Key, string Member)> IndexMembers(WfRun run)
    {
        var d = run.Doc;
        var hex = Hex(run.Id);
        var created = Inv(d.CreatedAt) + "|" + hex;
        var cell = Cell(d);
        var set = new HashSet<(string, string)> { (IxCreated, created), (IxCell(cell), created), (IxCells, cell) };
        if (d.State is "ready" or "running")
        {
            set.Add((IxActive, hex));
        }

        if (d.DeadlineAt is { } deadline && d.AbandonReason is null && !Closed(d))
        {
            set.Add((IxDeadline, T19(deadline) + "|" + hex));
        }

        if (d.CompletedAt is { } done && d.DetailExpiredAt is null && Terminal(d.State))
        {
            set.Add((IxDone, T19(done) + "|" + hex));
        }

        if (d.State is "ready" or "needs_attention")
        {
            set.Add((IxSince(d.Queue, d.State), T19(d.UpdatedAt) + "|" + hex));
        }

        if (d.State == "waiting" && d.NextDueAt is { } due)
        {
            set.Add((IxDue, T19(due) + "|" + d.Queue + "|" + hex));
            // Changes into and out of waiting load the wait set. Header-only
            // changes (e.g. pause) leave these members alone on both sides.
            foreach (var wait in run.Waits.Values)
            {
                if (wait is { State: "open", Kind: not "member", DueAt: { } at })
                {
                    set.Add((IxTimers, T19(at) + "|" + hex + "|" + wait.WaitId));
                }
            }
        }

        return set;
    }

    /// <summary>
    /// Moves a changed run's index members in the commit that writes its doc: removed members first, then added ones. The cell
    /// registry only grows (other runs may share a cell; an empty cell costs one ZCARD in a read).
    /// </summary>
    static void Reindex(Wx wx, WfRun run)
    {
        if (run.Doc.State != "waiting")
        {
            run.Doc.NextDueAt = null;
        }

        var now = IndexMembers(run);
        foreach (var (key, member) in run.Indexed.Where(m => !now.Contains(m) && m.Key != IxCells))
        {
            wx.ZRem(key, member);
        }

        foreach (var (key, member) in now.Where(m => !run.Indexed.Contains(m)))
        {
            wx.ZAdd(key, member);
        }

        run.Indexed = now;
    }

    static WorkflowRunHead HeadOf(Guid id, WfRunDoc d) => new(id, d.Name, d.Version, d.Queue, d.BusinessId, d.PriorState ?? d.State, d.Revision,
        d.Generation, d.PausedAt is not null, d.ErrorCode, d.AbandonReason, d.CleanupState, d.CompensationState, d.CreatedAt, d.UpdatedAt, d.CompletedAt,
        d.DeadlineAt, d.DetailExpiredAt, d.ParentRun, d.PredecessorRun, d.SuccessorRun, d.SourceRun, d.SourceKind, d.SourceStep, d.ChainDepth)
    {
        DueAt = d.State == "waiting" ? d.NextDueAt : null,
    };

    /// <summary>The docs of the given runs, in one read per page; runs of other applications and unknown runs are left out.</summary>
    async Task<List<(Guid Id, WfRunDoc Doc)>> DocsAsync(Wx wx, IEnumerable<Guid> ids)
    {
        var found = new List<(Guid, WfRunDoc)>();
        foreach (var page in ids.Distinct().Chunk(ScanPage))
        {
            var docs = await ReadAsync(wx, [.. page.Select(id => ("G", RunKey(id), "doc", ""))]).ConfigureAwait(false);
            for (var i = 0; i < page.Length; i++)
            {
                if (!docs[i].IsNull && Dec<WfRunDoc>((RedisValue)docs[i]) is { } d && d.Application == App)
                {
                    found.Add((page[i], d));
                }
            }
        }

        return found;
    }

    /// <summary>All registered cells (bounded by <see cref="MaxScannedRuns"/>), parsed.</summary>
    async Task<List<(string Cell, (string Name, int Version, string Queue, string State, string? Code) Parts)>> CellsAsync(Wx wx)
    {
        var members = (RedisResult[])(await ReadAsync(wx, [("Y", IxCells, Lex("-", "+"), (MaxScannedRuns + 1).ToString(CultureInfo.InvariantCulture))])
            .ConfigureAwait(false))[0]!;
        if (members.Length > MaxScannedRuns)
        {
            throw new StoreNotAppliedException("statement_timeout");
        }

        return [.. members.Select(m => (string)m!).Select(c => (c, ParseCell(c)))];
    }

    static bool CellMatches(WorkflowRunFilter f, (string Name, int Version, string Queue, string State, string? Code) c) =>
        (f.Queues is null || f.Queues.Contains(c.Queue, StringComparer.Ordinal)) && (f.Queue is null || c.Queue == f.Queue)
        && (f.Name is null || c.Name == f.Name) && (f.Version is null || c.Version == f.Version) && (f.State is null || c.State == f.State)
        && (f.AttentionCode is null || c.Code == f.AttentionCode);

    static bool NarrowsCells(WorkflowRunFilter f) =>
        f.Queues is not null || f.Queue is not null || f.Name is not null || f.Version is not null || f.State is not null || f.AttentionCode is not null;

    /// <summary>The created-order index range of the filter's window: inverted ticks, so <c>To</c> is the low bound and <c>From</c> the high one.</summary>
    static (string Lo, string Hi) Window(WorkflowRunFilter f, DateTimeOffset? before)
    {
        string? lo = null;
        foreach (var t in new[] { f.To, before })
        {
            if (t is { } at && (lo is null || string.CompareOrdinal(Inv(at), lo) > 0))
            {
                lo = Inv(at);
            }
        }

        return (lo is null ? "-" : "[" + lo, f.From is { } from ? "(" + Inv(from.AddTicks(-1)) : "+");
    }

    /// <summary>
    /// The runs matching the filter, newest first, from the created-order indexes: one index, or a k-way merge of the matching cells,
    /// read in pages and filtered on the docs. Stops after <paramref name="limit"/> runs (and the rest of the last created tick, so
    /// equal times are ordered by run ID as on the SQL stores) or after <see cref="MaxScannedRuns"/> members (query_budget_exceeded).
    /// </summary>
    async Task<List<WorkflowRunHead>> MatchAsync(Wx wx, WorkflowRunFilter f, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit)
    {
        if (f.Attributes is { } attributes)
        {
            // The attribute index names the candidates; their docs then get every other filter, the queue scope first, before the limit.
            var ids = await AttributeRunsAsync(wx, attributes).ConfigureAwait(false);
            if (f.RunIds is not null)
            {
                ids.IntersectWith(f.RunIds);
            }

            f = f with { Attributes = null, RunIds = [.. ids] };
        }

        if (f.RunIds is not null)
        {
            var found = (await DocsAsync(wx, f.RunIds).ConfigureAwait(false)).Select(x => HeadOf(x.Id, x.Doc)).Where(h => Matches(f, h, after)).ToList();
            return [.. (await WithOpenWaitAsync(wx, f, found).ConfigureAwait(false)).OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.RunId)
                .Take(limit)];
        }

        var (lo, hi) = Window(f, after?.CreatedAt);
        var heads = new List<WorkflowRunHead>();
        var pending = new List<string>();
        var scanned = 0;
        string? boundary = null; // once the limit is reached, only members of the last created tick still count
        while (true)
        {
            // Read all matching cells at one revision and advance them through
            // the same lexical interval. A run can move to a newly registered
            // state between discovery and the read, or between two pages.
            var size = ScanPage;
            RedisResult[] pages;
            if (NarrowsCells(f))
            {
                (_, pages) = await ConsistentCellsAsync(wx, f, cells =>
                {
                    size = Math.Clamp(2_000 / Math.Max(1, cells.Count), 1, ScanPage);
                    return cells.Select(c => ("Y", IxCell(c.Cell), Lex(lo, hi), size.ToString(CultureInfo.InvariantCulture)));
                }).ConfigureAwait(false);
            }
            else
            {
                pages = await ReadAsync(wx, [("Y", IxCreated, Lex(lo, hi), size.ToString(CultureInfo.InvariantCulture))]).ConfigureAwait(false);
            }

            var ranges = pages.Select(p => (RedisResult[])p!).ToArray();
            // Charge even the overlapping suffixes. With many uneven cells
            // the same members may otherwise be fetched on every refill.
            scanned += ranges.Sum(p => p.Length);
            if (scanned > MaxScannedRuns)
            {
                throw new StoreNotAppliedException("statement_timeout");
            }

            // Only the prefix through the earliest full page is complete.
            // Never buffer its suffix across revisions: it may change cells.
            var through = ranges.Where(p => p.Length == size).Select(p => (string)p[^1]!).Min(StringComparer.Ordinal);
            foreach (var member in ranges.SelectMany(p => p).Select(m => (string)m!).Order(StringComparer.Ordinal))
            {
                if (through is not null && string.CompareOrdinal(member, through) > 0)
                {
                    break;
                }

                if (boundary is not null && !member.StartsWith(boundary, StringComparison.Ordinal))
                {
                    through = null;
                    break;
                }

                pending.Add(member);
                if (pending.Count >= Math.Clamp(2 * (limit - heads.Count), 10, ScanPage))
                {
                    await Flush().ConfigureAwait(false);
                    if (heads.Count >= limit)
                    {
                        boundary = member[..19];
                    }
                }
            }

            if (through is null)
            {
                break;
            }

            lo = "(" + through;
        }

        await Flush().ConfigureAwait(false);
        return [.. heads.OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.RunId).Take(limit)];

        async Task Flush()
        {
            if (pending.Count == 0)
            {
                return;
            }

            var docs = await DocsAsync(wx, pending.Select(m => Guid.ParseExact(m[20..], "N"))).ConfigureAwait(false);
            pending.Clear();
            heads.AddRange(await WithOpenWaitAsync(wx, f, [.. docs.Select(x => HeadOf(x.Id, x.Doc)).Where(h => Matches(f, h, after))]).ConfigureAwait(false));
        }
    }

    /// <summary>Of <paramref name="candidates"/>, those with an open wait of the filter's kind (all of them when it names none).</summary>
    async Task<List<WorkflowRunHead>> WithOpenWaitAsync(Wx wx, WorkflowRunFilter f, List<WorkflowRunHead> candidates)
    {
        if (f.WaitKind is not { } kind || candidates.Count == 0)
        {
            return candidates;
        }

        var kept = new List<WorkflowRunHead>();
        foreach (var page in candidates.Chunk(ScanPage))
        {
            var waits = await ReadAsync(wx, [.. page.Select(h => ("H", Sub(h.RunId, 'w'), "", ""))]).ConfigureAwait(false);
            kept.AddRange(page.Where((h, i) => Hash(waits[i]).Values.Select(v => Dec<WfWait>(v)).Any(w => w.State == "open" && w.Kind == kind)));
        }

        return kept;
    }

    /// <summary>
    /// The runs that carry every given attribute, from <c>wf:attrs</c> (24 §14.4): each pair's members read in pages and intersected,
    /// index only. More than <see cref="MaxScannedRuns"/> members in all answer <c>query_budget_exceeded</c>, never a partial set.
    /// </summary>
    async Task<HashSet<Guid>> AttributeRunsAsync(Wx wx, IReadOnlyDictionary<string, string> attributes)
    {
        HashSet<Guid>? found = null;
        var walked = 0;
        foreach (var (name, value) in attributes)
        {
            var prefix = AttrPrefix(name, value);
            var (lo, hi) = ("[" + prefix, "[" + prefix + "g"); // members are the prefix and 32 lowercase hex digits, all below 'g'
            var ids = new HashSet<Guid>();
            while (true)
            {
                var members = (RedisResult[])(await ReadAsync(wx, [("Y", AttrIndex, Lex(lo, hi), ScanPage.ToString(CultureInfo.InvariantCulture))])
                    .ConfigureAwait(false))[0]!;
                if ((walked += members.Length) > MaxScannedRuns)
                {
                    throw new StoreNotAppliedException("statement_timeout");
                }

                ids.UnionWith(members.Select(m => Guid.ParseExact(((string)m!)[prefix.Length..], "N")));
                if (members.Length < ScanPage)
                {
                    break;
                }

                lo = "(" + (string)members[^1]!;
            }

            found = found is null ? ids : [.. found.Where(ids.Contains)];
            if (found.Count == 0)
            {
                break;
            }
        }

        return found ?? [];
    }

    static bool Matches(WorkflowRunFilter f, WorkflowRunHead h, (DateTimeOffset CreatedAt, Guid RunId)? after) =>
        (f.Queues is null || f.Queues.Contains(h.Queue, StringComparer.Ordinal)) && (f.Queue is null || h.Queue == f.Queue)
        && (f.Name is null || h.Name == f.Name) && (f.Version is null || h.Version == f.Version) && (f.State is null || h.State == f.State)
        && (f.AttentionCode is null || h.ErrorCode == f.AttentionCode) && (f.From is null || h.CreatedAt >= f.From) && (f.To is null || h.CreatedAt <= f.To)
        && (f.DueBefore is null || (h.State == "waiting" && h.DueAt <= f.DueBefore))
        && (after is not { } a || h.CreatedAt < a.CreatedAt || (h.CreatedAt == a.CreatedAt && h.RunId.CompareTo(a.RunId) < 0));

    static readonly WorkflowRunFilter Unfiltered = new(null);

    public async Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit,
        CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        if (after is null && filter == Unfiltered && limit is > 0 and <= ScanPage)
        {
            // The common operator poll reads the index and just the requested
            // documents at the same revision, without a second network trip.
            var result = (await ReadAsync(wx, [("P", IxCreated, limit.ToString(CultureInfo.InvariantCulture), "")]).ConfigureAwait(false))[0];
            if (!result.IsNull)
            {
                var pairs = (RedisResult[])result!;
                var heads = new List<WorkflowRunHead>(pairs.Length / 2);
                for (var i = 0; i < pairs.Length; i += 2)
                {
                    var doc = Dec<WfRunDoc>((RedisValue)pairs[i + 1]);
                    if (doc.Application != App)
                    {
                        return await MatchAsync(wx, filter, after, limit).ConfigureAwait(false);
                    }

                    heads.Add(HeadOf(Guid.ParseExact((string)pairs[i]!, "N"), doc));
                }

                return [.. heads.OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.RunId)];
            }
        }

        return await MatchAsync(wx, filter, after, limit).ConfigureAwait(false);
    }

    /// <summary>
    /// Exact counts per cell from the cell indexes: a cardinality (or, with a creation window, a lexical count) and the cell's oldest
    /// member, two commands per cell and no doc read. A wait-kind or run-ID filter counts the matching runs instead (bounded).
    /// </summary>
    public async Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        if (filter.WaitKind is not null || filter.RunIds is not null || filter.DueBefore is not null || filter.Attributes is not null)
        {
            return [.. (await MatchAsync(wx, filter, null, MaxScannedRuns).ConfigureAwait(false)).GroupBy(h => (h.Name, h.Version, h.Queue, h.State, h.ErrorCode))
                .Select(g => new WorkflowCountCell(g.Key.Name, g.Key.Version, g.Key.Queue, g.Key.State, g.Key.ErrorCode, g.Count(), g.Min(h => h.CreatedAt)))];
        }

        var (lo, hi) = Window(filter, null);
        var (cells, a) = await ConsistentCellsAsync(wx, filter,
            cs => cs.SelectMany(c => new[] { ("N", IxCell(c.Cell), Lex(lo, hi), ""), ("W", IxCell(c.Cell), Lex(lo, hi), "1") })).ConfigureAwait(false);
        var counts = new List<WorkflowCountCell>();
        for (var i = 0; i < cells.Count; i++)
        {
            var n = (long)a[2 * i];
            if (n > 0 && ((RedisResult[])a[(2 * i) + 1]!) is [var oldest])
            {
                var (name, version, queue, state, code) = cells[i].Parts;
                var created = new DateTimeOffset(DateTimeOffset.MaxValue.UtcTicks - long.Parse(((string)oldest!).AsSpan(0, 19), CultureInfo.InvariantCulture),
                    TimeSpan.Zero);
                counts.Add(new WorkflowCountCell(name, version, queue, state, code, n, created));
            }
        }

        return counts;
    }

    /// <summary>
    /// The cell registry and every matching cell's counts or ranges in one read script, so at one revision: a run moving between cells is
    /// seen once. A cell registered since the cells were listed (a run moved into a new one) is added and the read repeated; a
    /// registry that keeps growing answers <c>statement_timeout</c>, never a miscount (24 §17.2).
    /// </summary>
    async Task<(List<(string Cell, (string Name, int Version, string Queue, string State, string? Code) Parts)> Cells, RedisResult[] Results)>
        ConsistentCellsAsync(Wx wx, WorkflowRunFilter filter,
            Func<List<(string Cell, (string Name, int Version, string Queue, string State, string? Code) Parts)>, IEnumerable<(string, string, string, string)>> commands)
    {
        var cells = (await CellsAsync(wx).ConfigureAwait(false)).Where(c => CellMatches(filter, c.Parts)).ToList();
        for (var attempt = 0; ; attempt++)
        {
            List<(string, string, string, string)> read = [("Y", IxCells, Lex("-", "+"), (MaxScannedRuns + 1).ToString(CultureInfo.InvariantCulture)), .. commands(cells)];
            var a = await ReadAsync(wx, read).ConfigureAwait(false);
            var registry = ((RedisResult[])a[0]!).Select(m => (string)m!).ToList();
            if (registry.Count > MaxScannedRuns)
            {
                throw new StoreNotAppliedException("statement_timeout");
            }

            var known = cells.Select(c => c.Cell).ToHashSet(StringComparer.Ordinal);
            var added = registry.Where(c => !known.Contains(c)).Select(c => (c, ParseCell(c))).Where(c => CellMatches(filter, c.Item2)).ToList();
            if (added.Count == 0)
            {
                return (cells, a[1..]);
            }

            if (attempt >= 3)
            {
                throw new StoreNotAppliedException("statement_timeout");
            }

            cells.AddRange(added);
        }
    }

    /// <summary>
    /// Runs per creation bucket and state: one lexical count per matching cell and bucket on the cell indexes, no doc read. More
    /// than <see cref="MaxScannedRuns"/> counts answer <c>query_budget_exceeded</c>.
    /// </summary>
    public async Task<IReadOnlyList<(int Bucket, string State, long Runs)>> CountBucketsAsync(WorkflowRunFilter filter, TimeSpan bucket, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var (from, to) = (filter.From!.Value, filter.To!.Value);
        if (filter.Attributes is not null)
        {
            // An attribute filter has no per-cell index: its runs (bounded as a list) are counted per bucket from their creation times.
            return [.. (await MatchAsync(wx, filter with { WaitKind = null, DueBefore = null, RunIds = null }, null, MaxScannedRuns).ConfigureAwait(false))
                .GroupBy(h => ((int)Math.Floor((h.CreatedAt - from) / bucket), h.State)).Select(g => (g.Key.Item1, g.Key.State, (long)g.Count()))];
        }

        var buckets = (int)Math.Ceiling((to - from + TimeSpan.FromTicks(1)) / bucket);
        // As CountRunsAsync: the registry and every count in one read, so at one revision.
        var (cells, a) = await ConsistentCellsAsync(wx, filter, cs =>
        {
            if ((long)cs.Count * buckets > MaxScannedRuns)
            {
                throw new StoreNotAppliedException("statement_timeout");
            }

            return cs.SelectMany(c => Enumerable.Range(0, buckets).Select(i =>
            {
                var start = from + (bucket * i);
                var end = start + bucket - TimeSpan.FromTicks(1);
                var (lo, hi) = Window(filter with { From = start, To = end < to ? end : to }, null);
                return ("N", IxCell(c.Cell), Lex(lo, hi), "");
            }));
        }).ConfigureAwait(false);
        var counts = new Dictionary<(int, string), long>();
        for (var i = 0; i < a.Length; i++)
        {
            var (cell, b) = (cells[i / buckets], i % buckets);
            if ((long)a[i] is var n and > 0)
            {
                counts[(b, cell.Parts.State)] = counts.GetValueOrDefault((b, cell.Parts.State)) + n;
            }
        }

        return [.. counts.Select(c => (c.Key.Item1, c.Key.Item2, c.Value))];
    }

    /// <summary>
    /// The workflow gauges' snapshot (24 §19.2): active-state cell cardinalities, the first member of each queue's ready and
    /// needs-attention age index, and the overdue index up to the cutoff. Index reads only.
    /// </summary>
    public async Task<WorkflowSample> SampleAsync(TimeSpan overdueAfter, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var cells = (await CellsAsync(wx).ConfigureAwait(false)).Where(c => WorkflowSample.ActiveStates.Contains(c.Parts.State)).ToList();
        var runs = new Dictionary<(string, string), long>();
        foreach (var chunk in cells.Chunk(100))
        {
            var a = await ReadAsync(wx, [.. chunk.Select(c => ("C", IxCell(c.Cell), "", ""))]).ConfigureAwait(false);
            for (var i = 0; i < chunk.Length; i++)
            {
                var key = (chunk[i].Parts.Queue, chunk[i].Parts.State);
                runs[key] = Math.Min(WorkflowSample.MaxCount, runs.GetValueOrDefault(key) + (long)a[i]);
            }
        }

        var queues = cells.Select(c => c.Parts.Queue).Distinct(StringComparer.Ordinal).ToList();
        string[] aged = ["ready", "needs_attention"];
        var oldest = new List<(string, string, DateTimeOffset)>();
        foreach (var chunk in queues.SelectMany(q => aged.Select(st => (Queue: q, State: st))).Chunk(100))
        {
            var a = await ReadAsync(wx, [.. chunk.Select(x => ("Y", IxSince(x.Queue, x.State), Lex("-", "+"), "1"))]).ConfigureAwait(false);
            for (var i = 0; i < chunk.Length; i++)
            {
                if ((RedisResult[])a[i]! is [var first])
                {
                    oldest.Add((chunk[i].Queue, chunk[i].State, FromT19((string)first!)));
                }
            }
        }

        var due = (RedisResult[])(await ReadAsync(wx, [("Y", IxDue, Lex("-", "(" + T19(wx.Now - overdueAfter)), WorkflowSample.MaxCount.ToString(CultureInfo.InvariantCulture))])
            .ConfigureAwait(false))[0]!;
        var overdue = due.Select(m => ((string)m!).Split('|')[1]).GroupBy(q => q, StringComparer.Ordinal).Select(g => (g.Key, (long)g.Count())).ToList();
        return new WorkflowSample([.. runs.Where(r => r.Value > 0).Select(r => (r.Key.Item1, r.Key.Item2, r.Value))], oldest, overdue, wx.Now);
    }

    /// <summary>The head, ordered step page and reachable dependencies in one read script (24 §17.2).</summary>
    public async Task<WorkflowStepPage?> ReadStepsAsync(Guid runId, (int Ordinal, string StepId)? after, int limit, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var cursor = after is { } p ? (p.Ordinal + 1L).ToString("D10", CultureInfo.InvariantCulture) + "|" + p.StepId : "";
        var a = await ReadAsync(wx, [("M", RunKey(runId), "", ""), ("T", Sub(runId, 's'), cursor, limit.ToString(CultureInfo.InvariantCulture))])
            .ConfigureAwait(false);
        if (a[0].IsNull || Dec<WfRunDoc>((RedisValue)a[0]) is not { } d || d.Application != App)
        {
            return null;
        }

        var parts = (RedisResult[])a[1]!;
        var page = ((RedisResult[])parts[0]!).Select(v => Dec<WfStep>((RedisValue)v))
            .Select(s => new WorkflowStepRow(s.StepId, s.Ordinal, s.Kind, s.Name, s.Key, s.Occurrence, s.State, null, s.ErrorCode, s.ErrorMessage, s.Attempts,
                s.Generation, s.CreatedAt, s.CompletedAt, s.ResultType)
            { DependsOn = s.DependsOn, InheritedFrom = s.InheritedFrom, HasResult = s.HasResult || s.Result is not null }).ToList();
        var waits = ((RedisResult[])parts[2]!).Select(v => Dec<WfWait>((RedisValue)v)).ToDictionary(w => w.WaitId, w => w.DependsOn, StringComparer.Ordinal);
        return new WorkflowStepPage(HeadOf(runId, d), page, [.. ((RedisResult[])parts[1]!).Select(v => (string)v!)], waits, wx.Now);
    }

    static string HistoryField(long revision, Guid command) => revision.ToString("D19", CultureInfo.InvariantCulture) + "|" + command.ToString("N");

    /// <summary>Read the head and the requested history slice at one revision (24 §17.2).</summary>
    public async Task<WorkflowHistoryPage?> ReadHistoryAsync(Guid runId, (long Revision, Guid CommandId)? after, int limit, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var cursor = after is { } p ? HistoryField(p.Revision, p.CommandId) : "";
        var a = await ReadAsync(wx, [("M", RunKey(runId), "", ""), ("J", Sub(runId, 'h'), cursor, limit.ToString(CultureInfo.InvariantCulture))])
            .ConfigureAwait(false);
        if (a[0].IsNull || Dec<WfRunDoc>((RedisValue)a[0]) is not { } d || d.Application != App)
        {
            return null;
        }

        var items = (RedisResult[])a[1]!;
        var rows = new List<WorkflowHistoryRow>(items.Length / 2);
        for (var i = 0; i < items.Length; i += 2)
        {
            rows.Add(HistoryRow((string)items[i]!, (RedisValue)items[i + 1]));
        }

        return new WorkflowHistoryPage(HeadOf(runId, d), rows, wx.Now);
    }

    static WorkflowHistoryRow HistoryRow(string key, RedisValue value)
    {
        var o = JsonNode.Parse((string)value!)!.AsObject();
        return new WorkflowHistoryRow(Guid.ParseExact(key.AsSpan(20), "N"), (string)o["operation"]!, (string)o["actorSubject"]!, (string?)o["actorDisplay"],
            (string)o["actorScheme"]!, (string?)o["reason"], (long)o["expectedRevision"]!, (long)o["resultingRevision"]!, (int)o["generation"]!,
            o["details"]?.ToJsonString() ?? "{}", DateTimeOffset.Parse((string)o["occurredAt"]!, CultureInfo.InvariantCulture));
    }

    public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct) => ReadRunAsync(runId, WorkflowProjection.Full, ct);

    public Task<WorkflowRunRead?> ReadRunMetadataAsync(Guid runId, CancellationToken ct) => ReadRunAsync(runId, WorkflowProjection.Metadata, ct);

    public async Task<WorkflowRunRead?> ReadRunAsync(Guid runId, WorkflowProjection projection, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var values = projection == WorkflowProjection.Full;
        var hashes = projection switch
        {
            WorkflowProjection.Comparison => "st",
            WorkflowProjection.CriticalPath => "stwv",
            WorkflowProjection.Metadata => "stwa",
            WorkflowProjection.StepDetail => "stwax",
            _ => "stwiaxhvrc",
        };
        List<(string, string, string, string)> reads = [values ? ("H", RunKey(runId), "", "") : ("M", RunKey(runId), "", ""),
            .. hashes.Select(p => ("H", Sub(runId, p), "", ""))];
        if (projection == WorkflowProjection.Metadata)
        {
            reads.Add(("A", RunKey(runId), "", ""));
        }

        var a = await ReadAsync(wx, reads).ConfigureAwait(false);
        var head = values ? Hash(a[0]) : a[0].IsNull ? [] : new Dictionary<string, RedisValue>(StringComparer.Ordinal) { ["doc"] = (RedisValue)a[0] };
        if (!head.TryGetValue("doc", out var docValue) || Dec<WfRunDoc>(docValue) is not { } d || d.Application != App)
        {
            return null;
        }

        Dictionary<string, RedisValue> Records(char key)
        {
            var index = hashes.IndexOf(key, StringComparison.Ordinal);
            return index < 0 ? [] : Hash(a[index + 1]);
        }

        var results = Records('r');
        var steps = Records('s').Values.Select(v => Dec<WfStep>(v)).Select(s => new WorkflowStepRow(s.StepId, s.Ordinal, s.Kind, s.Name, s.Key, s.Occurrence,
            s.State, !values ? null : s.Result ?? (results.TryGetValue(s.StepId, out var r) ? (byte[])r! : null), s.ErrorCode, s.ErrorMessage, s.Attempts, s.Generation,
            s.CreatedAt, s.CompletedAt, s.ResultType)
        {
            DependsOn = s.DependsOn, InheritedFrom = s.InheritedFrom, HasResult = s.HasResult || s.Result is not null || results.ContainsKey(s.StepId),
            FailedDigest = s.State == "failed" ? s.Digest : null,
        })
            .OrderBy(s => s.Ordinal).ThenBy(s => s.StepId, StringComparer.Ordinal).ToList();
        var attempts = Records('t').Select(kv => (Step: kv.Key[..kv.Key.LastIndexOf('|')], Attempt: Dec<StepAttempt>(kv.Value)))
            .Select(x => new WorkflowAttemptRow(x.Step, x.Attempt.Attempt, x.Attempt.StartedAt, x.Attempt.EndedAt, x.Attempt.Outcome, x.Attempt.ErrorCode,
                x.Attempt.Usage))
            .OrderBy(x => x.StartedAt).ThenBy(x => x.StepId, StringComparer.Ordinal).ThenBy(x => x.Attempt).ToList();
        var waits = Records('w').Values.Select(v => Dec<WfWait>(v)).Select(w => new WorkflowWaitRow(w.WaitId, w.Kind, w.EventName, w.DueAt, w.State, w.ChildId,
            results.TryGetValue("w:" + w.WaitId, out var r) ? (byte[])r! : null, w.ErrorCode, w.ErrorMessage, w.CreatedAt, w.ResolvedAt, w.GroupId) { EventType = w.EventType, DependsOn = w.DependsOn, CorrelationId = w.CorrelationId }).OrderBy(w => w.CreatedAt).ThenBy(w => w.WaitId, StringComparer.Ordinal)
            .ToList();
        var inbox = Records('i').Concat(Records('c')).Where(kv => !kv.Key.StartsWith("m:", StringComparison.Ordinal)).Select(kv => Dec<WfMessage>(kv.Value))
            .Select(m => new WorkflowInboxRow(m.Seq, m.EventName, m.MessageId, m.Payload, m.AcceptedAt, m.ConsumedBy)).OrderBy(m => m.Seq).ToList();
        var attributes = Records('a').ToDictionary(kv => kv.Key, kv => (string)kv.Value!, StringComparer.Ordinal);
        var superseded = Records('x').Select(kv =>
        {
            var x = Dec<WfSuperseded>(kv.Value);
            var data = JsonNode.Parse(x.Data);
            return new WorkflowSupersededRow(Guid.ParseExact(kv.Key[..32], "N"), x.Kind, x.RecordId, x.Generation, (string?)data?["Name"], (string?)data?["State"],
                x.Attempts, x.SupersededAt);
        }).OrderBy(x => x.SupersededAt).ThenBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.RecordId, StringComparer.Ordinal).ToList();
        var history = Records('h').Select(kv => HistoryRow(kv.Key, kv.Value)).OrderBy(h => h.ResultingRevision).ThenBy(h => h.CommandId).ToList();
        return new WorkflowRunRead(HeadOf(runId, d), head.TryGetValue("input", out var input) ? (byte[])input! : [],
            values ? d.ReadResult(head.GetValueOrDefault("result")) : d.ResultBytes is null && d.Result is null ? null : [], d.ErrorMessage, d.CleanupError,
            d.CompensationError, attributes, steps, attempts, waits, inbox, superseded, history, wx.Now)
        {
            StopBefore = d.StopBefore,
            RunningStepsJson = projection == WorkflowProjection.Metadata ? (string?)a[^1] : null,
            Activations = [.. Records('v').Values.Select(v => Dec<WorkflowActivationRow>(v)).OrderBy(x => x.Seq)],
        };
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
    /// <summary>Where each class's expiry sweep of the done index stopped (24 §17.6): a field per class, absent at the start.</summary>
    const string ExpirySweep = "wf:ix:sweep";

    /// <summary>
    /// One workflow detail expiry pass under the budget the jobs' batch left (17 §4.1): the oldest finished runs past the horizon, from
    /// the class's stored cursor, so runs that stay protected (an open parent, a successor that keeps its detail) never hide later
    /// ones. Complete only when the sweep reached the horizon; the cursor then starts over.
    /// </summary>
    internal async Task<(int Expired, int Rows, long Bytes, bool Complete)> ExpireDetailAsync(bool completed, int rows, long bytes, bool atLeastOne,
        CancellationToken ct)
    {
        // Runs an earlier batch marked and did not finish: their records first (24 §17.6), even once the horizon is forever.
        var budget = new PurgeBudget(rows, bytes, atLeastOne);
        var purged = await PurgeMarkedAsync(budget, ct).ConfigureAwait(false);
        var policy = (await store.GetRetentionAsync(App, ct).ConfigureAwait(false)).Value.Policy.Policy;
        if ((completed ? policy.CompletedDetail : policy.FailedDetail) is not { } horizon)
        {
            return (0, rows - budget.Rows, bytes - budget.Bytes, purged);
        }

        if (!purged || (budget.Rows <= 0 && !budget.First))
        {
            return (0, rows - budget.Rows, bytes - budget.Bytes, false);
        }

        string[] states = completed ? ["completed", "cancelled", "continued"] : ["failed", "timed_out"];
        var cls = completed ? "completed" : "failed";
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var wx = new Wx(ct);
        var stored = (await ReadAsync(wx, [("G", ExpirySweep, cls, "")]).ConfigureAwait(false))[0]; // also fixes the decision time
        var cursor = stored.IsNull ? null : (string?)stored;
        var cutoff = wx.Now - horizon;
        var (scanned, expired, end) = (0, 0, false);
        bool Eligible(WfRunDoc d) => d.DetailExpiredAt is null && d.CompletedAt is { } at && at < cutoff && states.Contains(d.State) && d.PausedAt is null
            && !d.Compensating;
        while ((budget.Rows > 0 || budget.First) && scanned < MaxScannedRuns)
        {
            // The oldest finished runs whose detail is kept, in completion order up to the cutoff (the done index), a page at a time.
            var members = (RedisResult[])(await ReadAsync(wx, [("Y", IxDone, Lex(cursor is null ? "-" : "(" + cursor, "(" + T19(cutoff)),
                ScanPage.ToString(CultureInfo.InvariantCulture))]).ConfigureAwait(false))[0]!;
            if (members.Length == 0)
            {
                end = true;
                break;
            }

            scanned += members.Length;
            var docs = (await DocsAsync(wx, members.Select(m => Guid.ParseExact(((string)m!)[20..], "N"))).ConfigureAwait(false)).ToDictionary(x => x.Id, x => x.Doc);
            var stop = false;
            foreach (var member in members.Select(m => (string)m!))
            {
                var id = Guid.ParseExact(member[20..], "N");
                if (docs.TryGetValue(id, out var doc) && Eligible(doc))
                {
                    if (budget.Rows <= 0 && !budget.First)
                    {
                        stop = true;
                        break;
                    }

                    var (left, first) = (budget.Bytes, budget.First);
                    var size = await Do("WorkflowExpireDetail", async t =>
                    {
                        if (await ReadRunAsync(t, id, Parts.Input).ConfigureAwait(false) is not { } run || !Eligible(run.Doc))
                        {
                            return 0L;
                        }

                        // The parent and successor through the guarded reader: a parent rerun before this commit refuses it (24 §16.2).
                        var d = run.Doc;
                        if ((d.ParentRun is { } p && await ReadRunAsync(t, p, Parts.None).ConfigureAwait(false) is { Doc.CompletedAt: null })
                            || (d.SuccessorRun is { } n && await ReadRunAsync(t, n, Parts.None).ConfigureAwait(false) is not { Doc.DetailExpiredAt: not null }))
                        {
                            return 0L;
                        }

                        // Marked here (values cleared, detail refused from now on, 24 §17.6); its records are deleted in chunks by
                        // PurgeMarkedAsync, which counts their bytes. This commit counts the input and result it clears.
                        var size = run.Input.Length + (d.ResultBytes ?? d.Result?.Length ?? 0) + 1L;
                        if (!first && size > left)
                        {
                            return -1L; // over the detail budget: this batch ends here, nothing written
                        }

                        SetRunResult(t, run, null);
                        (d.ErrorMessage, d.CleanupError, d.CompensationError, d.CompensationSteps, d.DetailExpiredAt) = (null, null, null, null, t.Now);
                        Touch(run);
                        t.HSet(RunKey(id), "input", Array.Empty<byte>());
                        t.ZAdd(PurgeSet, Hex(id));

                        // Counted in the class's progress by the cleanup script that consumes it, so an interruption before that
                        // script loses no count; under the cleanup gate, so drain and maintenance stop it as they stop the jobs' batch.
                        // Dated with its UTC day, so a count left over midnight joins that day's summary (17 §4.2).
                        t.HIncr(ExpirySweep, "n:" + cls + ":" + (t.Now.ToUnixTimeMilliseconds() / 86_400_000).ToString(CultureInfo.InvariantCulture), 1);
                        t.Gate = 'n';
                        return size;
                    }, ct, lane: RxLane.Background).ConfigureAwait(false);
                    if (size < 0)
                    {
                        stop = true;
                        break;
                    }

                    if (size > 0)
                    {
                        expired++;
                        budget.Spend(1, size);
                        if (!await PurgeMarkedAsync(budget, ct).ConfigureAwait(false))
                        {
                            stop = true;
                            break;
                        }
                    }
                }

                cursor = member; // past every member decided, expired or skipped
            }

            if (stop)
            {
                break;
            }

            if (members.Length < ScanPage)
            {
                end = true;
                break;
            }
        }

        var next = end ? null : cursor;
        if (next != (stored.IsNull ? null : (string?)stored))
        {
            await Do("WorkflowExpirySweep", t =>
            {
                if (next is null)
                {
                    t.HDel(ExpirySweep, cls);
                }
                else
                {
                    t.HSet(ExpirySweep, cls, next);
                }

                return Task.FromResult(true);
            }, ct, lane: RxLane.Background).ConfigureAwait(false);
        }
        return (expired, rows - budget.Rows, bytes - budget.Bytes, end);
    }

    /// <summary>Runs whose detail expired and whose records are still being deleted (24 §17.6), by hex ID.</summary>
    const string PurgeSet = "wf:ix:purge";

    /// <summary>
    /// A run's record hashes a detail expiry deletes: steps, attempts, waits, inbox, superseded, history, activations, results, consumed
    /// messages and fork bases. Never <c>a</c>, the attributes, which an expired run keeps (24 §17.6).
    /// </summary>
    const string DetailParts = "stwixhvrcb";

    /// <summary>What a batch may still delete: records and value bytes; the first record of a batch is taken whatever its size.</summary>
    sealed class PurgeBudget(int rows, long bytes, bool first)
    {
        public int Rows { get; private set; } = rows;

        public long Bytes { get; private set; } = bytes;

        public bool First { get; private set; } = first;

        public void Spend(int rows, long bytes)
        {
            Rows -= rows;
            Bytes -= bytes;
            First = First && rows == 0;
        }
    }

    /// <summary>
    /// Deletes the records of marked runs in chunks (an HSCAN page at a time, cut at the bytes left), each chunk its own commit under the
    /// cleanup gate, and unmarks a run once its hashes are empty: no command ever handles a whole oversized history. True when no
    /// marked run is left.
    /// </summary>
    async Task<bool> PurgeMarkedAsync(PurgeBudget budget, CancellationToken ct)
    {
        var wx = new Wx(ct);
        while (true)
        {
            var marked = (RedisResult[])(await ReadAsync(wx, [("L", PurgeSet, "", "1")]).ConfigureAwait(false))[0]!;
            if (marked.Length == 0)
            {
                return true;
            }

            var hex = (string)marked[0]!;
            var id = Guid.ParseExact(hex, "N");
            foreach (var part in DetailParts)
            {
                // One HSCAN pass to cursor 0, deleting each page's fields before the next: a page may be empty while the cursor is not, so
                // only the end of the pass says the hash is done (every field present throughout a pass is returned by it).
                var cursor = "0";
                bool truncated;
                do
                {
                    if (budget.Rows <= 0 && !budget.First)
                    {
                        return false;
                    }

                    var page = (RedisResult[])(await ReadAsync(wx, [("S", Sub(id, part), cursor, Math.Clamp(budget.Rows, 1, ScanPage).ToString(CultureInfo.InvariantCulture))])
                        .ConfigureAwait(false))[0]!;
                    truncated = (long)page[2] != 0;
                    if (!truncated)
                    {
                        cursor = (string)page[0]!;
                    }

                    var items = (RedisResult[])page[1]!;
                    if (items.Length == 0)
                    {
                        continue;
                    }

                    var taken = new List<string>();
                    long used = 0;
                    for (var i = 0; i < items.Length && taken.Count < Math.Max(budget.Rows, 1); i += 2)
                    {
                        var size = (long)items[i + 1];
                        if (!(taken.Count == 0 && budget.First) && used + size > budget.Bytes)
                        {
                            break;
                        }

                        taken.Add((string)items[i]!);
                        used += size;
                    }

                    if (taken.Count == 0)
                    {
                        return false;
                    }

                    await Do("WorkflowPurgeDetail", t =>
                    {
                        foreach (var field in taken)
                        {
                            t.HDel(Sub(id, part), field);
                            if (part == 'h')
                            {
                                t.ZRem(Sub(id, part) + ":ix", field);
                            }
                        }

                        t.Gate = 'n';
                        return Task.FromResult(true);
                    }, ct, lane: RxLane.Background).ConfigureAwait(false);
                    budget.Spend(taken.Count, used);
                    if (taken.Count < items.Length / 2)
                    {
                        return false; // the budget ran out inside this page
                    }
                }
                while (truncated || cursor != "0");
            }

            // The marker goes only once every record hash is gone; otherwise this run's purge starts over.
            if ((await ReadAsync(wx, [.. DetailParts.Select(part => ("E", Sub(id, part), "", ""))]).ConfigureAwait(false)).Any(e => (long)e != 0))
            {
                continue;
            }

            await Do("WorkflowPurgeDone", t =>
            {
                t.ZRem(PurgeSet, hex);
                t.Gate = 'n';
                return Task.FromResult(true);
            }, ct, lane: RxLane.Background).ConfigureAwait(false);
        }
    }
}
