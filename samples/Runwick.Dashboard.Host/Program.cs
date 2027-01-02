// Usage: Runwick.Dashboard.Host [--build v2]
//   RUNWICK_DASH_PG | RUNWICK_DASH_SQLITE | RUNWICK_DASH_REDIS  the store's connection string (exactly one); the schema is migrated at start
//   RUNWICK_DASH_PORT  port on 127.0.0.1 (default 5791)
//   RUNWICK_DASH_USAGE  "0" disables worker resource measurements for the operator drill
//   RUNWICK_DASH_SCALE  "1" adds the 1,000-step rendering fixture to the workflow browser drill
//   RUNWICK_DASH_WORKFLOWS  "1" registers the demo.order workflow (charge, approval wait, parallel ship, sleep) and demo.refund (a quote that
//                      always fails, a confirmation wait and a long cool-off), plus demo.receipt (manual void-step recovery).
//                      RUNWICK_DASH_DEMO also starts orders.
//   RUNWICK_DASH_DEMO  "1" adds a steady stream of mixed jobs (imports, emails, thumbnails; some slow, some failing) so the
//                      Overview charts have data to show. Off by default: the browser flows never set it.
// A host with its own Inertia.Net page at /ops/ and the Runwick dashboard at /ops/runwick, mounted before the host's UseInertia().
// Users sign in with a cookie at /ops/login (admin, operator, viewer). "--build v2" serves a rebuilt client, standing in for a deploy.
// The data is seeded on every start into a fresh application name, including a job whose payload and error code are hostile text.
using System.Security.Claims;
using Inertia.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Runwick;
using Runwick.Dashboard;
using Runwick.Management;
using Runwick.Postgres.Migrations;

const string Hostile = "</script><script>alert(1)</script>\"'&<img src=x onerror=alert(2)>\u2028end";
var pg = Environment.GetEnvironmentVariable("RUNWICK_DASH_PG") is { Length: > 0 } p ? p : null;
var sqlite = Environment.GetEnvironmentVariable("RUNWICK_DASH_SQLITE") is { Length: > 0 } q ? q : null;
var redis = Environment.GetEnvironmentVariable("RUNWICK_DASH_REDIS") is { Length: > 0 } d ? d : null;
if (new[] { pg, sqlite, redis }.Count(c => c is not null) != 1)
{
    throw new InvalidOperationException("Set exactly one of RUNWICK_DASH_PG, RUNWICK_DASH_SQLITE and RUNWICK_DASH_REDIS.");
}

RunwickBuilder UseStore(RunwickBuilder r) => pg is not null ? r.UsePostgres(pg) : sqlite is not null ? r.UseSqlite(sqlite) : r.UseRedis(redis!);
var port = Environment.GetEnvironmentVariable("RUNWICK_DASH_PORT") ?? "5791";
var demo = Environment.GetEnvironmentVariable("RUNWICK_DASH_DEMO") == "1";
// "1" registers the demo.order workflow (the browser flows set it; RUNWICK_DASH_DEMO implies it and also starts orders).
var workflows = demo || Environment.GetEnvironmentVariable("RUNWICK_DASH_WORKFLOWS") == "1";
if (pg is not null)
{
    await RunwickPostgresMigrations.MigrateAsync(pg);
}
else if (sqlite is not null)
{
    await RunwickSqliteMigrations.MigrateAsync(sqlite);
}
else
{
    await RunwickRedisMigrations.MigrateAsync(redis!);
}

var application = "dashhost_" + Guid.NewGuid().ToString("N")[..8];

// A schedule needs capability "scheduler", which an operator raises once per application after its first start registers it
// (13 §6.1; CLI: store activate-capability). This sample does both here, with a short start of a host that runs nothing.
var first = Host.CreateApplicationBuilder();
first.Services.AddRunwick(r => UseStore(r.Application(application)));
using (var registrar = first.Build())
{
    await registrar.StartAsync();
    await registrar.StopAsync();
}

