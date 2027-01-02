// Packed-consumer host for WF23 and WF43 (eng/smoke-package-install.sh wf23|wf43). Built from the local package feed only, with the
// sample's OrderFulfilment.cs next to it. Env: RW_STORE (postgres|sqlite|redis), RW_CONN, RW_PORT (default 5800),
// RW_OTLP (OTLP/HTTP base URL; unset = no OpenTelemetry at all), RW_HOOK_SECRET (default local-hook-secret), RW_PLAIN=1.
// Full mode: dashboard at /runwick (cookie sign-in at /login/{user}), management API at /api/runwick (Bearer token-for-{user}),
// an application-owned webhook POST /hooks/approval that signals a run. It starts one order (attribute tenant=acme), waits until it
// is parked for approval, runs 3 ordinary jobs, prints "RUN <id>" and "READY <url>", then serves until SIGTERM.
// RW_PLAIN=1: production defaults with no exporters and no workflow registration: 5 ordinary jobs, prints "5 handled", exits.
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Runwick;
using Runwick.Management;
using Runwick.Postgres.Migrations;
using Runwick.Samples.Workflows;

var store = Environment.GetEnvironmentVariable("RW_STORE") ?? throw new InvalidOperationException("RW_STORE is not set");
var conn = Environment.GetEnvironmentVariable("RW_CONN") ?? throw new InvalidOperationException("RW_CONN is not set");
var port = Environment.GetEnvironmentVariable("RW_PORT") ?? "5800";
var otlp = Environment.GetEnvironmentVariable("RW_OTLP");
var ledger = Environment.GetEnvironmentVariable("RW_LEDGER");
var cut = Environment.GetEnvironmentVariable("RW_CUT");
var orderId = Environment.GetEnvironmentVariable("RW_ORDER_ID") is { } id ? Guid.Parse(id) : Guid.NewGuid();
var raceTimer = Environment.GetEnvironmentVariable("RW_TIMER_RACE") == "1";
var raceArmed = 0;
using var race = new Barrier(2);
using var startsRecorded = new ManualResetEventSlim();
void KillFirstPeer()
{
    if (!startsRecorded.Wait(TimeSpan.FromSeconds(60)))
    {
        throw new TimeoutException("Both start receipts were not observed.");
    }

    Console.WriteLine($"CUT charge {cut}");
    Console.Out.Flush();
    Process.GetCurrentProcess().Kill();
}
var hookSecret = Environment.GetEnvironmentVariable("RW_HOOK_SECRET") ?? "local-hook-secret";
await (store switch
{
    "postgres" => (Task)RunwickPostgresMigrations.MigrateAsync(conn),
    "sqlite" => RunwickSqliteMigrations.MigrateAsync(conn),
    "redis" => RunwickRedisMigrations.MigrateAsync(conn),
    _ => throw new InvalidOperationException($"unknown store {store}"),
});
RunwickBuilder UseStore(RunwickBuilder r) => store switch { "postgres" => r.UsePostgres(conn), "sqlite" => r.UseSqlite(conn), _ => r.UseRedis(conn) };

if (Environment.GetEnvironmentVariable("RW_PLAIN") == "1")
{
    var plain = Host.CreateApplicationBuilder();
    plain.Logging.SetMinimumLevel(LogLevel.Warning);
    plain.Services.AddRunwick(r =>
    {
        UseStore(r.Application("consumer-plain"));
        r.AddJob<Ping>();
        r.AddHandler<Ping, PingHandler>();
        r.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(4)));
    });
    using var jobsOnly = plain.Build();
    await jobsOnly.StartAsync();
    var handled = await RunPingsAsync(jobsOnly.Services, 5);
    await jobsOnly.StopAsync();
    Console.WriteLine(handled ? "5 handled" : $"timed out: {PingHandler.Handled} handled");
    return handled ? 0 : 1;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton<IPayments>(ledger is null ? new FakePayments() : new RecordedPayments(ledger,
    Environment.GetEnvironmentVariable("RW_IGNORE_KEY") == "1", cut == "before" ? KillFirstPeer : null));
