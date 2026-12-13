using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Faults;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Protocol;
using Runwick.Sqlite.Store;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Sqlite.Tests;

/// <summary>
/// Settlement-lane workflow writes of different runs share one commit on SQLite (24 §15.2, WF22 B): each keeps its own fence and
/// answer, an unknown commit outcome is resolved per write, and a running owner's abandon poll takes no writer slot.
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF22")]
public sealed class SqliteWorkflowGroupTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly Dictionary<string, string> None = [];

    static SavedStep Step(string id) => new(id, 0, "step", "charge", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);

    static StepAttempt[] Attempts => [new(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded", null)];

    /// <summary>Starts a run and reserves its start activation as a worker would (the host's engine is not started).</summary>
    static async Task<(Guid Run, Guid Job, Guid Attempt)> TakeAsync(DriverFixture f, WorkerHost w, TestClient c, int n)
    {
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never", n))).RunId;
        var taken = await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromMinutes(2));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND activation_job = @j",
            ("r", run.Value), ("j", taken.Handle.JobId)));
        return (run.Value, taken.Handle.JobId, taken.Handle.AttemptId);
    }

    /// <summary>Holds the writer thread until the returned release is set, so the calls made meanwhile queue behind it.</summary>
    static async Task<(Task<bool> Held, ManualResetEventSlim Release)> HoldWriterAsync(WorkerHost w)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim();
        var held = w.Services.GetRequiredService<SqExecutor>().WriteAsync(SqLane.Renewal, _ =>
        {
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(30));
            return true;
        }, Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        return (held, release);
    }

    static Task<long> Steps(DriverFixture f, Guid run) =>
        f.CountAsync("SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r", ("r", run));

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-FENCE")]
    public async Task A_write_that_fails_its_fence_is_refused_alone_and_the_others_share_one_commit()
    {
        await using var f = await DriverFixture.StartAsync("wf_group_fence_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var runner = w.Services.GetRequiredService<SqRunner>();
        var runs = new List<(Guid Run, Guid Job, Guid Attempt)>();
        for (var i = 0; i < 3; i++)
        {
            var r = await TakeAsync(f, w, c, i);
            Assert.NotNull(await store.ClaimAsync(r.Run, 1, null, r.Job, r.Attempt, (_, _) => true, Ct));
            runs.Add(r);
        }

        var (held, release) = await HoldWriterAsync(w);
        var commits = runner.Commits;
        Task[] saves;
        using (release)
        {
            try
            {
                // Each call reaches the writer queue before it returns (the store is ready and the lane has permits), so the three
                // writes wait behind the held writer and the writer takes them as one group. The middle one is not the owner.
                saves =
                [
                    store.SaveStepAsync(runs[0].Run, runs[0].Attempt, "s1", Step("s1"), Attempts, None, Ct),
                    store.SaveStepAsync(runs[1].Run, Guid.NewGuid(), "s1", Step("s1"), Attempts, None, Ct),
                    store.SaveStepAsync(runs[2].Run, runs[2].Attempt, "s1", Step("s1"), Attempts, None, Ct),
                ];
                Assert.All(saves, s => Assert.False(s.IsCompleted));
            }
            finally
            {
                release.Set();
            }

            Assert.True(await held);
        }

        await saves[0];
        await saves[2];
        var refused = await Assert.ThrowsAsync<WorkflowException>(() => saves[1]);
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, refused.Code);
        Assert.Equal(commits + 1, runner.Commits);
        Assert.Equal(1, await Steps(f, runs[0].Run));
        Assert.Equal(0, await Steps(f, runs[1].Run));
        Assert.Equal(1, await Steps(f, runs[2].Run));

        // The refused write changed nothing of its run: the real owner still saves its step.
        await store.SaveStepAsync(runs[1].Run, runs[1].Attempt, "s1", Step("s1"), Attempts, None, Ct);
        Assert.Equal(1, await Steps(f, runs[1].Run));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-UNKNOWN")]
    public async Task An_unknown_commit_outcome_is_resolved_once_per_write_with_no_lost_or_double_step()
    {
        await using var f = await DriverFixture.StartAsync("wf_group_unknown_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var a = await TakeAsync(f, w, c, 0);
        Assert.NotNull(await store.ClaimAsync(a.Run, 1, null, a.Job, a.Attempt, (_, _) => true, Ct));
        var b = await TakeAsync(f, w, c, 1);
        Assert.NotNull(await store.ClaimAsync(b.Run, 1, null, b.Job, b.Attempt, (_, _) => true, Ct));
        var claim = await TakeAsync(f, w, c, 2); // taken, not yet claimed

        // The dispatch group's seam: the shared commit succeeds and the replies of two of its writes are lost.
        var lostStep = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(a.Attempt));
        var lostClaim = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(claim.Attempt));
        var (held, release) = await HoldWriterAsync(w);
        Task saveA, saveB;
        Task<RunSnapshot?> claimed;
        using (release)
        {
            try
            {
                saveA = store.SaveStepAsync(a.Run, a.Attempt, "s1", Step("s1"), Attempts, None, Ct);
                saveB = store.SaveStepAsync(b.Run, b.Attempt, "s1", Step("s1"), Attempts, None, Ct);
                claimed = store.ClaimAsync(claim.Run, 1, null, claim.Job, claim.Attempt, (_, _) => true, Ct);
            }
            finally
            {
                release.Set();
            }

            Assert.True(await held);
        }

        // A step checkpoint is idempotent under its fence: its lost reply is resolved by one more run, which changes nothing.
        await saveA;
        await saveB;
        Assert.Equal(1, lostStep.Fired);
        foreach (var run in new[] { a.Run, b.Run })
        {
            Assert.Equal(1, await Steps(f, run));
            Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_step_attempts WHERE run_id = @r", ("r", run)));
        }

        // A claim is not run again in place: its caller gets the unknown outcome under its own attempt, and the same attempt's next
        // claim finds the run it already owns (the retake), with the activation recorded once.
        var unknown = await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => claimed);
        Assert.Equal(claim.Attempt, unknown.CommandId);
        Assert.Equal(1, lostClaim.Fired);
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND state = 'running' AND owner_attempt = @a",
            ("r", claim.Run), ("a", claim.Attempt)));
        Assert.NotNull(await store.ClaimAsync(claim.Run, 1, null, claim.Job, claim.Attempt, (_, _) => true, Ct));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_activations WHERE run_id = @r", ("r", claim.Run)));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-ABANDON-READ")]
    public async Task An_abandon_check_reads_without_the_writer()
    {
        await using var f = await DriverFixture.StartAsync("wf_abandon_read_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var r = await TakeAsync(f, w, c, 0);
        Assert.NotNull(await store.ClaimAsync(r.Run, 1, null, r.Job, r.Attempt, (_, _) => true, Ct));
        Assert.True(await Client(w).CancelAsync(new WorkflowRunId(r.Run)));

        var (held, release) = await HoldWriterAsync(w);
        using (release)
        {
            try
            {
                // The writer is held: the poll answers from a reader snapshot, both for a run with a latched reason and for one without.
                Assert.Equal("cancelled", await store.AbandonReasonAsync(r.Run, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
                Assert.Null(await store.AbandonReasonAsync(Guid.NewGuid(), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
                Assert.False(held.IsCompleted);
            }
            finally
            {
                release.Set();
            }

            Assert.True(await held);
        }
    }
}