await (pg is not null ? RunwickPostgresMigrations.ActivateCapabilityAsync(pg, application, "scheduler", "dashboard-sample")
    : sqlite is not null ? RunwickSqliteMigrations.ActivateCapabilityAsync(sqlite, application, "scheduler", "dashboard-sample")
    : RunwickRedisMigrations.ActivateCapabilityAsync(redis!, application, "scheduler", "dashboard-sample"));

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddInertia(o =>
{
    o.Version = "host-1";
    o.TypeScript.OutputPath = "inertia-host.d.ts"; // the host writes types; the Runwick dashboard mount must not make --inertia-types fail
    o.Share("hostUser", _ => "host-secret-user");
});
builder.Services.AddRunwick(r =>
{
    UseStore(r.Application(application));
    r.AddJob<Report>().Named("sample.report").ToQueue("reports");
    r.AddJob<Flaky>().Named("sample.flaky").ToQueue("default");
    r.AddHandler<Report, ReportHandler>();
    r.AddHandler<Flaky, FlakyHandler>();
    if (workflows)
    {
        r.AddWorkflow<DemoOrder, DemoOrderHandler>();
        r.AddWorkflow<DemoRefund, DemoRefundHandler>();
        r.AddWorkflow<DemoReceipt, DemoReceiptHandler>();
        if (Environment.GetEnvironmentVariable("RUNWICK_DASH_SCALE") == "1")
        {
            r.AddWorkflow<DemoBatch, DemoBatchHandler>();
        }
    }

    r.AddScheduler();
    r.AddSchedule("sample.yearly-report", new Report("finance@example.com")).Cron("0 6 1 1 *"); // never due during a run: the counts the flows check stay put
    r.AddWorker(w =>
    {
        w.Pool("main", p => p.Queue("default", 1).FixedConcurrency(2)); // "reports" has no worker: its jobs stay pending
        if (Environment.GetEnvironmentVariable("RUNWICK_DASH_USAGE") == "0")
        {
            w.Configure(o => o.RecordResourceUsage = false);
        }

        if (demo)
        {
            w.Pool("demo", p => p.Queue("imports", 1).Queue("emails", 1).Queue("media", 1).FixedConcurrency(3));
        }
    });
    if (demo)
    {
        r.AddJob<Import>().Named("demo.import").ToQueue("imports");
        r.AddJob<Email>().Named("demo.email").ToQueue("emails");
        r.AddJob<Thumbnail>().Named("demo.thumbnail").ToQueue("media");
        r.AddHandler<Import, DemoHandler>();
        r.AddHandler<Email, DemoHandler>();
        r.AddHandler<Thumbnail, DemoHandler>();
    }
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o => o.LoginPath = "/login");
// The presets leave out payload, error and audit reads (16 §1); the sample's staff get them explicitly.
IReadOnlyList<ManagementGrant> WithDisclosure(IReadOnlyList<ManagementGrant> preset) => [.. preset,
    new(ManagementPermissions.JobsReadPayload), new(ManagementPermissions.JobsReadError), new(ManagementPermissions.AuditRead)];
// Workflow permissions are explicit: no job role implies them (24 §17.1). The sample gives admin and operator all of them, and wfviewer read only.
IReadOnlyList<ManagementGrant> WorkflowGrants = [.. ManagementPermissions.Workflows.Select(p => new ManagementGrant(p))];
var grants = new Dictionary<string, IReadOnlyList<ManagementGrant>>(StringComparer.Ordinal)
{
    ["admin"] = [.. WithDisclosure(ManagementRoles.Administrator), new(ManagementPermissions.JobsDispatch), .. WorkflowGrants], ["operator"] = [.. WithDisclosure(ManagementRoles.Operator), .. WorkflowGrants],
    ["viewer"] = ManagementRoles.Viewer, ["wfviewer"] = [.. ManagementRoles.Viewer, new(ManagementPermissions.WorkflowsRead)],
};
builder.Services.AddRunwickManagement(m => m
    .AuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
    .MapGrants(p => grants.GetValueOrDefault(p.FindFirstValue(ClaimTypes.NameIdentifier) ?? "", []))
    // A page load is the HTML plus its deferred props; the browser flows load every page at both widths within a minute.
    .Configure(o => o.ReadsPerMinute = 1_000));
builder.Services.AddRunwickDashboard("default", d =>
{
    d.SignOutPath = "/ops/logout"; // the sidebar's Sign out posts here (21 §2)
    if (args.Contains("v2"))
    {
        d.Assets = SampleBuild.Rebuilt(DashboardAssets.Embedded); // internal hook, visible to this sample only
    }
});

var app = builder.Build();
app.UsePathBase("/ops");
app.UseAuthentication(); // after UsePathBase, so login redirects carry /ops
app.MapRunwickDashboard("/runwick"); // before UseInertia(): the host's version check never sees dashboard requests
app.UseInertia();
app.MapGet("/", () => Inertia.Net.Inertia.Render("Home", new InertiaProps { ["greeting"] = "host page" }));
app.MapGet("/healthz", () => "ok");
app.MapGet("/login", (string? ReturnUrl, string? signedOut) =>
    Results.Content(SignInPage.Html(ReturnUrl, signedOut == "1", "/ops/runwick"), "text/html"));
app.MapGet("/login/{user}", async (HttpContext ctx, string user, string? returnUrl) =>
{
    var display = user == "operator" ? Hostile : user; // the operator's display name is hostile text too
    await ctx.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, user), new Claim(ClaimTypes.Name, display)], CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.LocalRedirect(string.IsNullOrEmpty(returnUrl) || !returnUrl.StartsWith("/ops/", StringComparison.Ordinal) ? "/ops/runwick" : returnUrl);
});
app.MapMethods("/logout", ["GET", "POST"], async (HttpContext ctx) =>
{
    await ctx.SignOutAsync();
    return Results.LocalRedirect("/ops/login?signedOut=1");
});

