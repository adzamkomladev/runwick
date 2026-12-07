# Runwick v0.3.0 release checklist

Record results in the [Stage 7 report](../reports/queue-stage7.md) before publishing.

Local checks:

1. `eng/check-package-graph.sh`: allowed project and package edges.
2. `eng/check-release.sh`: packs all 13 packages (and symbols) into `artifacts/packages` with 0 warnings and inspects each one: metadata, licence, README, dependency list, `net10.0` only, no unexpected files.
3. `eng/check-licenses.sh`: every NuGet and bundled npm package is on `eng/license-allowlist.txt`.
4. `dotnet test tests/Runwick.Core.Tests --filter Item=SP-030`: documented defaults equal the code.
5. `eng/smoke-package-install.sh [linux-x64|win-x64]`: the packed packages install into a fresh project and run jobs on SQLite (after step 2).
6. `eng/smoke-cli-publish.sh [linux-x64|win-x64]`: the CLI publishes as one self-contained binary and runs.

The Windows x64 CI job runs SQL-08 and the two Windows smokes. Final qualification also includes all Linux suites, all-store conformance, G-2, steady worker kills at 100 and 500 jobs/s, the 24-hour SP-029 soak and the same-host benchmark. See the [Phase 5 checklist](../plans/queue-throughput-stage-7-handoff.md#phase-5-final-qualification-documents-release-plan-section-phase-5).

Runwick is MIT-licensed, with copyright held by Komla Adzam. Verify package notices against [licenses.md](licenses.md). Build from a clone of [adzamkomladev/runwick](https://github.com/adzamkomladev/runwick) so SourceLink points to the release commit. The separate v1 G-6 qualification is tracked in [SP-030](../reports/sp-030.md).

Publishing:

1. Verify `Directory.Build.props` says `0.3.0`, review the [release notes](v0.3.0-notes.md), and fast-forward local `main` to the release commit.
2. Show the final qualification and packaging results to the owner and get approval to publish.
3. Push `main` and tag the same commit `v0.3.0`. Pushing the tag starts [the release workflow](../../.github/workflows/release.yml).
4. Wait for the workflow to succeed and verify that all 13 packages appear at version `0.3.0` on NuGet.
