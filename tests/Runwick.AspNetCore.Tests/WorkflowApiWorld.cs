using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Workflows;
using static Runwick.AspNetCore.Tests.StandaloneHostTests;

namespace Runwick.AspNetCore.Tests;

[WorkflowName("test.api")]
public sealed record ApiWorkflow(string Order) : IWorkflow<string>;

internal sealed class ApiWorkflowHandler : IWorkflowHandler<ApiWorkflow, string>
{
    public async Task<string> RunAsync(ApiWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var charge = await wf.StepAsync("charge", () => Task.FromResult("ch-" + input.Order));
        return charge + ":" + (await wf.WaitForEventAsync<string>("approval")).Value;
    }
}

/// <summary>One run the sweeps drive: its queue, its one step and its open wait.</summary>
internal sealed record ApiRun(Guid Id, string Queue, string BusinessId, string StepId, string WaitId, long Revision, int Generation);

/// <summary>
/// A store of the given kind with two management hosts that run workflows on different activation queues (<c>default</c> and
/// <see cref="BQueue"/>), one run waiting on each, and optionally a standalone host that runs none. Everything the access, command-safety
/// and surface tests of the workflow routes share.
/// </summary>
internal sealed class ApiWorld : IAsyncDisposable
{
    public const string BQueue = "wf-b", ACommandQueue = "default";
    public static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    ApiWorld(DriverFixture f, MgmtHost a) => (F, A) = (f, a);

    public DriverFixture F { get; }

    /// <summary>Runs workflows on <c>default</c>.</summary>
    public MgmtHost A { get; }

    /// <summary>Runs workflows on <see cref="BQueue"/> (null unless asked for).</summary>
    public MgmtHost? B { get; private set; }

    /// <summary>Runs no workflow and no worker (null unless asked for).</summary>
    public MgmtHost? C { get; private set; }

    public ApiRun RunA { get; private set; } = null!;

    public ApiRun? RunB { get; private set; }

    public IEnumerable<ApiRun> Runs => RunB is null ? [RunA] : [RunA, RunB];

    public IEnumerable<MgmtHost> Hosts => new[] { A, B, C }.OfType<MgmtHost>();

    static void RegisterA(RunwickBuilder r) =>
        r.AddWorkflow<ApiWorkflow, ApiWorkflowHandler>().AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1)));

    static void RegisterB(RunwickBuilder r)
    {
        r.AddWorkflow<ApiWorkflow, ApiWorkflowHandler>();
        r.ConfigureJob<WorkflowActivation>().ToQueue(BQueue);
        r.AddWorker(w => w.Pool("main", p => p.Queues(BQueue).FixedConcurrency(1)));
    }

    public static async Task<ApiWorld> StartAsync(StoreKind kind, string name, bool both = true, bool standalone = false, bool browser = false,
        Action<ManagementOptions>? options = null)
    {
        var f = await DriverFixture.StartAsync(Ns(name), kind);
        MgmtHost? a = null, b = null, c = null;
        try
        {
            a = await MgmtHost.StartAsync(f, browser: browser, options: options, register: RegisterA);
            Users.Seed(a);
            var world = new ApiWorld(f, a);
            if (both)
            {
                b = await MgmtHost.StartAsync(f, identity: "mgmt-b", register: RegisterB);
                Users.Seed(b);
                world.B = b;
            }

            if (standalone)
            {
                c = await MgmtHost.StartAsync(f, identity: "mgmt-c");
                Users.Seed(c);
                world.C = c;
            }

            world.RunA = await world.StartRunAsync(a, "order-A");
            if (b is not null)
            {
                world.RunB = await world.StartRunAsync(b, "order-B");
            }

            return world;
        }
        catch
        {
            foreach (var h in new[] { c, b, a }.OfType<MgmtHost>())
            {
                await h.DisposeAsync();
            }

            await f.DisposeAsync();
            throw;
        }
    }

    static readonly ManagementCaller Admin = new(new ManagementActor("seed", null, "test"), Users.All);

    static IManagementSession Session(MgmtHost h) => (IManagementSession)h.App.Services.GetService(typeof(IManagementSession))!;

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task WaitState(MgmtHost h, Guid id, string state) => await Runwick.Harness.Engine.WorkerHost.WaitUntil(() =>
        Session(h).GetWorkflowAsync(Admin, id, Ct).GetAwaiter().GetResult().Run.State == state, Long, $"run {id} {state}");

    /// <summary>Starts a run through <paramref name="h"/>'s session and waits until it waits for its approval (a browser host has no machine scheme, so seeding does not use HTTP).</summary>
    async Task<ApiRun> StartRunAsync(MgmtHost h, string business, string order = "7", bool wait = true)
    {
        var id = (await Session(h).StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.api", JsonNode.Parse($$"""{"order":"{{order}}"}"""),
            BusinessId: business), Ct)).RunId;
        if (!wait)
        {
            return new ApiRun(id, "", business, "", "", 0, 0);
        }

        await WaitState(h, id, "waiting");
        var d = await Session(h).GetWorkflowAsync(Admin, id, Ct);
        var step = (await Session(h).ListWorkflowStepsAsync(Admin, id, cancellationToken: Ct)).Items[0].StepId;
        return new ApiRun(id, d.Run.Queue, business, step, d.OpenWaits[0].WaitId, d.Run.Revision, d.Run.Generation);
    }

    /// <summary>The run's position as the admin reads it now.</summary>
    public async Task<(string State, long Revision, int Generation, bool Paused)> PositionAsync(ApiRun run)
    {
        var r = (await Session(A).GetWorkflowAsync(Admin, run.Id, Ct)).Run;
        return (r.State, r.Revision, r.Generation, r.Paused);
    }

    /// <summary>Starts a run on host A, signals its approval and waits until it completed (so it can be edited and rerun).</summary>
    public async Task<ApiRun> CompleteAsync(string business, string order = "7")
    {
        var run = await StartRunAsync(A, business, order);
        await Session(A).SignalWorkflowAsync(Admin, run.Id, new WorkflowSignalRequest("approval", "m-" + business, JsonValue.Create("yes"), null, null, null, null, null), Ct);
        await WaitState(A, run.Id, "completed");
        return run;
    }

    /// <summary>Every workflow route the host really mapped, as <c>METHOD pattern</c> relative to the API's <c>/v1/</c>.</summary>
    public static IReadOnlyList<string> WorkflowRoutes(MgmtHost h) =>
    [
        .. ((IEndpointRouteBuilder)h.App).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => (Method: m, Pattern: e.RoutePattern.RawText!)))
            .Select(x => (x.Method, Path: x.Pattern[(x.Pattern.IndexOf("/v1/", StringComparison.Ordinal) + 4)..]))
            .Where(x => x.Path.StartsWith("workflow", StringComparison.Ordinal))
            .Select(x => x.Method + " " + x.Path).Order(StringComparer.Ordinal),
    ];

    public async ValueTask DisposeAsync()
    {
        foreach (var h in new[] { C, B, A }.OfType<MgmtHost>())
        {
            await h.DisposeAsync();
        }

        await F.DisposeAsync();
    }
}