await app.StartAsync();
var dispatcher = app.Services.GetRequiredService<IJobDispatcher>();
var later = new DispatchOptions { NotBefore = DateTimeOffset.UtcNow.AddDays(1) };
for (var i = 0; i < 3; i++)
{
    await dispatcher.DispatchAsync(new Report($"ops-{i}@example.com"), later);
}

await dispatcher.DispatchAsync(new Report(Hostile), later); // newest, so first in the list: the reveal rate limit allows few tries
await dispatcher.DispatchAsync(new Flaky("fails with a hostile error code"));
if (demo)
{
    var client = app.Services.GetRequiredService<IWorkflowClient>();
    _ = Task.Run(async () =>
    {
        for (var n = 0; !app.Lifetime.ApplicationStopping.IsCancellationRequested; n++)
        {
            try { await client.StartAsync(new DemoOrder($"order-{n}", 10 + n % 90), new WorkflowStartOptions { BusinessId = $"demo-{n}" }); }
            catch (Exception ex) { Console.WriteLine($"demo workflow: {ex.Message}"); }
            await Task.Delay(Random.Shared.Next(4000, 9000));
        }
    });
    _ = Task.Run(async () =>
    {
        // Bursty arrivals, a little faster than the three demo slots drain, so pending work builds and clears.
        for (var n = 0; !app.Lifetime.ApplicationStopping.IsCancellationRequested; n++)
        {
            IQueueJob job = (n % 5) switch { 0 or 1 => new Email(n), 2 or 3 => new Thumbnail(n), _ => new Import(n) };
            try { await dispatcher.DispatchAsync(job); } catch (Exception ex) { Console.WriteLine($"demo dispatch: {ex.Message}"); }
            await Task.Delay(Random.Shared.Next(n % 40 < 20 ? 150 : 600, n % 40 < 20 ? 500 : 1500));
        }
    });
}

Console.WriteLine($"ready http://127.0.0.1:{port}/ops/runwick");
await app.WaitForShutdownAsync();

[WorkflowName("demo.order")]
sealed record DemoOrder(string OrderId, int Amount) : IWorkflow<string>;

/// <summary>An order: charge, wait for approval, ship two parcels in parallel, settle for a few seconds.</summary>
[Compensates("charge")]
sealed class DemoOrderHandler : IWorkflowHandler<DemoOrder, string>, IWorkflowCompensation<DemoOrder>
{
    public Task CompensateAsync(DemoOrder input, CompensationTarget target, IWorkflowContext wf, CancellationToken cancellationToken) =>
        wf.StepAsync("refund", () => Task.FromResult($"refunded_{input.OrderId}"));

    public async Task<string> RunAsync(DemoOrder input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var charge = await wf.StepAsync("charge", () => Task.FromResult($"ch_{input.OrderId}"));
        var approval = await wf.WaitForEventAsync<string>("approval");
        await Task.WhenAll(wf.StepAsync("ship", () => Task.FromResult(1), key: "parcel-1"), wf.StepAsync("ship", () => Task.FromResult(2), key: "parcel-2"));
        await wf.SleepAsync("settle", TimeSpan.FromSeconds(5));
        return $"{charge}:{approval.Value}";
    }
}

[WorkflowName("demo.refund")]
sealed record DemoRefund(string OrderId) : IWorkflow<string>;

