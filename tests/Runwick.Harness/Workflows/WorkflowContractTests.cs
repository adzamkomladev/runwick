using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Runwick.Harness.Engine;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

/// <summary>A second workflow name with two versions, for the capability filter on every store (24 §10).</summary>
[WorkflowName("test.contract.versioned")]
public sealed record ContractV1(string Order) : IWorkflow<string>;

[WorkflowName("test.contract.versioned", Version = 2)]
public sealed record ContractV2(string Order) : IWorkflow<string>;

internal sealed class ContractVersionedHandler(SuiteScripts scripts) : IWorkflowHandler<ContractV1, string>, IWorkflowHandler<ContractV2, string>
{
    public Task<string> RunAsync(ContractV1 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("v1:" + input.Order);
        return Task.FromResult("v1");
    }

    public Task<string> RunAsync(ContractV2 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("v2:" + input.Order);
        return Task.FromResult("v2");
    }
}

[WorkflowName("test.reusable")]
public sealed record ReusableOrder(string Id) : IWorkflow<string>;

internal sealed class QuoteStep(SuiteScripts scripts) : IWorkflowStep<int[], int>
{
    public Task<StepResult<int>> RunAsync(int[] input, IStepContext context)
    {
        scripts.Hit("quote:" + input[0]);
        scripts.Hit("key:" + context.IdempotencyKey);
        if (input[0] < 0)
        {
            return Task.FromResult(StepResult<int>.Failed("rejected", "negative quantity"));
        }

        var amount = input[0];
        input[0] = 999; // must not change the handler's input or the next try
        return Task.FromResult(context.Attempt == 1
            ? StepResult<int>.Retry("busy", TimeSpan.FromSeconds(scripts.Count("delay")))
            : StepResult<int>.Succeeded(amount));
    }
}

internal sealed class ReusableOrderHandler(QuoteStep quote, SuiteScripts scripts) : IWorkflowHandler<ReusableOrder, string>
{
    public async Task<string> RunAsync(ReusableOrder input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        int[] quantity = [scripts.Count("changed") == 0 ? 7 : 8];
        var price = await wf.StepAsync("quote", quote, quantity, input.Id);
        var rejected = await wf.TryStepAsync("quote", quote, new[] { -1 }, "rejected");
        await wf.WaitForEventAsync<string>("go");
        scripts.Hit("after");
        return $"{price}:{quantity[0]}:{rejected.Error?.Code}";
    }
}

/// <summary>Job middleware that answers success for chosen activation attempts without calling the activation (WF02 short-circuit).</summary>
internal sealed class ShortCircuit
{
    public Func<int, bool> Skip { get; set; } = _ => false;

    public int Activations;

    public int Skipped;
}

internal sealed class ShortCircuitMiddleware(ShortCircuit gate) : IJobMiddleware
{
    public Task<JobExecutionResult> InvokeAsync(IJobContext context, JobExecutionDelegate next, CancellationToken cancellationToken)
    {
        if (context.JobName == WorkflowActivation.Name && gate.Skip(Interlocked.Increment(ref gate.Activations)))
        {
            Interlocked.Increment(ref gate.Skipped);
            return Task.FromResult(JobExecutionResult.Succeeded());
        }

        return next();
    }
}

