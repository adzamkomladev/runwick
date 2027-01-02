# Runwick

Runwick is a background-job library for .NET 10. Jobs are stored in PostgreSQL, SQLite or Redis and run by
workers inside your application or in separate processes. It includes schedules, retries, rate limits,
uniqueness, a transactional outbox, a management API, a web dashboard and a command line.

**Durable Workflows (0.4.2) are alpha-stage.** Start with PostgreSQL or Redis.
SQLite Workflows are experimental: sustained writes can exhaust lock retries.
External effects can repeat after a crash. Use a provider that honors the step's
idempotency key. See the [workflow guide](https://runwick.temtem.dev/docs/workflows).

Before upgrading, [review the store migrations and worker requirements](https://github.com/adzamkomladev/runwick/blob/v0.4.2/docs/release/v0.4.2-notes.md).
Upgrade all workflow writers together, including Redis signal senders.

```csharp
[JobName("email.welcome")]
public sealed record SendWelcomeEmail(Guid UserId) : IQueueJob;

builder.Services.AddRunwick(runwick =>
{
    runwick.Application("my-app")
        .UsePostgres(connectionString)              // or UseSqlite(...) or UseRedis(...)
        .AddJobsFromAssemblyContaining<SendWelcomeEmail>();
    runwick.AddHandler<SendWelcomeEmail, SendWelcomeEmailHandler>();
    runwick.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(4)));
});

await dispatcher.DispatchAsync(new SendWelcomeEmail(userId));
```

- Delivery is at-least-once. Make handlers safe to run twice, or use idempotency keys.
- Cancellation is cooperative: a running handler is asked to stop through its cancellation token.
- Exactly-once effects exist only for work done in the same database as the job (transactional completion).

Speed: on PostgreSQL, Runwick 0.3.0 adds single jobs from one caller at about 35% of River's rate and about 60% of pg-boss's, measured on the same runner (see `docs/reports/queue-stage7.md`). Redis stores created before 0.2.0 cannot be upgraded in place; start a fresh one.

Documentation: https://github.com/adzamkomladev/runwick (start with `docs/guide/getting-started.md`). Licence: MIT.
