using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Faults;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Redis.Store;
using Runwick.Workflows;
using StackExchange.Redis;

namespace Runwick.Redis.Tests;

/// <summary>
/// Redis faults on workflow transitions (WF11, 22 §12): successive write-prefix interruptions and a
/// genuine lost final reply (the script ran and published, the connection then fails) for start, step save, park, finish and an operator
/// control; a script and function reload mid-run; a kill -9 and AOF restart with workflows parked.
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-CRASH")]
public sealed class RedisWorkflowFaultTests
{
    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static readonly ControlActor Operator = new("ops@example.test", "Operator", "test", "test reason");

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static IWorkflowClient Client(WorkerHost w) => w.Services.GetRequiredService<IWorkflowClient>();

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    /// <summary>A one-slot host whose workflow store goes through the fault injector and whose Redis client the seam can interrupt.</summary>
    static WorkerHost Host(string connectionString, string application, SuiteScripts scripts, RedisInterrupt seam,
        string control = WorkflowAction.Pause, CtlScripts? controls = null)
    {
        var w = WorkerHost.Create(connectionString, application, new HarnessFaultInjector(), 1,
            services: s => s.AddSingleton(scripts).AddSingleton(seam).AddSingleton(controls ?? new CtlScripts()),
            configure: r =>
            {
                if (controls is not null)
                {
                    r.AddWorkflow<CtlWorkflow, CtlHandler>();
                }

                r.AddWorkflow<SuiteWorkflow, SuiteHandler>().ConfigureJob<WorkflowActivation>()
                    .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(10);
            },
            overrides: WorkflowStoreFaults.Install);
        var client = w.Services.GetRequiredService<RedisStore>().Runner.Client;
        var lose = 0;
        // Both seams are aimed at the target transition's own scripts: a lease renewal, a claim or the recovery script running at the
        // same moment in this process is never cut (a cut there could refuse the target call before it ran).
        seam.SetFailAfter = n =>
        {
            client.FailAfterOperation = n > 0 ? RedisOperation(seam.Target, control) : null;
            client.FailAfter = n;
        };
        seam.SetLoseReply = on => Volatile.Write(ref lose, on ? 1 : 0);
        client.Traced = (_, args, _) =>
        {
            // The target's write script (its operation is ARGV 3) ran to the end and published; its reply is then lost on the wire.
            if (args.Length > 2 && (string?)args[2] == RedisOperation(seam.Target, control) && Interlocked.Exchange(ref lose, 0) == 1)
            {
                Interlocked.Increment(ref seam.RepliesLost);
                throw new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "reply lost (injected)", null, CommandStatus.Sent);
            }
        };
        return w;
    }

    /// <summary>The Redis store operation (script ARGV 3) of a workflow store call.</summary>
    static string? RedisOperation(string? target, string control) => target switch
    {
        WorkflowStoreFaults.Start => "WorkflowStart",
        WorkflowStoreFaults.SaveStep => "WorkflowSaveStep",
        WorkflowStoreFaults.Park => "WorkflowPark",
        WorkflowStoreFaults.Signal => "WorkflowSignal",
        WorkflowStoreFaults.Finish => "WorkflowFinish",
        WorkflowStoreFaults.Continue => "WorkflowContinue",
        WorkflowStoreFaults.Control => control,
        _ => null,
    };

    /// <summary>charge (counted per order, and per idempotency key), an approval, ship (counted per order).</summary>
    static SuiteScripts Scripts()
    {
        var scripts = new SuiteScripts();
        scripts.Scripts["order"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", s =>
            {
                scripts.Hit("charge-" + input.N);
                scripts.Hit("charge-key-" + input.N + "|" + s.IdempotencyKey); // the effect ledger: one entry per key
                return Task.FromResult("ch-" + input.N);
            });
            var approval = await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("ship", () =>
            {
                scripts.Hit("ship-" + input.N);
                return Task.CompletedTask;
            });
            return charge + ":" + approval.Value;
        };
        return scripts;
    }

    /// <summary>The run's state; null while the store answers Recovering or the read fails for a moment.</summary>
    static async Task<string?> State(WorkerHost w, WorkflowRunId run)
    {
        try
        {
            return (await Store(w).ReadRunAsync(run.Value, Ct))?.Head.State;
        }
        catch (Exception ex) when (ex is StoreNotAppliedException or StoreOutcomeUnknownException or RedisException or WorkflowException)
        {
            return null;
        }
    }

    static Task WaitState(WorkerHost w, WorkflowRunId run, string state) =>
        WorkerHost.WaitUntil(() => State(w, run).GetAwaiter().GetResult() == state, Long, $"run {run} {state}");

    /// <summary>Retries a call the store answered Recovering (or not applied) until recovery finished the pending intent.</summary>
    static async Task<T> Settled<T>(Func<Task<T>> call)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (i < 100 && ex is StoreNotAppliedException or StoreOutcomeUnknownException or RedisException
                || i < 100 && ex is WorkflowException { Code: "store_recovering" or "store_unavailable" })
            {
                await Task.Delay(100, Ct);
            }
        }
    }

    static async Task<WorkflowCommand> Cmd(WorkerHost w, WorkflowRunId run)
    {
        var row = (await Settled(() => Store(w).GetAsync(run.Value, CancellationToken.None)))!;
        return new WorkflowCommand(Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation);
    }

    public static TheoryData<string> Transitions =>
        [WorkflowStoreFaults.Start, WorkflowStoreFaults.SaveStep, WorkflowStoreFaults.Park, WorkflowStoreFaults.Finish, WorkflowStoreFaults.Control];

    // Reading the committed result can beat the proxy's catch block. Await the
    // armed call itself and distinguish the intended fault from an unrelated outage.
    static async Task<bool> AssertCut(Task<Exception?> observation, int writes)
    {
        var failure = await observation.WaitAsync(Long, Ct);
        var unknown = Assert.IsType<StoreOutcomeUnknownException>(failure);
        if (writes == 0)
        {
            var lost = Assert.IsType<RedisConnectionException>(unknown.InnerException);
            Assert.Contains("reply lost (injected)", lost.Message, StringComparison.Ordinal);
            return true;
        }
        else
        {
            var server = Assert.IsType<RedisServerException>(unknown.InnerException);
            if (server.Message.Contains($"INJECTED reply lost after write {writes}", StringComparison.Ordinal))
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"Publication at write {writes}");
                return true;
            }

            Assert.Contains($"INJECTED failure after write {writes}", server.Message, StringComparison.Ordinal);
            return false;
        }
    }

    // The final write produces a distinct Lua error. Require that witness
    // before testing connection loss (cut zero); a successful call or a
    // missing injection must never masquerade as the end of the sequence.
    static int NextCut(int writes, bool published)
    {
        Assert.InRange(writes, 1, 96);
        return published ? 0 : writes + 1;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF06")]
    public async Task Interrupted_signal_recovers_the_original_value_and_consumption_after_producer_restart(bool early)
    {
        await using var f = await DriverFixture.StartAsync("wf_rdsig_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var scripts = new SuiteScripts();
        scripts.Scripts["receive"] = async (input, wf, _) =>
        {
            if (early)
            {
                await wf.WaitForEventAsync<string>("release");
            }

            var message = await wf.WaitForEventAsync<string>("item");
            return await wf.StepAsync("apply", () =>
            {
                scripts.Hit("apply-" + input.N);
                return Task.FromResult(message.Value!);
            });
        };
        await using var worker = Host(f.ClientConnectionString("worker"), f.Application, scripts, new RedisInterrupt());
        await worker.StartAsync();
        bool published;
        for (var cut = 1; ; cut = NextCut(cut, published))
        {
            var run = (await Client(worker).StartAsync(new SuiteWorkflow("receive", cut), ct: Ct)).RunId;
            await WaitState(worker, run, "waiting");
            var seam = new RedisInterrupt();
            await using (var producer = Host(f.ClientConnectionString("sender"), f.Application, scripts, seam))
            {
                var observation = seam.Arm(WorkflowStoreFaults.Signal, cut);
                await Assert.ThrowsAnyAsync<Exception>(() => Client(producer).SignalAsync(run, "item", "original", "item-1", ct: Ct));
                published = await AssertCut(observation, cut);
            }

            await using var next = Host(f.ClientConnectionString("replacement"), f.Application, scripts, new RedisInterrupt());
            var client = Client(next);
            var replay = await Settled(() => client.SignalAsync(run, "item", "changed", "item-1", ct: Ct));
            Assert.Equal(SignalDisposition.Duplicate, replay.Disposition);
            if (early)
            {
                Assert.Equal("waiting", await State(worker, run));
                Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "release", "go", "go-1", ct: Ct)).Disposition);
            }

            Assert.Equal("original", (await client.WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
            var history = (await Store(next).ReadRunAsync(run.Value, Ct))!;
            var item = Assert.Single(history.Inbox, m => m.MessageId == "item-1");
            Assert.Equal(Assert.Single(history.Waits, w => w.EventName == "item").WaitId, item.ConsumedByWait);
            Assert.Equal(early ? 2 : 1, history.Inbox.Count);
            Assert.Equal(1, scripts.Count("apply-" + cut));
            if (cut == 0)
            {
                break;
            }
        }
    }

    [Fact]
    [Trait("Case", "WF10")]
    [Trait("Case", "WF11")]
    public async Task Interrupted_continuation_moves_the_binding_and_unconsumed_message_once()
    {
        await using var f = await DriverFixture.StartAsync("wf_rdchain_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var scripts = new SuiteScripts();
        scripts.Scripts["before"] = async (input, wf, _) =>
        {
            await wf.WaitForEventAsync<string>("go");
            await wf.ContinueAsNewAsync(new SuiteWorkflow("after", input.N));
            return "unreachable";
        };
        scripts.Scripts["after"] = async (input, wf, _) =>
        {
            var value = await wf.WaitForEventAsync<string>("carry");
            return await wf.StepAsync("apply", () =>
            {
                scripts.Hit("apply-" + input.N);
                return Task.FromResult(value.Value!);
            });
        };
        var seam = new RedisInterrupt();
        await using var w = Host(f.ClientConnectionString("worker"), f.Application, scripts, seam);
        await w.StartAsync();
        var client = Client(w);
        var orders = 0;
        bool published;
        for (var cut = 1; ; cut = NextCut(cut, published))
        {
            orders++;
            var business = "chain-" + cut;
            var first = (await client.StartAsync(new SuiteWorkflow("before", cut), new WorkflowStartOptions { BusinessId = business }, Ct)).RunId;
            await WaitState(w, first, "waiting");
            Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(first, "carry", business, "m1", ct: Ct)).Disposition);
            var observation = seam.Arm(WorkflowStoreFaults.Continue, cut);
            Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(first, "go", "go", "m2", ct: Ct)).Disposition);
            await WaitState(w, first, "continued");
            published = await AssertCut(observation, cut);
            var next = (await client.GetAsync(first, Ct))!.SuccessorRunId!.Value;
            await WaitState(w, next, "completed");
            Assert.Equal(business, (await client.WaitForResultAsync<string>(next, Ct).WaitAsync(Long, Ct)).Value);
            Assert.Equal(next.Value, await Store(w).FindByBusinessIdAsync("test.suite", business, Ct));
            Assert.Single((await Store(w).ReadRunAsync(next.Value, Ct))!.Inbox);
            Assert.Equal(1, scripts.Count("apply-" + cut));
            Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(next, "go", "go", "m2", ct: Ct)).Disposition);
            Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(first, "carry", business, "m1", ct: Ct)).Disposition);
            if (cut == 0)
            {
                break;
            }
        }

        Assert.Equal(1, seam.RepliesLost);
        Assert.Equal(2 * orders, (await Store(w).ListRunsAsync(new WorkflowRunFilter(null), null, 200, Ct)).Count);
    }

    /// <summary>
    /// WF11 on Redis: interrupt every write prefix of each fixture and lose its final reply after full publication.
    /// Every order still ends with one run and binding, one charge,
    /// one ship, one message and two finished activations: either no effect or the full published decision, never a partial one.
    /// </summary>
    [Theory]
    [MemberData(nameof(Transitions))]
    [Trait("Case", "WF11")]
    public async Task Each_workflow_transition_interrupted_after_each_write_or_with_its_final_reply_lost_applies_once(string transition)
    {
        await using var f = await DriverFixture.StartAsync("wf_rdint_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var scripts = Scripts();
        var seam = new RedisInterrupt();
        await using var w = Host(f.ClientConnectionString("worker"), f.Application, scripts, seam);
        await w.StartAsync();
        var n = 0;
        bool published;
        for (var writes = 1; ; writes = NextCut(writes, published))
        {
            n++;
            var cut = writes > 0 ? $"cut after write {writes}" : "final reply lost after full publication";
            try
            {
                published = await OneOrder(n, writes);
                if (writes == 0)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{transition}, order {n}: {cut}. {ex.Message}", ex);
            }
        }

        Assert.Equal(1, seam.RepliesLost);
        Assert.Equal(n, (await Store(w).ListRunsAsync(new WorkflowRunFilter(null), null, 100, Ct)).Count);

        async Task<bool> OneOrder(int n, int writes)
        {
            var input = new SuiteWorkflow("order", n);
            var options = new WorkflowStartOptions { BusinessId = "order-" + n };
            WorkflowRunId run;
            Task<Exception?>? observation = null;
            if (transition == WorkflowStoreFaults.Start)
            {
                observation = seam.Arm(transition, writes);
                try
                {
                    await Client(w).StartAsync(input, options, Ct);
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    // the outcome is unknown: the same start again resolves it
                }

                run = (await Settled(() => Client(w).StartAsync(input, options, Ct))).RunId;
            }
            else
            {
                if (transition != WorkflowStoreFaults.Control)
                {
                    observation = seam.Arm(transition, writes); // charge save, park on the approval, or the finish
                }

                run = (await Client(w).StartAsync(input, options, Ct)).RunId;
            }

            await WaitState(w, run, "waiting");
            if (transition == WorkflowStoreFaults.Control)
            {
                var pause = await Cmd(w, run);
                observation = seam.Arm(transition, writes);
                try
                {
                    await Control(w).PauseAsync(pause, Ct);
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                }

                var replay = await Settled(() => Control(w).PauseAsync(pause, Ct));
                Assert.True(replay.Status == StoreStatus.Applied, replay.ToString());
                Assert.Equal(StoreStatus.Applied, (await Control(w).ResumeAsync(await Cmd(w, run), Ct)).Status);
                await WaitState(w, run, "waiting");
                Assert.Equal(2, (await Store(w).ReadRunAsync(run.Value, Ct))!.History.Count);
            }

            Assert.Contains((await Settled(() => Client(w).SignalAsync(run, "approval", "yes", "m-" + n, ct: Ct))).Disposition,
                new[] { SignalDisposition.Accepted, SignalDisposition.Duplicate });
            var outcome = await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);
            Assert.Equal((WorkflowOutcomeStatus.Completed, $"ch-{n}:yes"), (outcome.Status, outcome.Value));
            var finished = await AssertCut(observation!, writes);
            // One idempotency key for every call of the step (one effect at an idempotent service); and with the cut aimed at the
            // transition's own script the body ran once: a cut or answerless save is finished by recovery, never lost.
            Assert.Single(scripts.Counters.Keys, k => k.StartsWith("charge-key-" + n + "|", StringComparison.Ordinal));
            Assert.Equal((1, 1), (scripts.Count("charge-" + n), scripts.Count("ship-" + n)));

            var read = (await Store(w).ReadRunAsync(run.Value, Ct))!;
            Assert.Equal(["charge|succeeded|1", "ship|succeeded|1"], read.Steps.OrderBy(s => s.Ordinal).Select(s => s.Name + "|" + s.State + "|" + s.Attempts));
            Assert.Single(read.Inbox);
            Assert.Equal(run.Value, await Store(w).FindByBusinessIdAsync("test.suite", "order-" + n, Ct));
            var session = w.Services.GetRequiredService<IManagementSession>();
            var jobs = await session.ListJobsAsync(Admin, new JobListQuery(JobName: WorkflowActivation.Name, Limit: 500), Ct);
            var mine = (await Task.WhenAll(jobs.Items.Select(j => session.GetJobAsync(Admin, j.JobId, Ct)))).Where(j => j.WorkflowRunId == run.Value).ToList();
            Assert.Equal(2, mine.Count);
            Assert.All(mine, j => Assert.Equal("succeeded", j.Job.State));
            return finished;
        }
    }

    static IWorkflowControl Control(WorkerHost w) => w.Services.GetRequiredService<IWorkflowControl>();

    [Theory]
    [InlineData(WorkflowAction.Resume, "resumed")]
    [InlineData(WorkflowAction.Cancel, "cancelled")]
    [InlineData(WorkflowAction.Wake, "woken")]
    [InlineData(WorkflowAction.RetryStep, "retrying")]
    [InlineData(WorkflowAction.SupplyResult, "result_supplied")]
    [InlineData(WorkflowAction.Rerun, "rerun")]
    [InlineData(WorkflowAction.Compensate, "compensation_requested")]
    [Trait("Case", "WF11")]
    public async Task Interrupted_control_replays_one_decision_after_each_write(string action, string effect)
    {
        await using var f = await DriverFixture.StartAsync("wf_rdctl_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var scripts = new CtlScripts();
        var repair = action is WorkflowAction.RetryStep or WorkflowAction.SupplyResult;
        var sleep = action is WorkflowAction.Wake or WorkflowAction.Cancel or WorkflowAction.Resume;
        scripts.Scripts["control"] = async (input, wf, _) =>
        {
            if (sleep)
            {
                await wf.SleepAsync("later", TimeSpan.FromHours(1));
            }

            return await wf.StepAsync("charge", () =>
            {
                if (scripts.Hit("charge-" + input.N) == 1 && repair)
                {
                    throw new PermanentJobFailureException("declined", "declined");
                }

                return Task.FromResult("paid");
            });
        };
        scripts.Undo = (_, wf) => wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("refund-" + wf.RunId.Value)));
        var seam = new RedisInterrupt();
        WorkerHost Open(string name, RedisInterrupt fault) => Host(f.ClientConnectionString(name), f.Application, new SuiteScripts(), fault, action, scripts);
        await using var w = Open("worker", new RedisInterrupt());
        await w.StartAsync();
        bool published;
        for (var cut = 1; ; cut = NextCut(cut, published))
        {
            var run = (await Client(w).StartAsync(new CtlWorkflow("control", cut), ct: Ct)).RunId;
            await WaitState(w, run, sleep ? "waiting" : repair ? "needs_attention" : "completed");
            var before = (await Store(w).ReadRunAsync(run.Value, Ct))!;
            var id = sleep ? Assert.Single(before.Waits).WaitId : Assert.Single(before.Steps).StepId;
            if (action == WorkflowAction.Resume)
            {
                Assert.Equal(StoreStatus.Applied, (await Control(w).PauseAsync(await Cmd(w, run), Ct)).Status);
                Assert.Equal(StoreStatus.Applied, (await Control(w).WakeAsync(await Cmd(w, run), id, Ct)).Status);
                await WaitState(w, run, "ready");
            }

            var cmd = await Cmd(w, run);
            Task<StoreReply<WorkflowControlResult>> Send(IWorkflowControl c) => action switch
            {
                WorkflowAction.Resume => c.ResumeAsync(cmd, Ct),
                WorkflowAction.Cancel => c.CancelAsync(cmd, Ct),
                WorkflowAction.Wake => c.WakeAsync(cmd, id, Ct),
                WorkflowAction.RetryStep => c.RetryStepAsync(cmd, id, Ct),
                WorkflowAction.SupplyResult => c.SupplyResultAsync(cmd, id, "\"approved\"", Ct),
                WorkflowAction.Rerun => c.RerunAsync(cmd, id, Ct),
                WorkflowAction.Compensate => c.CompensateAsync(cmd, [id], Ct),
                _ => throw new ArgumentOutOfRangeException(nameof(action)),
            };
            await using (var sender = Open("sender", seam))
            {
                var observation = seam.Arm(WorkflowStoreFaults.Control, cut);
                await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => Send(Control(sender)));
                published = await AssertCut(observation, cut);
            }

            var replay = await Settled(() => Send(Control(w)));
            Assert.True(replay is { Status: StoreStatus.Applied, Replayed: true }, replay.ToString());
            Assert.Equal(effect, replay.Value!.Effect);
            if (action == WorkflowAction.Compensate)
            {
                await WorkerHost.WaitUntil(() => Store(w).ReadRunAsync(run.Value, Ct).GetAwaiter().GetResult()!.Head.CompensationState == "completed",
                    Long, "undo settled");
            }

            await WaitState(w, run, action == WorkflowAction.Cancel ? "cancelled" : "completed");
            var after = (await Store(w).ReadRunAsync(run.Value, Ct))!;
            Assert.Equal(action, Assert.Single(after.History, h => h.CommandId == cmd.CommandId).Operation);
            Assert.Equal(action == WorkflowAction.Rerun ? 2 : 1, after.Head.Generation);
            var audits = await w.Services.GetRequiredService<IManagementSession>().ListAuditAsync(Admin, new AuditQuery("workflow", run.Value.ToString("D")), Ct);
            Assert.Equal(action, Assert.Single(audits.Items, a => a.CommandId == cmd.CommandId).Operation);
            Assert.Equal(action switch
            {
                WorkflowAction.Cancel => 0,
                WorkflowAction.Rerun or WorkflowAction.RetryStep => 2,
                _ => 1,
            }, scripts.Count("charge-" + cut));
            if (action == WorkflowAction.SupplyResult)
            {
                Assert.Equal("approved", (await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
            }
            else if (action == WorkflowAction.Compensate)
            {
                Assert.Equal(1, scripts.Count("refund-" + run.Value));
                Assert.Single(after.Steps, s => s.Kind == "undone");
            }

            if (cut == 0)
            {
                break;
            }
        }

        Assert.Equal(1, seam.RepliesLost);
    }

    [Theory]
    [InlineData(WorkflowAction.Fork)]
    [InlineData(WorkflowAction.EditAndRerun)]
    [Trait("Case", "WF11")]
    public async Task Interrupted_branch_publishes_one_binding_receipt_and_source_decision(string action)
    {
        await using var f = await DriverFixture.StartAsync("wf_rdbranch_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var scripts = new SuiteScripts();
        scripts.Scripts["branch"] = async (input, wf, _) =>
        {
            var value = await wf.StepAsync("prepare", () =>
            {
                scripts.Hit("prepare-" + input.N);
                return Task.FromResult("value-" + input.N);
            });
            return await wf.StepAsync("publish", () =>
            {
                scripts.Hit("publish-" + input.N);
                return Task.FromResult(value);
            });
        };
        var fork = action == WorkflowAction.Fork;
        var seam = new RedisInterrupt();
        await using var w = Host(f.ClientConnectionString("worker"), f.Application, scripts, new RedisInterrupt());
        await w.StartAsync();
        var n = 0;
        bool published;
        for (var cut = 1; ; cut = NextCut(cut, published))
        {
            n++;
            var source = (await Client(w).StartAsync(new SuiteWorkflow("branch", n), ct: Ct)).RunId;
            await WaitState(w, source, "completed");
            var step = (await Store(w).ReadRunAsync(source.Value, Ct))!.Steps.Single(s => s.Name == "publish").StepId;
            var cmd = await Cmd(w, source);
            var business = "copy-" + n;
            Task<StoreReply<WorkflowControlResult>> Send(WorkerHost host) => fork
                ? Control(host).ForkAsync(cmd, step, business, Ct)
                : Control(host).EditAndRerunAsync(cmd, new SuiteWorkflow("branch", -n), business, Ct);

            await using (var sender = Host(f.ClientConnectionString("sender"), f.Application, scripts, seam, action))
            {
                var observation = seam.Arm(WorkflowStoreFaults.Control, cut);
                await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => Send(sender));
                published = await AssertCut(observation, cut);
            }

            // Preparing a fresh proposal generates another ID. The receipt must
            // name the original branch, including after a lost final reply.
            var reply = await Settled(() => Send(w));
            Assert.True(reply is { Status: StoreStatus.Applied, Replayed: true }, reply.ToString());
            Assert.Equal(fork ? "forked" : "edited", reply.Value!.Effect);
            var copy = new WorkflowRunId(reply.Value.NewRunId!.Value);
            Assert.Equal(copy.Value, await Store(w).FindByBusinessIdAsync("test.suite", business, Ct));
            await WaitState(w, copy, "completed");
            var saved = (await Store(w).ReadRunAsync(copy.Value, Ct))!;
            Assert.Equal(source.Value, saved.Head.SourceRunId);
            Assert.Equal(fork ? source.Value : (Guid?)null, saved.Steps.Single(s => s.Name == "prepare").InheritedFrom);
            Assert.Equal("value-" + (fork ? n : -n), (await Client(w).WaitForResultAsync<string>(copy, Ct).WaitAsync(Long, Ct)).Value);
            Assert.Equal((1, fork ? 2 : 1), (scripts.Count("prepare-" + n), scripts.Count("publish-" + n)));
            if (!fork)
            {
                Assert.Equal((1, 1), (scripts.Count("prepare-" + -n), scripts.Count("publish-" + -n)));
            }

            var session = w.Services.GetRequiredService<IManagementSession>();
            var history = Assert.Single((await session.ListWorkflowHistoryAsync(Admin, source.Value, cancellationToken: Ct)).Items);
            Assert.Equal((cmd.CommandId, copy.Value), (history.CommandId, history.NewRunId!.Value));
            var audit = Assert.Single((await session.ListAuditAsync(Admin, new AuditQuery("workflow", source.Value.ToString("D")), Ct)).Items);
            Assert.Equal(cmd.CommandId, audit.CommandId);
            Assert.Equal(copy.Value.ToString("D"), (string?)audit.Details["newRunId"]);
            if (cut == 0)
            {
                break;
            }
        }

        Assert.Equal(1, seam.RepliesLost);
        Assert.Equal(2 * n, (await Store(w).ListRunsAsync(new WorkflowRunFilter(null), null, 200, Ct)).Count);
    }

    /// <summary>
    /// WF11 on Redis: the scripts and the function library vanish (SCRIPT FLUSH, FUNCTION FLUSH) while a step body runs; the step save,
    /// the park, the signal and the finish reload them and every effect happens once. Its own server: flushes stay off the shared one.
    /// </summary>
    [Fact]
    [Trait("Case", "WF11")]
    public async Task A_script_and_function_reload_mid_run_loses_nothing_and_repeats_nothing()
    {
        await using var node = await RedisNode.StartAsync(namePrefix: "runwick-wf-reload-");
        await RunwickRedisMigrations.MigrateAsync(node.Configuration, Ct);
        var scripts = Scripts();
        var gate = new TaskCompletionSource();
        scripts.Scripts["gated"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", async () =>
            {
                scripts.Hit("charge-" + input.N);
                await gate.Task;
                return "ch-" + input.N;
            });
            var approval = await wf.WaitForEventAsync<string>("approval");
            return charge + ":" + approval.Value;
        };
        await using var w = Host(RedisServer.Prefix + node.Configuration, "wf_reload_" + Guid.NewGuid().ToString("N")[..8], scripts, new RedisInterrupt());
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("gated", 1), ct: Ct)).RunId;
        await WorkerHost.WaitUntil(() => scripts.Count("charge-1") == 1, Long, "charge body running");

        Assert.Equal("OK", await node.CliAsync("SCRIPT", "FLUSH"));
        Assert.Equal("OK", await node.CliAsync("FUNCTION", "FLUSH"));
        gate.SetResult();

        await WaitState(w, run, "waiting");
        Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(run, "approval", "yes", "m-1", ct: Ct)).Disposition);
        var outcome = await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ch-1:yes"), (outcome.Status, outcome.Value));
        Assert.Equal(1, scripts.Count("charge-1"));

        // A fresh run on the reloaded scripts completes as well.
        var next = (await Client(w).StartAsync(new SuiteWorkflow("order", 2), ct: Ct)).RunId;
        await WaitState(w, next, "waiting");
        await Client(w).SignalAsync(next, "approval", "ok", "m-2", ct: Ct);
        Assert.Equal("ch-2:ok", (await Client(w).WaitForResultAsync<string>(next, Ct).WaitAsync(Long, Ct)).Value);
        Assert.Equal((1, 1), (scripts.Count("charge-2"), scripts.Count("ship-2")));
    }

    /// <summary>
    /// WF11 on Redis: with runs parked on an approval and on a sleep, the server is killed (kill -9) and restarted from its AOF
    /// (appendfsync always). Every parked run, wait, binding and timer survives; each run then completes once.
    /// </summary>
    [Fact]
    [Trait("Case", "WF11")]
    public async Task Workflows_parked_across_a_kill_and_AOF_restart_resume_once()
    {
        await using var node = await RedisNode.StartAsync(namePrefix: "runwick-wf-aof-");
        await RunwickRedisMigrations.MigrateAsync(node.Configuration, Ct);
        var scripts = Scripts();
        scripts.Scripts["nap"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () =>
            {
                scripts.Hit("charge-" + input.N);
                return Task.FromResult("ch-" + input.N);
            });
            await wf.SleepAsync("nap", TimeSpan.FromSeconds(4));
            return charge + ":napped";
        };
        var app = "wf_aof_" + Guid.NewGuid().ToString("N")[..8];
        var cs = RedisServer.Prefix + node.Configuration;
        var runs = new List<WorkflowRunId>();
        WorkflowRunId napper;
        await using (var a = Host(cs, app, scripts, new RedisInterrupt()))
        {
            await a.StartAsync();
            for (var i = 1; i <= 3; i++)
            {
                runs.Add((await Client(a).StartAsync(new SuiteWorkflow("order", i), new WorkflowStartOptions { BusinessId = "order-" + i }, Ct)).RunId);
            }

            napper = (await Client(a).StartAsync(new SuiteWorkflow("nap", 9), ct: Ct)).RunId;
            foreach (var run in runs)
            {
                await WaitState(a, run, "waiting");
            }

            await WaitState(a, napper, "waiting");
            await node.KillAsync();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Record.ExceptionAsync(() => a.StopAsync(stop.Token));
        }

        await node.StartAgainAsync();
        await using var b = Host(cs, app, scripts, new RedisInterrupt());
        await b.StartAsync();
        foreach (var (run, i) in runs.Select((r, i) => (r, i + 1)))
        {
            Assert.Equal(run.Value, await Settled(() => Store(b).FindByBusinessIdAsync("test.suite", "order-" + i, Ct)));
            await WaitState(b, run, "waiting");
            Assert.Equal(SignalDisposition.Accepted, (await Settled(() => Client(b).SignalAsync(run, "approval", "go", "m-" + i, ct: Ct))).Disposition);
        }

        foreach (var (run, i) in runs.Select((r, i) => (r, i + 1)))
        {
            Assert.Equal($"ch-{i}:go", (await Client(b).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
            Assert.Equal((1, 1), (scripts.Count("charge-" + i), scripts.Count("ship-" + i)));
        }

        Assert.Equal("ch-9:napped", (await Client(b).WaitForResultAsync<string>(napper, Ct).WaitAsync(Long, Ct)).Value);
        Assert.Equal(1, scripts.Count("charge-9"));
        Assert.Equal(4, (await Store(b).ListRunsAsync(new WorkflowRunFilter(null), null, 100, Ct)).Count);
    }
}
