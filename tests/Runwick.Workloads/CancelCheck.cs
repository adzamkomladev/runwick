using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Worker;

namespace Runwick.Workloads;

/// <summary>
/// <c>bench --mode drain --cancel-check</c> (Stage 4 safety check, eng/bench-compare/stage4-safety.py). Long handlers (<c>--job-ms</c>) signal entry and
/// timestamp their cancellation token. Once every slot runs a handler (and, with claim ahead, the local queue has filled), every unfinished load job
/// is cancelled: running ones, ones claimed and waiting locally, and ones still in the store. The drain then waits until the store holds no
/// unfinished load job, and the result joins, per job ID, the cancel reply time, handler starts, token time and the job's final state in the store.
/// "Started after cancel requested" counts a handler start after the cancel was sent: a conservative bound, since the store accepts it somewhere
/// between send and acknowledgment. Token latency is measured from the client's cancel acknowledgment (the store keeps no separate acceptance timestamp); a token that fires before
/// the reply arrived is kept and shows as a negative latency.
/// </summary>
internal sealed class CancelCheck
{
    static double NowMs => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    readonly ConcurrentDictionary<Guid, JobPosition> _reserved = new();
    readonly ConcurrentDictionary<Guid, List<double>> _entered = new();
    readonly ConcurrentDictionary<Guid, double> _token = new();
    readonly ConcurrentDictionary<Guid, double> _settledAtWorker = new();
    readonly ConcurrentDictionary<Guid, Target> _targets = new();

    sealed class Target
    {
        public required string Kind { get; set; }
        public double SentMs { get; set; }
        public double? AckMs { get; set; }
        public string? Result { get; set; }
    }

    public ConcurrentBag<Guid> Accepted { get; } = [];

    string Classify(Guid id) => _entered.ContainsKey(id) ? "running" : _reserved.ContainsKey(id) ? "waitingLocally" : "inStore";

    public void Entered(Guid id) => _entered.GetOrAdd(id, _ => []).Add(NowMs);

    public void TokenFired(Guid id) => _token.TryAdd(id, NowMs);

    public void OnEvent(string name, AttemptEntry entry)
    {
        var id = entry.Reserved.Position.JobId;
        if (name == "reserved")
        {
            _reserved[id] = entry.Reserved.Position;
        }
        else if (name is "finished" or "finishReplayed")
        {
            _settledAtWorker.TryAdd(id, NowMs);
        }
    }

    /// <summary>Waits for every slot to run a handler and (up to 5 s more) for the claim-ahead queue to fill, then cancels every unfinished job.</summary>
    public async Task<JsonObject> CancelAllAsync(IServiceProvider provider, int slots, int claimAhead)
    {
        var accepted = Accepted.ToHashSet();
        var waitStarted = Stopwatch.StartNew();
        while (_entered.Count < Math.Min(slots, accepted.Count) && waitStarted.Elapsed < TimeSpan.FromSeconds(120))
        {
            await Task.Delay(10).ConfigureAwait(false);
        }

        var wantWaiting = Math.Min(claimAhead, Math.Max(0, accepted.Count - slots));
        var fill = Stopwatch.StartNew();
        while (_reserved.Keys.Count(id => !_entered.ContainsKey(id)) < wantWaiting && fill.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10).ConfigureAwait(false);
        }

