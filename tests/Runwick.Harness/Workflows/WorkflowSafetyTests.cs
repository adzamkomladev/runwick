using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

/// <summary>
/// Store safety on every store (Astra review, 24 §2.3, §8, §9): the activation job's lease fences claims and writes, a due deadline
/// is latched at claim, abandonment retires open waits, message IDs stay duplicates across a continuation chain.
/// </summary>
public abstract class WorkflowSafetyTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    static async Task<List<string>> Waits(WorkerHost w, WorkflowRunId run) =>
        [.. (await Store(w).ReadRunAsync(run.Value, CancellationToken.None))!.Waits.OrderBy(x => x.WaitId, StringComparer.Ordinal)
            .Select(x => x.Kind + "|" + x.EventName + "|" + x.State)];

    [Fact]
    public async Task Renewal_wave_isolates_step_observations_and_hides_them_on_expiry_and_reclaim()
    {
        await using var f = await Start("wf_wave");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        async Task<(Guid Run, LeaseHandle Lease)> Claim()
        {
            var id = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId.Value;
            var lease = (await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromSeconds(30))).Handle;
            Assert.NotNull(await store.ClaimAsync(id, 1, null, lease.JobId, lease.AttemptId, (_, _) => true, CancellationToken.None));
            return (id, lease);
        }

        var (a, first) = await Claim();
        var (b, second) = await Claim();
        async Task<string?> Sample(Guid run) => (await store.ReadRunMetadataAsync(run, CancellationToken.None))!.RunningStepsJson;
        const string Charge = """{"s1":"charge"}""";
        const string Ship = """{"s2":"ship"}""";
        var wave = (ILeaseBatchStore)c.Driver;
        var samples = new Dictionary<Guid, string> { [first.AttemptId] = Charge, [second.AttemptId] = Ship };
        var reply = await wave.RenewManyAsync(c.Command(new RenewManyRequest([second, first], TimeSpan.FromSeconds(2), samples)), CancellationToken.None);
        Assert.All(reply.Value!.Outcomes, item => Assert.Equal(StoreStatus.Applied, item.Status));
        Assert.Equal(Charge, await Sample(a));
        Assert.Equal(Ship, await Sample(b));

        // A wrong token cannot overwrite the first report. The live sibling clears its previous sample.
        var stale = first with { OwnershipToken = Guid.NewGuid() };
        var mixed = new RenewManyRequest([stale, second], TimeSpan.FromSeconds(30), new Dictionary<Guid, string> { [first.AttemptId] = Ship });
        var result = await wave.RenewManyAsync(c.Command(mixed), CancellationToken.None);
        Assert.Equal(StoreStatus.StaleLease, result.Value!.Outcomes[0].Status);
        Assert.Equal(StoreStatus.Applied, result.Value.Outcomes[1].Status);
        Assert.Equal(Charge, await Sample(a));
        Assert.Null(await Sample(b));

        var expiry = reply.Value.Outcomes[1].Value!.Lease.ExpiresAt;
        await Task.Delay(expiry - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500));
        Assert.Null(await Sample(a));
        Assert.Equal(StoreStatus.Applied, (await c.RecoverAsync(new ExpiredLease(first.JobId, first.AttemptId, first.OwnershipToken, "running", expiry))).Status);
        var replacement = (await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromSeconds(30))).Handle;
        Assert.Equal(first.JobId, replacement.JobId);
        Assert.NotNull(await store.ClaimAsync(a, 1, null, first.JobId, replacement.AttemptId, (_, _) => true, CancellationToken.None));
        Assert.Null(await Sample(a));
    }

    [Fact]
    [Trait("Case", "WF-FENCE-LEASE")]
    public async Task An_attempt_whose_lease_expired_can_neither_claim_nor_write_and_the_next_attempt_takes_the_run()
    {
        await using var f = await Start("wf_lease");
        await using var w = Host(f, new SuiteScripts());
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId;
        var c = await f.OpenClient();
        var store = Store(w);
        var stale = await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromSeconds(2));
        var (job, attempt) = (stale.Handle.JobId, stale.Handle.AttemptId);
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, job, attempt, (_, _) => true, CancellationToken.None));

        var step = new SavedStep("s1", 0, "step", "charge", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        StepAttempt[] attempts = [new(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded", null)];
        var none = new Dictionary<string, string>();

        // The lease ran out: the run still names this attempt, but the store refuses its claim and its checkpoint.
        await Task.Delay(stale.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500));
        Assert.Null(await store.ClaimAsync(run.Value, 1, null, job, attempt, (_, _) => true, CancellationToken.None));
        var save = await Assert.ThrowsAsync<WorkflowException>(() => store.SaveStepAsync(run.Value, attempt, "s1", step, attempts, none, CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, save.Code);
        Assert.Empty((await store.ReadRunAsync(run.Value, CancellationToken.None))!.Steps);
        var read = await Assert.ThrowsAsync<WorkflowException>(() => store.ReadValuesAsync(run.Value, attempt, "step", ["s1"], CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, read.Code); // nor read replay values, though no attempt has taken the run yet

        // Recovery retries the job; its next attempt takes the run back and writes, and the stale one still cannot.
        Assert.Equal(StoreStatus.Applied, (await c.RecoverAsync(new ExpiredLease(job, attempt, stale.Handle.OwnershipToken, "running", stale.ExpiresAt))).Status);
        var current = await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromSeconds(30));
        Assert.Equal(job, current.Handle.JobId);
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, job, current.Handle.AttemptId, (_, _) => true, CancellationToken.None));
        var park = await Assert.ThrowsAsync<WorkflowException>(() => store.ParkAsync(run.Value, attempt,
            [new WaitRecord("w1", "event", "go", null, "open", null)], none, w.Services, CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, park.Code);
        await store.SaveStepAsync(run.Value, current.Handle.AttemptId, "s1", step, attempts, none, CancellationToken.None);
        Assert.Single((await store.ReadRunAsync(run.Value, CancellationToken.None))!.Steps);
        Assert.Equal("1"u8.ToArray(), (await store.ReadValuesAsync(run.Value, current.Handle.AttemptId, "step", ["s1"], CancellationToken.None))["s1"]);
        await Assert.ThrowsAsync<WorkflowException>(() => store.ReadValuesAsync(run.Value, attempt, "step", ["s1"], CancellationToken.None));
        Assert.Null(await store.ClaimAsync(run.Value, 1, null, Guid.NewGuid(), Guid.NewGuid(), (_, _) => true, CancellationToken.None));
    }

    [Fact]
    [Trait("Case", "WF-LATCH-CLAIM")]
    public async Task A_deadline_due_before_the_claim_is_latched_by_the_claim_so_the_body_never_runs()
    {
        await using var f = await Start("wf_latch");
        await using var w = Host(f, new SuiteScripts());
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"), new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(1) })).RunId;
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        var c = await f.OpenClient();
        LeaseGrant first;
        do
        {
            first = await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromSeconds(30)); // the start activation, not the deadline's
            var snapshot = await Store(w).ClaimAsync(run.Value, 1, null, first.Handle.JobId, first.Handle.AttemptId, (_, _) => true, CancellationToken.None);
            if (snapshot is not null)
            {
                Assert.Equal("timed_out", snapshot.AbandonReason);
                Assert.Equal("timed_out", (await Store(w).AbandonReasonAsync(run.Value, CancellationToken.None)));
                return;
            }
        }
        while (true);
    }

    [Fact]
    [Trait("Case", "WF-ABANDON-WAITS")]
    public async Task Cancelling_a_parked_run_retires_its_open_waits_so_a_later_message_wakes_nothing()
    {
        await using var f = await Start("wf_retire");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go", TimeSpan.FromHours(1))).Value ?? "none";
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("wait"))).RunId;
        await WorkerHost.WaitUntil(() => Client(w).GetAsync(run).GetAwaiter().GetResult()!.State == "waiting", Long, "waiting");
        Assert.True(await Client(w).CancelAsync(run));
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long)).Status);
        Assert.Equal(["event|go|retired"], await Waits(w, run));
        Assert.Equal(SignalDisposition.RunClosed, (await Client(w).SignalAsync(run, "go", "late", "m-late")).Disposition);
    }

    /// <summary>A payment provider fixture keyed by idempotency key: charges and refunds are counted, and a lookup can be made to fail.</summary>
    sealed class Provider(bool lookupFails)
    {
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _charges = new(StringComparer.Ordinal);
        int _refunds;
        int _lookups;

        public int Charges => _charges.Values.Sum();

        public int Refunds => Volatile.Read(ref _refunds);

        public int Lookups => Volatile.Read(ref _lookups);

        public void Charge(string key) => _charges.AddOrUpdate(key, 1, (_, n) => n + 1);

        public bool Exists(string key)
        {
            Interlocked.Increment(ref _lookups);
            return lookupFails ? throw new InvalidOperationException("provider unreachable") : _charges.ContainsKey(key);
        }

        public void Refund(string key)
        {
            Assert.True(_charges.ContainsKey(key));
            Interlocked.Increment(ref _refunds);
        }
    }

    [Fact]
    [Trait("Case", "WF08")]
    public async Task Cancellation_before_a_delayed_retry_save_retires_only_the_handlers_retry()
    {
        await using var f = await Start("wf_cancel_retry");
        var scripts = new SuiteScripts();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["pay"] = async (_, wf, _) =>
        {
            await wf.TryStepAsync<int>("charge", async () =>
            {
                scripts.Hit("charge");
                running.TrySetResult();
                await release.Task;
                return StepResult<int>.Retry("busy", TimeSpan.FromDays(1));
            });
            return "paid";
        };
        scripts.Cleanups["pay"] = (wf, _) => wf.TryStepAsync<int>("refund", () => Task.FromResult(
            scripts.Hit("refund") == 1 ? StepResult<int>.Retry("busy", TimeSpan.FromSeconds(1)) : StepResult<int>.Succeeded(1)));
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("pay"))).RunId;
        await running.Task.WaitAsync(Long);
        try
        {
            Assert.True(await client.CancelAsync(run));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await client.WaitForResultAsync<string>(run).WaitAsync(Long)).Status);
        Assert.Equal("completed", (await client.GetAsync(run))!.CleanupState);
        Assert.Equal((1, 2), (scripts.Count("charge"), scripts.Count("refund")));
        Assert.Equal(["retry||resolved", "retry||retired"], (await Waits(w, run)).Order(StringComparer.Ordinal));
    }

    [Theory]
    [Trait("Case", "WF29")]
    [InlineData("exists")]
    [InlineData("absent")]
    [InlineData("unknown")]
    public async Task A_cancel_after_the_charge_but_before_its_result_is_saved_refunds_once_skips_or_leaves_the_cleanup_unresolved(string fixture)
    {
        await using var f = await Start("wf_refund");
        var provider = new Provider(lookupFails: fixture == "unknown");
        var scripts = new SuiteScripts();
        var charged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? key = null;
        scripts.Scripts["pay"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", async s =>
            {
                key = s.IdempotencyKey; // stable: the same key on every try, available before the body acts
                if (fixture != "absent")
                {
                    provider.Charge(key); // "absent": the provider never took the request
                }

                charged.TrySetResult();
                await release.Task; // ignores cancellation: the body ends, and its result is saved, after the cancel
                return 1;
            });
            return "paid";
        };
        scripts.Cleanups["pay"] = (wf, _) => wf.StepAsync("refund", () =>
        {
            if (provider.Exists(key!))
            {
                provider.Refund(key!);
            }

            return Task.CompletedTask;
        });

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("pay"))).RunId;
        await charged.Task.WaitAsync(Long);
        Assert.True(await client.CancelAsync(run));
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal("running", (await client.GetAsync(run))!.State); // the slot is held until the body ends
        release.SetResult();
        var outcome = await client.WaitForResultAsync<string>(run).WaitAsync(Long);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, outcome.Status);

        var cleanup = (await client.GetAsync(run))!.CleanupState;
        Assert.Equal(fixture == "absent" ? 0 : 1, provider.Charges); // no second charge, whatever the cleanup does
        switch (fixture)
        {
            case "exists":
                Assert.Equal(("completed", 1), (cleanup, provider.Refunds));
                break;
            case "absent":
                Assert.Equal(("completed", 0), (cleanup, provider.Refunds));
                break;
            default:
                // Unverifiable: no blind refund; the failed cleanup stays visible next to the original reason.
                Assert.Equal(("failed", 0), (cleanup, provider.Refunds));
                Assert.Contains("Cleanup failed", outcome.Error!.Message, StringComparison.Ordinal);
                Assert.True(provider.Lookups >= 1);
                break;
        }

        Assert.Equal(RunwickErrorCodes.WorkflowCancelled, outcome.Error!.Code);
    }

    [Fact]
    [Trait("Case", "WF-DEDUP-CHAIN")]
    [Trait("Case", "WF10")]
    public async Task A_message_consumed_before_continue_as_new_stays_a_duplicate_for_the_successor()
    {
        await using var f = await Start("wf_dedup");
        var scripts = new SuiteScripts();
        scripts.Scripts["chain"] = async (input, wf, _) =>
        {
            var go = await wf.WaitForEventAsync<string>("go");
            if (input.N == 0)
            {
                await wf.ContinueAsNewAsync(new SuiteWorkflow("chain", 1));
            }

            return go.Value!;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var first = (await client.StartAsync(new SuiteWorkflow("chain"), new WorkflowStartOptions { BusinessId = "chain-1" })).RunId;
        await WorkerHost.WaitUntil(() => client.GetAsync(first).GetAwaiter().GetResult()!.State == "waiting", Long, "waiting");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(first, "go", "one", "m1")).Disposition);
        await WorkerHost.WaitUntil(() => client.GetAsync(first).GetAwaiter().GetResult()!.SuccessorRunId is not null, Long, "continued");
        var next = (await client.GetAsync(first))!.SuccessorRunId!.Value;

        // The producer lost the first reply and resends m1 to the business ID's current run: it is a duplicate, not a new message.
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(next, "go", "one", "m1")).Disposition);
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(next, "go", "two", "m2")).Disposition);
        Assert.Equal("two", (await client.WaitForResultAsync<string>(next).WaitAsync(Long)).Value);
        // A sender still addressing the predecessor must also see IDs first accepted by the successor.
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(first, "go", "two", "m2")).Disposition);
        Assert.Equal(SignalDisposition.RunClosed, (await client.SignalAsync(first, "go", "new", "m3")).Disposition);
    }

    [Theory]
    [Trait("Case", "WF08")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cleanup_approval_must_be_replayed_before_a_refund_but_the_abandoned_handlers_wait_is_ignored(bool removeApproval)
    {
        await using var f = await Start("wf_cleanup_wait");
        var scripts = new SuiteScripts();
        scripts.Scripts["pay"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("ship")).Value!;
        scripts.Cleanups["pay"] = async (wf, _) =>
        {
            if (scripts.Hit("cleanup-version") == 1 || !removeApproval)
            {
                await wf.WaitForEventAsync<string>("confirm-refund");
            }
            await wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("refund")));
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("pay"))).RunId;
        await WorkerHost.WaitUntil(() => Waits(w, run).GetAwaiter().GetResult().Contains("event|ship|open"), Long, "handler parked");
        Assert.True(await client.CancelAsync(run));
        await WorkerHost.WaitUntil(() => Waits(w, run).GetAwaiter().GetResult().Contains("event|confirm-refund|open"), Long, "cleanup parked");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "confirm-refund", "yes", "m1")).Disposition);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await client.WaitForResultAsync<string>(run).WaitAsync(Long)).Status);
        var read = (await Store(w).ReadRunAsync(run.Value, CancellationToken.None))!;
        Assert.Equal(removeApproval ? "failed" : "completed", read.Head.CleanupState);
        Assert.Equal(removeApproval ? 0 : 1, scripts.Count("refund"));
        if (removeApproval)
        {
            Assert.StartsWith(RunwickErrorCodes.WorkflowReplayMismatch, read.CleanupError, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Case", "WF-CLEANUP-RETRY")]
    public async Task A_renamed_cleanup_step_whose_parked_retry_its_timer_resolved_fails_the_cleanup_as_a_replay_mismatch()
    {
        await using var f = await Start("wf_cleanup_retry");
        var scripts = new SuiteScripts();
        var name = "refund";
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        scripts.Cleanups["wait"] = (wf, _) =>
        {
            var step = name;
            return wf.TryStepAsync(step, () => Task.FromResult(scripts.Hit(step) == 1
                ? StepResult<int>.Retry("busy", TimeSpan.FromSeconds(3)) : StepResult<int>.Succeeded(1)));
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("wait"))).RunId;
        await WorkerHost.WaitUntil(() => client.GetAsync(run).GetAwaiter().GetResult()!.State == "waiting", Long, "waiting");
        Assert.True(await client.CancelAsync(run));

        // The cleanup parked on its retry (the store keeps whose retry it is); a deployment renames the step before the timer.
        await WorkerHost.WaitUntil(() => Waits(w, run).GetAwaiter().GetResult().Contains("retry||open"), Long, "cleanup retry parked");
        name = "refund-renamed";
        var outcome = await client.WaitForResultAsync<string>(run).WaitAsync(Long);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, outcome.Status);
        Assert.Equal((1, 0), (scripts.Count("refund"), scripts.Count("refund-renamed")));
        var read = (await Store(w).ReadRunAsync(run.Value, CancellationToken.None))!;
        Assert.Equal("failed", read.Head.CleanupState);
        Assert.StartsWith(RunwickErrorCodes.WorkflowReplayMismatch, read.CleanupError, StringComparison.Ordinal);
    }
}