builder.Services.AddSingleton<IWarehouse>(ledger is null ? new FakeWarehouse() : new RetryingWarehouse(orderId));
builder.Services.AddScoped<CheckRelease>();
builder.Services.AddRunwick(r =>
{
    UseStore(r.Application("consumer"));
    r.AddWorkflow<FulfilOrder, FulfilOrderWorkflow>();
    r.AddWorkflow<ReleaseRequest, ReleaseHandler>();
    r.AddWorkflow<Publication, PublicationHandler>();
    r.AddWorkflow<QuoteV1, QuoteV1Handler>();
    r.AddWorkflow<QuoteV2, QuoteV2Handler>();
    r.AddJob<SendReceipt>();
    r.AddHandler<SendReceipt, SendReceiptHandler>();
    r.AddJob<Ping>();
    r.AddHandler<Ping, PingHandler>();
    r.AddWorker(w =>
    {
        w.Pool("main", p => p.Queues("default").FixedConcurrency(1));
        if (Environment.GetEnvironmentVariable("RW_USAGE") == "off")
        {
            w.Configure(o => o.RecordResourceUsage = false);
        }
    });
});
if (otlp is not null)
{
    builder.Services.AddOpenTelemetry()
        .WithTracing(t => t.AddRunwickInstrumentation()
            .AddOtlpExporter(o => (o.Endpoint, o.Protocol) = (new Uri(otlp + "/v1/traces"), OtlpExportProtocol.HttpProtobuf)))
        .WithMetrics(m => m.AddRunwickInstrumentation()
            .AddOtlpExporter((o, reader) =>
            {
                (o.Endpoint, o.Protocol) = (new Uri(otlp + "/v1/metrics"), OtlpExportProtocol.HttpProtobuf);
                reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 2000;
            }));
}

// Local sign-in only: a cookie for the dashboard, a fixed bearer token per user for the CLI. Stand-ins for the host's real schemes.
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o => o.LoginPath = "/login")
    .AddScheme<AuthenticationSchemeOptions, BearerHandler>("Bearer", null);
var queue = new HashSet<string>(StringComparer.Ordinal) { "default" };
var grants = new Dictionary<string, IReadOnlyList<ManagementGrant>>(StringComparer.Ordinal)
{
    ["admin"] = [.. ManagementRoles.Administrator, new(ManagementPermissions.JobsReadPayload), new(ManagementPermissions.JobsReadError),
        new(ManagementPermissions.AuditRead), .. ManagementPermissions.Workflows.Select(p => new ManagementGrant(p))],
    ["viewer"] = ManagementRoles.Viewer, // no workflow permission: workflow reads must be refused
    ["reader"] = [new(ManagementPermissions.WorkflowsRead, queue)],
    ["branch-source"] = [new(ManagementPermissions.WorkflowsRead, queue), new(ManagementPermissions.WorkflowsStart, queue)],
    ["branch-destination"] = [new(ManagementPermissions.WorkflowsRead, queue), new(ManagementPermissions.WorkflowsFork, queue),
        new(ManagementPermissions.WorkflowsEditAndRerun, queue), new(ManagementPermissions.WorkflowsStart, new HashSet<string> { "other" })],
    ["controller"] = [new(ManagementPermissions.WorkflowsRead, queue), new(ManagementPermissions.WorkflowsSupplyResult, queue)],
    ["support"] = [new(ManagementPermissions.WorkflowsRead, queue), new(ManagementPermissions.WorkflowsReadPayload, queue)],
    ["elsewhere"] = [new(ManagementPermissions.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { "other" })],
};
// The CLI signs in with a bearer token, so the API is a machine-client group (no antiforgery, 16 §5, 19 §3): bearer only.
// The dashboard takes the cookie scheme on its own mount; a cookie scheme on the API would make every POST need antiforgery.
builder.Services.AddRunwickManagement(m => m
    .AuthenticationSchemes("Bearer")
    .MapGrants(p => grants.GetValueOrDefault(p.FindFirstValue(ClaimTypes.NameIdentifier) ?? "", [])));
builder.Services.AddRunwickDashboard("default", d => d.AuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme));

