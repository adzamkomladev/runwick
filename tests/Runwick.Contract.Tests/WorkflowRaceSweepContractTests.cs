using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.ReferenceModel;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Contract.Tests;

/// <summary>
/// Seeded workflow race sweeps (plan item 1, WF11 "compare accepted history and error codes to the oracle"): each race runs 100 seeded
/// schedules on a real store with a live worker. After every step of a schedule the store's run (read through
/// <see cref="WorkflowModelReader"/>), the answers each command got and the number of activation jobs created must equal one outcome
/// the reference model (<see cref="WfExplorer"/>, rules from spec 24) allows for that step's commands in some order. A failure names the
/// seed, the step, the store's state and the model's outcomes; RUNWICK_WF_SWEEP_SEED=n reruns one seed, RUNWICK_WF_SWEEP_SEEDS=n
/// changes the count (default 100).
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
[Trait("Sweep", "workflow-race")]
public sealed class WorkflowRaceSweepContractTests
{
    public static TheoryData<StoreKind> Kinds => CoreContractTests.Kinds;

    static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    static readonly ControlActor Operator = new("ops@example.test", "Operator", "test", "sweep");

    static IEnumerable<int> Seeds() =>
        Environment.GetEnvironmentVariable("RUNWICK_WF_SWEEP_SEED") is { Length: > 0 } one ? [int.Parse(one, CultureInfo.InvariantCulture)]
        : Enumerable.Range(1, Environment.GetEnvironmentVariable("RUNWICK_WF_SWEEP_SEEDS") is { Length: > 0 } n ? int.Parse(n, CultureInfo.InvariantCulture) : 100);

    /// <summary>The test's hold on one seed's run: gates the handler and step bodies wait on, and the seed's script variant.</summary>
    sealed class Hooks
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource BodyEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource BodyRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Invocations;
        public int Bodies;
        public int Variant;

