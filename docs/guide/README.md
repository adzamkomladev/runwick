# Runwick user guide

Runwick runs background jobs in .NET 10. Your app writes a job to a database (PostgreSQL, SQLite or Redis); a worker, inside your app or in another process, picks it up and runs your handler.

[Watch a dispatch and retry](https://runwick.temtem.dev/docs/introduction#how-it-works) or [follow an outbox message](https://runwick.temtem.dev/docs/outbox#when-the-relay-loses-a-reply). The diagrams let you pause and inspect each handoff.

For **Workflows (v0.4.0, alpha)**, start with the [checkpoint walkthrough](https://runwick.temtem.dev/docs/workflows#what-survives-a-crash), then run the [SQLite order sample](../../samples/Runwick.Samples.Workflows). SQLite Workflows are experimental. Use PostgreSQL or Redis for evaluation. The [workflow guides](../Runwick.Docs/content/docs/workflows.mdx) cover writing, testing and operating runs.

For background jobs, read these in order the first time:

1. [Getting started](getting-started.md): install, set up each store, dispatch and run a first job.
2. [What Runwick promises (and does not)](delivery-semantics.md): at-least-once delivery, idempotency keys, the one exactly-once case.
3. [Cancelling jobs](cancellation.md): what "cancel" can and cannot do to code that is already running.
4. [Which store, which topology](topology.md): what each store supports, and what it does not.
5. [Configuration reference](configuration.md): the options and their defaults.
6. [Management, dashboard and CLI](management.md): operating jobs from a web page, an HTTP API or a terminal.
7. [Observability](observability.md): traces, metrics, logs, health checks, shipped alert rules.

The numbers in these pages come from `docs/spec/06-defaults.md` and the store specs; a test (`DefaultsMatchCodeTests`) fails if a documented default differs from the code. The spec files in `docs/spec` are the exact rules; this guide is the short version. Release checks and licences: [docs/release](../release/licenses.md).

This guide covers Runwick 0.3.0. Upgrading a PostgreSQL store from v0.2.0 requires a fresh store. Redis stores from v0.2.0 already use layout 3. See the [upgrade runbook](../runbooks/upgrade.md), [Stage 7 report](../reports/queue-stage7.md) and [conformance reports](../conformance).