        var control = provider.GetRequiredService<IJobControl>();
        var session = provider.GetRequiredService<IManagementSession>();
        var reader = new ManagementCaller(new ManagementActor("svc:bench-cancel", null, "host"), [new(ManagementPermissions.JobsRead)]);
        var actor = new ManagementActor("svc:bench-cancel", null, "host");
        var snapshot = accepted.Select(id => (Id: id, Kind: Classify(id)))
            .Where(t => !_settledAtWorker.ContainsKey(t.Id)).ToList();
        foreach (var (id, kind) in snapshot)
        {
            _targets[id] = new Target { Kind = kind, SentMs = NowMs };
        }

        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(snapshot.Select(async t =>
        {
            await gate.WaitAsync().ConfigureAwait(false);

            // Every attempt: the send timestamp first, then the local state, then the request. A handler start between the two reads lands
            // after the timestamp (counted as started after the request) and makes the job "running"; the safe direction both ways.
            async Task<JobControlResult> SendAsync(int generation, long revision)
            {
                var target = _targets[t.Id];
                target.SentMs = NowMs;
                target.Kind = Classify(t.Id);
                return await control.CancelAsync(new JobTarget(new JobId(t.Id), generation, revision), actor).ConfigureAwait(false);
            }

            try
            {
                // The position the worker saw may be stale (claim and begin move the revision); read the store's own before cancelling.
                var job = (await session.GetJobAsync(reader, t.Id).ConfigureAwait(false)).Job;
                var r = await SendAsync(job.Generation, job.Revision).ConfigureAwait(false);
                if (!r.Succeeded && r.Revision is { } actual && actual != job.Revision)
                {
                    r = await SendAsync(job.Generation, actual).ConfigureAwait(false); // the revision retry is classified and timestamped afresh
                }

                var target = _targets[t.Id];
                target.AckMs = NowMs;
                target.Result = r.Succeeded ? "accepted:" + r.Effect : "refused:" + r.Code;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _targets[t.Id].Result = "error:" + ex.GetType().Name;
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return new JsonObject { ["waitForSlotsMs"] = Math.Round(waitStarted.Elapsed.TotalMilliseconds), ["targets"] = snapshot.Count };
    }

    /// <summary>Per-kind results joined with the final store state of every targeted job (<paramref name="states"/>, from the store after the drain).</summary>
    public JsonObject Report(IReadOnlyDictionary<Guid, JobSummary>? states)
    {
        var kinds = new JsonObject();
        foreach (var group in _targets.GroupBy(t => t.Value.Kind))
        {
            var accepted = group.Where(t => t.Value.Result?.StartsWith("accepted:", StringComparison.Ordinal) == true).ToList();
            var tokenLatency = new List<double>();
            long startedAfterAck = 0, startedAfterSent = 0, tokensFired = 0, tokenBeforeAck = 0, notStartedAtAcceptedSend = 0, noToken = 0, succeededAfterAccept = 0, missingState = 0;
            var finalStates = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var (id, t) in accepted)
            {
                if (_entered.TryGetValue(id, out var starts) && starts.Any(s => s > t.AckMs))
                {
                    startedAfterAck++;
                }

                // Waiting locally when the accepted attempt was sent: no handler start at or before that attempt's send timestamp.
                notStartedAtAcceptedSend += starts is null || starts.All(x => x > t.SentMs) ? 1 : 0;

                // Conservative bound: the store accepted the cancel somewhere between send and acknowledgment, so a start after the send may
                // still have preceded acceptance.
                if (starts is not null && starts.Any(s => s > t.SentMs))
                {
                    startedAfterSent++;
                }

                var ran = _entered.ContainsKey(id);
                if (_token.TryGetValue(id, out var tokenMs))
                {
                    tokensFired++;
                    tokenLatency.Add(tokenMs - t.AckMs!.Value);
                    tokenBeforeAck += tokenMs < t.AckMs ? 1 : 0;
                }
                else if (ran)
                {
                    noToken++;
                }

                if (states is null || !states.TryGetValue(id, out var job))
                {
                    missingState++;
                    continue;
                }

                finalStates[job.State] = finalStates.GetValueOrDefault(job.State) + 1;
                succeededAfterAccept += job.State == "succeeded" ? 1 : 0;
            }

            var results = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var t in group)
            {
                results[t.Value.Result ?? "noReply"] = results.GetValueOrDefault(t.Value.Result ?? "noReply") + 1;
            }

            kinds[group.Key] = new JsonObject
            {
                ["targeted"] = group.Count(),
                ["accepted"] = accepted.Count,
                ["results"] = new JsonObject([.. results.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
                ["handlerStartedAfterAck"] = startedAfterAck,
                ["handlerStartedAfterCancelRequested"] = startedAfterSent,
                ["tokensFired"] = tokensFired,
                ["acceptedNotStartedAtSend"] = notStartedAtAcceptedSend,
                ["ranWithoutTokenFiring"] = noToken,
                ["ackToTokenMs"] = SteadyCrashRun.Percentiles(tokenLatency),
                ["tokenBeforeAck"] = tokenBeforeAck,
                ["finalStateAfterAccept"] = new JsonObject([.. finalStates.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
                ["settledSucceededAfterAccept"] = succeededAfterAccept,
                ["finalStateMissing"] = missingState,
            };
        }

        return new JsonObject
        {
            ["targeted"] = _targets.Count,
            ["accepted"] = _targets.Values.Count(t => t.Result?.StartsWith("accepted:", StringComparison.Ordinal) == true),
            ["byKind"] = kinds,
        };
    }

    /// <summary>Every load job the store holds (management list, paged), by ID; null when the read fails.</summary>
    public static async Task<Dictionary<Guid, JobSummary>?> ListLoadJobsAsync(IServiceProvider provider)
    {
        if (provider.GetService<IManagementSession>() is not { } session)
        {
            return null;
        }

        var caller = new ManagementCaller(new ManagementActor("svc:bench-jobs", null, "host"), [new(ManagementPermissions.JobsRead)]);
        var jobs = new Dictionary<Guid, JobSummary>();
        var now = DateTimeOffset.UtcNow;
        string? cursor = null;
        try
        {
            do
            {
                var query = new JobListQuery(Queue: LoadRegistration.Queue, From: now.AddHours(-12), To: now.AddMinutes(5), Limit: 500, Cursor: cursor);
                var page = await BenchMode.RetryBudgetAsync(() => session.ListJobsAsync(caller, query)).ConfigureAwait(false);
                foreach (var job in page.Items)
                {
                    jobs[job.JobId] = job;
                }

                cursor = page.Next;
            }
            while (cursor is not null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine("listing load jobs failed: " + ex.Message);
            return null;
        }

        return jobs;
    }

    /// <summary>
    /// <c>--job-report path</c>: one JSON line per load job (state, executions) and, for jobs begun more than once, the attempt history, so the
    /// safety runner can check every accepted ID and explain each duplicate from the store.
    /// </summary>
    public static async Task<bool> WriteJobReportAsync(IServiceProvider provider, string path, IReadOnlySet<Guid>? only = null, bool allAttempts = false)
    {
        var jobs = await ListLoadJobsAsync(provider).ConfigureAwait(false);
        if (jobs is null)
        {
            return false;
        }

        var session = provider.GetRequiredService<IManagementSession>();
        var caller = new ManagementCaller(new ManagementActor("svc:bench-jobs", null, "host"), [new(ManagementPermissions.JobsRead)]);
        await using var file = new StreamWriter(path, append: false);
        foreach (var job in jobs.Values.Where(j => only is null || only.Contains(j.JobId)))
        {
            var line = new JsonObject { ["id"] = job.JobId.ToString("N"), ["state"] = job.State, ["executions"] = job.ExecutionCount, ["terminalReason"] = job.TerminalReason };
            if (job.ExecutionCount > 1 || only is not null || allAttempts)
            {
                var detail = await BenchMode.RetryBudgetAsync(() => session.GetJobAsync(caller, job.JobId)).ConfigureAwait(false);
                line["attempts"] = new JsonArray([.. detail.Attempts.OrderBy(x => x.ReservedAt).Select(x => (JsonNode?)new JsonObject
                {
                    ["worker"] = x.WorkerInstanceId.ToString("N"), ["executionNumber"] = x.ExecutionNumber, ["reservedAt"] = x.ReservedAt.ToUnixTimeMilliseconds(),
                    ["finishedAt"] = x.FinishedAt?.ToUnixTimeMilliseconds(), ["outcome"] = x.Outcome, ["disposition"] = x.Disposition,
                })]);
            }

            await file.WriteLineAsync(line.ToJsonString()).ConfigureAwait(false);
        }

        return true;
    }
}

/// <summary>The load handler with the cancel check's instrumentation: entry signal and token timestamp per job ID.</summary>
internal sealed class ProbedLoadHandler(LoadBehaviour behaviour, CancelCheck check, IJobContext context) : IJobHandler<LoadJob>
{
    public async Task HandleAsync(LoadJob job, CancellationToken cancellationToken)
    {
        var id = context.JobId.Value;
        check.Entered(id);
        await using var _ = cancellationToken.Register(() => check.TokenFired(id));
        if (behaviour.Delay > TimeSpan.Zero)
        {
            await Task.Delay(behaviour.Delay, cancellationToken).ConfigureAwait(false);
        }
    }
}