        /// <summary>The first invocation of the run waits here until the test releases it (the model's <see cref="WfGate"/>).</summary>
        public async Task Gate()
        {
            if (Interlocked.Increment(ref Invocations) == 1)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
        }
    }

    /// <summary>One command of a step: what the model applies and what the test does (it returns the answer in the model's words).</summary>
    sealed record Op(WfCmd Model, Func<Task<string>> Act);

    /// <summary>One seed's schedule on the shared fixture and worker: its run, its model outcomes and its commands.</summary>
    sealed class Seed(int number, DriverFixture f, WorkerHost w, Hooks hooks)
    {
        public readonly int Number = number;
        public readonly Random Rng = new(number);
        public readonly Hooks Hooks = hooks;
        public Guid? Run;
        public Guid? Fork;
        public string? BusinessId;
        public Func<byte[], string?>? Input;
        List<WfCandidate> _candidates = [];
        long _jobs;
        int _step;
        readonly Dictionary<string, (WorkflowCommand Command, string Kind, string StepId)> _commands = new(StringComparer.Ordinal);
        readonly Dictionary<string, WorkflowControlResult> _applied = new(StringComparer.Ordinal);

        IWorkflowClient Client => WorkflowSuite.Client(w);

        IWorkflowStore Store => w.Services.GetRequiredService<IWorkflowStore>();

        IWorkflowControl Control => w.Services.GetRequiredService<IWorkflowControl>();

        WorkflowRunId RunId => new(Run ?? throw new InvalidOperationException("no run yet"));

        public async Task BeginAsync(WfScript script)
        {
            _candidates = [new WfCandidate(WfWorld.New(script), [])];
            _jobs = await WorkflowModelReader.ActivationJobsAsync(f);
        }

        public int Delay(int max) => Rng.Next(0, max + 1);

        /// <summary>Runs the step's commands at once (each after its own delay), then waits for the store to settle on a model outcome.</summary>
        public async Task<string[]> StepAsync(string what, params Op[] ops)
        {
            _step++;
            var fresh = ops.Select(o => o.Model).OfType<WfControl>().Where(c => !c.RetryOnConflict && !_commands.ContainsKey(c.Key)).ToList();
            if (fresh.Count > 0)
            {
                // Every operator command of a step is built from one read: the same expected revision (and generation).
                var row = (await Store.GetAsync(RunId.Value, CancellationToken.None))!;
                foreach (var c in fresh)
                {
                    _commands[c.Key] = (new WorkflowCommand(Guid.CreateVersion7(), RunId.Value, row.Revision, Operator, row.Generation), c.Kind,
                        c.Step is null ? "" : await StepIdAsync(c.Step));
                }
            }

            string[] outputs;
            try
            {
                outputs = await Task.WhenAll(ops.Select(o => o.Act()));
            }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
            {
                Assert.Fail($"seed {Number} step {_step} ({what}): a command threw. Rerun with RUNWICK_WF_SWEEP_SEED={Number}.\n{ex}");
                throw;
            }

            var next = WfExplorer.Step(_candidates.Select(c => c.World), [.. ops.Select(o => o.Model)]);
            var until = DateTimeOffset.UtcNow + Settle;
            var store = "";
            var why = "";
            while (true)
            {
                var main = await ReadMainAsync();
                var fork = Fork is null ? null : await WorkflowModelReader.ReadAsync(Store, Fork.Value);
                var matching = next.Where(c => c.Outputs.SequenceEqual(outputs)
                    && Same(main, c.World.Runs[0]) && Same(fork, c.World.Runs.Count > 1 ? c.World.Runs[1] : null)).ToList();
                store = Text(main, _candidates[0].World.Runs[0]) + (fork is null ? "" : "\n--- fork\n" + fork.Render());
                if (matching.Count > 0)
                {
                    var jobs = await WorkflowModelReader.ActivationJobsAsync(f) - _jobs;
                    var settled = matching.Where(c => c.World.JobsCreated == jobs).ToList();
                    if (settled.Count > 0)
                    {
                        _candidates = settled;
                        return outputs;
                    }

                    why = $"activation jobs created: {jobs}, the model allows {string.Join(" or ", matching.Select(c => c.World.JobsCreated).Distinct())}";
                }

                if (DateTimeOffset.UtcNow > until)
                {
                    var allowed = string.Join("\n\n", next.Take(8).Select(c => $"answers [{string.Join(", ", c.Outputs)}], jobs {c.World.JobsCreated}\n"
                        + string.Join("\n--- fork\n", c.World.Runs.Select(r => r.Render()))));
                    Assert.Fail($"seed {Number} step {_step} ({what}): the store matches no outcome the model allows. Rerun with RUNWICK_WF_SWEEP_SEED={Number}.\n"
                        + $"answers [{string.Join(", ", outputs)}] {why}\n--- store\n{store}\n--- model ({next.Count} outcomes)\n{allowed}");
                }

                await Task.Delay(50);
            }
        }

        /// <summary>The seed's run; a start race finds it by its business ID once one start committed.</summary>
        async Task<WfObserved?> ReadMainAsync()
        {
            if (Run is null && BusinessId is not null)
            {
                Run = await Store.FindByBusinessIdAsync("test.suite", BusinessId, CancellationToken.None);
            }

            return Run is null ? null : await WorkflowModelReader.ReadAsync(Store, Run.Value, Input);
        }

        static bool Same(WfObserved? store, WfModelRun? model) =>
            store is null ? model is null || model.Render() == "none" : model is not null && store.Render(model.MaskedAttempts) == model.Render();

        static string Text(WfObserved? store, WfModelRun model) => store?.Render(model.MaskedAttempts) ?? "none";

        async Task<string> StepIdAsync(string name)
        {
            var read = (await Store.ReadRunAsync(RunId.Value, CancellationToken.None))!;
            return read.Steps.FirstOrDefault(s => s.Name == name)?.StepId ?? "missing";
        }

        // ---- commands

        public Op Start(string label, int delay) => new(new WfStart(label), async () =>
        {
            await Task.Delay(delay);
            try
            {
                var started = await Client.StartAsync(new SuiteWorkflow("start", Number, label == "A" ? "alpha" : "bravo"),
                    new WorkflowStartOptions { BusinessId = BusinessId });
                return started.Created ? "created" : "existing";
            }
            catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowStartConflict)
            {
                return "conflict";
            }
        });

        /// <summary>Starts the seed's run of <paramref name="script"/>; with <paramref name="waitFor"/>, until the handler holds that gate.</summary>
        readonly Dictionary<string, Guid> _startCommands = new(StringComparer.Ordinal);

        static readonly ManagementCaller Starter = new(new ManagementActor("sweep@example.test", "Sweep", "test"),
            [new ManagementGrant(ManagementPermissions.WorkflowsStart)]);

        /// <summary>
        /// A management start (24 §14.1) of the labelled input under the command ID named <paramref name="command"/> (one GUID per name and
        /// seed), with the seed's business ID or, with <paramref name="otherBusiness"/>, another one.
        /// </summary>
        public Op ManagedStart(string label, string command, bool otherBusiness, int delay)
        {
            if (!_startCommands.TryGetValue(command, out var id))
            {
                _startCommands[command] = id = Guid.CreateVersion7();
            }

            return new(new WfStart(label, command, otherBusiness), async () =>
            {
                await Task.Delay(delay);
                var input = new JsonObject { ["script"] = "start", ["n"] = Number, ["note"] = label == "A" ? "alpha" : "bravo" };
                try
                {
                    var started = await w.Services.GetRequiredService<IManagementSession>().StartWorkflowAsync(Starter,
                        new WorkflowStartRequest(id, "test.suite", input, BusinessId: otherBusiness ? BusinessId + "-other" : BusinessId));
                    return started.Disposition == "created" ? "created" : "existing";
                }
                catch (ManagementConflictException ex) when (ex.Code == RunwickErrorCodes.WorkflowStartConflict)
                {
                    return "conflict";
                }
                catch (ManagementConflictException ex) when (ex.Code == RunwickErrorCodes.CommandConflict)
                {
                    return "command_conflict";
                }
            });
        }

        public Op StartRun(string script, TaskCompletionSource? waitFor = null) => new(new WfStart("-"), async () => // "-": input not compared
        {
            var started = await Client.StartAsync(new SuiteWorkflow(script, Number));
            Run = started.RunId.Value;
            if (waitFor is not null)
            {
                await waitFor.Task.WaitAsync(Settle);
            }

            return started.Created ? "created" : "existing";
        });

        public Op Signal(string eventName, string messageId, int delay = 0) => new(new WfSignal(eventName, messageId), async () =>
        {
            await Task.Delay(delay);
            return (await Client.SignalAsync(RunId, eventName, "v", messageId)).Disposition.ToString();
        });

        public Op ClientCancel(int delay = 0) => new(new WfClientCancel(), async () =>
        {
            await Task.Delay(delay);
            return (await Client.CancelAsync(RunId)) ? "true" : "false";
        });

        public Op ReleaseGate(int delay, bool body = false) => new(new WfRelease(body), async () =>
        {
            await Task.Delay(delay);
            (body ? Hooks.BodyRelease : Hooks.Release).TrySetResult();
            return "";
        });

        /// <summary>The store clock passes the wait's due time: the command returns once it has (the timer runs on its own).</summary>
        public Op Clock(string label, DateTimeOffset due) => new(new WfClock(label), async () =>
        {
            var left = due - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(100);
            if (left > TimeSpan.Zero)
            {
                await Task.Delay(left);
            }

            return "";
        });

        public async Task<DateTimeOffset> DueAsync(string kind)
        {
            var read = (await Store.ReadRunAsync(RunId.Value, CancellationToken.None))!;
            // The timer can win between the settled snapshot and this read.
            // Each script has one timed wait; the next open event is untimed.
            return read.Waits.Single(x => x.Kind == kind && x.DueAt.HasValue).DueAt!.Value;
        }

        public static int Until(DateTimeOffset at, int jitter) => Math.Max(0, (int)(at - DateTimeOffset.UtcNow).TotalMilliseconds + jitter);

        /// <summary>
        /// An operator command. A key seen before resends the same command ID and body. With <paramref name="retryOnConflict"/> the operator
        /// reads the revision again after each <c>revision_conflict</c> (a fresh command each time, as a refused one writes no receipt).
        /// </summary>
        public Op Ctl(string kind, string key, string? step = null, int delay = 0, bool retryOnConflict = false) =>
            new(new WfControl(kind, key, step, retryOnConflict), async () =>
            {
                await Task.Delay(delay);
                while (true)
                {
                    if (retryOnConflict)
                    {
                        var row = (await Store.GetAsync(RunId.Value, CancellationToken.None))!;
                        _commands[key] = (new WorkflowCommand(Guid.CreateVersion7(), RunId.Value, row.Revision, Operator, row.Generation), kind,
                            step is null ? "" : await StepIdAsync(step));
                    }

                    var (command, _, stepId) = _commands[key];
                    var reply = kind switch
                    {
                        "Pause" => await Control.PauseAsync(command),
                        "Resume" => await Control.ResumeAsync(command),
                        "Cancel" => await Control.CancelAsync(command),
                        "RetryStep" => await Control.RetryStepAsync(command, stepId),
                        "SupplyResult" => await Control.SupplyResultAsync(command, stepId, "\"supplied\""),
                        "Rerun" => await Control.RerunAsync(command, stepId),
                        "Fork" => await Control.ForkAsync(command, stepId),
                        _ => throw new InvalidOperationException(kind),
                    };

                    if (retryOnConflict && reply.Status == StoreStatus.VersionConflict)
                    {
                        continue;
                    }

                    if (reply.Status != StoreStatus.Applied)
                    {
                        return reply.Status == StoreStatus.VersionConflict ? "conflict" : "refused:" + reply.Error?.Code;
                    }

                    if (reply.Replayed)
                    {
                        // A replay answers exactly what the command answered when it applied (24 §13.1).
                        Assert.Equal(_applied[key], reply.Value);
                        return "replayed";
                    }

                    _applied[key] = reply.Value!;
                    Fork = reply.Value!.NewRunId ?? Fork;
                    return kind == "Pause" ? "applied:" + reply.Value.Effect : "applied";
                }
            });
    }

    static async Task SweepAsync(StoreKind kind, string name, Action<SuiteScripts, ConcurrentDictionary<int, Hooks>> register, Func<Seed, Task> schedule)
    {
        await using var f = await DriverFixture.StartAsync("wf_sweep_" + name + "_" + Guid.NewGuid().ToString("N")[..8], kind);
        var scripts = new SuiteScripts();
        var hooks = new ConcurrentDictionary<int, Hooks>();
        register(scripts, hooks);
        await using var w = Host(f, scripts, "sweeper", concurrency: 4);
        await w.StartAsync();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var count = 0;
        foreach (var number in Seeds())
        {
            var h = hooks.GetOrAdd(number, _ => new Hooks());
            try
            {
                await schedule(new Seed(number, f, w, h));
                count++;
            }
            finally
            {
                // Never leave a handler or body waiting on the test: the next seed shares the worker.
                h.Release.TrySetResult();
                h.BodyRelease.TrySetResult();
            }
        }

        TestContext.Current.SendDiagnosticMessage($"{name} on {kind}: {count} seeds in {clock.Elapsed}");
    }

    static T[] Shuffled<T>(Random rng, params T[] items) => [.. items.OrderBy(_ => rng.Next())];

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF06")]
    public Task A_signal_racing_a_park(StoreKind kind) => SweepAsync(kind, "park", (scripts, hooks) =>
        scripts.Scripts["park"] = async (input, wf, _) =>
        {
            var h = hooks[input.N];
            await h.Gate();
            var go = h.Variant == 1 ? await wf.ReadEventAsync<string>("go") : await wf.WaitForEventAsync<string>("go");
            var finish = await wf.WaitForEventAsync<string>("finish");
            return go.Value + finish.Value;
        }, async s =>
        {
            // The handler is held before its wait; the release (and so the park) races one or two signals, a FIFO read in a third of seeds.
            s.Hooks.Variant = s.Rng.Next(3) == 0 ? 1 : 0;
            await s.BeginAsync(new WfScript([new WfGate(), new WfEvent("go", Read: s.Hooks.Variant == 1), new WfEvent("finish")], []));
            await s.StepAsync("start", s.StartRun("park", s.Hooks.Entered));
            var race = new List<Op> { s.ReleaseGate(s.Delay(25)), s.Signal("go", "m1", s.Delay(25)) };
            if (s.Rng.Next(3) == 0)
            {
                race.Add(s.Signal("go", "m2", s.Delay(25)));
            }

            var finished = s.Rng.Next(3) == 0;
            if (finished)
            {
                race.Add(s.Signal("finish", "f1", s.Delay(25)));
            }

            await s.StepAsync("release racing the signals", [.. race]);
            if (s.Rng.Next(2) == 0)
            {
                await s.StepAsync("resend", s.Signal("go", "m1"));
            }

            if (!finished)
            {
                await s.StepAsync("finish", s.Signal("finish", "f1"));
            }
        });

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF06")]
    public Task A_signal_racing_a_timeout(StoreKind kind) => SweepAsync(kind, "timeout", (scripts, _) =>
        scripts.Scripts["timeout"] = async (_, wf, _) =>
        {
            var go = await wf.WaitForEventAsync<string>("go", TimeSpan.FromMilliseconds(1500));
            var finish = await wf.WaitForEventAsync<string>("finish");
            return (go.TimedOut ? "timed out" : go.Value) + finish.Value;
        }, async s =>
        {
            // The signal lands within 300 ms either side of the wait's due time, as the clock passes it.
            await s.BeginAsync(new WfScript([new WfEvent("go", Timed: true), new WfEvent("finish")], []));
            await s.StepAsync("start", s.StartRun("timeout"));
            var due = await s.DueAsync("event");
            await s.StepAsync("signal racing the timer", s.Signal("go", "m1", Seed.Until(due, s.Rng.Next(-300, 301))), s.Clock("event:go#1", due));
            Assert.Equal(due, await s.DueAsync("event")); // only "finish" is now open
            if (s.Rng.Next(3) == 0)
            {
                await s.StepAsync("resend", s.Signal("go", "m1"));
            }

            await s.StepAsync("finish", s.Signal("finish", "f1"));
        });

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF36")]
    [Trait("Case", "WF37")]
    public Task An_any_or_all_group_racing_its_members_and_its_park(StoreKind kind) => SweepAsync(kind, "group", (scripts, hooks) =>
        scripts.Scripts["group"] = async (input, wf, _) =>
        {
            var h = hooks[input.N];
            await h.Gate();
            EventSpec[] members = [new("a", typeof(string)), new("b", typeof(string))];
            var picked = h.Variant == 1
                ? string.Join('+', (await wf.WaitForAllAsync("pick", members)).Value!.Matches.Select(m => m.Member.EventName))
                : (await wf.WaitForAnyAsync("pick", members)).Value!.Member.EventName;
            return picked + (await wf.WaitForEventAsync<string>("finish")).Value;
        }, async s =>
        {
            // Both members are signalled from two clients while the handler is released toward the group's park; all-groups in a third.
            s.Hooks.Variant = s.Rng.Next(3) == 0 ? 1 : 0;
            await s.BeginAsync(new WfScript([new WfGate(), new WfGroup(s.Hooks.Variant == 1 ? "all" : "any", ["a", "b"]), new WfEvent("finish")], []));
            await s.StepAsync("start", s.StartRun("group", s.Hooks.Entered));
            await s.StepAsync("members racing the park", s.ReleaseGate(s.Delay(20)), s.Signal("a", "ma", s.Delay(20)), s.Signal("b", "mb", s.Delay(20)));
            if (s.Rng.Next(2) == 0)
            {
                // A resend of a stored member is a duplicate; one never stored (its address retired) is retired again (24 §7.3).
                await s.StepAsync("resend", [.. Shuffled(s.Rng, "a", "b").Select(m => s.Signal(m, "m" + m, s.Delay(10)))]);
            }

            await s.StepAsync("finish", s.Signal("finish", "f1"));
        });

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF08")]
    public Task A_cancel_racing_a_step_save(StoreKind kind) => SweepAsync(kind, "cancel", (scripts, hooks) =>
    {
        scripts.Scripts["cancel"] = async (input, wf, _) =>
        {
            var h = hooks[input.N];
            await wf.StepAsync("charge", async () =>
            {
                if (Interlocked.Increment(ref h.Bodies) == 1)
                {
                    h.BodyEntered.TrySetResult();
                    await h.BodyRelease.Task; // ignores the handler's cancellation: the body runs on and is saved (24 §8)
                }

                return "charged";
            });
            return (await wf.WaitForEventAsync<string>("finish")).Value!;
        };
        scripts.Cleanups["cancel"] = (wf, _) => wf.StepAsync("refund", () => Task.FromResult("refunded"));
    }, async s =>
    {
        await s.BeginAsync(new WfScript([new WfStep("charge", BodyGate: true), new WfEvent("finish")], ["refund"]));
        await s.StepAsync("start", s.StartRun("cancel", s.Hooks.BodyEntered));
        await s.StepAsync("cancel racing the save", s.ReleaseGate(s.Delay(30), body: true), s.ClientCancel(s.Delay(30)));
        await s.StepAsync("after the end", s.ClientCancel(), s.Signal("finish", "late"));
    });

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF08")]
    public Task A_pause_racing_a_timer(StoreKind kind) => SweepAsync(kind, "pause", (scripts, _) =>
        scripts.Scripts["pause"] = async (_, wf, _) =>
        {
            await wf.SleepAsync("nap", TimeSpan.FromMilliseconds(1500));
            return (await wf.WaitForEventAsync<string>("finish")).Value!;
        }, async s =>
        {
            await s.BeginAsync(new WfScript([new WfSleep(), new WfEvent("finish")], []));
            await s.StepAsync("start", s.StartRun("pause"));
            var due = await s.DueAsync("sleep");
            await s.StepAsync("pause racing the timer", s.Ctl("Pause", "pause", delay: Seed.Until(due, s.Rng.Next(-300, 301)), retryOnConflict: true),
                s.Clock("sleep#1", due));
            if (s.Rng.Next(2) == 0)
            {
                await s.StepAsync("resend pause", s.Ctl("Pause", "pause"));
            }

            await s.StepAsync("resume", s.Ctl("Resume", "resume"));
            Assert.Equal(due, await s.DueAsync("sleep"));
            await s.StepAsync("finish", s.Signal("finish", "f1"));
        });

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF15")]
    public Task Two_operators_on_one_revision(StoreKind kind) => SweepAsync(kind, "operators", (scripts, hooks) =>
        scripts.Scripts["operators"] = (input, wf, _) => wf.StepAsync("charge", () => Interlocked.Increment(ref hooks[input.N].Bodies) == 1
            ? Task.FromException<string>(new PermanentJobFailureException("charge_declined", "declined"))
            : Task.FromResult("charged")),
        async s =>
        {
            // A needs-attention run; two operators send commands built from the same revision at about the same time.
            await s.BeginAsync(new WfScript([new WfStep("charge", FailFirst: "charge_declined")], []));
            await s.StepAsync("start", s.StartRun("operators"));
            string[] kinds = ["Pause", "Cancel", "RetryStep", "SupplyResult"];
            var (a, b) = (kinds[s.Rng.Next(kinds.Length)], kinds[s.Rng.Next(kinds.Length)]);
            var answers = await s.StepAsync("two operators", s.Ctl(a, "x", "charge", s.Delay(20)), s.Ctl(b, "y", "charge", s.Delay(20)));
            await s.StepAsync("resend both", s.Ctl(a, "x", "charge", s.Delay(10)), s.Ctl(b, "y", "charge", s.Delay(10)));

            var winner = answers[0].StartsWith("applied", StringComparison.Ordinal) ? a : b;
            if (winner == "Pause")
            {
                await s.StepAsync("resume", s.Ctl("Resume", "resume"));
                await s.StepAsync("retry", s.Ctl("RetryStep", "retry", "charge"));
            }

            if (winner == "Cancel")
            {
                if (s.Rng.Next(2) == 0)
                {
                    await s.StepAsync("rerun refused", s.Ctl("Rerun", "rerun", "charge"));
                }

                return;
            }

            // A completed run: nothing more, a rerun from the step (a new generation) or a fork from it (a new run), and maybe a resend.
            var then = s.Rng.Next(3);
            if (then == 0)
            {
                return;
            }

            var next = then == 1 ? "Rerun" : "Fork";
            await s.StepAsync(next, s.Ctl(next, "next", "charge"));
            if (s.Rng.Next(2) == 0)
            {
                await s.StepAsync("resend " + next, s.Ctl(next, "next", "charge"));
            }
        });

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF03")]
    public Task A_start_command_replay(StoreKind kind) => SweepAsync(kind, "start", (scripts, _) =>
        scripts.Scripts["start"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("finish")).Value!,
        async s =>
        {
            // 2 to 5 identical starts under one business ID race, with a changed input among them in a third of seeds; then resends.
            s.BusinessId = "sweep-" + s.Number.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
            s.Input = bytes => Encoding.UTF8.GetString(bytes).Contains("bravo", StringComparison.Ordinal) ? "B" : "A";
            await s.BeginAsync(new WfScript([new WfEvent("finish")], []));
            var starts = Enumerable.Range(0, s.Rng.Next(2, 6)).Select(_ => "A").ToList();
            if (s.Rng.Next(3) == 0)
            {
                starts.Insert(s.Rng.Next(starts.Count + 1), "B");
            }

            if (s.Rng.Next(2) == 0)
            {
                // Client and management starts race; management starts of one input share a command ID (the same request each time).
                await s.StepAsync("racing starts", [.. starts.Select(label => s.Rng.Next(2) == 0
                    ? s.Start(label, s.Delay(20))
                    : s.ManagedStart(label, "cmd-" + label, false, s.Delay(20)))]);
                await s.StepAsync("resend", s.Start("A", 0), s.Start(s.Rng.Next(2) == 0 ? "A" : "B", s.Delay(10)),
                    s.ManagedStart("A", "cmd-A", false, s.Delay(10)));
            }
            else
            {
                // One management start makes the run and its receipt; then its command ID comes back with the same request (reused), with
                // another input or under another business ID (command_conflict, nothing written), racing plain starts (24 §14.1).
                await s.StepAsync("command start", s.ManagedStart("A", "cmd", false, 0));
                Op[] choices = [s.ManagedStart("A", "cmd", false, s.Delay(20)), s.ManagedStart("B", "cmd", false, s.Delay(20)),
                    s.ManagedStart("A", "cmd", true, s.Delay(20)), s.Start("A", s.Delay(20)), s.Start("B", s.Delay(20))];
                await s.StepAsync("command resends", [.. Shuffled(s.Rng, choices).Take(s.Rng.Next(2, 6))]);
            }

            await s.StepAsync("finish", s.Signal("finish", "f1"));
            await s.StepAsync("start after the end", s.Start("A", 0), s.ManagedStart("A", "cmd-end", false, s.Delay(10)));
        });
}
