// WF21 upgrade-rehearsal fixture (eng/rehearse-wf21.sh). The same source is built twice from packages only:
//   old: Runwick 0.3.0 (store revision PostgreSQL 33, SQLite 4, Redis layout 3), no WORKFLOWS symbol;
//   new: this branch's packed build, with WORKFLOWS defined.
// Usage: fixture <mode>. Env: FIX_STORE (postgres|sqlite|redis), FIX_CONN (connection string), FIX_IDS (id file, appended),
// FIX_SCHEDULE_SECONDS (delay of the scheduled jobs, default 90), FIX_TIMEOUT_SECONDS (verify and wf-finish, default 420).
// Modes and exit codes (0 = the expectation held):
//   version    print the Runwick assembly version
//   seed       migrate, then make finished, pending, scheduled and running jobs; prints SEEDED and blocks (kill -9 it)
//   smoke      run one new job to the end (recorded as after-backup); exit 75 when admission refuses startup
//   verify     run every recorded job to success; --absent after-backup: those jobs must not exist (a restore lost them)
//   probe      exit 3 for a schema mismatch only, 0 if the binary ran
//   wf-start   (new) park two runs, arm a stop before "last" on the signal run, leave one run inside a step and block for SIGTERM
//   wf-finish  (new) deploy v2 beside v1, signal through the restored stop, resume and wait for every run
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Runwick;
using Runwick.Management;
using Runwick.Postgres.Migrations;

var mode = args.FirstOrDefault() ?? "version";
var store = Env("FIX_STORE");
var conn = Env("FIX_CONN");
var idsFile = Environment.GetEnvironmentVariable("FIX_IDS") ?? "ids.txt";
var timeout = TimeSpan.FromSeconds(int.Parse(Environment.GetEnvironmentVariable("FIX_TIMEOUT_SECONDS") ?? "420"));
Console.WriteLine($"runwick {typeof(IJobDispatcher).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion} mode {mode} store {store}");
if (mode == "version")
{
    return 0;
}

if (mode == "seed")
{
    await (store switch
    {
        "postgres" => (Task)RunwickPostgresMigrations.MigrateAsync(conn),
        "sqlite" => RunwickSqliteMigrations.MigrateAsync(conn),
        _ => (Task)RunwickRedisMigrations.MigrateAsync(conn),
    });
}

Hang.Block = mode == "seed";
#if WORKFLOWS
Wf21Handler.Block = mode == "wf-start";
#endif
string[] pools = mode switch { "seed" => ["fast", "hang"], "smoke" => ["fast"], "probe" => ["fast"], "verify" => ["fast", "held", "hang"], _ => ["default"] };
var builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddRunwick(r =>
{
    var app = r.Application("wf21");
    _ = store switch { "postgres" => app.UsePostgres(conn), "sqlite" => app.UseSqlite(conn), _ => app.UseRedis(conn) };
    r.AddJob<Ping>().ToQueue("fast");
    r.AddJob<Held>().ToQueue("held");
    r.AddJob<Hang>().ToQueue("hang");
    r.AddHandler<Ping, Done>();
    r.AddHandler<Held, Done>();
    r.AddHandler<Hang, HangHandler>();
#if WORKFLOWS
    if (mode is "wf-start" or "wf-finish")
    {
        r.AddWorkflow<Wf21Order, Wf21Handler>();
    }

    if (mode == "wf-finish")
    {
        r.AddWorkflow<Wf21OrderV2, Wf21HandlerV2>(); // the forward change: version 2 deployed beside version 1
    }
#endif
    r.AddWorker(w =>
    {
        foreach (var pool in pools)
        {
            w.Pool(pool, p => p.Queues(pool).FixedConcurrency(2));
        }
    });
});

using var host = builder.Build();
var start = host.StartAsync();
try
{
    await start.WaitAsync(TimeSpan.FromSeconds(60));
}
catch (AdmissionClosedException ex)
{
    Console.WriteLine($"REFUSED admission: {ex.Message}");
    return 75;
}
catch (StoreIncompatibleException ex) when (mode == "probe" && ex.Message.Contains("schema_incompatible", StringComparison.Ordinal))
{
    Console.WriteLine($"REFUSED {ex.GetType().Name}: {ex.Message}");
    return 3;
}

