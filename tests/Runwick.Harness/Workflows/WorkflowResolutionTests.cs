using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

/// <summary>
/// B8 coverage batch 4 on every store: double-resolution and ordering races (WF03, WF06, WF15, WF25, WF32, WF35, WF36, WF37). Every body
/// reads the store through <see cref="IWorkflowStore"/> and the management session, so one body runs on PostgreSQL, SQLite and Redis.
/// </summary>
public abstract class WorkflowResolutionTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static readonly ManagementCaller Other = new(new ManagementActor("oncall@example.test", "On call", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static EventSpec Paid => EventSpec.For<string>("paid");

    static EventSpec Declined => EventSpec.For<string>("declined");

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    static IManagementSession Session(WorkerHost w) => w.Services.GetRequiredService<IManagementSession>();

    static async Task<WorkflowRunRead> Read(WorkerHost w, WorkflowRunId run) => (await Store(w).ReadRunAsync(run.Value, Ct))!;

    static Task WaitFor(WorkerHost w, WorkflowRunId run, Func<WorkflowRunRead, bool> done, string what) =>
        WorkerHost.WaitUntil(() => done(Read(w, run).GetAwaiter().GetResult()), Long, what);

    static Task WaitState(WorkerHost w, WorkflowRunId run, string state) => WaitFor(w, run, r => r.Head.State == state, $"run {run} {state}");

    static Task<WorkflowOutcome<string>> Result(WorkerHost w, WorkflowRunId run) => Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);

    static Task<WorkflowStartResult> SessionStart(WorkerHost w, Guid command, string script, string? business) =>
        Session(w).StartWorkflowAsync(Admin, new WorkflowStartRequest(command, "test.suite", JsonNode.Parse($$"""{"script":"{{script}}"}"""), BusinessId: business), Ct);

    static async Task<int> Runs(WorkerHost w, string business) =>
        (await Session(w).LookupWorkflowsAsync(Admin, new WorkflowLookupRequest("test.suite", business), Ct)).Items.Count;

    /// <summary>Waits until the local clock passes a store due time plus an offset (the stores run on this host's clock).</summary>
    static async Task Until(DateTimeOffset due, TimeSpan offset)
    {
        var left = due + offset - DateTimeOffset.UtcNow;
        if (left > TimeSpan.Zero)
        {
            await Task.Delay(left, Ct);
        }
    }

    // ------------------------------------------------------------------ WF03

    [Fact]
    [Trait("Case", "WF03")]
    public async Task Thirty_two_starts_through_separate_clients_make_one_run_one_binding_and_one_activation()
    {
        await using var f = await Start("wfr_starts");
        var scripts = new SuiteScripts();
        scripts.Scripts["idle"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;

        // Four producer hosts, each with its own connections and client, start the same run eight times each, all at once.
        var producers = Enumerable.Range(0, 4).Select(i => Host(f, scripts, identity: "producer" + i)).ToList();
        try
        {
            using var gate = new ManualResetEventSlim();
            var starts = Enumerable.Range(0, 32).Select(i => Task.Run(() =>
            {
                gate.Wait(Ct);
                return Client(producers[i % 4]).StartAsync(new SuiteWorkflow("idle", Note: "same"), new WorkflowStartOptions { BusinessId = "b-32" }, Ct);
            })).ToList();
            gate.Set();
            var done = await Task.WhenAll(starts);
            Assert.Single(done.Select(s => s.RunId).Distinct());
            Assert.Single(done, s => s.Created);
            var run = done[0].RunId;

            // Matching retries converge; a changed input under the business ID conflicts, from any client.
            Assert.False((await Client(producers[3]).StartAsync(new SuiteWorkflow("idle", Note: "same"), new WorkflowStartOptions { BusinessId = "b-32" }, Ct)).Created);
            var conflict = await Assert.ThrowsAsync<WorkflowException>(() =>
                Client(producers[1]).StartAsync(new SuiteWorkflow("idle", Note: "other"), new WorkflowStartOptions { BusinessId = "b-32" }, Ct));
            Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, conflict.Code);

            // One run, one binding: only it is listed, and one activation ran its body once.
            await using var w = Host(f, scripts);
            await w.StartAsync();
            Assert.Equal(1, await Runs(w, "b-32"));
            Assert.Equal([run.Value], (await Session(w).ListWorkflowsAsync(Admin, new WorkflowListQuery(Name: "test.suite"), Ct)).Items.Select(i => i.RunId));
            await WaitState(w, run, "waiting");
            Assert.Equal(1, scripts.Count("invoke:idle"));
            Assert.Single((await Read(w, run)).Activations);

            // A cancelled result wait leaves the run active.
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(producers[2]).WaitForResultAsync<string>(run, cts.Token));
            Assert.Equal("waiting", (await Read(w, run)).Head.State);
            await Client(producers[0]).SignalAsync(run, "go", "ok", "g-1", ct: Ct);
            Assert.Equal("ok", (await Result(w, run)).Value);
        }
        finally
        {
            foreach (var p in producers)
            {
                await p.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Case", "WF03")]
    [Trait("Case", "WF15")]
    public async Task A_start_command_ID_reused_for_another_request_is_refused_and_starts_nothing()
    {
        await using var f = await Start("wfr_startcmd");
        var scripts = new SuiteScripts();
        scripts.Scripts["idle"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        scripts.Scripts["other"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts);

        // The same request under one command ID replays the run.
        var x = Guid.CreateVersion7();
        var first = await SessionStart(w, x, "idle", "r-1");
        Assert.Equal("created", first.Disposition);
        Assert.Equal((first.RunId, "reused"), ((await SessionStart(w, x, "idle", "r-1")).RunId, (await SessionStart(w, x, "idle", "r-1")).Disposition));

        // Another business ID or another input under it is refused (24 §14.1) and starts nothing.
        var elsewhere = await Assert.ThrowsAsync<ManagementConflictException>(() => SessionStart(w, x, "idle", "r-2"));
        Assert.Equal(RunwickErrorCodes.CommandConflict, elsewhere.Code);
        Assert.Equal(0, await Runs(w, "r-2"));
        var changed = await Assert.ThrowsAsync<ManagementConflictException>(() => SessionStart(w, x, "other", "r-1"));
        Assert.Equal(RunwickErrorCodes.CommandConflict, changed.Code);
        Assert.Equal(1, await Runs(w, "r-1"));

        // Without a business ID the command ID stands in for one: a resend is the same run, a business ID under it is refused.
        var y = Guid.CreateVersion7();
        var bare = await SessionStart(w, y, "idle", null);
        Assert.Equal((bare.RunId, "reused"), ((await SessionStart(w, y, "idle", null)).RunId, (await SessionStart(w, y, "idle", null)).Disposition));
        Assert.Equal(RunwickErrorCodes.CommandConflict, (await Assert.ThrowsAsync<ManagementConflictException>(() => SessionStart(w, y, "idle", "r-3"))).Code);
        Assert.Equal(0, await Runs(w, "r-3"));

        // Simultaneous starts under one new command ID for two business IDs: one of them gets the run, the other is refused.
        var z = Guid.CreateVersion7();
        using var gate = new ManualResetEventSlim();
        var racing = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            gate.Wait(Ct);
            try
            {
                return (await SessionStart(w, z, "idle", i % 2 == 0 ? "c-a" : "c-b")).RunId.ToString();
            }
            catch (ManagementConflictException ex)
            {
                return ex.Code;
            }
        })).ToList();
        gate.Set();
        var answers = await Task.WhenAll(racing);
        Assert.Single(answers.Where(a => a != RunwickErrorCodes.CommandConflict).Distinct());
        Assert.Equal(4, answers.Count(a => a == RunwickErrorCodes.CommandConflict));
        Assert.Equal(1, await Runs(w, "c-a") + await Runs(w, "c-b"));
    }

    [Fact]
    [Trait("Case", "WF06")]
    public async Task The_last_inbox_slot_is_atomic_and_a_full_buffer_cannot_block_a_direct_wake()
    {
        await using var f = await Start("wfr_full");
        var scripts = new SuiteScripts();
        scripts.Scripts["buffer"] = async (_, wf, _) =>
        {
            await wf.WaitForEventAsync<string>("go");
            var oldest = await wf.ReadEventAsync<string>("pending");
            await wf.WaitForEventAsync<string>("finish");
            return oldest.Value!;
        };
        await using var w = Host(f, scripts);
        await using var other = Host(f, scripts, "sender");
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("buffer"), ct: Ct)).RunId;
        for (var i = 0; i < 255; i++)
        {
            Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "pending", "v" + i, "m" + i, ct: Ct)).Disposition);
        }

        var raced = await Task.WhenAll(client.SignalAsync(run, "pending", "last", "a", ct: Ct),
            Client(other).SignalAsync(run, "pending", "last", "b", ct: Ct));
        var accepted = Assert.Single(raced, r => r.Disposition == SignalDisposition.Accepted);
        var refused = Assert.Single(raced, r => r.Disposition == SignalDisposition.InboxFull);
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(run, "pending", "last", accepted.MessageId, ct: Ct)).Disposition);
        var request = new WorkflowSignalRequest("pending", refused.MessageId, JsonValue.Create("last"));
        Assert.Equal("inbox_full", (await Session(w).SignalWorkflowAsync(Admin, run.Value, request, Ct)).Disposition);
        async Task<(int Total, int Consumed)> Counts()
        {
            var inbox = (await Read(w, run)).Inbox;
            return (inbox.Count, inbox.Count(m => m.ConsumedByWait is not null));
        }

        Assert.Equal((256, 0), await Counts());

        await w.StartAsync();
        await WaitState(w, run, "waiting");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "go", "go", "go", ct: Ct)).Disposition);
        await WaitFor(w, run, r => r.Head.State == "waiting" && r.Waits.Any(x => x.EventName == "finish" && x.State == "open"), "second wait");
        Assert.Equal("accepted", (await Session(w).SignalWorkflowAsync(Admin, run.Value, request, Ct)).Disposition);
        Assert.Equal((258, 2), await Counts());
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "finish", "ok", "finish", ct: Ct)).Disposition);
        Assert.Equal("v0", (await Result(w, run)).Value);
        Assert.Equal((259, 3), await Counts());
    }

    // ------------------------------------------------------------------ WF06, WF36: the cutoff

    [Fact]
    [Trait("Case", "WF06")]
    [Trait("Case", "WF37")]
    public async Task Zero_timeouts_replay_a_partial_group_without_consuming_the_next_stream_message()
    {
        await using var f = await Start("wfr_zero");
        var scripts = new SuiteScripts();
        var entries = 0;
        scripts.Scripts["poll"] = async (_, wf, _) =>
        {
            Interlocked.Increment(ref entries);
            var group = await wf.WaitForAllAsync("both", [Paid, Declined], TimeSpan.Zero);
            var empty = await wf.ReadEventAsync<string>("declined", TimeSpan.Zero);
            var next = await wf.ReadEventAsync<string>("declined");
            return $"{group.TimedOut}:{group.Value!.Get<string>("paid")}:{empty.TimedOut}:{next.Value}";
        };
        await using var w = Host(f, scripts);
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("poll"), ct: Ct)).RunId;
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "paid", "early", "first", ct: Ct)).Disposition);
        await w.StartAsync();
        await WaitFor(w, run, r => r.Head.State == "waiting" && r.Waits.Any(x => x.Kind == "read" && x.State == "open" && x.DueAt is null),
            "unbounded stream read after zero timeouts");
        var parked = await Read(w, run);
        Assert.Equal(1, Volatile.Read(ref entries));
        Assert.Equal("timed_out", Assert.Single(parked.Waits, x => x.Kind == "all").State);
        Assert.Single(parked.Waits, x => x.Kind == "read" && x.State == "timed_out");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "declined", "late", "second", ct: Ct)).Disposition);
        Assert.Equal("True:early:True:late", (await Result(w, run)).Value);
        Assert.Equal(2, Volatile.Read(ref entries));
        var done = await Read(w, run);
        Assert.Equal(2, done.Inbox.Count);
        Assert.All(done.Inbox, message => Assert.NotNull(message.ConsumedByWait));
    }

    [Fact]
    [Trait("Case", "WF06")]
    [Trait("Case", "WF36")]
    public async Task A_message_at_or_after_the_cutoff_never_resolves_the_wait_and_one_before_it_resolves_it_once()
    {
        await using var f = await Start("wfr_cutoff");
        var scripts = new SuiteScripts();
        scripts.Scripts["event"] = async (_, wf, _) =>
        {
            var e = await wf.WaitForEventAsync<string>("answer", TimeSpan.FromSeconds(1));
            return e.TimedOut ? "timeout" : "got:" + e.Value;
        };
        scripts.Scripts["any"] = async (_, wf, _) =>
        {
            var any = await wf.WaitForAnyAsync("pay", [Paid, Declined], TimeSpan.FromSeconds(1));
            return any.TimedOut ? "timeout" : "got:" + any.Value!.Member.EventName;
        };
        await using var w = Host(f, scripts, concurrency: 4);
        await w.StartAsync();
        var client = Client(w);

        // Each run is signalled at its own offset from the stored due time, from 30 ms before it to 30 ms after it: whichever side of the
        // cutoff the store's acceptance lands on, it decides alone. A message the store accepted before the due time resolves the wait;
        // one accepted at the due time or later never does (at equality the timeout wins) and stays unconsumed.
        var (before, after) = (0, 0);
        for (var i = 0; i < 16; i++)
        {
            var script = i % 2 == 0 ? "event" : "any";
            var run = (await client.StartAsync(new SuiteWorkflow(script, i), ct: Ct)).RunId;
            var kind = script == "event" ? "event" : "any";
            await WaitFor(w, run, r => r.Head.State == "waiting" && r.Waits.Any(x => x.Kind == kind && x.State == "open"), "the wait");
            var due = (await Read(w, run)).Waits.Single(x => x.Kind == kind).DueAt!.Value;
            await Until(due, TimeSpan.FromMilliseconds((i * 4) - 30));
            var sent = await client.SignalAsync(run, script == "event" ? "answer" : "paid", "yes", "m-" + i, ct: Ct);
            var outcome = (await Result(w, run)).Value;

            var read = await Read(w, run);
            var wait = read.Waits.Single(x => x.Kind == kind);
            var message = read.Inbox.SingleOrDefault(m => m.MessageId == "m-" + i);
            if (outcome == "timeout")
            {
                after++;
                Assert.Equal("timed_out", wait.State);
                Assert.All(read.Waits.Where(x => x.Kind == "member"), m => Assert.Equal("retired", m.State));
                if (message is not null)
                {
                    Assert.Null(message.ConsumedByWait);
                    Assert.True(message.AcceptedAt >= due, $"run {i}: a message accepted at {message.AcceptedAt:O}, before the due time {due:O}, did not resolve the wait");
                }
                else
                {
                    Assert.NotEqual(SignalDisposition.Accepted, sent.Disposition); // refused (closed or retired), never stored and lost
                }
            }
            else
            {
                before++;
                Assert.Equal(script == "event" ? "got:yes" : "got:paid", outcome);
                Assert.Equal(SignalDisposition.Accepted, sent.Disposition);
                Assert.Equal("resolved", wait.State);
                Assert.NotNull(message?.ConsumedByWait);
                Assert.True(message!.AcceptedAt < due, $"run {i}: a message accepted at {message.AcceptedAt:O}, not before the due time {due:O}, resolved the wait");
            }
        }

        Assert.Equal(16, before + after);
    }

    // ------------------------------------------------------------------ WF25: FIFO with a null value after a restart

    [Fact]
    [Trait("Case", "WF25")]
    public async Task A_timed_out_read_consumes_nothing_and_after_a_restart_a_null_message_and_a_data_message_are_read_in_order()
    {
        await using var f = await Start("wfr_fifo");
        var scripts = new SuiteScripts();
        scripts.Scripts["fifo"] = async (_, wf, _) =>
        {
            var first = await wf.ReadEventAsync<string?>("tick", TimeSpan.FromMilliseconds(500));
            await wf.WaitForEventAsync<string>("go");
            var a = await wf.ReadEventAsync<string?>("tick");
            var b = await wf.ReadEventAsync<string?>("tick");
            return $"{first.TimedOut}|{a.TimedOut}:{a.Value ?? "null"}|{b.TimedOut}:{b.Value ?? "null"}";
        };
        var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("fifo"), ct: Ct)).RunId;
        await WaitFor(w, run, r => r.Waits.Any(x => x.Kind == "read" && x.State == "timed_out") && r.Waits.Any(x => x.Kind == "event" && x.State == "open"),
            "the first read timed out");

        // Restart, then deliver message 1 with a permitted null value and message 2 with data.
        await w.DisposeAsync();
        await using var again = Host(f, scripts);
        await again.StartAsync();
        var client = Client(again);
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync<string?>(run, "tick", null, "t-1", ct: Ct)).Disposition);
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync<string?>(run, "tick", "data", "t-2", ct: Ct)).Disposition);
        await client.SignalAsync(run, "go", "", "g-1", ct: Ct);

        // Read 2 consumes message 1 (null, not a timeout) and read 3 message 2; the timed-out read consumed nothing.
        Assert.Equal("True|False:null|False:data", (await Result(again, run)).Value);
        var read = await Read(again, run);
        var reads = read.Waits.Where(x => x.Kind == "read").ToList();
        Assert.Equal(["resolved", "resolved", "timed_out"], reads.Select(x => x.State).Order(StringComparer.Ordinal));
        var consumers = read.Inbox.Where(m => m.EventName == "tick").OrderBy(m => m.Seq).Select(m => m.ConsumedByWait).ToList();
        Assert.Equal(2, consumers.Count);
        Assert.All(consumers, c => Assert.Contains(reads, x => x.WaitId == c && x.State == "resolved"));
        Assert.NotEqual(consumers[0], consumers[1]);
        Assert.DoesNotContain(reads.Single(x => x.State == "timed_out").WaitId, consumers);
    }

    // ------------------------------------------------------------------ WF06, WF25, WF36: replacement waits and two waits of one name

    [Fact]
    [Trait("Case", "WF25")]
    [Trait("Case", "WF36")]
    public async Task An_old_approval_bound_to_an_expired_wait_or_a_retired_loser_cannot_satisfy_its_replacement()
    {
        await using var f = await Start("wfr_replace");
        var scripts = new SuiteScripts();
        scripts.Scripts["approve"] = async (_, wf, _) =>
        {
            var first = await wf.WaitForEventAsync<string>("approval", TimeSpan.FromSeconds(1));
            return first.TimedOut ? "second:" + (await wf.WaitForEventAsync<string>("approval")).Value : "first:" + first.Value;
        };
        scripts.Scripts["any"] = async (_, wf, _) =>
        {
            var any = await wf.WaitForAnyAsync("pay", [Paid, Declined]);
            var replacement = await wf.WaitForEventAsync<string>("paid");
            return any.Value!.Member.EventName + "|" + replacement.Value;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);

        // The approval expires and a replacement opens; the old approval, bound to the expired wait, is refused and stores nothing.
        var run = (await Client(w).StartAsync(new SuiteWorkflow("approve"), ct: Ct)).RunId;
        await WaitFor(w, run, r => r.Waits.Count(x => x.Kind == "event") == 1 && r.Head.State == "waiting", "the first approval");
        var expired = (await Read(w, run)).Waits.Single(x => x.Kind == "event").WaitId;
        await WaitFor(w, run, r => r.Head.State == "waiting" && r.Waits.Any(x => x.Kind == "event" && x.State == "open" && x.WaitId != expired), "the replacement");
        var old = await Assert.ThrowsAsync<ManagementConflictException>(() => session.SignalWorkflowAsync(Admin, run.Value,
            new WorkflowSignalRequest("approval", "old-1", JsonValue.Create("yes"), WaitId: expired), Ct));
        Assert.Equal(IWorkflowStore.StaleWait, old.Code);
        var read = await Read(w, run);
        Assert.Empty(read.Inbox);
        Assert.Equal("timed_out", read.Waits.Single(x => x.WaitId == expired).State);
        var replacement = read.Waits.Single(x => x.Kind == "event" && x.State == "open").WaitId;
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, run.Value,
            new WorkflowSignalRequest("approval", "new-1", JsonValue.Create("ok"), WaitId: replacement), Ct)).Disposition);
        Assert.Equal("second:ok", (await Result(w, run)).Value);

        // An any group resolves on "declined"; its "paid" member is retired. A late "paid" bound to that member is refused and cannot
        // reach the replacement wait on the same event name; an unbound one is the replacement's.
        var group = (await Client(w).StartAsync(new SuiteWorkflow("any"), ct: Ct)).RunId;
        await WaitFor(w, group, r => r.Head.State == "waiting" && r.Waits.Any(x => x.Kind == "any" && x.State == "open"), "the group");
        var loser = (await Read(w, group)).Waits.Single(x => x.Kind == "member" && x.EventName == "paid").WaitId;
        Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(group, "declined", "no", "d-1", ct: Ct)).Disposition);
        await WaitFor(w, group, r => r.Head.State == "waiting" && r.Waits.Any(x => x.Kind == "event" && x.State == "open"), "the replacement");
        var late = await Assert.ThrowsAsync<ManagementConflictException>(() => session.SignalWorkflowAsync(Admin, group.Value,
            new WorkflowSignalRequest("paid", "p-late", JsonValue.Create("late"), WaitId: loser), Ct));
        Assert.Equal(IWorkflowStore.StaleWait, late.Code);
        Assert.DoesNotContain((await Read(w, group)).Inbox, m => m.MessageId == "p-late");
        Assert.Equal("waiting", (await Read(w, group)).Head.State);
        await Client(w).SignalAsync(group, "paid", "fresh", "p-1", ct: Ct);
        Assert.Equal("declined|fresh", (await Result(w, group)).Value);
        Assert.Equal("retired", (await Read(w, group)).Waits.Single(x => x.WaitId == loser).State);
    }

    [Fact]
    [Trait("Case", "WF06")]
    public async Task Two_waits_of_one_name_each_take_their_own_message_once_and_a_resend_satisfies_neither()
    {
        await using var f = await Start("wfr_twice");
        var scripts = new SuiteScripts();
        scripts.Scripts["twice"] = async (_, wf, _) =>
        {
            scripts.Hit("body");
            var a = await wf.WaitForEventAsync<string>("approval");
            var b = await wf.WaitForEventAsync<string>("approval");
            return a.Value + "|" + b.Value;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var run = (await client.StartAsync(new SuiteWorkflow("twice"), ct: Ct)).RunId;
        await WaitFor(w, run, r => r.Head.State == "waiting" && r.Waits.Count(x => x.Kind == "event") == 1, "the first wait");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "approval", "one", "m-1", ct: Ct)).Disposition);
        await WaitFor(w, run, r => r.Head.State == "waiting" && r.Waits.Count(x => x.Kind == "event") == 2, "the second wait");

        // A resend of message 1 (lost reply, changed body) is a duplicate: the second wait stays open and the run does not wake.
        Assert.Equal(2, scripts.Count("body"));
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(run, "approval", "one-again", "m-1", ct: Ct)).Disposition);
        var read = await Read(w, run);
        Assert.Equal(("waiting", 2), (read.Head.State, scripts.Count("body")));
        Assert.Single(read.Waits, x => x.Kind == "event" && x.State == "open");

        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "approval", "two", "m-2", ct: Ct)).Disposition);
        Assert.Equal("one|two", (await Result(w, run)).Value);
        read = await Read(w, run);
        Assert.Equal(2, read.Inbox.Count);
        Assert.Equal(2, read.Inbox.Select(m => m.ConsumedByWait).Distinct().Count());
        Assert.All(read.Waits.Where(x => x.Kind == "event"), x => Assert.Equal("resolved", x.State));
        Assert.Equal(3, scripts.Count("body"));
    }

    // ------------------------------------------------------------------ WF36: same timestamp, lost reply, restart

    [Fact]
    [Trait("Case", "WF36")]
    public async Task Members_of_an_any_group_racing_each_other_give_one_winner_and_its_lost_reply_and_a_restart_change_nothing()
    {
        await using var f = await Start("wfr_anyrace");
        var scripts = new SuiteScripts();
        scripts.Scripts["race"] = async (input, wf, _) =>
        {
            scripts.Hit("body:" + input.N); // once per activation that runs the body (each replays from the top)
            var any = await wf.WaitForAnyAsync("pay", [Paid, Declined]);
            await wf.WaitForEventAsync<string>("finish");
            return any.Value!.Member.EventName + ":" + any.Value.Get<string>();
        };
        var w = Host(f, scripts, concurrency: 4);
        await w.StartAsync();
        var runs = new List<(WorkflowRunId Run, int N, string Winner)>();
        for (var i = 0; i < 8; i++)
        {
            var run = (await Client(w).StartAsync(new SuiteWorkflow("race", i), ct: Ct)).RunId;
            await WaitFor(w, run, r => r.Head.State == "waiting" && r.Waits.Any(x => x.Kind == "any" && x.State == "open"), "the group");

            // Both members at once, as close to one store instant as two clients get.
            using var gate = new ManualResetEventSlim();
            var paid = Task.Run(() => { gate.Wait(Ct); return Client(w).SignalAsync(run, "paid", "p", "p-" + i, ct: Ct); });
            var declined = Task.Run(() => { gate.Wait(Ct); return Client(w).SignalAsync(run, "declined", "d", "d-" + i, ct: Ct); });
            gate.Set();
            var answers = await Task.WhenAll(paid, declined);

            // One stable winner: the group's message, whichever answer each sender got (an early loser is stored, unconsumed).
            await WaitFor(w, run, r => r.Waits.Any(x => x.Kind == "any" && x.State == "resolved"), "the group resolved");
            var read = await Read(w, run);
            var members = read.Waits.Where(x => x.Kind == "member").ToList();
            var winner = Assert.Single(members, x => x.State == "resolved");
            Assert.Equal("retired", Assert.Single(members, x => x.State != "resolved").State);
            var consumed = Assert.Single(read.Inbox, m => m.ConsumedByWait is not null);
            Assert.Equal(winner.WaitId, consumed.ConsumedByWait);
            Assert.Equal(winner.EventName, consumed.EventName);
            Assert.Contains(answers, a => a.Disposition == SignalDisposition.Accepted && a.MessageId == consumed.MessageId);

            // The winner's reply was lost: its resend is a duplicate. The loser's resend stores nothing new.
            Assert.Equal(SignalDisposition.Duplicate, (await Client(w).SignalAsync(run, winner.EventName!, "again", consumed.MessageId, ct: Ct)).Disposition);
            var loser = winner.EventName == "paid" ? ("declined", "d-" + i) : ("paid", "p-" + i);
            Assert.NotEqual(SignalDisposition.Accepted, (await Client(w).SignalAsync(run, loser.Item1, "again", loser.Item2, ct: Ct)).Disposition);
            Assert.Equal(read.Inbox.Count, (await Read(w, run)).Inbox.Count);
            runs.Add((run, i, winner.EventName + ":" + (winner.EventName == "paid" ? "p" : "d")));
        }

        // Restart every worker; the winners stand and each run continued once for its group.
        await w.DisposeAsync();
        await using var again = Host(f, scripts, concurrency: 4);
        await again.StartAsync();
        foreach (var (run, n, winner) in runs)
        {
            await WaitFor(again, run, r => r.Head.State == "waiting" && r.Waits.Any(x => x.Kind == "event" && x.State == "open"), "the finish wait");
            await Client(again).SignalAsync(run, "finish", "", "f-" + run, ct: Ct);
            Assert.Equal(winner, (await Result(again, run)).Value);
            Assert.Single((await Read(again, run)).Waits, x => x.Kind == "any" && x.State == "resolved");
            Assert.Equal(3, scripts.Count("body:" + n)); // start, the group, the finish: one continuation per resolution
        }
    }

    // ------------------------------------------------------------------ WF37: the last member against expiry and pause

    [Fact]
    [Trait("Case", "WF37")]
    public async Task An_all_group_paused_with_partial_progress_gives_one_complete_result_or_an_explicit_timeout_when_its_last_member_races_expiry()
    {
        await using var f = await Start("wfr_allcut");
        var scripts = new SuiteScripts();
        EventSpec[] docs = [EventSpec.For<string>("invoice"), EventSpec.For<string>("receipt")];
        scripts.Scripts["docs"] = async (input, wf, _) =>
        {
            scripts.Hit("body:" + input.N);
            var all = await wf.WaitForAllAsync("documents", docs, TimeSpan.FromSeconds(2));
            return (all.TimedOut ? "timeout:" : "complete:") + string.Join(",", all.Value!.Matches.Select(m => m.Member.EventName).Order(StringComparer.Ordinal));
        };
        await using var w = Host(f, scripts, concurrency: 4);
        await w.StartAsync();
        var session = Session(w);
        var client = Client(w);
        var (complete, timedOut) = (0, 0);
        for (var i = 0; i < 8; i++)
        {
            var run = (await client.StartAsync(new SuiteWorkflow("docs", i), ct: Ct)).RunId;
            await WaitFor(w, run, r => r.Head.State == "waiting" && r.Waits.Any(x => x.Kind == "all" && x.State == "open"), "the group");
            var due = (await Read(w, run)).Waits.Single(x => x.Kind == "all").DueAt!.Value;

            // Partial progress, then a pause: the member stays matched and nothing wakes.
            Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "invoice", "inv", "i-" + i, ct: Ct)).Disposition);
            var d = await session.GetWorkflowAsync(Admin, run.Value, Ct);
            Assert.True((await session.ControlWorkflowAsync(Admin, run.Value, "pause", new WorkflowControlRequest(Guid.CreateVersion7(), d.Run.Revision, d.Run.Generation), Ct))
                .Succeeded);
            Assert.Equal("resolved", (await Read(w, run)).Waits.Single(x => x.Kind == "member" && x.EventName == "invoice").State);

            // The last member races the expiry while paused; resume after the due time.
            await Until(due, TimeSpan.FromMilliseconds((i * 8) - 30));
            var sent = await client.SignalAsync(run, "receipt", "rec", "r-" + i, ct: Ct);
            // Either the signal or the timer moves the paused run to ready.
            // Reading its revision before the timer commits races the resume.
            await Until(due, TimeSpan.Zero);
            await WaitFor(w, run, r => r.Head.State == "ready" && r.Waits.Single(x => x.Kind == "all").State != "open",
                "the winner resolved the group while paused");
            var paused = await session.GetWorkflowAsync(Admin, run.Value, Ct);
            Assert.True(paused.Run.Paused);
            var resume = await session.ControlWorkflowAsync(Admin, run.Value, "resume", new WorkflowControlRequest(Guid.CreateVersion7(), paused.Run.Revision, paused.Run.Generation), Ct);
            Assert.True(resume.Succeeded, resume.Code);
            var outcome = (await Result(w, run)).Value;

            var read = await Read(w, run);
            var group = read.Waits.Single(x => x.Kind == "all");
            var receipt = read.Inbox.SingleOrDefault(m => m.MessageId == "r-" + i);
            if (outcome == "complete:invoice,receipt")
            {
                complete++;
                Assert.Equal("resolved", group.State);
                Assert.NotNull(receipt?.ConsumedByWait);
                Assert.True(receipt!.AcceptedAt < due, $"run {i}: the last member accepted at {receipt.AcceptedAt:O}, not before {due:O}, completed the group");
            }
            else
            {
                timedOut++;
                Assert.Equal("timeout:invoice", outcome); // explicit, with the partial progress
                Assert.Equal("timed_out", group.State);
                Assert.Equal("retired", read.Waits.Single(x => x.Kind == "member" && x.EventName == "receipt").State);
                Assert.True(receipt is null ? sent.Disposition != SignalDisposition.Accepted : receipt.ConsumedByWait is null && receipt.AcceptedAt >= due,
                    $"run {i}: the last member ({sent.Disposition}) was stored before the due time {due:O} but did not complete the group");
            }

            // One resolution, one wake: the start, then the activation after resume (a timer claimed while paused holds the run).
            Assert.Equal(2, scripts.Count("body:" + i));
        }

        Assert.Equal(8, complete + timedOut);
    }

    [Fact]
    [Trait("Case", "WF07")]
    public async Task A_sleep_timer_and_an_operator_wake_share_one_resume_at_one_slot()
    {
        await using var f = await Start("wfr_sleep");
        var scripts = new SuiteScripts();
        scripts.Scripts["nap"] = async (_, wf, _) =>
        {
            await wf.SleepAsync("nap", TimeSpan.FromSeconds(2));
            scripts.Hit("awake");
            return "awake";
        };
        await using var w = Host(f, scripts, concurrency: 1);
        await w.StartAsync();
        var session = Session(w);
        Task<long> Unfinished() => WorkflowSql.CountAsync(f,
            "SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation' AND state <> 'succeeded'");
        foreach (var offset in new[] { -500, -10, 0, 10, 500 })
        {
            var run = (await Client(w).StartAsync(new SuiteWorkflow("nap", offset), ct: Ct)).RunId;
            await WaitState(w, run, "waiting");
            var parked = await session.GetWorkflowAsync(Admin, run.Value, Ct);
            var sleep = Assert.Single(parked.OpenWaits);
            var cmd = new WorkflowControlRequest(Guid.CreateVersion7(), parked.Run.Revision, parked.Run.Generation, "wake race")
            {
                WaitId = sleep.WaitId,
            };
            await Until(sleep.DueAt!.Value, TimeSpan.FromMilliseconds(offset));
            Task<WorkflowCommandResult> Wake() => session.ControlWorkflowAsync(Admin, run.Value, "wake", cmd, Ct);
            var sent = await Wake();
            Assert.Equal("awake", (await Result(w, run)).Value);
            await WorkerHost.WaitUntil(() => Unfinished().GetAwaiter().GetResult() == 0,
                Long, "both the timer and the winning activation settled");
            var history = (await session.ListWorkflowHistoryAsync(Admin, run.Value, cancellationToken: Ct)).Items;
            if (sent.Succeeded)
            {
                Assert.Equal("woken", sent.Effect);
                Assert.True((await Wake()).Replayed);
                Assert.Equal(["WorkflowWake"], history.Select(h => h.Operation));
            }
            else
            {
                Assert.Equal("stale_revision", sent.Code);
                Assert.Empty(history);
            }

            var resolved = Assert.Single((await Read(w, run)).Waits);
            Assert.Equal(("sleep", "resolved"), (resolved.Kind, resolved.State));
        }

        Assert.Equal(5, scripts.Count("awake"));
        Assert.Equal(10, scripts.Count("invoke:nap"));
    }

    [Fact]
    [Trait("Case", "WF08")]
    public async Task Cancellation_racing_a_normal_finish_cannot_publish_a_late_success()
    {
        await using var f = await Start("wfr_finish");
        var scripts = new SuiteScripts();
        await using var w = Host(f, scripts);
        await w.StartAsync();
        foreach (var order in new[] { "cancel", "race", "finish" })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scripts.Scripts[order] = async (_, _, _) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(Long, Ct); // deliberately ignore the workflow cancellation token
                return "normal";
            };
            var run = (await Client(w).StartAsync(new SuiteWorkflow(order), ct: Ct)).RunId;
            await entered.Task.WaitAsync(Long, Ct);
            if (order == "finish")
            {
                release.SetResult();
                await WaitState(w, run, "completed");
            }

            var cancel = Client(w).CancelAsync(run, Ct);
            if (order == "cancel")
            {
                Assert.True(await cancel);
                Assert.Equal(0, scripts.Count("cleanup:" + order));
            }

            release.TrySetResult();
            var won = await cancel;
            var outcome = await Result(w, run);
            Assert.Equal(won ? WorkflowOutcomeStatus.Cancelled : WorkflowOutcomeStatus.Completed, outcome.Status);
            Assert.Equal(won ? null : "normal", outcome.Value);
            Assert.Equal(won ? 1 : 0, scripts.Count("cleanup:" + order));
            Assert.Equal(1, scripts.Count("invoke:" + order));
            Assert.False(await Client(w).CancelAsync(run, Ct));
            Assert.Equal(outcome.Status, (await Result(w, run)).Status);
        }
    }

    // ------------------------------------------------------------------ WF15: simultaneous operators

    [Fact]
    [Trait("Case", "WF15")]
    [Trait("Case", "WF08")]
    public async Task Simultaneous_operators_on_one_revision_apply_exactly_one_command_and_the_other_changes_nothing()
    {
        await using var f = await Start("wfr_ops");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value ?? "none";
        await using var w = Host(f, scripts);
        await w.StartAsync();
        await using var other = Host(f, scripts, identity: "operator2");
        var (a, b) = (Session(w), Session(other));

        foreach (var (first, second) in new[] { ("pause", "pause"), ("pause", "cancel"), ("cancel", "pause"), ("cancel", "cancel"),
            ("resume", "cancel"), ("cancel", "resume") })
        {
            var run = (await Session(w).StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
                JsonNode.Parse("""{"script":"wait"}""")), Ct)).RunId;
            await WaitState(w, new WorkflowRunId(run), "waiting");
            var d = await a.GetWorkflowAsync(Admin, run, Ct);
            Guid? setup = null;
            if (first == "resume" || second == "resume")
            {
                var pause = new WorkflowControlRequest(Guid.CreateVersion7(), d.Run.Revision, d.Run.Generation);
                Assert.True((await a.ControlWorkflowAsync(Admin, run, "pause", pause, Ct)).Succeeded);
                setup = pause.CommandId;
                Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(new WorkflowRunId(run), "go", "held", "held", ct: Ct)).Disposition);
                d = await a.GetWorkflowAsync(Admin, run, Ct);
                Assert.True(d.Run.Paused);
                Assert.Equal("ready", d.Run.State);
            }
            using var gate = new ManualResetEventSlim();
            Task<WorkflowCommandResult> Send(IManagementSession s, ManagementCaller who, string action) => Task.Run(() =>
            {
                gate.Wait(Ct);
                return s.ControlWorkflowAsync(who, run, action, new WorkflowControlRequest(Guid.CreateVersion7(), d.Run.Revision, d.Run.Generation, "race"), Ct);
            });
            var sent = new[] { Send(a, Admin, first), Send(b, Other, second) };
            gate.Set();
            var results = await Task.WhenAll(sent);

            // Exactly one applied; the other was refused on the moved revision and wrote nothing.
            var applied = Assert.Single(results, r => r.Succeeded);
            var refused = Assert.Single(results, r => !r.Succeeded);
            Assert.Equal("stale_revision", refused.Code);
            var byFirst = results[0].Succeeded;
            var action = byFirst ? first : second;
            var all = (await a.ListWorkflowHistoryAsync(Admin, run, cancellationToken: Ct)).Items;
            Assert.Equal(setup.HasValue ? 2 : 1, all.Count);
            var history = all.Where(h => h.CommandId != setup).ToArray();
            Assert.Equal([applied.CommandId], history.Select(h => h.CommandId));
            Assert.Equal(byFirst ? "ops@example.test" : "oncall@example.test", history[0].ActorSubject);
            // The history row is the revision at the command's commit. A
            // cancellation can already have been claimed by the cleanup worker.
            Assert.Equal(d.Run.Revision, history[0].ExpectedRevision);
            Assert.Equal(applied.Revision, history[0].ResultingRevision);
            if (action == "pause")
            {
                var after = await a.GetWorkflowAsync(Admin, run, Ct);
                Assert.Equal(applied.Revision, after.Run.Revision);
                Assert.True(after.Run.Paused);
                Assert.Equal("waiting", after.Run.State);
            }
            else if (action == "resume")
            {
                Assert.Equal("held", (await Result(w, new WorkflowRunId(run))).Value);
            }
            else
            {
                Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await Result(w, new WorkflowRunId(run))).Status);
            }
        }
    }

    // ------------------------------------------------------------------ WF32: a fork and its source go their own ways

    [Fact]
    [Trait("Case", "WF32")]
    public async Task A_fork_and_its_source_advance_cancel_and_prune_independently()
    {
        await using var f = await Start("wfr_fork");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) =>
        {
            var s = await wf.StepAsync("s", () => Task.FromResult("s" + scripts.Hit("s")));
            await wf.StepAsync("t", () => Task.FromResult("t"));
            return s + ":" + (await wf.WaitForEventAsync<string>("go")).Value;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var source = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"wait"}"""), BusinessId: "fork-src"), Ct)).RunId;
        await WaitState(w, new WorkflowRunId(source), "waiting");
        var t = (await session.ListWorkflowStepsAsync(Admin, source, cancellationToken: Ct)).Items.Single(x => x.Name == "t").StepId;
        var d = await session.GetWorkflowAsync(Admin, source, Ct);
        var command = new WorkflowControlRequest(Guid.CreateVersion7(), d.Run.Revision, d.Run.Generation, "fork") { Acknowledge = true, StepId = t, BusinessId = "fork-copy" };
        var forked = await session.ControlWorkflowAsync(Admin, source, "fork", command, Ct);
        Assert.True(forked.Succeeded, forked.Code);
        var copy = forked.NewRunId!.Value;

        // The reply was lost: the resend replays the same fork.
        var resent = await session.ControlWorkflowAsync(Admin, source, "fork", command, Ct);
        Assert.Equal((true, copy), (resent.Replayed, resent.NewRunId!.Value));
        await WaitState(w, new WorkflowRunId(copy), "waiting");

        // Cancel the source: the fork keeps waiting.
        var sd = await session.GetWorkflowAsync(Admin, source, Ct);
        Assert.True((await session.ControlWorkflowAsync(Admin, source, "cancel", new WorkflowControlRequest(Guid.CreateVersion7(), sd.Run.Revision, sd.Run.Generation), Ct)).Succeeded);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await Result(w, new WorkflowRunId(source))).Status);
        Assert.Equal("waiting", (await session.GetWorkflowAsync(Admin, copy, Ct)).Run.State);

        // Prune the source's detail: the fork's inherited steps and its own records stay.
        await WorkflowManagementTestsBase.AgeRunsAsync(f, [source], TimeSpan.FromDays(30));
        await PruneAsync(w, f);
        Assert.True((await session.GetWorkflowAsync(Admin, source, Ct)).Run.DetailExpired);
        Assert.Equal(0L, await WorkflowManagementTestsBase.RecordsLeftAsync(f, source));
        Assert.False((await session.GetWorkflowAsync(Admin, copy, Ct)).Run.DetailExpired);
        Assert.Equal(["s", "t"], (await session.ListWorkflowStepsAsync(Admin, copy, cancellationToken: Ct)).Items.Select(x => x.Name).Order(StringComparer.Ordinal));

        // Advance the fork alone: it finishes with the inherited step's result, never running that step again.
        Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(new WorkflowRunId(copy), "go", "on", "g-copy", ct: Ct)).Disposition);
        Assert.Equal("s1:on", (await Result(w, new WorkflowRunId(copy))).Value);
        Assert.Equal(1, scripts.Count("s"));

        // Then prune the fork: its detail goes too, and the source's identity and state are still read.
        await WorkflowManagementTestsBase.AgeRunsAsync(f, [copy], TimeSpan.FromDays(30));
        await PruneAsync(w, f);
        Assert.True((await session.GetWorkflowAsync(Admin, copy, Ct)).Run.DetailExpired);
        Assert.Equal(0L, await WorkflowManagementTestsBase.RecordsLeftAsync(f, copy));
        Assert.Equal("cancelled", (await session.GetWorkflowAsync(Admin, source, Ct)).Run.State);
    }

    static async Task PruneAsync(WorkerHost w, DriverFixture f)
    {
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        for (var i = 0; i < 20; i++)
        {
            var r = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(500, 1 << 20, TimeSpan.FromSeconds(10)), Ct);
            Assert.Equal("done", r.Status);
            if (r.PassComplete)
            {
                return;
            }
        }
    }

    // ------------------------------------------------------------------ WF35: a fixed target set

    [Fact]
    [Trait("Case", "WF35")]
    public async Task A_bulk_applies_to_its_listed_runs_only_while_the_live_filter_changes_and_its_replay_repeats_nothing()
    {
        await using var f = await Start("wfr_bulk");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        async Task<Guid> Run()
        {
            var id = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite", JsonNode.Parse("""{"script":"wait"}""")), Ct)).RunId;
            await WaitState(w, new WorkflowRunId(id), "waiting");
            return id;
        }

        for (var i = 0; i < 3; i++)
        {
            await Run();
        }

        // The operator picks the waiting runs; then the live filter changes: one picked run finishes and a new run starts waiting.
        var picked = (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "waiting"), Ct)).Items;
        Assert.Equal(3, picked.Count);
        var items = picked.Select(p => new WorkflowBulkTarget(p.RunId, "pause", Guid.CreateVersion7(), p.Revision, p.Generation)).ToList();
        await Client(w).SignalAsync(new WorkflowRunId(picked[1].RunId), "go", "done", "g-1", ct: Ct);
        await WaitState(w, new WorkflowRunId(picked[1].RunId), "completed");
        var late = await Run();
        Assert.Equal(3, (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "waiting"), Ct)).Items.Count);

        // The bulk applies to its own list, in its order: the finished run is refused, the newcomer is not touched.
        var results = await session.BulkWorkflowsAsync(Admin, items, "maintenance", Ct);
        Assert.Equal(items.Select(i => i.RunId), results.Select(r => r.RunId));
        Assert.Equal(["applied", "rejected", "applied"], results.Select(r => r.Status));
        Assert.False((await session.GetWorkflowAsync(Admin, late, Ct)).Run.Paused);
        Assert.Empty((await session.ListWorkflowHistoryAsync(Admin, late, cancellationToken: Ct)).Items);

        // Interrupted and replayed: the applied items replay, nothing applies twice, one history row per applied item.
        var replay = await session.BulkWorkflowsAsync(Admin, items, "maintenance", Ct);
        Assert.Equal(results.Select(r => r.Status), replay.Select(r => r.Status));
        Assert.All(replay.Where(r => r.Status == "applied"), r => Assert.True(r.Result!.Replayed));
        foreach (var i in new[] { 0, 2 })
        {
            Assert.Equal([items[i].CommandId], (await session.ListWorkflowHistoryAsync(Admin, items[i].RunId, cancellationToken: Ct)).Items.Select(h => h.CommandId));
            Assert.True((await session.GetWorkflowAsync(Admin, items[i].RunId, Ct)).Run.Paused);
        }

        Assert.Empty((await session.ListWorkflowHistoryAsync(Admin, items[1].RunId, cancellationToken: Ct)).Items);
    }
}
