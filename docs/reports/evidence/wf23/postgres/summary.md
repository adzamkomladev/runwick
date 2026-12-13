# WF23 on postgres

Commit fa6c1df7, Runwick 0.3.0, 2026-12-13T10:50:27Z. Verdict: **PASS**.

The consumer is a clean project that references the packed packages only (eng/evidence/Consumer.cs with the sample's
OrderFulfilment.cs), run inside the network namespace of a `--network none` container that holds the store, so only loopback
exists. The CLI is the single-file publish. Sign-in is local: a cookie for the dashboard, a fixed bearer token for the CLI.

- PASS a clean consumer restores from the local feed and builds (PackageReference only, empty NuGet cache)
- PASS the single-file CLI publishes and passes its smoke (eng/smoke-cli-publish.sh)
- PASS the packaged Grafana dashboard and Prometheus alerts ship in Runwick.OpenTelemetry, equal to ops/
- PASS the workflow sample runs unchanged from the packages, as its README says (SQLite)
- PASS the host's network namespace has only loopback: no route, a public address is unreachable
- PASS the packed consumer starts: order parked for approval, 3 ordinary jobs handled beside it
- PASS the application's webhook refuses a wrong secret (401)
- PASS a signal delivered through the application's webhook is Accepted
- PASS the run completes after the signal (CLI workflows get)
- PASS CLI workflows list shows the run
- PASS CLI workflows get: completed, version 1, attribute tenant=acme
- PASS CLI workflows stats counts it
- PASS CLI workflows compare answers
- PASS CLI attribute filter: tenant=acme finds the run, tenant=nobody finds none
- PASS CLI workflows analyze answers
- PASS a viewer without workflow grants is refused (exit 5)
- PASS dashboard: local cookie sign-in
- PASS dashboard: the workflows page HTML is served by the host
- PASS dashboard: scripts and styles are the package's prebuilt assets; no Node
- PASS dashboard: workflows list
- PASS dashboard: compare page
- PASS dashboard: run page
- PASS dashboard: run analysis (deferred prop)
- PASS production defaults: no exporters, no workflow registration, ordinary jobs run

Files: log.txt (every check's output), host.txt (the consumer's console), host-env.txt (its whole environment), cli-*.json.
