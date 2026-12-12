# Runwick

[![NuGet](https://img.shields.io/nuget/v/Runwick.svg)](https://www.nuget.org/packages/Runwick)
[![ci](https://github.com/adzamkomladev/runwick/actions/workflows/ci.yml/badge.svg)](https://github.com/adzamkomladev/runwick/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Runwick is a background-job library for .NET 10. Your app writes a job to a store (PostgreSQL, SQLite or Redis), and a worker picks it up and runs your handler. The worker can run inside your app or in a separate process.

- **Three stores, one API.** PostgreSQL is the reference store, for many hosts. SQLite suits a single machine. Redis needs one durable primary.
- **Honest guarantees.** Delivery is at-least-once, with idempotency keys. Cancellation is cooperative. The one exactly-once case is completing a job in the same PostgreSQL or SQLite transaction as your own work.
- **Durable workflows** (v0.4.0, not yet released). A long process written as C# that waits for events and timers, survives restarts and can be paused, retried and rerun by an operator, on all three stores.
- **Schedules, retries, rate limits and uniqueness** are built in. So are queues you can pause, and worker pools with fixed or automatic concurrency.
- **Transactional outbox.** It commits a job together with your business data (PostgreSQL or SQLite source), and then delivers it to any store.
- **Operations included.** There is a management HTTP API, a web dashboard and a `runwick` command line. All three share the same permissions and audit trail.
- **Observable.** It has OpenTelemetry traces and metrics, structured logs, health checks and shipped alert rules.

![Runwick dashboard: a job's details, status history and the resources each attempt used](docs/images/dashboard-job.png)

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

```csharp
builder.Services.AddRunwickManagement(m => m
    .AuthenticationSchemes("Cookies")                        // you bring the sign-in
    .MapGrants(principal => ManagementRoles.Operator));
builder.Services.AddRunwickDashboard("default", d => { });

app.MapRunwickManagement("/runwick/api");
app.MapRunwickDashboard("/runwick");
```

There is no anonymous mode. Every request is checked on the server, and changes are written to an audit trail. [Management, dashboard and CLI](docs/guide/management.md) explains it.

## Workflows (v0.4.0, not yet released)

A workflow is a C# method that can run for days. Each side effect goes in a named step, whose result is saved. If a worker dies or you deploy, the run goes on from the last finished step. While it waits for an event or a timer it holds no worker.

```csharp
[WorkflowName("order.fulfil", Version = 1)]
public sealed record FulfilOrder(Guid OrderId, decimal Amount) : IWorkflow<string>;

public sealed class FulfilOrderWorkflow(IPayments payments) : IWorkflowHandler<FulfilOrder, string>
{
    public async Task<string> RunAsync(FulfilOrder input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var charge = await wf.StepAsync("charge", step => payments.ChargeAsync(input.OrderId, input.Amount, step.IdempotencyKey, step.CancellationToken));
        var decision = await wf.WaitForEventAsync<Approval>("approval", timeout: TimeSpan.FromDays(1));   // parks the run
        return decision.TimedOut ? "expired" : charge;
    }
}
```

Workflows use the packages you already have and need no account or key. They run on PostgreSQL, SQLite and Redis. A v0.3.0 store upgrades in place (PostgreSQL revision 33 to 34, SQLite 4 to 5, Redis layout 3 to 4). Run the order-fulfilment sample on SQLite with `dotnet run --project samples/Runwick.Samples.Workflows`. The [release notes](docs/release/v0.4.0-notes.md) and the docs pages Workflows, Writing workflows and Operating workflows have the rest.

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

**The current release is 0.1.5; 0.2.0 is prepared and not yet tagged.** The API and storage formats can still change before 1.0. The qualification work for 1.0 is not finished yet:
- the Windows and macOS checks;
- the benchmark on a dedicated reference machine;
- the 24-hour soak test.

Stage 6 qualification results (recoverable throughput, transactional outbox, throttled tenant, matched competitor runs) are in the [Stage 6 report](docs/reports/queue-stage6-qualification.md). Stage 7 measurements are in the [Stage 7 report](docs/reports/queue-stage7.md). On the same runner, Runwick 0.3.0 on PostgreSQL adds single jobs from one caller at about 35% of River's rate and about 60% of pg-boss's, and drains at about 20% of River's rate.

Until it is, no store is labelled "certified". The conformance reports are in [docs/conformance](docs/conformance).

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