/// <summary>Real activation attempts for the fence tests: reserved and begun as a worker would, their leases expired and recovered.</summary>
internal static class WorkflowLeases
{
    /// <summary>Reserves and begins the next activation job as a worker would, with the lease given.</summary>
    public static async Task<LeaseGrant> TakeActivationAsync(TestClient c, WorkerHost w, TimeSpan lease)
    {
        var until = DateTimeOffset.UtcNow + Long;
        while (true)
        {
            if ((await c.ReserveAsync(lease: lease, contracts: w.Engine.Contracts).ConfigureAwait(false)).Value is { } reserved)
            {
                var begun = await c.BeginAsync(reserved.Lease.Handle).ConfigureAwait(false);
                Assert.True(begun.Reply.Status == StoreStatus.Applied, begun.Reply.ToString());
                return reserved.Lease with { ExpiresAt = begun.Reply.Value!.Lease.ExpiresAt };
            }

            Assert.True(DateTimeOffset.UtcNow < until, "no activation to reserve");
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A run's start activation claimed by one real attempt whose lease then expired, and claimed again (the lease-loss retake) by the
    /// job's next attempt after recovery (24 §2.3): the stale attempt still named by nothing, the current one owning the run.
    /// </summary>
    public static async Task<(Guid Job, Guid Stale, Guid Current)> StaleAndCurrentAsync(DriverFixture f, WorkerHost w, WorkflowRunId run)
    {
        var c = await f.OpenClient().ConfigureAwait(false);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var stale = await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, stale.Handle.JobId, stale.Handle.AttemptId, (_, _) => true, CancellationToken.None)
            .ConfigureAwait(false));
        await Task.Delay(stale.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
        var recovered = await c.RecoverAsync(new ExpiredLease(stale.Handle.JobId, stale.Handle.AttemptId, stale.Handle.OwnershipToken, "running", stale.ExpiresAt))
            .ConfigureAwait(false);
        Assert.True(recovered.Status == StoreStatus.Applied, recovered.ToString());
        var current = await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        Assert.Equal(stale.Handle.JobId, current.Handle.JobId);
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, current.Handle.JobId, current.Handle.AttemptId, (_, _) => true, CancellationToken.None)
            .ConfigureAwait(false));
        return (stale.Handle.JobId, stale.Handle.AttemptId, current.Handle.AttemptId);
    }
}