var dispatcher = host.Services.GetRequiredService<IJobDispatcher>();
var session = host.Services.GetRequiredService<IManagementSession>();
var caller = new ManagementCaller(new ManagementActor("svc:wf21", null, "fixture"), ManagementRoles.Administrator);
#if WORKFLOWS
var controller = new ManagementCaller(caller.Actor,
    [new(ManagementPermissions.WorkflowsRead), new(ManagementPermissions.WorkflowsPause), new(ManagementPermissions.WorkflowsResume)]);
#endif

switch (mode)
{
    case "probe":
        try
        {
            var probe = await dispatcher.DispatchAsync(new Ping(0)).WaitAsync(TimeSpan.FromSeconds(30));
            Console.WriteLine($"ACCEPTED: dispatched {probe.JobId.Value} on this store");
            return 0;
        }
        catch (StoreIncompatibleException ex) when (ex.Message.Contains("schema_incompatible", StringComparison.Ordinal))
        {
            Console.WriteLine($"REFUSED {ex.GetType().Name}: {ex.Message}");
            return 3;
        }

    case "seed":
    {
        var finished = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            finished.Add(await DispatchAsync(new Ping(i), "finished"));
        }

        if (!await WaitSucceededAsync(finished, TimeSpan.FromSeconds(120)))
        {
            return 1;
        }
        for (var i = 0; i < 5; i++)
        {
            await DispatchAsync(new Held(i), "pending");
        }

        var due = DateTimeOffset.UtcNow.AddSeconds(int.Parse(Environment.GetEnvironmentVariable("FIX_SCHEDULE_SECONDS") ?? "90"));
        for (var i = 0; i < 3; i++)
        {
            await DispatchAsync(new Held(100 + i), "scheduled", new DispatchOptions { NotBefore = due });
        }

        await DispatchAsync(new Hang(), "running");
        await Hang.Started.Task.WaitAsync(TimeSpan.FromSeconds(120));
        Console.WriteLine("SEEDED");
        await Task.Delay(Timeout.Infinite);
        return 1;
    }

    case "smoke":
    {
        var id = await DispatchAsync(new Ping(999), "after-backup");
        if (!await WaitSucceededAsync([id], TimeSpan.FromSeconds(120)))
        {
            return 1;
        }
        Console.WriteLine($"smoke job {id} succeeded");
        await host.StopAsync();
        return 0;
    }

    case "verify":
    {
        if (!File.Exists(idsFile))
        {
            Console.WriteLine("BAD missing job/workflow identity ledger");
            return 1;
        }

        var all = File.ReadAllLines(idsFile).Select(l => l.Split(' ')).ToList();
        var absentKind = args.Skip(1).SkipWhile(a => a != "--absent").Skip(1).FirstOrDefault();
        // A missing ID must not shrink the expected population on either side of restore.
        var counts = new Dictionary<string, int>
        {
            ["finished"] = 5, ["pending"] = 5, ["scheduled"] = 3, ["running"] = 1, ["after-backup"] = 1,
        };
        if (absentKind == "after-backup")
        {
            foreach (var kind in new[] { "wf-signal", "wf-timer", "wf-active", "wf-stop", "wf-v2", "wf-restored-v2" })
            {
                counts.Add(kind, 1);
            }
        }

        if (absentKind is not (null or "after-backup") || all.Count != counts.Values.Sum() ||
            all.Any(f => f.Length != 2 || !Guid.TryParseExact(f[1], "D", out var id) || id == Guid.Empty) ||
            all.Select(f => Guid.Parse(f[1])).Distinct().Count() != all.Count ||
            counts.Any(pair => all.Count(f => f[0] == pair.Key) != pair.Value))
        {
            Console.WriteLine("BAD job/workflow identity ledger");
            return 1;
        }

        var absent = all.Where(f => f[0] == absentKind).Select(f => Guid.Parse(f[1])).ToList();
        var required = all.Where(f => f[0] != absentKind && !f[0].StartsWith("wf-", StringComparison.Ordinal)).Select(f => Guid.Parse(f[1])).ToList();
        var ok = await WaitSucceededAsync(required, timeout);
        foreach (var id in absent)
        {
            try
            {
                var found = await session.GetJobAsync(caller, id);
                Console.WriteLine($"PRESENT (expected absent) {id} {found.Job.State}");
                ok = false;
            }
            catch (ManagementNotFoundException)
            {
                Console.WriteLine($"absent {id}: written after the backup, lost by the restore (reconcile: its effect happened, its record is gone)");
            }
        }

        await host.StopAsync();
        return ok ? 0 : 1;
    }

