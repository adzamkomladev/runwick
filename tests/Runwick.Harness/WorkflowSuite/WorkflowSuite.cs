using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Redis.Store;
using Runwick.Registration;
using Runwick.Workflows;
using StackExchange.Redis;

namespace Runwick.Harness.Workflows;

/// <summary>A workflow whose body each test supplies by name (the store-neutral workflow suites, 24 §6).</summary>
[WorkflowName("test.suite")]
public sealed record SuiteWorkflow(string Script, int N = 0, string Note = "") : IWorkflow<string>;

/// <summary>Per-test workflow bodies and counters, shared by every host of one test (the "same code" after a crash).</summary>
public sealed class SuiteScripts
{
    public ConcurrentDictionary<string, Func<SuiteWorkflow, IWorkflowContext, CancellationToken, Task<string>>> Scripts { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, Func<IWorkflowContext, AbandonReason, Task>> Cleanups { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, int> Counters { get; } = new(StringComparer.Ordinal);

    public int Hit(string name) => Counters.AddOrUpdate(name, 1, (_, n) => n + 1);

    public int Count(string name) => Counters.GetValueOrDefault(name);
}

internal sealed class SuiteHandler(SuiteScripts scripts) : IWorkflowHandler<SuiteWorkflow, string>, IWorkflowCleanup<SuiteWorkflow>
{
    public Task<string> RunAsync(SuiteWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("invoke:" + input.Script);
        return scripts.Scripts[input.Script](input, wf, cancellationToken);
    }

    public Task OnAbandonedAsync(SuiteWorkflow input, IWorkflowContext wf, AbandonReason reason, CancellationToken cancellationToken)
    {
        scripts.Hit("cleanup:" + input.Script);
        return scripts.Cleanups.TryGetValue(input.Script, out var cleanup) ? cleanup(wf, reason) : Task.CompletedTask;
    }
}

/// <summary>Hosts and the stored-state probe of the store-neutral workflow suites.</summary>
internal static class WorkflowSuite
{
    public static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    public static WorkerHost Host(DriverFixture f, SuiteScripts scripts, string identity = "worker", int concurrency = 1, int maxExecutions = 3,
        Action<RunwickBuilder>? more = null, Action<IServiceCollection>? services = null, Action<WorkerOptions>? options = null) =>
        WorkerHost.Create(f.ClientConnectionString(identity), f.Application, f.Faults, concurrency, options: options,
            services: s =>
            {
                s.AddSingleton(scripts);
                services?.Invoke(s);
            },
            configure: r =>
            {
                r.AddWorkflow<SuiteWorkflow, SuiteHandler>().ConfigureJob<WorkflowActivation>()
                    .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(maxExecutions);
                more?.Invoke(r);
            });

    public static IWorkflowClient Client(WorkerHost w) => w.Services.GetRequiredService<IWorkflowClient>();

    /// <summary>Moves runs' creation and finish times into the past, as a store would see them after that long.</summary>
    internal static async Task AgeRunsAsync(DriverFixture f, IReadOnlyList<Guid> runs, TimeSpan by)
    {
        switch (f.Kind)
        {
            case StoreKind.Redis:
                var db = (await RedisServer.AdminAsync().ConfigureAwait(false)).GetDatabase();
                foreach (var run in runs)
                {
                    var key = RedisServer.Key(f.Application, "wf:" + run.ToString("N"));
                    var doc = JsonNode.Parse((string)(await db.HashGetAsync(key, "doc").ConfigureAwait(false))!)!.AsObject();
                    foreach (var field in new[] { "CreatedAt", "CompletedAt" })
                    {
                        if (doc[field] is { } v && v.GetValueKind() == System.Text.Json.JsonValueKind.String)
                        {
                            doc[field] = DateTimeOffset.Parse(v.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).Subtract(by);
                        }
                    }

                    await db.HashSetAsync(key, "doc", doc.ToJsonString()).ConfigureAwait(false);

                    // The retention index (24 §19.7) holds the completion time too: move the run's member with it.
                    var done = RedisServer.Key(f.Application, "wf:ix:done");
                    foreach (var member in (await db.SortedSetRangeByValueAsync(done).ConfigureAwait(false)).Where(m => ((string)m!).EndsWith("|" + run.ToString("N"), StringComparison.Ordinal)))
                    {
                        var ticks = long.Parse(((string)member!)[..19], System.Globalization.CultureInfo.InvariantCulture) - by.Ticks;
                        await db.SortedSetRemoveAsync(done, member).ConfigureAwait(false);
                        await db.SortedSetAddAsync(done, ticks.ToString("D19", System.Globalization.CultureInfo.InvariantCulture) + "|" + run.ToString("N"), 0).ConfigureAwait(false);
                    }
                }

                break;
            case StoreKind.Sqlite:
                using (var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "UPDATE runwick_wf_runs SET created_at = created_at - @by, completed_at = completed_at - @by";
                    cmd.Parameters.AddWithValue("@by", (long)by.TotalMilliseconds);
                    cmd.ExecuteNonQuery();
                }

                break;
            default:
                await f.ExecAsync("UPDATE runwick.wf_runs SET created_at = created_at - @by, completed_at = completed_at - @by", ("by", by)).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>The stored-state reader for this fixture's store.</summary>
    public static IWorkflowProbe Probe(DriverFixture f) => f.Kind switch
    {
        StoreKind.Redis => new RedisWorkflowProbe(f.Application),
        _ => throw new NotSupportedException($"No workflow probe for {f.Kind} yet."),
    };

    public static Task WaitRunState(IWorkflowProbe p, WorkflowRunId run, string state) =>
        WorkerHost.WaitUntil(() => p.RunStateAsync(run).GetAwaiter().GetResult() == state, Long, $"run {run} {state}");
}

/// <summary>What the workflow suites read from a store's stored state, in the same text shapes on every store.</summary>
public interface IWorkflowProbe
{
    /// <summary>The run's stored state (not the reported one: a compensating run reads <c>compensating</c> where the store keeps it).</summary>
    Task<string?> RunStateAsync(WorkflowRunId run);

    /// <summary>A stored run field by its PostgreSQL column name (error_code, activation_job, abandon_reason, ...), as text.</summary>
    Task<string?> RunFieldAsync(WorkflowRunId run, string column);

    /// <summary>One <c>name|state|attempts</c> line per step, in step order.</summary>
    Task<List<string>> StepsAsync(WorkflowRunId run);

    /// <summary>The ID of the step with this name.</summary>
    Task<string> StepIdAsync(WorkflowRunId run, string name);

    /// <summary>One <c>name|attempt|outcome</c> line per step attempt, ordered by name then attempt.</summary>
    Task<List<string>> AttemptsAsync(WorkflowRunId run);

    /// <summary>One <c>kind|state</c> line per wait, ordered.</summary>
    Task<List<string>> WaitsAsync(WorkflowRunId run);

    /// <summary>Inbox messages of the run and how many are consumed.</summary>
    Task<(int Total, int Consumed)> InboxAsync(WorkflowRunId run);

    /// <summary>Activation jobs of the application (all, or those not succeeded).</summary>
    Task<int> ActivationsAsync(bool unfinishedOnly = false);

    /// <summary>Stored runs and business bindings of the application.</summary>
    Task<(int Runs, int Bindings)> CountsAsync();

    /// <summary>History entries (operations, in revision order).</summary>
    Task<List<string>> HistoryAsync(WorkflowRunId run);
}

/// <summary>Reads layout 4 workflow keys (22 §3.1) directly.</summary>
internal sealed class RedisWorkflowProbe(string application) : IWorkflowProbe
{
    static readonly Dictionary<string, string> Columns = new(StringComparer.Ordinal)
    {
        ["state"] = "State", ["error_code"] = "ErrorCode", ["error_message"] = "ErrorMessage", ["activation_job"] = "ActivationJob",
        ["abandon_reason"] = "AbandonReason", ["cleanup_state"] = "CleanupState", ["successor_run_id"] = "SuccessorRun", ["revision"] = "Revision",
        ["generation"] = "Generation", ["paused_at"] = "PausedAt", ["compensation_state"] = "CompensationState", ["business_id"] = "BusinessId",
        ["parent_run_id"] = "ParentRun", ["predecessor_run_id"] = "PredecessorRun", ["chain_depth"] = "ChainDepth", ["activation_seq"] = "Seq",
    };

    static async Task<IDatabase> Db() => (await RedisServer.AdminAsync().ConfigureAwait(false)).GetDatabase();

    string Key(WorkflowRunId run, string suffix = "") => RedisServer.Key(application, "wf:" + run.Value.ToString("N") + suffix);

    async Task<JsonObject?> Doc(WorkflowRunId run) =>
        await (await Db().ConfigureAwait(false)).HashGetAsync(Key(run), "doc").ConfigureAwait(false) is { IsNull: false } v ? JsonNode.Parse((string)v!)!.AsObject() : null;

    async Task<List<JsonObject>> Values(WorkflowRunId run, string part) =>
        [.. (await (await Db().ConfigureAwait(false)).HashGetAllAsync(Key(run, ":" + part)).ConfigureAwait(false))
            .Where(e => !((string)e.Name!).StartsWith("m:", StringComparison.Ordinal)).Select(e => JsonNode.Parse((string)e.Value!)!.AsObject())];

    public async Task<string?> RunStateAsync(WorkflowRunId run) => (string?)(await Doc(run).ConfigureAwait(false))?["State"];

    public async Task<string?> RunFieldAsync(WorkflowRunId run, string column) =>
        (await Doc(run).ConfigureAwait(false))?[Columns[column]] is { } n ? (n.GetValueKind() == System.Text.Json.JsonValueKind.String ? (string)n! : n.ToJsonString()) : null;

    public async Task<List<string>> StepsAsync(WorkflowRunId run) =>
        [.. (await Values(run, "s").ConfigureAwait(false)).OrderBy(s => (int)s["Ordinal"]!).Select(s => $"{s["Name"]}|{s["State"]}|{s["Attempts"]}")];

    public async Task<string> StepIdAsync(WorkflowRunId run, string name) =>
        (string)(await Values(run, "s").ConfigureAwait(false)).Single(s => (string?)s["Name"] == name)["StepId"]!;

    public async Task<List<string>> AttemptsAsync(WorkflowRunId run)
    {
        var db = await Db().ConfigureAwait(false);
        var names = (await Values(run, "s").ConfigureAwait(false)).ToDictionary(s => (string)s["StepId"]!, s => (string)s["Name"]!, StringComparer.Ordinal);
        return [.. (await db.HashGetAllAsync(Key(run, ":t")).ConfigureAwait(false))
            .Select(e => (Step: ((string)e.Name!)[..((string)e.Name!).LastIndexOf('|')], A: JsonNode.Parse((string)e.Value!)!))
            .Select(x => (Name: names.GetValueOrDefault(x.Step, x.Step), N: (int)x.A["Attempt"]!, Outcome: (string)x.A["Outcome"]!))
            .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.N).Select(x => $"{x.Name}|{x.N}|{x.Outcome}")];
    }

    public async Task<List<string>> WaitsAsync(WorkflowRunId run) =>
        [.. (await Values(run, "w").ConfigureAwait(false)).Select(w => $"{w["Kind"]}|{w["State"]}").Order(StringComparer.Ordinal)];

    public async Task<(int Total, int Consumed)> InboxAsync(WorkflowRunId run)
    {
        var m = (await Values(run, "i").ConfigureAwait(false)).Concat(await Values(run, "c").ConfigureAwait(false)).ToList(); // pending, consumed
        return (m.Count, m.Count(x => x["ConsumedBy"] is not null));
    }

    public async Task<int> ActivationsAsync(bool unfinishedOnly = false)
    {
        var mux = await RedisServer.AdminAsync().ConfigureAwait(false);
        var db = mux.GetDatabase();
        var prefix = RedisServer.Key(application, "job:");
        var n = 0;
        await foreach (var k in mux.GetServer(mux.GetEndPoints()[0]).KeysAsync(db.Database, prefix + "*", 1000).ConfigureAwait(false))
        {
            if (((string)k!).Length != prefix.Length + 32)
            {
                continue;
            }

            var v = await db.HashGetAsync(k, ["name", "state"]).ConfigureAwait(false);
            if ((string?)v[0] == "runwick.workflow.activation" && (!unfinishedOnly || (string?)v[1] != "succeeded"))
            {
                n++;
            }
        }

        return n;
    }

    public async Task<(int Runs, int Bindings)> CountsAsync()
    {
        var db = await Db().ConfigureAwait(false);
        return ((int)await db.SortedSetLengthAsync(RedisServer.Key(application, "wf:ix:c")).ConfigureAwait(false),
            (int)await db.HashLengthAsync(RedisServer.Key(application, "wf:bind")).ConfigureAwait(false));
    }

    public async Task<List<string>> HistoryAsync(WorkflowRunId run) =>
        [.. (await (await Db().ConfigureAwait(false)).HashGetAllAsync(Key(run, ":h")).ConfigureAwait(false))
            .Select(e => JsonNode.Parse((string)e.Value!)!).OrderBy(h => (long)h["resultingRevision"]!).Select(h => (string)h["operation"]!)];
}
