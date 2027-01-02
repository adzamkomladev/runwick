using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Workloads;

[WorkflowName("wf22.soak")]
public sealed record SoakCanary(int Epoch, int History) : IWorkflow<int>;

internal sealed class SoakCanaryHandler(WfProbe probe) : IWorkflowHandler<SoakCanary, int>
{
    public async Task<int> RunAsync(SoakCanary input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var retry = await wf.TryStepAsync("retry", step => Task.FromResult(step.Attempt == 1
            ? StepResult<int>.Retry("transient", TimeSpan.FromSeconds(1))
            : StepResult<int>.Succeeded(step.Attempt))).ConfigureAwait(true);
        if (retry.Value != 2)
        {
            throw new InvalidOperationException("The delayed retry did not settle on its second attempt.");
        }

        var sum = 0;
        for (var i = 0; i < input.History; i++)
        {
            sum += await wf.StepAsync("part", () =>
            {
                probe.Counts.Count("canaryParts");
                return Task.FromResult(1);
            }, key: i.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(true);
        }

        var signal = await wf.WaitForEventAsync<int>("release").ConfigureAwait(true);
        return await wf.StepAsync("verify", () => Task.FromResult(signal.Value == input.Epoch ? sum : -1)).ConfigureAwait(true);
    }
}

internal static partial class WorkflowBench
{
    // Closed-loop durability exercise, not a sustainable-rate measurement. Keep
    // one epoch's IDs in memory; persist its observations before starting another.
    static async Task<int> SoakAsync(Args a, string store, WfProbe probe, JsonObject result)
    {
        var duration = TimeSpan.FromSeconds(a.Double("seconds", 86400));
        var period = TimeSpan.FromSeconds(a.Double("epoch-s", 900));
        var history = a.Int("checkpoints", 1000);
        var slots = a.Int("slots", 16);
        var interval = TimeSpan.FromSeconds(1 / a.Double("pairs-per-s", 1));
        var output = Path.GetFullPath(a.Str("out"));
        if (duration <= TimeSpan.Zero || period <= TimeSpan.Zero || interval <= TimeSpan.Zero || interval > period
            || history is < 1 or > 1000 || slots <= 0 || a.Has("store-reuse") || store is not ("sqlite" or "postgres" or "redis"))
        {
            throw new ArgumentException("Soak requires a fresh store, positive duration, slots and rate, and 1–1000 checkpoints.");
        }

        var dir = Directory.CreateDirectory(output + ".workers-" + Guid.NewGuid().ToString("N")[..8]).FullName;
        await using var setup = await SetupAsync(a, store, probe, withWorker: false).ConfigureAwait(false);
        result["serverVersion"] = setup.ServerVersion;
        var sp = setup.Provider;
        var client = sp.GetRequiredService<IWorkflowClient>();
        var jobs = sp.GetRequiredService<IJobDispatcher>();
        var runs = sp.GetRequiredService<IWorkflowStore>();
        var control = sp.GetRequiredService<IWorkflowControl>();
        var session = sp.GetRequiredService<IManagementSession>();
        var retention = (IRetentionStore)sp.GetRequiredService<IRunwickStore>();
        var admin = new ManagementCaller(new ManagementActor("svc:soak", null, "host"), ManagementRoles.Administrator);
        var current = await session.GetRetentionAsync(admin).ConfigureAwait(false);
        var policy = current.Policy with { CompletedDetail = TimeSpan.FromHours(1) };
        var edit = await session.EditRetentionPolicyAsync(admin, Guid.CreateVersion7(), current.Revision, policy, "Workflow soak").ConfigureAwait(false);
        Require(edit.Succeeded, "retention policy");

        ChildProcess Start(string name) => ChildProcess.Start(name, Path.Combine(dir, name + ".log"),
            ["wf", "--scenario", "worker", "--soak-worker", "--store", store, "--store-reuse", "--slots", slots.ToString(CultureInfo.InvariantCulture),
             "--body-ms", "10", .. new[] { "conn", "db", "redis", "lease-seconds" }.Where(f => a.OptStr(f) is not null)
                 .SelectMany(f => new[] { "--" + f, a.OptStr(f)! }),
             .. setup.SqliteFile is { } file ? new[] { "--sqlite-file", file } : []]);

        static void Require(bool ok, string check)
        {
            if (!ok)
            {
                throw new InvalidOperationException("Workflow soak failed: " + check);
            }
        }

        var elapsed = Stopwatch.StartNew();
        var epochs = new JsonArray();
        result["epochs"] = epochs;
        result["requestedSeconds"] = duration.TotalSeconds;
        result["checkpoints"] = history;
        var safety = new JsonObject { ["pass"] = false };
        result["safety"] = safety;
        var actor = new ControlActor("svc:soak", null, "host", "stale control drill");
        long sequence = 0;
        Guid? first = null;
        do
        {
            var epoch = epochs.Count + 1;
            var row = new JsonObject { ["epoch"] = epoch, ["startedUtc"] = DateTimeOffset.UtcNow };
            epochs.Add(row);
            var target = elapsed.Elapsed + period;
            if (target > duration)
            {
                target = duration;
            }

            using var timeout = new CancellationTokenSource(target - elapsed.Elapsed + TimeSpan.FromMinutes(10));
            var ct = timeout.Token;
            var cleanupRows = 0L;
            var batches = 0;
            var skipped = 0;
            row["cleanupSkippedLocked"] = 0;
            async Task CleanupAsync()
            {
                // The worker is also sweeping this class. A locked skip is
                // not a completed batch and never satisfies the ledger.
                for (var attempt = 0; ; attempt++)
                {
                    var batch = await retention.RunCleanupBatchAsync("bench", RecordClasses.JobDetailCompleted,
                        new CleanupLimits(100, 1024 * 1024, TimeSpan.FromSeconds(10)), ct).ConfigureAwait(false);
                    if (batch.Status == "done")
                    {
                        cleanupRows += batch.Rows;
                        row["cleanupRows"] = cleanupRows;
                        row["cleanupBatches"] = ++batches;
                        return;
                    }

                    if (batch.Status == "skipped_locked")
                    {
                        row["cleanupSkippedLocked"] = ++skipped;
                    }

                    Require(batch is { Status: "skipped_locked", Rows: 0, ErrorCode: null } && attempt < 5,
                        $"bounded cleanup: {batch.Status} ({batch.ErrorCode ?? "no code"}), attempt {attempt + 1}");
                    await Task.Delay(TimeSpan.FromMilliseconds(100 << attempt), ct).ConfigureAwait(false);
                }
            }

            WorkflowRunId canary;
            await using (var worker = Start($"before-{epoch}"))
            {
                worker.WaitFor("ready", TimeSpan.FromMinutes(2));
                await worker.SendAsync("disconnect").ConfigureAwait(false);
                worker.WaitFor("disconnected", TimeSpan.FromSeconds(30));
                canary = (await client.StartAsync(new SoakCanary(epoch, history), ct: ct).ConfigureAwait(false)).RunId;
                first ??= canary.Value;
                row["canary"] = canary.Value;
                // A retry also parks. Only the event wait proves the long prefix committed.
                while (true)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    Require(!worker.HasExited, "worker exited during collector outage");
                    if (await runs.GetAsync(canary.Value, ct).ConfigureAwait(false) is { State: "waiting" }
                        && (await runs.ReadRunMetadataAsync(canary.Value, ct).ConfigureAwait(false))!.Waits.Any(w => w is { Kind: "event", State: "open" }))
                    {
                        break;
                    }
                }

                await worker.SendAsync("prefix").ConfigureAwait(false);
                Require(worker.WaitFor("prefix ", TimeSpan.FromSeconds(30)) == $"prefix {history} spans 0", "collector outage or prefix execution");
                row["prefixBodies"] = history;
                row["disconnectedCheckpointSpans"] = 0;
                var before = (await runs.GetAsync(canary.Value, ct).ConfigureAwait(false))!;
                var pause = new WorkflowCommand(Guid.CreateVersion7(), canary.Value, before.Revision, actor, before.Generation);
                Require((await control.PauseAsync(pause, ct).ConfigureAwait(false)).Status == StoreStatus.Applied, "pause");
                var stale = await control.CancelAsync(pause with { CommandId = Guid.CreateVersion7() }, ct).ConfigureAwait(false);
                Require(stale.Status == StoreStatus.VersionConflict, "stale cancellation accepted");
                row["staleRefused"] = true;
                Require(!worker.HasExited, "worker exited before kill");
            } // SIGKILL while parked, no graceful shutdown

            var message = "release-" + epoch.ToString(CultureInfo.InvariantCulture);
            var receipt = await client.SignalAsync(canary, "release", epoch, message, ct: ct).ConfigureAwait(false);
            Require(receipt.Disposition == SignalDisposition.Accepted, "offline signal");
            var held = (await runs.GetAsync(canary.Value, ct).ConfigureAwait(false))!;
            Require(held.Paused && held.State == "ready", "pause did not hold signal");
            await using var replacement = Start($"after-{epoch}");
            replacement.WaitFor("ready", TimeSpan.FromMinutes(2));
            var resume = new WorkflowCommand(Guid.CreateVersion7(), canary.Value, held.Revision, actor, held.Generation);
            Require((await control.ResumeAsync(resume, ct).ConfigureAwait(false)).Status == StoreStatus.Applied, "resume");
            var outcome = await client.WaitForResultAsync<int>(canary, ct).ConfigureAwait(false);
            Require(outcome.Status == WorkflowOutcomeStatus.Completed && outcome.Value == history, "replayed result");
            Require((await client.SignalAsync(canary, "release", epoch, message, ct: ct).ConfigureAwait(false)).Disposition == SignalDisposition.Duplicate,
                "signal deduplication");
            var saved = (await runs.ReadRunMetadataAsync(canary.Value, ct).ConfigureAwait(false))!;
            Require(saved.Steps.Count == history + 2 && saved.Steps.All(s => s.State == "succeeded")
                && saved.Attempts.Count == history + 3 && saved.Steps.Single(s => s.Name == "retry").Attempts == 2, "checkpoint or retry history");
            row["attempts"] = saved.Attempts.Count;
            var pairs = 0;
            var next = elapsed.Elapsed;
            do
            {
                var job = await jobs.DispatchAsync(LoadJob.Create(++sequence, 1024), cancellationToken: ct).ConfigureAwait(false);
                row["pendingJob"] = job.JobId.Value;
                var run = await client.StartAsync(Input(a, sequence, 2), ct: ct).ConfigureAwait(false);
                row["pendingWorkflow"] = run.RunId.Value;
                var completed = await client.WaitForResultAsync<int>(run.RunId, ct).ConfigureAwait(false);
                Require(completed.Status == WorkflowOutcomeStatus.Completed && completed.Value == 2, "mixed workflow");
                while (true)
                {
                    var state = (await session.GetJobAsync(Reader, job.JobId.Value, ct).ConfigureAwait(false)).Job.State;
                    if (state == "succeeded")
                    {
                        break;
                    }

                    Require(state is not ("failed" or "cancelled"), "ordinary job");
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }

                row.Remove("pendingJob");
                row.Remove("pendingWorkflow");
                row["pairs"] = ++pairs;
                if (pairs % 20 == 0)
                {
                    await CleanupAsync().ConfigureAwait(false);
                }

                next += interval;
                var delay = (next < target ? next : target) - elapsed.Elapsed;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
            while (elapsed.Elapsed < target);
            row["workerRssMiB"] = RssMb(replacement.Id);
            await CleanupAsync().ConfigureAwait(false);
            Require(await replacement.StopAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false) == 0, "replacement shutdown");
            Require(replacement.WaitFor("canaryParts ", TimeSpan.FromSeconds(5)) == "canaryParts 0", "committed prefix executed again");
            row["replayedPrefixBodies"] = 0;
            var spans = long.Parse(replacement.WaitFor("checkpoints ", TimeSpan.FromSeconds(5)).AsSpan(12), CultureInfo.InvariantCulture);
            Require(spans > 0, "collector did not resume");
            row["checkpointSpans"] = spans;
            Require(replacement.WaitFor("ordinary ", TimeSpan.FromSeconds(5)) == $"ordinary {pairs}", "ordinary job body count");
            Require(replacement.WaitFor("bodies ", TimeSpan.FromSeconds(5)) == $"bodies {2L * pairs} reexecuted 0", "workflow body count or repeat");
            row["ordinaryBodies"] = pairs;
            row["workflowBodies"] = 2L * pairs;
            row["reexecuted"] = 0;
            row["elapsedSeconds"] = elapsed.Elapsed.TotalSeconds;
            await File.AppendAllTextAsync(Path.Combine(dir, "epochs.jsonl"), row.ToJsonString() + "\n", ct).ConfigureAwait(false);
        }
        while (elapsed.Elapsed < duration);