#if WORKFLOWS
    case "wf-start":
    {
        var client = host.Services.GetRequiredService<IWorkflowClient>();
        var signal = (await client.StartAsync(new Wf21Order("signal"))).RunId;
        var timer = (await client.StartAsync(new Wf21Order("timer"))).RunId;
        var active = (await client.StartAsync(new Wf21Order("active"))).RunId;
        await File.AppendAllLinesAsync(idsFile, [$"wf-signal {signal.Value}", $"wf-timer {timer.Value}", $"wf-active {active.Value}"]);
        if (!await WaitStateAsync(client, signal, "waiting") || !await WaitStateAsync(client, timer, "waiting"))
        {
            return 1;
        }

        await Wf21Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(120));
        if (await client.GetAsync(signal) is not { Version: 1, State: "waiting" } ||
            await client.GetAsync(timer) is not { Version: 1, State: "waiting" } ||
            await client.GetAsync(active) is not { Version: 1, State: "running" })
        {
            Console.WriteLine("BAD pre-backup workflow states");
            return 1;
        }

        var head = (await session.GetWorkflowAsync(controller, signal.Value)).Run;
        var command = new WorkflowControlRequest(Guid.CreateVersion7(), head.Revision, head.Generation) { StopBefore = "last" };
        var armed = await session.ControlWorkflowAsync(controller, signal.Value, "pause", command);
        if (armed is not { Succeeded: true, Replayed: false, Effect: "stop_requested" })
        {
            Console.WriteLine($"BAD named stop: {armed}");
            return 1;
        }

        await File.AppendAllLinesAsync(idsFile, [$"wf-stop {command.CommandId}"]);
        Console.WriteLine($"WF_STARTED signal={signal.Value} stop={command.CommandId} timer={timer.Value} active={active.Value} (active is inside its step)");
        await Task.Delay(Timeout.Infinite, host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping).ContinueWith(_ => { });
        await host.StopAsync();
        return 0;
    }

    case "wf-finish":
    {
        var client = host.Services.GetRequiredService<IWorkflowClient>();
        var records = File.ReadAllLines(idsFile).Select(l => l.Split(' ')).Where(f => f.Length == 2).ToList();
        var lines = new[] { "wf-signal", "wf-timer", "wf-active" }.Select(kind => records.Single(f => f[0] == kind)).ToList();
        var runs = lines.Select(f => new WorkflowRunId(Guid.Parse(f[1]))).ToList();
        var restored = args.Contains("--restored");
        if (restored)
        {
            var originalV2 = new WorkflowRunId(Guid.Parse(records.Single(f => f[0] == "wf-v2")[1]));
            if (await client.GetAsync(originalV2) is not null || await client.GetAsync(runs[0]) is not { Version: 1, State: "waiting" })
            {
                Console.WriteLine("BAD restore: post-backup v2 run exists or v1 signal wait is missing");
                return 1;
            }

            Console.WriteLine($"absent {originalV2.Value}: reconcile post-backup v2 run; v1 signal wait restored");
        }

        // The workflow backup must contain the armed pause and its receipt,
        // without the resume issued after that backup on the first pass.
        var signal = runs[0].Value;
        var stop = Guid.Parse(records.Single(f => f[0] == "wf-stop")[1]);
        var armed = await session.GetWorkflowAsync(controller, signal);
        var pause = (await session.ListWorkflowHistoryAsync(controller, signal)).Items.Single();
        if (armed is not { Run.State: "waiting", Run.Paused: false, StopBefore: "last", StopTargetStarted: false, Steps: 1 } ||
            pause.CommandId != stop || pause.Operation != "WorkflowPause" || pause.Effect != "stop_requested" ||
            pause.ResultingRevision != armed.Run.Revision)
        {
            Console.WriteLine("BAD armed stop or control history after restart");
            return 1;
        }

        var command = new WorkflowControlRequest(stop, pause.ExpectedRevision, pause.Generation) { StopBefore = "last" };
        var replay = await session.ControlWorkflowAsync(controller, signal, "pause", command);
        if (replay is not { Replayed: true, Succeeded: true, Effect: "stop_requested" } || replay.Revision != armed.Run.Revision)
        {
            Console.WriteLine($"BAD stop receipt replay: {replay}");
            return 1;
        }

        var fresh = (await client.StartAsync(new Wf21OrderV2("new"))).RunId;
        await File.AppendAllLinesAsync(idsFile, [$"{(restored ? "wf-restored-v2" : "wf-v2")} {fresh.Value}"]);
        var receipt = await client.SignalAsync(runs[0], "go", "proceed", messageId: $"wf21-go-{signal}");
        Console.WriteLine($"signal to {signal}: {receipt.Disposition}");
        if (receipt.Disposition != SignalDisposition.Accepted)
        {
            return 1;
        }

        var held = await session.GetWorkflowAsync(controller, signal);
        for (var i = 0; i < 60 && !held.Run.Paused && held.Run.CompletedAt is null; i++)
        {
            await Task.Delay(1000);
            held = await session.GetWorkflowAsync(controller, signal);
        }
        if (held is not { Run.State: "ready", Run.Paused: true, StopBefore: "last", StopTargetStarted: false, Steps: 1 } ||
            Wf21Handler.FirstCalls != 0 || Wf21Handler.LastCalls != 0)
        {
            Console.WriteLine("BAD named stop or saved step executed again");
            return 1;
        }

        var resume = new WorkflowControlRequest(Guid.CreateVersion7(), held.Run.Revision, held.Run.Generation);
        var resumed = await session.ControlWorkflowAsync(controller, signal, "resume", resume);
        if (resumed is not { Succeeded: true, Replayed: false, Effect: "resumed" })
        {
            Console.WriteLine($"BAD resume: {resumed}");
            return 1;
        }
        Console.WriteLine($"stop {stop} replayed and held before last, resumed with {resume.CommandId}");
        var ok = true;
        foreach (var (run, version) in runs.Select(r => (r, 1)).Append((fresh, 2)))
        {
            var outcome = await client.WaitForResultAsync<string>(run).WaitAsync(timeout);
            var status = await client.GetAsync(run);
            var kind = version == 2 ? "new" : lines.Single(f => Guid.Parse(f[1]) == run.Value)[0][3..];
            var good = outcome.Status == WorkflowOutcomeStatus.Completed && status?.Version == version && outcome.Value == $"{kind} finished on v{version}";
            ok &= good;
            Console.WriteLine($"{(good ? "ok" : "BAD")} run {run.Value} v{status?.Version} {outcome.Status}: {outcome.Value}");
        }

        var steps = (await session.ListWorkflowStepsAsync(controller, signal)).Items;
        var history = (await session.ListWorkflowHistoryAsync(controller, signal)).Items;
        Console.WriteLine($"signal run body calls after restart: first={Wf21Handler.FirstCalls} last={Wf21Handler.LastCalls}");
        ok &= Wf21Handler.FirstCalls == 0 && Wf21Handler.LastCalls == 1 &&
              steps is [{ Name: "first", State: "succeeded", Attempts: 1 }, { Name: "last", State: "succeeded", Attempts: 1 }] &&
              history.Count == 2 && history[0] == pause && history[1].CommandId == resume.CommandId && history[1].Effect == "resumed";
        var duplicate = await client.SignalAsync(runs[0], "go", "proceed", messageId: $"wf21-go-{signal}");
        Console.WriteLine($"signal after completion: {duplicate.Disposition}");
        await host.StopAsync();
        return ok && duplicate.Disposition == SignalDisposition.Duplicate ? 0 : 1;
    }
