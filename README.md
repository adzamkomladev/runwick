# Runwick

[![NuGet](https://img.shields.io/nuget/v/Runwick.svg)](https://www.nuget.org/packages/Runwick)
[![ci](https://github.com/adzamkomladev/runwick/actions/workflows/ci.yml/badge.svg)](https://github.com/adzamkomladev/runwick/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Runwick runs **background jobs in .NET 10**. Queue work in PostgreSQL, SQLite or Redis, then run your C# handlers in the same process or on a separate worker. You host the app and the store. There’s no Runwick server to deploy.

[![Your app dispatches a job to the store. A worker leases it, runs the handler and records the result.](docs/images/job-lifecycle.svg)](https://runwick.temtem.dev/#how-it-works)

[Interactive walkthroughs](https://runwick.temtem.dev/#how-it-works) · [Quick start](#quick-start) · [Run the workflow sample](samples/Runwick.Samples.Workflows) · [Documentation](https://runwick.temtem.dev/docs/introduction)

## What you can build

- **Three stores, one API.** PostgreSQL is the reference store, for many hosts. SQLite suits a single machine. Redis needs one durable primary.
- **Honest guarantees.** Delivery is at-least-once, with idempotency keys. Cancellation is cooperative. The one exactly-once case is completing a job in the same PostgreSQL or SQLite transaction as your own work.
- **Durable workflows** (v0.4.2, alpha). Write a process in C# that waits for events and timers, survives restarts and can be paused, retried and rerun by an operator.
- **Schedules, retries, rate limits and uniqueness** are built in. So are queues you can pause, and worker pools with fixed or automatic concurrency.
- **Transactional outbox.** It commits a job together with your business data (PostgreSQL or SQLite source), and then delivers it to any store.
- **Operations included.** There is a management HTTP API, a web dashboard and a `runwick` command line. All three share the same permissions and audit trail.
- **Observable.** It has OpenTelemetry traces and metrics, structured logs, health checks and shipped alert rules.

## Install

```bash
dotnet add package Runwick
dotnet add package Runwick.Postgres   # or Runwick.Sqlite, or Runwick.Redis
```

| You want | Package |
|---|---|
| Job types only, shared with a producer that has no database code | `Runwick.Contracts` |
| Run jobs | `Runwick` plus one store: `Runwick.Postgres`, `Runwick.Sqlite` or `Runwick.Redis` |
| Management HTTP API | `Runwick.AspNetCore` |
| Web dashboard | `Runwick.Dashboard` |
| Metrics and traces | `Runwick.OpenTelemetry` |
| Transactional outbox | `Runwick.Outbox` plus `Runwick.Outbox.Postgres` or `Runwick.Outbox.Sqlite` |
| Test your own code without a database | `Runwick.Testing` |
| Command line | `dotnet tool install --global Runwick.Cli` (command `runwick`) |

Every package targets `net10.0` only. You never need Node or npm, because the dashboard's web files are inside its package.

## Native AOT

On .NET 10 Linux x64, the [native sample](samples/Runwick.NativeAot) runs jobs and durable workflows with SQLite, PostgreSQL or Redis. Both PostgreSQL and SQLite outboxes can deliver to all three stores. Both `AddWorkflow<TInput, THandler>()` and `AddWorkflow<TInput, TResult, THandler>()` support Native AOT. Use explicit registrations or scan C# assemblies built with the Runwick.Contracts generator. Runwick generates JSON metadata for C# jobs and workflows at build time, including the metadata used by `WorkflowStartIntent.For` before the host starts.

See the [0.4.1 release notes](docs/release/v0.4.1-notes.md) for native publishing, management, dashboard and CLI coverage.

See the [0.4.2 release notes](docs/release/v0.4.2-notes.md) for dashboard changes and the required store and worker upgrades.

## Quick start

A job, and the handler that runs it:

```csharp
[JobName("email.welcome")]   // the stored name; CLR type names are never stored
public sealed record SendWelcomeEmail(Guid UserId) : IQueueJob;

public sealed class SendWelcomeEmailHandler : IJobHandler<SendWelcomeEmail>
{
    public Task HandleAsync(SendWelcomeEmail job, CancellationToken cancellationToken)
    {
        // Do the work. Stop promptly when cancellationToken is cancelled. This code may run more than once.
        return Task.CompletedTask;
    }
}
```

Create the schema once, with a role that may create schemas:

```csharp
await RunwickPostgresMigrations.MigrateAsync(connectionString);   // or: runwick migrate --provider postgres --connection-env MY_CONN
```

Register Runwick and a worker:

```csharp
builder.Services.AddRunwick(runwick =>
{
    runwick.Application("my-app")
        .UsePostgres(connectionString)              // or UseSqlite(...) or UseRedis(...)
        .AddJobsFromAssemblyContaining<SendWelcomeEmail>();
    runwick.AddHandler<SendWelcomeEmail, SendWelcomeEmailHandler>();
    runwick.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(4)));   // leave out in a producer-only app
});
```

Dispatch from anywhere, using `IJobDispatcher` from dependency injection:

```csharp
await dispatcher.DispatchAsync(new SendWelcomeEmail(userId));
```

`DispatchAsync` returns only after the store has confirmed the write. If it reports that the outcome is unknown, the write may or may not have happened. [Delivery semantics](docs/guide/delivery-semantics.md) explains what to do.

## Stores

| | PostgreSQL | SQLite | Redis |
|---|---|---|---|
| Server | PostgreSQL 16, 17, 18 | a local file, SQLite 3.38 or newer (bundled) | Redis 8.2 or newer |
| Hosts | many, connected to the primary | one machine | many, all reaching one standalone primary |
| Job in the same transaction as your data | yes | yes | no (use the outbox) |
| Refused at startup | replica or proxy profiles | network share, in-memory, sync weaker than FULL | replica, Cluster, Sentinel, wrong AOF settings |

Runwick verifies each store's durability settings. SQLite defaults to WAL with `synchronous=FULL`, and Redis defaults to `appendfsync always` with `noeviction`. Both have explicit opt-in settings that can lose recent acknowledged work after power loss. [Which store, which topology](docs/guide/topology.md) has the full list.

## Dashboard and API

![Runwick dashboard: a job's details, status history and the resources each attempt used](docs/images/dashboard-job.png)

```csharp
builder.Services.AddRunwickManagement(m => m
    .AuthenticationSchemes("Cookies")                        // you bring the sign-in
    .MapGrants(principal => ManagementRoles.Operator));
builder.Services.AddRunwickDashboard("default", d => { });

app.MapRunwickManagement("/runwick/api");
app.MapRunwickDashboard("/runwick");
```

There is no anonymous mode. Every request is checked on the server, and changes are written to an audit trail. [Management, dashboard and CLI](docs/guide/management.md) explains it.

## Workflows (v0.4.2, alpha)

A job runs a handler. A workflow coordinates steps, jobs, timers and events over time. An order can wait overnight for approval without holding a worker slot.

On each wake, the method starts at the top. `StepAsync` returns a saved result if one exists. If the card was charged but the worker died **before** saving the result, the payment call can happen again. The payment provider must honor the same idempotency key to prevent a second charge. [Compare the two crash points](https://runwick.temtem.dev/docs/workflows#what-survives-a-crash).

```csharp
[WorkflowName("order.fulfil", Version = 1)]
public sealed record FulfilOrder(Guid OrderId, decimal Amount) : IWorkflow<string>;

public sealed class FulfilOrderWorkflow(IPayments payments) : IWorkflowHandler<FulfilOrder, string>
{
    public async Task<string> RunAsync(FulfilOrder input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var charge = await wf.StepAsync("charge", step => payments.ChargeAsync(input.OrderId, input.Amount, step.IdempotencyKey, step.CancellationToken));
        var decision = await wf.WaitForEventAsync<Approval>("approval", timeout: TimeSpan.FromDays(1));   // parks the run
        if (decision.TimedOut || decision.Value is not { Approved: true })
        {
            await wf.StepAsync("refund", step => payments.RefundAsync(charge, step.IdempotencyKey, step.CancellationToken));
            return decision.TimedOut ? "expired" : "rejected";
        }

        return charge;
    }
}
```

Run the [complete order example](samples/Runwick.Samples.Workflows) from this checkout. It uses SQLite and fake services, so no payment credentials or database server are needed.

```bash
dotnet run --project samples/Runwick.Samples.Workflows
```

The sample handles rejection and timeout with a refund, ships each order line in parallel and waits for a receipt job. See [Writing workflows](docs/Runwick.Docs/content/docs/writing-workflows.mdx), [Operating workflows](docs/Runwick.Docs/content/docs/operating-workflows.mdx) and the [upgrade guide](docs/Runwick.Docs/content/docs/upgrading-to-workflows.mdx).

## Documentation

1. [Getting started](docs/guide/getting-started.md)
2. [What Runwick promises (and does not)](docs/guide/delivery-semantics.md)
3. [Cancelling jobs](docs/guide/cancellation.md)
4. [Which store, which topology](docs/guide/topology.md)
5. [Configuration reference](docs/guide/configuration.md)
6. [Management, dashboard and CLI](docs/guide/management.md)
7. [Observability](docs/guide/observability.md)

The exact rules are in [docs/spec](docs/spec). The guide is the short version.

## Status

**[Workflows in v0.4.2](docs/release/v0.4.2-notes.md) are alpha-stage.** Use PostgreSQL or Redis for evaluation. SQLite Workflows are experimental: prolonged writer contention can cause a submission to fail. Check [NuGet](https://www.nuget.org/packages/Runwick) for published versions. The API and storage formats can still change before 1.0. The [24-hour recovery drills](docs/reports/checkpoint-screen-2026-12-26.md#full-recovery-on-the-new-linux-build) passed on a Linux development build. Windows and macOS checks, sustained capacity and performance qualification on a dedicated host remain open.

Stage 6 qualification results (recoverable throughput, transactional outbox, throttled tenant, matched competitor runs) are in the [Stage 6 report](docs/reports/queue-stage6-qualification.md). Stage 7 measurements are in the [Stage 7 report](docs/reports/queue-stage7.md). On the same runner, Runwick 0.3.0 on PostgreSQL adds single jobs from one caller at about 35% of River's rate and about 60% of pg-boss's, and drains at about 20% of River's rate.

The [performance plan after v0.4.0](docs/plans/performance-after-v0.4.0.md) covers queue throughput, workflow checkpoints, live admission and recovery on all three stores.

The [development scorecards](docs/reports/runwick-performance-scorecards.md) track measurements, missed targets and release checks. The [dashboard walkthrough](docs/Runwick.Docs/content/docs/dashboard.mdx#read-a-workflow-run) follows an order through approval and a shipping failure.

No store is labelled "certified" yet. See the [conformance reports](docs/conformance) and [workflow qualification results](docs/reports/workflows-post-base.md).

## Building from source

You need the .NET SDK pinned in [global.json](global.json).

```bash
dotnet build Runwick.slnx
dotnet test tests/Runwick.Core.Tests
```

Store tests need a PostgreSQL server, either from `RUNWICK_TEST_PG` or a Docker container started by Testcontainers. Redis tests need `RUNWICK_TEST_REDIS`.

## Releasing

Pushing a tag `v<version>` that matches `<Version>` in `Directory.Build.props` runs [the release workflow](.github/workflows/release.yml). It builds and tests, then packs and inspects every package. Then it creates the GitHub release, and publishes to nuget.org through trusted publishing.

## Licence

[MIT](LICENSE). Copyright (c) 2026 Komla Adzam. Runwick's dependencies are MIT or Apache-2.0. The exceptions are the SQLite engine, which is public domain, and the dashboard's two fonts, which are OFL-1.1. See [docs/release/licenses.md](docs/release/licenses.md).