/// <summary>A refund for the operator drill: the quote always fails (retry fails again; an operator supplies it), then a confirmation and a cool-off to wake.</summary>
sealed class DemoRefundHandler : IWorkflowHandler<DemoRefund, string>
{
    public async Task<string> RunAsync(DemoRefund input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var quote = await wf.StepAsync<int>("quote", () => throw new PermanentJobFailureException("pricing_unavailable", "The pricing service refused the quote."));
        var confirm = await wf.WaitForEventAsync<string>("confirm");
        await wf.SleepAsync("cool-off", TimeSpan.FromMinutes(10));
        var refund = await wf.StepAsync("refund", () => Task.FromResult($"rf_{input.OrderId}_{quote}"));
        return $"{refund}:{confirm.Value}";
    }
}

[WorkflowName("demo.receipt")]
sealed record DemoReceipt(string OrderId) : IWorkflow<string>;

sealed class DemoReceiptHandler : IWorkflowHandler<DemoReceipt, string>
{
    public async Task<string> RunAsync(DemoReceipt input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var recipient = await wf.ReadEventAsync<string>("recipient");
        await wf.StepAsync("send", () => Task.FromException(new PermanentJobFailureException("receipt_unavailable", "Send the receipt manually.")));
        return $"{input.OrderId}:{recipient.Value}";
    }
}

[WorkflowName("demo.batch")]
sealed record DemoBatch : IWorkflow<int>;

sealed class DemoBatchHandler : IWorkflowHandler<DemoBatch, int>
{
    public async Task<int> RunAsync(DemoBatch input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var release = await wf.WaitForEventAsync<string>("release");
        var partials = await Task.WhenAll(Enumerable.Range(0, 100)
            .Select(i => wf.StepAsync("parcel", () => Task.FromResult(i), key: $"line-{i}")));
        // The scale drill needs a real failure just beyond the first page.
        if (release.Value == "fail")
        {
            return await wf.StepAsync<int>("dispatch", () => throw new PermanentJobFailureException("carrier_unavailable", "Carrier refused dispatch."), key: "private-carrier-id");
        }

        var sum = partials.Sum();
        for (var i = 0; i < 900; i++)
        {
            var value = sum + 1;
            sum = await wf.StepAsync($"checkpoint-{i:D3}", () => Task.FromResult(value));
        }

        return sum;
    }
}

sealed record Report(string To) : IQueueJob;

sealed record Flaky(string Note) : IQueueJob;

sealed class ReportHandler : IJobHandler<Report>
{
    public Task HandleAsync(Report job, CancellationToken cancellationToken) => Task.CompletedTask;
}

sealed class FlakyHandler : IJobHandler<Flaky>
{
    public Task HandleAsync(Flaky job, CancellationToken cancellationToken) =>
        throw new PermanentJobFailureException("</script><img src=x onerror=alert(4)>\u2028", "error-text-secret");
}

sealed record Import(int N) : IQueueJob;

sealed record Email(int N) : IQueueJob;

sealed record Thumbnail(int N) : IQueueJob;

/// <summary>Demo work: 50 ms to 1.5 s, and about one in twelve fails (imports more often).</summary>
sealed class DemoHandler : IJobHandler<Import>, IJobHandler<Email>, IJobHandler<Thumbnail>
{
    public Task HandleAsync(Import job, CancellationToken ct) => RunAsync(job.N, 5, ct);

    public Task HandleAsync(Email job, CancellationToken ct) => RunAsync(job.N, 14, ct);

    public Task HandleAsync(Thumbnail job, CancellationToken ct) => RunAsync(job.N, 20, ct);

    static async Task RunAsync(int n, int failEvery, CancellationToken ct)
    {
        await Task.Delay(Random.Shared.Next(50, 1500), ct);
        if (n % failEvery == 3)
        {
            throw new PermanentJobFailureException("demo.upstream_unavailable", "The demo upstream refused the call.");
        }
    }
}

static class SampleBuild
{
    /// <summary>The embedded build with its entry renamed and changed, as a deploy of a new client produces.</summary>
    public static DashboardAssets Rebuilt(DashboardAssets old)
    {
        var entry = old.Entry.Replace(".js", "-v2.js", StringComparison.Ordinal);
        var files = old.Files.Where(f => f.Key != old.Entry && f.Key != "manifest.json").ToDictionary();
        files[entry] = [.. old.Files[old.Entry], .. "\n// v2"u8.ToArray()];
        files["manifest.json"] = System.Text.Encoding.UTF8.GetBytes(
            System.Text.Encoding.UTF8.GetString(old.Files["manifest.json"]).Replace(old.Entry, entry, StringComparison.Ordinal));
        return new DashboardAssets(files);
    }
}