        var final = await BenchMode.RetryBudgetAsync(() => session.GetWorkflowStatsAsync(Reader, new WorkflowStatsQuery())).ConfigureAwait(false);
        // Now covers all live jobs regardless of creation time (§16.2.4).
        // Don't compute a day of unused terminal-job duration percentiles.
        var activationQuery = new JobStatsQuery(From: final.ObservedAt.AddMinutes(-1), To: final.ObservedAt, Buckets: 1, JobName: WorkflowActivation.Name);
        var activations = await BenchMode.RetryBudgetAsync(() => session.GetJobStatsAsync(Reader, activationQuery)).ConfigureAwait(false);
        safety["storeCompleted"] = final.Cells.Where(c => c.State == "completed").Sum(c => c.Runs);
        safety["liveActivations"] = activations.Now.Values.Sum();
        Require(final.Total == sequence + epochs.Count && final.Total == safety["storeCompleted"]!.GetValue<long>()
            && activations.Now.Values.All(count => count == 0), "final reconciliation");
        // Management hides partially purged records immediately. Inspect the
        // internal full snapshot to distinguish marking from completed pruning.
        var oldest = await runs.ReadRunAsync(first.Value, CancellationToken.None).ConfigureAwait(false);
        Require(oldest is { Head.State: "completed" }, "first canary missing");
        var expired = oldest!.Head.DetailExpiredAt is not null;
        var remaining = oldest.Steps.Count + oldest.Attempts.Count + oldest.Waits.Count + oldest.Inbox.Count
            + oldest.Superseded.Count + oldest.History.Count + oldest.Activations.Count;
        result["firstDetailExpired"] = expired;
        result["firstRemainingRecords"] = remaining;
        result["elapsedSeconds"] = elapsed.Elapsed.TotalSeconds;
        result["completedPairs"] = sequence;
        result["fullProfile"] = duration >= TimeSpan.FromHours(24) && history == 1000 && epochs.Count >= 2 && expired && remaining == 0;
        safety["pass"] = duration < TimeSpan.FromHours(24) || result["fullProfile"]!.GetValue<bool>();
        return 0;
    }
}