#endif

    default:
        Console.WriteLine($"unknown mode {mode}");
        return 2;
}

async Task<Guid> DispatchAsync<T>(T job, string kind, DispatchOptions? options = null) where T : class, IQueueJob
{
    var id = (await dispatcher.DispatchAsync(job, options)).JobId.Value;
    await File.AppendAllLinesAsync(idsFile, [$"{kind} {id}"]);
    return id;
}

async Task<bool> WaitSucceededAsync(IReadOnlyList<Guid> ids, TimeSpan limit)
{
    var deadline = DateTime.UtcNow + limit;
    Dictionary<Guid, string> states = [];
    while (true)
    {
        foreach (var id in ids)
        {
            try
            {
                states[id] = (await session.GetJobAsync(caller, id)).Job.State;
            }
            catch (ManagementNotFoundException)
            {
                states[id] = "MISSING";
            }
        }

        if (states.Values.All(s => s == "succeeded") || DateTime.UtcNow > deadline)
        {
            break;
        }

        await Task.Delay(1000);
    }

    Console.WriteLine($"jobs: {string.Join(", ", states.Values.GroupBy(s => s).Select(g => $"{g.Count()} {g.Key}"))}");
    foreach (var (id, state) in states.Where(s => s.Value != "succeeded"))
    {
        Console.WriteLine($"NOT SUCCEEDED {id} {state}");
    }

    return states.Values.All(s => s == "succeeded");
}