var app = builder.Build();
app.UseAuthentication();
if (ledger is not null)
{
    // Drop only the packed drill's first successful supply response. Capture
    // the real API receipt after serialization but before any bytes go out.
    app.Use(async (context, next) =>
    {
        if (context.Request.Headers["X-Drop-Reply"] != "1"
            || !context.Request.Path.StartsWithSegments("/api/runwick/v1/workflows")
            || context.Request.Path.Value?.EndsWith("/supply-result", StringComparison.Ordinal) != true)
        {
            await next(context);
            return;
        }

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = original;
        }

        buffer.Position = 0;
        if (context.Response.StatusCode == 200 && !context.Response.HasStarted)
        {
            using var receipt = await System.Text.Json.JsonDocument.ParseAsync(buffer);
            Console.WriteLine($"Dropped supply receipt {receipt.RootElement.GetRawText()}");
            context.Abort();
            return;
        }

        await buffer.CopyToAsync(original);
    });
}
app.MapRunwickDashboard("/runwick");
app.MapRunwickManagement("/api/runwick").ForMachineClients();
app.MapGet("/login", () => "sign in at /login/admin");
app.MapGet("/login/{user}", async (HttpContext ctx, string user) =>
{
    if (!grants.ContainsKey(user))
    {
        return Results.NotFound();
    }

    await ctx.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, user), new Claim(ClaimTypes.Name, user)], CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.LocalRedirect("/runwick/workflows");
});

// The application's own webhook: it authenticates the caller its own way and turns the request into a workflow signal.
app.MapPost("/hooks/approval", async (HttpRequest request, IWorkflowClient client) =>
{
    if (request.Headers["X-Hook-Secret"] != hookSecret)
    {
        return Results.Unauthorized();
    }

    var hook = await request.ReadFromJsonAsync<ApprovalHook>();
    if (hook is null)
    {
        return Results.BadRequest();
    }

    var receipt = await client.SignalAsync(new WorkflowRunId(hook.RunId), "approval", new Approval(hook.Approved, hook.By), messageId: hook.MessageId);
    if (ledger is not null && request.Headers["X-Drop-Reply"] == "1" && receipt.Disposition == SignalDisposition.Accepted)
    {
        if (raceTimer)
        {
            Volatile.Write(ref raceArmed, 1);
        }

        Console.WriteLine($"Dropped accepted approval {hook.RunId:D}");
        request.HttpContext.Abort();
        return Results.Empty;
    }

    return Results.Ok(new { disposition = receipt.Disposition.ToString() });
});

// The first peer runs no other workflow. Hold the very first checkpoint's
// synchronous stop callback until both start receipts are available, then
// die before the handler receives the result or can publish its wait.
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == "Runwick",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
    ActivityStarted = activity =>
    {
        // After the dropped response the run is paused, the three pings
        // have settled and only the old approval timer is due. Hold its
        // wake span and the retry's signal span just before store entry.
        if (Volatile.Read(ref raceArmed) == 1 && activity.OperationName is "runwick.workflow.wake" or "runwick.workflow.signal")
        {
            var met = race.SignalAndWait(TimeSpan.FromSeconds(90));
            Volatile.Write(ref raceArmed, 0);
            activity.SetCustomProperty("approval-race", met);
        }
    },
    ActivityStopped = activity =>
    {
        if (activity.GetCustomProperty("approval-race") is bool met)
        {
            Console.WriteLine($"Approval race {activity.OperationName}: {met} {activity.GetTagItem("runwick.workflow.run_id")} {activity.GetTagItem("runwick.result")}");
        }

        if (cut == "checkpoint" && activity.OperationName == "runwick.workflow.checkpoint")
        {
            KillFirstPeer();
        }
    },
};
if (cut == "checkpoint" || raceTimer)
{
    ActivitySource.AddActivityListener(listener);
}

await app.StartAsync();
// A replacement at the partial-group cut must not seed a second order or
// dispatch fresh pings. The external caller checks the durable wait first.
if (Environment.GetEnvironmentVariable("RW_RESUME_GROUP") is { } group)
{
    Console.WriteLine($"RESUMED GROUP {Guid.Parse(group):D}");
    await app.WaitForShutdownAsync();
    return 0;
}

var workflows = app.Services.GetRequiredService<IWorkflowClient>();
var order = new FulfilOrder(orderId, 42.50m, [new("book", 1), new("pen", 3)], CoolOff: TimeSpan.FromSeconds(1));
var options = new WorkflowStartOptions
{
    BusinessId = $"order-{order.OrderId}",
    Attributes = new Dictionary<string, string> { ["tenant"] = "acme" },
};
var start = await workflows.StartAsync(order, options);
if (ledger is not null)
{
    var duplicate = await workflows.StartAsync(order, options);
    if (start.Created != (cut is not null) || duplicate.Created || duplicate.RunId != start.RunId)
    {
        throw new InvalidOperationException("The business binding did not survive a repeated start.");
    }

    Console.WriteLine($"BOUND {start.RunId.Value}");
    startsRecorded.Set();
}

