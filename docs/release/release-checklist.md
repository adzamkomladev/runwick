# Runwick v0.4.0 alpha-stage release checklist

Record the exact release commit, feed hashes, test results and outstanding risks in the [Workflows handoff](../reports/workflows-after-v0.4.0.md). The package version is `0.4.0`; NuGet treats it as a stable version. Alpha describes Workflows maturity.

Local checks:

1. `eng/check-package-graph.sh`: allowed project and package edges.
2. `eng/check-release.sh`: packs all 13 packages (and symbols) into `artifacts/packages` with 0 warnings and inspects each one: metadata, licence, README, dependency list, `net10.0` only, no unexpected files.
3. `eng/check-licenses.sh`: every NuGet and bundled npm package is on `eng/license-allowlist.txt`.
4. `dotnet test tests/Runwick.Core.Tests --filter Item=SP-030`: documented defaults equal the code.
5. `eng/smoke-package-install.sh [linux-x64|win-x64]`: the packed packages install into a fresh project and run jobs on SQLite (after step 2).
6. `eng/smoke-cli-publish.sh [linux-x64|win-x64]`: the CLI publishes as one self-contained binary and runs.

7. Mirror the release workflow: locked solution restore, Release build and the full Core suite. Review failures for data loss, corruption and authorization issues before deciding to ship.
8. Use the same private feed for WF21 migration and restore, WF23 cold installation and WF43 recovery on PostgreSQL and Redis. Check SQLite separately as experimental. Use new evidence directories and `SKIP_PACK=1` after packing. Keep the v0.3.0 control feed separate.
9. Confirm the [release notes](v0.4.0-notes.md) describe provider status, backup and rollback, at-least-once effects and performance limits. Track production-only work in the handoff.

Runwick is MIT-licensed, with copyright held by Komla Adzam. Verify package notices against [licenses.md](licenses.md). Build from a clone of [adzamkomladev/runwick](https://github.com/adzamkomladev/runwick) so SourceLink points to the release commit. The separate v1 G-6 qualification is tracked in [SP-030](../reports/sp-030.md).

Publishing:

1. Verify `Directory.Build.props` says `0.4.0` and review the exact candidate and [release notes](v0.4.0-notes.md).
2. Show the final qualification and packaging results to the owner and get approval to publish.
3. After approval, release the reviewed commit on `main` and tag that same commit `v0.4.0`. Pushing the tag starts [the release workflow](../../.github/workflows/release.yml).
4. Verify the workflow succeeded, all 13 packages appear at `0.4.0` on NuGet, and their repository revision matches the tag. Record the workflow URL and publication time.