/// <summary>
/// B8 batch 7 on every store (24 §2.4, §3, §10): registration and producer-only hosts, size and count limits at limit −1, limit and
/// limit +1, declared-intent digests that name the changed category (WF27), middleware short-circuits (WF02) and step timeouts (WF04).
/// </summary>
public abstract class WorkflowContractTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    static async Task<WorkflowRunRead> Read(WorkerHost w, WorkflowRunId run) => (await Store(w).ReadRunAsync(run.Value, CancellationToken.None))!;

    static string State(WorkerHost w, WorkflowRunId run) => Client(w).GetAsync(run).GetAwaiter().GetResult()!.State;

    static Task WaitState(WorkerHost w, WorkflowRunId run, string state) => WorkerHost.WaitUntil(() => State(w, run) == state, Long, $"run {run} {state}");

    static Task<WorkflowOutcome<string>> Result(WorkerHost w, WorkflowRunId run) => Client(w).WaitForResultAsync<string>(run).WaitAsync(Long);

    static int Bytes(object value, Type type) => WorkflowValues.Serialize(value, type, int.MaxValue, "test").Length;

    static async Task<string> Limited(Func<Task> call)
    {
        try
        {
            await call();
            return "ok";
        }
        catch (WorkflowException ex)
        {
            return ex.Code;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Case", "WF04")]
    [Trait("Case", "WF27")]
    public async Task An_injected_reusable_step_replays_its_value_and_handled_failure_only_for_the_original_input(bool changed)
    {
        await using var f = await Start("wf_reusable");
        var scripts = new SuiteScripts();
        WorkerHost Worker(string id) => Host(f, scripts, id, services: s => s.AddScoped<QuoteStep>(),
            more: r => r.AddWorkflow<ReusableOrder, ReusableOrderHandler>());
        WorkflowRunId run;
        await using (var first = Worker("first"))
        {
            await first.StartAsync();
            run = (await Client(first).StartAsync(new ReusableOrder("item"))).RunId;
            await WaitState(first, run, "waiting");
        }

        if (changed)
        {
            scripts.Hit("changed");
        }

        await using var second = Worker("second");
        await second.StartAsync();
        await Client(second).SignalAsync(run, "go", "yes", "m1");
        if (changed)
        {
            await WaitState(second, run, "needs_attention");
            Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, (await Read(second, run)).Head.ErrorCode);
            Assert.Equal(0, scripts.Count("after"));
        }
        else
        {
            Assert.Equal("7:7:rejected", (await Result(second, run)).Value);
            Assert.Equal(1, scripts.Count("after"));
        }

        Assert.Equal((2, 1, 0), (scripts.Count("quote:7"), scripts.Count("quote:-1"), scripts.Count("quote:8")));
        Assert.Equal([1, 2], scripts.Counters.Where(x => x.Key.StartsWith("key:", StringComparison.Ordinal)).Select(x => x.Value).Order());
        Assert.Equal(3, (await Read(second, run)).Attempts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Case", "WF04")]
    [Trait("Case", "WF27")]
    public async Task Restart_in_reusable_backoff_checks_the_original_intent_before_try_two(bool changed)
    {
        await using var f = await Start("wf_quote_retry");
        var scripts = new SuiteScripts();
        scripts.Counters["delay"] = 5;
        scripts.Scripts["order"] = async (_, wf, _) =>
        {
            var price = await wf.StepAsync("price", new QuoteStep(scripts), new[] { 7 + scripts.Count("changed") });
            return $"price:{price}";
        };
        WorkflowRunId run;
        await using (var first = Host(f, scripts, "first"))
        {
            await first.StartAsync();
            run = (await Client(first).StartAsync(new SuiteWorkflow("order"))).RunId;
            await WaitState(first, run, "waiting");
        }

        await using var second = Host(f, scripts, "second");
        var parked = await Read(second, run);
        Assert.Empty(parked.Steps);
        var firstTry = Assert.Single(parked.Attempts);
        Assert.Equal((1, "retry"), (firstTry.Attempt, firstTry.Outcome));
        var retry = Assert.Single(parked.Waits);
        Assert.Equal(("retry", "open"), (retry.Kind, retry.State));
        Assert.True(retry.DueAt >= firstTry.EndedAt.AddSeconds(5));
        if (changed)
        {
            scripts.Hit("changed");
        }

        await second.StartAsync();
        await WaitState(second, run, changed ? "needs_attention" : "completed");
        var resumed = await Read(second, run);
        Assert.Equal("resolved", Assert.Single(resumed.Waits).State);
        Assert.Equal(0, scripts.Count("quote:8"));
        Assert.Equal(changed ? 1 : 2, scripts.Count("quote:7"));
        Assert.Single(scripts.Counters.Keys, k => k.StartsWith("key:", StringComparison.Ordinal));
        if (changed)
        {
            Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, resumed.Head.ErrorCode);
            Assert.Single(resumed.Attempts);
            Assert.Empty(resumed.Steps);
        }
        else
        {
            Assert.Equal("price:7", (await Result(second, run)).Value);
            Assert.Equal(2, resumed.Attempts.Count);
            var next = Assert.Single(resumed.Attempts, a => a.Attempt == 2);
            Assert.Equal("succeeded", next.Outcome);
            Assert.True(next.StartedAt >= retry.DueAt);
        }
    }

    // ------------------------------------------------------------------ WF01 producer-only host, capability filter

    [Fact]
    [Trait("Case", "WF01")]
    public async Task A_producer_only_host_starts_runs_it_cannot_claim_and_a_worker_without_the_version_never_claims_them()
    {
        await using var f = await Start("wf_producer");
        var scripts = new SuiteScripts();
        scripts.Scripts["p"] = (_, _, _) => Task.FromResult("ran");

        // A producer-only process: the workflow contract and the store, no worker.
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(scripts);
        var cs = f.ClientConnectionString("producer");
        services.AddRunwick(r =>
        {
            r.Application(f.Application);
            _ = RedisServer.IsRedis(cs) ? r.UseRedis(RedisServer.ConfigurationOf(cs)) : TestClient.IsSqlite(cs) ? r.UseSqlite(cs) : r.UsePostgres(cs);
            r.AddWorkflow<SuiteWorkflow, SuiteHandler>().AddWorkflow<ContractV1, ContractVersionedHandler>();
        });
        await using var producer = services.BuildServiceProvider();
        var client = producer.GetRequiredService<IWorkflowClient>();
        var run = (await client.StartAsync(new SuiteWorkflow("p"))).RunId;
        var v1 = (await client.StartAsync(new ContractV1("old"))).RunId;

        // A worker that registered only version 2 of the other name: neither run is claimed by it, and both stay visibly ready.
        await using (var v2Only = WorkerHost.Create(f.ClientConnectionString("v2"), f.Application, f.Faults, 1, services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<ContractV2, ContractVersionedHandler>()))
        {
            await v2Only.StartAsync();
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal(("ready", "ready"), ((await client.GetAsync(run))!.State, (await client.GetAsync(v1))!.State));
            Assert.Equal((0, 0, 0), (scripts.Count("invoke:p"), scripts.Count("v1:old"), scripts.Count("v2:old")));
            Assert.Empty((await producer.GetRequiredService<IWorkflowStore>().ReadRunAsync(v1.Value, CancellationToken.None))!.Activations);
        }

        // A worker with both registrations runs them, each with its own version's handler.
        await using var w = Host(f, scripts, more: r => r.AddWorkflow<ContractV1, ContractVersionedHandler>());
        await w.StartAsync();
        Assert.Equal("ran", (await Result(w, run)).Value);
        Assert.Equal("v1", (await Result(w, v1)).Value);
        Assert.Equal((1, 1, 0), (scripts.Count("invoke:p"), scripts.Count("v1:old"), scripts.Count("v2:old")));
    }

    [WorkflowName("test.contract.payload")]
    public sealed record PayloadWorkflow(object Value) : IWorkflow<string>;

    internal sealed class PayloadHandler : IWorkflowHandler<PayloadWorkflow, string>
    {
        public async Task<string> RunAsync(PayloadWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken) =>
            $"{input.Value}:{(await wf.WaitForEventAsync<string>("answer")).Value}";
    }

    [Fact]
    [Trait("Case", "WF01")]
    public async Task Unsupported_json_values_do_not_reserve_a_business_id_or_message_id()
    {
        await using var f = await Start("wf_json");
        await using var w = Host(f, new SuiteScripts(), more: r => r.AddWorkflow<PayloadWorkflow, PayloadHandler>());
        var client = Client(w);
        var options = new WorkflowStartOptions { BusinessId = "payload-1" };
        // A runtime System.Type cannot be encoded by the workflow JSON profile.
        await Assert.ThrowsAsync<NotSupportedException>(() => client.StartAsync(new PayloadWorkflow(typeof(string)), options));
        Assert.Null(await Store(w).FindByBusinessIdAsync("test.contract.payload", "payload-1", CancellationToken.None));
        var start = await client.StartAsync(new PayloadWorkflow("ok"), options);
        Assert.True(start.Created);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SignalAsync(start.RunId, "answer", typeof(string), "m1"));
        Assert.Empty((await Read(w, start.RunId)).Inbox);
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(start.RunId, "answer", "yes", "m1")).Disposition);
        await w.StartAsync();
        Assert.Equal("ok:yes", (await Result(w, start.RunId)).Value);
    }

    // ------------------------------------------------------------------ WF01 size and count limits

    [Fact]
    [Trait("Case", "WF01")]
    public async Task Input_step_result_run_result_and_signal_payload_fit_at_their_limit_and_are_refused_one_byte_over()
    {
        await using var f = await Start("wf_bytes");
        var scripts = new SuiteScripts();
        // A string of n JSON bytes is n − 2 characters between its quotes.
        scripts.Scripts["result"] = async (input, wf, _) =>
        {
            var outcome = await wf.TryStepAsync("big", () => Task.FromResult(StepResult<string>.Succeeded(new string('r', input.N - 2))));
            return outcome.Succeeded ? "len:" + outcome.Value!.Length : outcome.Error!.Code;
        };
        scripts.Scripts["run"] = (input, _, _) => Task.FromResult(new string('o', input.N - 2));
        scripts.Scripts["signal"] = async (_, wf, _) =>
        {
            var a = await wf.ReadEventAsync<string>("go");
            var b = await wf.ReadEventAsync<string>("go");
            return a.Value!.Length + "|" + b.Value!.Length;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        // Input: the whole serialized input counts.
        var overhead = Bytes(new SuiteWorkflow("s"), typeof(SuiteWorkflow));
        string Note(int total) => new('i', total - overhead);
        foreach (var total in (int[])[WorkflowValues.MaxInputBytes - 1, WorkflowValues.MaxInputBytes])
        {
            var input = new SuiteWorkflow("s", 0, Note(total));
            Assert.Equal(total, Bytes(input, typeof(SuiteWorkflow)));
            Assert.True((await client.StartAsync(input, new WorkflowStartOptions { BusinessId = "in-" + total })).Created);
        }

        var over = await Assert.ThrowsAsync<WorkflowException>(() =>
            client.StartAsync(new SuiteWorkflow("s", 0, Note(WorkflowValues.MaxInputBytes + 1)), new WorkflowStartOptions { BusinessId = "in-over" }));
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, over.Code);
        // Nothing was bound: the business ID is still free for another input.
        Assert.True((await client.StartAsync(new SuiteWorkflow("s", 0, "small"), new WorkflowStartOptions { BusinessId = "in-over" })).Created);

        // Step result: saved at the limit, a failed step with the limit code one byte over (never truncated).
        var results = new Dictionary<int, WorkflowRunId>();
        foreach (var n in (int[])[WorkflowValues.MaxResultBytes - 1, WorkflowValues.MaxResultBytes, WorkflowValues.MaxResultBytes + 1])
        {
            results[n] = (await client.StartAsync(new SuiteWorkflow("result", n))).RunId;
        }

        Assert.Equal("len:" + (WorkflowValues.MaxResultBytes - 3), (await Result(w, results[WorkflowValues.MaxResultBytes - 1])).Value);
        Assert.Equal("len:" + (WorkflowValues.MaxResultBytes - 2), (await Result(w, results[WorkflowValues.MaxResultBytes])).Value);
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, (await Result(w, results[WorkflowValues.MaxResultBytes + 1])).Value);
        var failed = Assert.Single((await Read(w, results[WorkflowValues.MaxResultBytes + 1])).Steps);
        Assert.Equal(("failed", RunwickErrorCodes.WorkflowLimitExceeded, null), (failed.State, failed.ErrorCode, failed.Result));
        Assert.Equal(WorkflowValues.MaxResultBytes, (await Read(w, results[WorkflowValues.MaxResultBytes])).Steps.Single().Result!.Length);

        // The run's own result has the same limit.
        var atLimit = (await client.StartAsync(new SuiteWorkflow("run", WorkflowValues.MaxResultBytes))).RunId;
        var overLimit = (await client.StartAsync(new SuiteWorkflow("run", WorkflowValues.MaxResultBytes + 1))).RunId;
        Assert.Equal(WorkflowValues.MaxResultBytes - 2, (await Result(w, atLimit)).Value!.Length);
        await WorkerHost.WaitUntil(() => State(w, overLimit) is "failed" or "needs_attention", Long, "oversized result refused");
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, (await client.GetAsync(overLimit))!.ErrorCode);
        Assert.Null((await Read(w, overLimit)).Result);

        // Signal payload: refused at the call one byte over, nothing stored; limit − 1 and limit are delivered whole.
        var reader = (await client.StartAsync(new SuiteWorkflow("signal"))).RunId;
        await WaitState(w, reader, "waiting");
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, (await Assert.ThrowsAsync<WorkflowException>(() =>
            client.SignalAsync(reader, "go", new string('s', WorkflowValues.MaxSignalBytes - 1), "m-over"))).Code);
        Assert.Empty((await Read(w, reader)).Inbox);
        await client.SignalAsync(reader, "go", new string('s', WorkflowValues.MaxSignalBytes - 3), "m-1");
        await client.SignalAsync(reader, "go", new string('s', WorkflowValues.MaxSignalBytes - 2), "m-2");
        Assert.Equal($"{WorkflowValues.MaxSignalBytes - 3}|{WorkflowValues.MaxSignalBytes - 2}", (await Result(w, reader)).Value);
    }

    [Fact]
    [Trait("Case", "WF01")]
    public async Task A_run_holds_exactly_its_step_limit_and_the_next_step_call_is_refused_before_any_effect()
    {
        await using var f = await Start("wf_steps");
        var scripts = new SuiteScripts();
        scripts.Scripts["many"] = async (_, wf, _) =>
        {
            for (var i = 0; i < WorkflowValues.MaxStepsPerRun; i++)
            {
                await wf.StepAsync("s", () => Task.FromResult(scripts.Hit("body")));
            }

            var code = await Limited(() => wf.StepAsync("s", () => Task.FromResult(scripts.Hit("body"))));
            return code;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("many"))).RunId;
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, (await Client(w).WaitForResultAsync<string>(run).WaitAsync(TimeSpan.FromMinutes(10))).Value);
        Assert.Equal(WorkflowValues.MaxStepsPerRun, scripts.Count("body")); // the 10,001st body never ran
        Assert.Equal(WorkflowValues.MaxStepsPerRun, (await Store(w).ReadRunMetadataAsync(run.Value, CancellationToken.None))!.Steps.Count);
    }

    [Fact]
    [Trait("Case", "WF01")]
    public async Task At_most_the_parallel_body_limit_runs_at_once_and_the_next_body_waits_for_a_free_slot()
    {
        await using var f = await Start("wf_wide");
        var scripts = new SuiteScripts();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0, peak = 0, started = 0;
        scripts.Scripts["wide"] = async (input, wf, _) =>
        {
            var values = await Task.WhenAll(Enumerable.Range(0, input.N).Select(i => wf.StepAsync("part", async () =>
            {
                Interlocked.Increment(ref started);
                var now = Interlocked.Increment(ref running);
                int seen;
                while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen)
                {
                }

                await gate.Task;
                Interlocked.Decrement(ref running);
                return i;
            }, key: i.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            return values.Sum().ToString(System.Globalization.CultureInfo.InvariantCulture);
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();

        foreach (var n in (int[])[WorkflowValues.MaxParallelBodies - 1, WorkflowValues.MaxParallelBodies + 1])
        {
            (gate, running, peak, started) = (new(TaskCreationOptions.RunContinuationsAsynchronously), 0, 0, 0);
            var run = (await Client(w).StartAsync(new SuiteWorkflow("wide", n))).RunId;
            var expected = Math.Min(n, WorkflowValues.MaxParallelBodies);
            await WorkerHost.WaitUntil(() => Volatile.Read(ref started) == expected, Long, $"{expected} bodies running");
            await Task.Delay(TimeSpan.FromSeconds(1)); // the body over the limit, if any, has had time to start and must not have
            Assert.Equal((expected, expected), (Volatile.Read(ref started), Volatile.Read(ref peak)));
            gate.SetResult();
            Assert.Equal((n * (n - 1) / 2).ToString(System.Globalization.CultureInfo.InvariantCulture), (await Result(w, run)).Value);
            Assert.Equal((n, expected), (started, peak));
        }
    }

    [Fact]
    [Trait("Case", "WF01")]
    [Trait("Case", "WF44")]
    public async Task Attributes_fit_at_their_count_name_and_value_limits_and_are_refused_one_over_at_start_and_in_the_handler()
    {
        await using var f = await Start("wf_attrs");
        var scripts = new SuiteScripts();
        scripts.Scripts["attr"] = (_, wf, _) =>
        {
            wf.SetAttribute("a15", "fits"); // the 16th, counting the 15 stored at start
            string code;
            try
            {
                wf.SetAttribute("a16", "one too many");
                code = "ok";
            }
            catch (WorkflowException ex)
            {
                code = ex.Code;
            }

            return Task.FromResult(code);
        };
        scripts.Scripts["noop"] = (_, _, _) => Task.FromResult("ok");
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        Task<string> StartWith(Dictionary<string, string> attributes) =>
            Limited(() => client.StartAsync(new SuiteWorkflow("noop"), new WorkflowStartOptions { Attributes = attributes }));
        Dictionary<string, string> Count(int n) => Enumerable.Range(0, n).ToDictionary(i => "a" + i, _ => "v");

        string name64 = new('n', WorkflowValues.MaxAttributeNameBytes), value256 = new('v', WorkflowValues.MaxAttributeValueBytes);
        Assert.Equal("ok", await StartWith(Count(WorkflowValues.MaxAttributes - 1)));
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, await StartWith(Count(WorkflowValues.MaxAttributes + 1)));
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, await StartWith(new() { [name64 + "n"] = "v" }));
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, await StartWith(new() { ["x"] = value256 + "v" }));
        // Multi-byte text counts in UTF-8 bytes: 128 two-byte characters are 256 bytes, one more is over.
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, await StartWith(new() { ["x"] = new string('é', 129) }));

        var full = Count(WorkflowValues.MaxAttributes);
        full.Remove("a0");
        full[name64] = value256;
        full["x"] = new string('é', 128);
        full.Remove("a1");
        var stored = (await client.StartAsync(new SuiteWorkflow("noop"), new WorkflowStartOptions { Attributes = full })).RunId;
        Assert.Equal(full.OrderBy(a => a.Key, StringComparer.Ordinal), (await Read(w, stored)).Attributes.OrderBy(a => a.Key, StringComparer.Ordinal));

        var run = (await client.StartAsync(new SuiteWorkflow("attr"), new WorkflowStartOptions { Attributes = Count(WorkflowValues.MaxAttributes - 1) })).RunId;
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, (await Result(w, run)).Value);
        var attributes = (await Read(w, run)).Attributes;
        Assert.Equal((WorkflowValues.MaxAttributes, "fits", false), (attributes.Count, attributes["a15"], attributes.ContainsKey("a16")));
    }

    [Fact]
    [Trait("Case", "WF01")]
    [Trait("Case", "WF37")]
    public async Task A_group_takes_one_to_its_member_limit_and_an_invalid_group_is_refused_at_the_call_before_any_write()
    {
        await using var f = await Start("wf_group");
        var scripts = new SuiteScripts();
        static List<EventSpec> Members(int n) => [.. Enumerable.Range(0, n).Select(i => EventSpec.For<string>("e" + i))];
        scripts.Scripts["group"] = async (_, wf, _) =>
        {
            var none = await Limited(() => wf.WaitForAnyAsync("g0", Members(0), TimeSpan.FromSeconds(1)));
            var over = await Limited(() => wf.WaitForAllAsync("g17", Members(WorkflowValues.MaxGroupMembers + 1), TimeSpan.FromSeconds(1)));
            var under = await wf.WaitForAnyAsync("g15", Members(WorkflowValues.MaxGroupMembers - 1), TimeSpan.FromSeconds(1));
            var full = await wf.WaitForAllAsync("g16", Members(WorkflowValues.MaxGroupMembers), TimeSpan.FromSeconds(1));
            return $"{none}|{over}|{under.TimedOut}|{full.TimedOut}";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("group"))).RunId;
        var code = RunwickErrorCodes.WorkflowLimitExceeded;
        Assert.Equal($"{code}|{code}|True|True", (await Result(w, run)).Value);
        var waits = (await Read(w, run)).Waits;
        Assert.Equal([("all", 1), ("any", 1), ("member", 2 * WorkflowValues.MaxGroupMembers - 1)],
            waits.GroupBy(x => x.Kind).Select(g => (g.Key, g.Count())).OrderBy(g => g.Key, StringComparer.Ordinal));
        Assert.DoesNotContain(waits, x => x.EventName == "e16"); // the refused 17-member group wrote nothing
    }

    // ------------------------------------------------------------------ WF27 changed intent names its category

    [Fact]
    [Trait("Case", "WF27")]
    public async Task A_changed_payload_type_or_timeout_parks_before_any_effect_and_the_error_names_only_that_category()
    {
        await using var f = await Start("wf_intent");
        var scripts = new SuiteScripts();
        var typed = false;
        var timeout = TimeSpan.FromHours(1);
        scripts.Scripts["type"] = async (_, wf, _) => typed
            ? (await wf.WaitForEventAsync<int>("go", TimeSpan.FromHours(1))).Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : (await wf.WaitForEventAsync<string>("go", TimeSpan.FromHours(1))).Value!;
        scripts.Scripts["timeout"] = async (_, wf, _) =>
        {
            _ = await wf.WaitForEventAsync<string>("go", timeout);
            return await wf.StepAsync("after", () => Task.FromResult("effect:" + scripts.Hit("after")));
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var byType = (await client.StartAsync(new SuiteWorkflow("type"))).RunId;
        var byTimeout = (await client.StartAsync(new SuiteWorkflow("timeout"))).RunId;
        await WaitState(w, byType, "waiting");
        await WaitState(w, byTimeout, "waiting");

        // A deployment changes one category of each wait; the next activation replays against the saved digest.
        (typed, timeout) = (true, TimeSpan.FromHours(2));
        await client.SignalAsync(byType, "go", "yes", "m1");
        await client.SignalAsync(byTimeout, "go", "yes", "m1");
        await WaitState(w, byType, "needs_attention");
        await WaitState(w, byTimeout, "needs_attention");
        foreach (var (run, category, other) in new[] { (byType, "payload type", "timeout"), (byTimeout, "timeout", "payload type") })
        {
            var read = await Read(w, run);
            Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, read.Head.ErrorCode);
            Assert.Contains($"its {category} changed", read.ErrorMessage, StringComparison.Ordinal);
            Assert.DoesNotContain(other, read.ErrorMessage, StringComparison.Ordinal);
        }

        Assert.Equal(0, scripts.Count("after")); // parked before the effect after the wait
    }

    [Fact]
    [Trait("Case", "WF27")]
    public async Task Changing_only_the_trace_context_reuses_the_checkpoint_and_child()
    {
        await using var f = await Start("wf_trace");
        var scripts = new SuiteScripts();
        var traces = new System.Collections.Concurrent.ConcurrentQueue<ActivityTraceId>();
        scripts.Scripts["trace"] = async (_, wf, _) =>
        {
            using var scope = new Activity("test.replay").SetIdFormat(ActivityIdFormat.W3C)
                .SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded).Start();
            traces.Enqueue(scope.TraceId);
            var value = await wf.StepAsync("key", () => Task.FromResult(scripts.Hit("key")));
            await wf.RunJobAsync("receipt", new WorkJob("receipt"));
            return $"saved:{value}";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("trace"))).RunId;
        Assert.Equal("saved:1", (await Result(w, run)).Value);
        Assert.Equal(2, traces.Distinct().Count());
        Assert.Equal(1, scripts.Count("key"));
        Assert.Equal(1, w.Script.InvocationsOf("receipt"));
        var saved = await Read(w, run);
        Assert.Single(saved.Attempts);
        Assert.Single(saved.Waits, wait => wait.Kind == "job" && wait.State == "resolved");
    }

    [Fact]
    [Trait("Case", "WF27")]
    public async Task A_changed_child_input_or_target_parks_before_a_new_child_and_names_only_that_category()
    {
        await using var f = await Start("wf_child");
        var scripts = new SuiteScripts();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (id, target) = ("a", "work");
        scripts.Scripts["input"] = async (_, wf, _) =>
        {
            await wf.RunJobAsync("child", new WorkJob("in-" + id));
            return "done";
        };
        scripts.Scripts["target"] = async (_, wf, _) =>
        {
            await wf.RunJobAsync("child", target == "work" ? new WorkJob("tg-a") : new PingJob("tg-a"));
            return "done";
        };
        await using var w = Host(f, scripts, concurrency: 2);
        w.Script.Default = (_, _, _) => release.Task;
        await w.StartAsync();
        var client = Client(w);
        var byInput = (await client.StartAsync(new SuiteWorkflow("input"))).RunId;
        var byTarget = (await client.StartAsync(new SuiteWorkflow("target"))).RunId;
        await WorkerHost.WaitUntil(() => w.Script.InvocationsOf("in-a") == 1 && w.Script.InvocationsOf("tg-a") == 1, Long, "children running");

        (id, target) = ("b", "ping");
        release.SetResult();
        await WaitState(w, byInput, "needs_attention");
        await WaitState(w, byTarget, "needs_attention");
        foreach (var (run, category, other) in new[] { (byInput, "input", "target"), (byTarget, "target", "input") })
        {
            var read = await Read(w, run);
            Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, read.Head.ErrorCode);
            Assert.Contains($"its {category} changed", read.ErrorMessage, StringComparison.Ordinal);
            Assert.DoesNotContain(other, read.ErrorMessage, StringComparison.Ordinal);
            Assert.Single(read.Waits, x => x.Kind == "job"); // no second child
        }

        Assert.Equal((0, 0), (w.Script.InvocationsOf("in-b"), w.Script.InvocationsOf("ping:tg-a")));
    }

    [Fact]
    [Trait("Case", "WF27")]
    public async Task A_step_that_changed_kind_parks_before_the_new_child_and_names_the_saved_step()
    {
        await using var f = await Start("wf_kind");
        var scripts = new SuiteScripts();
        var asJob = false;
        scripts.Scripts["kind"] = async (_, wf, _) =>
        {
            if (asJob)
            {
                await wf.RunJobAsync("ship", new WorkJob("ship"));
            }
            else
            {
                await wf.StepAsync("ship", () => Task.FromResult(scripts.Hit("ship")));
            }

            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("kind"))).RunId;
        await WaitState(w, run, "waiting");
        asJob = true;
        await client.SignalAsync(run, "go", "yes", "m1");
        await WaitState(w, run, "needs_attention");
        var read = await Read(w, run);
        Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, read.Head.ErrorCode);
        Assert.Contains("saved step 'ship'", read.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(read.Waits, x => x.Kind == "job");
        Assert.Equal((1, 0), (scripts.Count("ship"), w.Script.InvocationsOf("ship")));
    }

    // ------------------------------------------------------------------ WF02 middleware short-circuit

    [Fact]
    [Trait("Case", "WF02")]
    public async Task A_middleware_that_short_circuits_activations_never_completes_the_run_and_recovery_runs_each_effect_once()
    {
        await using var f = await Start("wf_mw");
        var scripts = new SuiteScripts();
        scripts.Scripts["mw"] = async (_, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => Task.FromResult("ch-" + scripts.Hit("charge")));
            return charge + ":" + (await wf.WaitForEventAsync<string>("go")).Value;
        };
        var gate = new ShortCircuit { Skip = n => n % 2 == 1 }; // the start and the wake are each answered "succeeded" unrun once
        await using var w = Host(f, scripts, services: s => s.AddSingleton(gate), more: r => r.UseMiddleware<ShortCircuitMiddleware>());
        await w.StartAsync();
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("mw"))).RunId;
        await WorkerHost.WaitUntil(() => gate.Skipped >= 1, Long, "start activation skipped");
        Assert.Equal(("ready", 0), (State(w, run), scripts.Count("invoke:mw"))); // no false success, no effect

        await WaitState(w, run, "waiting"); // recovery staged a new activation for the ready run whose job finished
        await client.SignalAsync(run, "go", "yes", "m1");
        var outcome = await Result(w, run);
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ch-1:yes"), (outcome.Status, outcome.Value));
        Assert.True(gate.Skipped >= 2, $"skipped {gate.Skipped}");
        Assert.Equal(1, scripts.Count("charge"));
    }

    // ------------------------------------------------------------------ WF04 step timeouts

    [Fact]
    [Trait("Case", "WF04")]
    public async Task A_step_body_that_times_out_is_a_retried_try_and_exhausts_its_budget_with_the_retries_code()
    {
        await using var f = await Start("wf_timeout");
        var scripts = new SuiteScripts();
        scripts.Scripts["slow"] = async (input, wf, _) =>
        {
            var outcome = await wf.TryStepAsync("call", async () =>
            {
                // The body's own deadline: an outside call that takes too long, or a token of its own that fires.
                if (scripts.Hit("call") <= input.N)
                {
                    using var own = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
                    await Task.Delay(TimeSpan.FromSeconds(30), own.Token);
                }

                return StepResult<string>.Succeeded("answered");
            });
            return outcome.Succeeded ? outcome.Value! : outcome.Error!.Code;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        // Two timeouts, then an answer: three tries, the result saved once.
        var recovers = (await client.StartAsync(new SuiteWorkflow("slow", 2))).RunId;
        Assert.Equal("answered", (await Result(w, recovers)).Value);
        Assert.Equal(["exception", "exception", "succeeded"], (await Read(w, recovers)).Attempts.OrderBy(a => a.Attempt).Select(a => a.Outcome));

        // Always too slow: the budget of three tries ends the step with the retries code, not a cancellation of the run.
        scripts.Counters.Clear();
        var exhausts = (await client.StartAsync(new SuiteWorkflow("slow", 99))).RunId;
        Assert.Equal(RunwickErrorCodes.WorkflowStepRetriesExhausted, (await Result(w, exhausts)).Value);
        var read = await Read(w, exhausts);
        Assert.Equal(WorkflowValues.StepAttemptBudget, read.Attempts.Count);
        Assert.Equal(("failed", RunwickErrorCodes.WorkflowStepRetriesExhausted), (read.Steps.Single().State, read.Steps.Single().ErrorCode));
    }

    [Fact]
    [Trait("Case", "WF04")]
    public async Task An_activation_that_hits_its_execution_timeout_inside_a_step_saves_nothing_and_the_next_activation_runs_the_step_once_more()
    {
        await using var f = await Start("wf_exec_timeout");
        var scripts = new SuiteScripts();
        scripts.Scripts["hang"] = async (_, wf, ct) =>
        {
            var value = await wf.StepAsync("call", async () =>
            {
                if (scripts.Hit("call") == 1)
                {
                    await Task.Delay(TimeSpan.FromMinutes(5), ct); // honours the activation's token, which the execution timeout cancels
                }

                return "answered";
            });
            return value + ":" + scripts.Hit("after");
        };
        await using var w = Host(f, scripts, more: r => r.ConfigureJob<WorkflowActivation>().WithExecutionTimeout(TimeSpan.FromSeconds(2)));
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("hang"))).RunId;
        Assert.Equal("answered:1", (await Result(w, run)).Value);
        Assert.Equal(2, scripts.Count("call"));
        var read = await Read(w, run);
        Assert.Equal(("succeeded", 1), (read.Steps.Single().State, read.Steps.Single().Attempts)); // the timed-out try left no row
    }
}