for (var i = 0; i < (ledger is null ? 600 : 1800) && (await workflows.GetAsync(start.RunId))?.State != "waiting"; i++)
{
    await Task.Delay(100);
}

if ((await workflows.GetAsync(start.RunId))?.State != "waiting")
{
    Console.WriteLine("order did not park for approval");
    return 1;
}

if (!await RunPingsAsync(app.Services, 3))
{
    Console.WriteLine($"ordinary jobs timed out: {PingHandler.Handled} handled");
    return 1;
}

Console.WriteLine($"3 ordinary jobs handled beside the workflow");
Console.WriteLine($"RUN {start.RunId.Value}");
Console.WriteLine($"READY http://127.0.0.1:{port}");
await app.WaitForShutdownAsync();
return 0;

static async Task<bool> RunPingsAsync(IServiceProvider services, int count)
{
    PingHandler.Expected = PingHandler.Handled + count;
    var dispatcher = services.GetRequiredService<IJobDispatcher>();
    for (var i = 0; i < count; i++)
    {
        await dispatcher.DispatchAsync(new Ping(i));
    }

    for (var i = 0; i < 600 && Volatile.Read(ref PingHandler.Handled) < PingHandler.Expected; i++)
    {
        await Task.Delay(100);
    }

    return Volatile.Read(ref PingHandler.Handled) >= PingHandler.Expected;
}

[JobName("consumer.ping")]
public sealed record Ping(int N) : IQueueJob;

public sealed class PingHandler : IJobHandler<Ping>
{
    public static int Handled;
    public static int Expected;

    public Task HandleAsync(Ping job, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Handled);
        return Task.CompletedTask;
    }
}

public sealed record ApprovalHook(Guid RunId, bool Approved, string By, string MessageId);

// On the original order, keep the book call in flight through the pen retry.
// The independent single-line branch and edit orders have no such rendezvous.
public sealed class RetryingWarehouse(Guid original) : IWarehouse
{
    readonly FakeWarehouse _warehouse = new();
    readonly TaskCompletionSource _book = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
    string? _penKey;

    public async Task<string> ShipAsync(Guid orderId, OrderLine line, string idempotencyKey, CancellationToken ct)
    {
        if (orderId == original && line.Sku == "book")
        {
            _book.TrySetResult();
            await _retried.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        else if (orderId == original && line.Sku == "pen")
        {
            await _book.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            if (_penKey is null)
            {
                _penKey = idempotencyKey;
                throw new InvalidOperationException("Temporary warehouse failure.");
            }

            if (_penKey != idempotencyKey)
            {
                throw new InvalidOperationException("Shipment key changed during retry.");
            }

            _retried.TrySetResult();
        }

        return await _warehouse.ShipAsync(orderId, line, idempotencyKey, ct);
    }
}

// Two sequential processes share the fake provider. A call is always logged;
// the non-idempotent control deliberately creates an effect for every call.
public sealed class RecordedPayments(string directory, bool ignoreKey, Action? afterEffect) : IPayments
{
    public Task<string> ChargeAsync(Guid orderId, decimal amount, string idempotencyKey, CancellationToken ct)
    {
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(idempotencyKey)));
        File.AppendAllText(Path.Combine(directory, "calls"), $"{orderId:D} {digest}\n");
        var effect = Path.Combine(directory, ignoreKey ? Guid.NewGuid().ToString("N") : digest);
        if (!File.Exists(effect))
        {
            File.WriteAllText(effect, orderId.ToString("D"));
        }

        afterEffect?.Invoke();
        return Task.FromResult("ch_" + Path.GetFileName(effect));
    }

    public Task RefundAsync(string chargeId, string idempotencyKey, CancellationToken ct) => Task.CompletedTask;
}

[WorkflowName("consumer.publication")]
public sealed record Publication : IWorkflow<string>;