#if WORKFLOWS
static async Task<bool> WaitStateAsync(IWorkflowClient client, WorkflowRunId run, string state)
{
    for (var i = 0; i < 600; i++)
    {
        if ((await client.GetAsync(run))?.State == state)
        {
            return true;
        }

        await Task.Delay(200);
    }

    Console.WriteLine($"BAD run {run.Value} did not reach {state}.");
    return false;
}
#endif

static string Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{name} is not set");

[JobName("wf21.ping")]
public sealed record Ping(int N) : IQueueJob;

[JobName("wf21.held")]
public sealed record Held(int N) : IQueueJob;

[JobName("wf21.hang")]
public sealed record Hang : IQueueJob
{
    public static bool Block;
    public static readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class Done : IJobHandler<Ping>, IJobHandler<Held>
{
    public Task HandleAsync(Ping job, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task HandleAsync(Held job, CancellationToken cancellationToken) => Task.CompletedTask;
}

// In seed mode the job holds its lease until the process is killed; afterwards it finishes at once.
public sealed class HangHandler : IJobHandler<Hang>
{
    public async Task HandleAsync(Hang job, CancellationToken cancellationToken)
    {
        if (Hang.Block)
        {
            Hang.Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}

#if WORKFLOWS
[WorkflowName("wf21.order", Version = 1)]
public sealed record Wf21Order(string Kind) : IWorkflow<string>;

[WorkflowName("wf21.order", Version = 2)]
public sealed record Wf21OrderV2(string Kind) : IWorkflow<string>;

// signal: parks on an event; timer: parks on a 40 s sleep; active: is inside a step when the first process stops.
public sealed class Wf21Handler : IWorkflowHandler<Wf21Order, string>
{
    public static bool Block;
    public static int FirstCalls, LastCalls;
    public static readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<string> RunAsync(Wf21Order input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await wf.StepAsync("first", () =>
        {
            if (input.Kind == "signal") Interlocked.Increment(ref FirstCalls);
            return Task.FromResult(input.Kind);
        });
        switch (input.Kind)
        {
            case "signal":
                await wf.WaitForEventAsync<string>("go");
                break;
            case "timer":
                await wf.SleepAsync("nap", TimeSpan.FromSeconds(40));
                break;
            default:
                await wf.StepAsync("inside", async step =>
                {
                    if (Block)
                    {
                        Entered.TrySetResult();
                        await Task.Delay(Timeout.Infinite, step.CancellationToken);
                    }

                    return 1;
                });
                break;
        }

        await wf.StepAsync("last", () =>
        {
            if (input.Kind == "signal") Interlocked.Increment(ref LastCalls);
            return Task.FromResult(1);
        });
        return $"{input.Kind} finished on v1";
    }
}

public sealed class Wf21HandlerV2 : IWorkflowHandler<Wf21OrderV2, string>
{
    public async Task<string> RunAsync(Wf21OrderV2 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await wf.StepAsync("only", () => Task.FromResult(1));
        return $"{input.Kind} finished on v2";
    }
}
#endif