// One publication per fresh WF43 fixture. Hold the repeated effect until the
// operator's cancellation is durable, even if its token is already cancelled.
public sealed class PublicationHandler : IWorkflowHandler<Publication, string>, IWorkflowCleanup<Publication>
{
    public async Task<string> RunAsync(Publication input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await wf.StepAsync("prepare", () =>
        {
            Console.WriteLine("Publication prepared");
            return Task.CompletedTask;
        });
        await wf.StepAsync("publish", async step =>
        {
            var file = Environment.GetEnvironmentVariable("RW_PUBLICATION") ?? throw new InvalidOperationException("No publication ledger.");
            var repeat = File.Exists(file);
            var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(step.IdempotencyKey));
            File.AppendAllText(file, Convert.ToHexStringLower(digest) + "\n");
            if (repeat)
            {
                Console.WriteLine("Publication held");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                while (!File.Exists(file + ".release"))
                {
                    await Task.Delay(100, timeout.Token);
                }

                Console.WriteLine("Publication drained");
            }
        });
        return await wf.StepAsync("notify", () =>
        {
            Console.WriteLine("Publication notification");
            return Task.FromResult("sent");
        });
    }

    public Task OnAbandonedAsync(Publication input, IWorkflowContext wf, AbandonReason reason, CancellationToken cancellationToken) =>
        wf.StepAsync("withdraw", () =>
        {
            Console.WriteLine($"Publication cleanup {reason}");
            return Task.CompletedTask;
        });
}

[WorkflowName("consumer.quote", Version = 1)]
public sealed record QuoteV1(int Units) : IWorkflow<int>;

[WorkflowName("consumer.quote", Version = 2)]
public sealed record QuoteV2(int Units) : IWorkflow<int>;

public sealed class QuoteV1Handler : IWorkflowHandler<QuoteV1, int>
{
    public async Task<int> RunAsync(QuoteV1 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var units = await wf.StepAsync("legacy", () => Task.FromResult(input.Units));
        return await wf.StepAsync("quote", () => Task.FromResult(units * 10));
    }
}

public sealed class QuoteV2Handler : IWorkflowHandler<QuoteV2, int>
{
    public async Task<int> RunAsync(QuoteV2 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var price = await wf.TryStepAsync("rate", async attempt =>
        {
            // Give the local service a measurable interval even at millisecond resolution.
            await Task.Delay(TimeSpan.FromMilliseconds(50), attempt.CancellationToken);
            return attempt.Attempt == 1 ? StepResult<int>.Retry("busy", TimeSpan.Zero) : StepResult<int>.Succeeded(10);
        });
        var quote = await wf.StepAsync("quote", () => Task.FromResult((long)input.Units * price.Value));
        return checked((int)quote);
    }
}

// WF43 exercises the public reusable-step and group APIs from packages only.
[WorkflowName("consumer.release")]
public sealed record ReleaseRequest(DateTimeOffset Until, string? PrivateNote = null) : IWorkflow<string>;

public sealed class CheckRelease : IWorkflowStep<int, int>
{
    public Task<StepResult<int>> RunAsync(int input, IStepContext context)
    {
        // An invocation is observable even if the worker dies before saving its result.
        Console.WriteLine("Ticket started");
        return Task.FromResult(input < 0
            ? StepResult<int>.Failed("ticket_missing", "Manual reconciliation required.")
            : StepResult<int>.Succeeded(input));
    }
}

public sealed class ReleaseHandler(CheckRelease check) : IWorkflowHandler<ReleaseRequest, string>
{
    public async Task<string> RunAsync(ReleaseRequest input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await wf.SleepUntilAsync("past", DateTimeOffset.UnixEpoch);
        var route = await wf.WaitForAnyAsync("route", [EventSpec.For<int>("manual"), EventSpec.For<int>("automatic")]);
        var ticket = await wf.StepAsync("ticket", check, route.Value!.Get<int>());
        var conditions = await wf.WaitForAllAsync("release", [EventSpec.For<Approval>("approval"), EventSpec.For<int>("stock")]);
        if (route.Value.Member.EventName != "manual" || ticket != 7 || conditions.Value!.Get<Approval>("approval")?.Approved != true
            || conditions.Value.Get<int>("stock") != ticket)
        {
            throw new InvalidOperationException("Unexpected release conditions.");
        }

        await wf.SleepUntilAsync("hold", input.Until);
        return "released";
    }
}

/// <summary>Accepts "Authorization: Bearer token-for-NAME" (as samples/Runwick.Scenarios/Auth.cs). Names without grants get none.</summary>
sealed class BearerHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var h = Request.Headers.Authorization.ToString();
        if (!h.StartsWith("Bearer token-for-", StringComparison.Ordinal))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var user = h["Bearer token-for-".Length..];
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user), new Claim(ClaimTypes.Name, user)], Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}
