# Packaged worker recovery, 27 December 2026

These are Linux development checks on the working tree based on `f788acb6`. The packages use the repository's existing 0.4.0 version. Nothing was published. The [first capture](evidence/checkpoint-screen-2026-12-26/packed-initial.json) includes the package and log hashes, the shared checks, and per-store outcomes. The eight Runwick libraries shared by the package feed and the [restart workload](evidence/checkpoint-screen-2026-12-26/current-restarts.sha256) matched byte for byte. This first capture predates the follow-up fixes to live pagination and Overview.

| Store | Consumer checks | Recovery checks | Armed revision | After restart | Held before ticket | Resumed | Successful ticket attempts |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 29 | 50 | 4 | 4 | 7 | 9 | 1 |
| SQLite | 29 | 50 | 4 | 4 | 7 | 9 | 1 |
| Redis | 29 | 50 | 4 | 4 | 7 | 9 | 1 |

Counts are per report. Six consumer checks and four recovery checks run once during setup and appear in each store's report. Each host ran in an isolated network namespace with loopback only. The consumer restored from the private feed with an empty NuGet cache and used the published command-line tool. WF43 traced the host and CLI processes and inspected local telemetry. No external connection or DNS attempt was observed.

## What the restart tested

One release had received one of two required signals. The other was waiting for a route. A reader received HTTP 403 when trying to stop the second release before `ticket`. An administrator armed that stop and the dashboard showed it before the worker was killed. A replacement with one slot served both workflows.

The replacement returned the same pause receipt with the replay flag set. Receiving the route left the run ready and paused, with no ticket invocation. Resume and its retry produced one decision and one audit entry. The ticket ran once. The first release kept its outstanding stock wait through the crash, deduplicated approval and completed after twelve refused deliveries and a corrected one. An order charged before the crash kept its saved charge and produced one payment effect.

The independent checker also rejected five modified PostgreSQL captures. The changes redirected an audit entry to another run, altered the replay revision, cleared the held pause, duplicated the ticket attempt or changed the resume effect.

## After the map and Overview fixes

The [six new package profiles](evidence/checkpoint-screen-2026-12-26/packed-recovery.json) each ran on PostgreSQL, SQLite and Redis. All 13 packed assembly hashes match across the six builds. The table shows the original order only. All three stores produced the same counts per profile.

| Profile | Option | Checks per store including setup | Charge calls | External charge effects |
| --- | --- | ---: | ---: | ---: |
| Consumer | WF23 | 29 | — | — |
| Restart after checkpoint and during a partial group | `WF43_GROUP_RESTART=on` | 50 | 1 | 1 |
| Crash after charge, before checkpoint | `WF43_CUT=before` | 50 | 2 | 1 |
| Same crash, recipient ignores the key | `WF43_CUT=nonidempotent` | 50 | 2 | 2 |
| Approval retry meets its old timer | `WF43_TIMER_RACE=on` | 52 | 1 | 1 |
| Export and usage disabled | `WF43_EXPORTER=off WF43_USAGE=off` | 49 | 1 | 1 |

The double charge in the negative control is deliberate. When the worker dies after the external operation and before saving the result, it can only repeat the request with its original key. The recipient has to recognize that key to prevent a second effect. A saved checkpoint prevented even a second invocation.

The old timer settled while the order was paused. The retry was a duplicate, the wake was stale and the handler did not run again. Both OTLP ports stayed unused in the disabled profile. Each enabled profile delivered metrics and traces to the local receiver.

## After the Redis authority fix and Inertia.Net 1.15.3

The [six repeated profiles](evidence/checkpoint-screen-2026-12-26/rc153-pack.json) reproduced the counts and charge effects above on each store. All 13 packed Runwick assemblies matched across the six profiles and matched the Release test outputs byte for byte. All eight assemblies shared with the [frozen workload](evidence/checkpoint-screen-2026-12-26/release153-runtime.sha256) matched as well. The packed dashboard declares Inertia.Net 1.15.3.

The [repeat from 0.3.0](evidence/checkpoint-screen-2026-12-26/rc153-030.json) passed 42 checks each on PostgreSQL and SQLite and 43 on Redis, including setup. The [repeat from 0.4.0](evidence/checkpoint-screen-2026-12-26/rc153-040.json) kept the parked checkpoint and wait on all three stores. Each of the two step bodies ran once across the upgrade. These runs used the same feed as the partial-group restart.

## After closed-run and screen-reader fixes

The [six packaged profiles](evidence/checkpoint-screen-2026-12-26/closed153-pack.json) on 28 December repeated every count and charge effect in the table. On each store a replacement worker restored the named stop before the ticket body started. The six feeds contained the same 13 Runwick assemblies as the [Release tests](provider-regressions-2026-12-27.md#linux-checks-on-frozen-builds). All eight shared assemblies matched the [new workload capture](evidence/checkpoint-screen-2026-12-26/closed153-runtime.sha256).

The [0.3.0 upgrade and rollback](evidence/checkpoint-screen-2026-12-26/closed153-030.json) and [0.4.0 workflow upgrade](evidence/checkpoint-screen-2026-12-26/closed153-040.json) passed again on all three stores. The latter preserved the stored checkpoint and wait, accepted the first signal, rejected the duplicate and required no work on the second migration. These packages used Inertia.Net 1.15.3.

## Inertia.Net 1.15.4

The [six package profiles](evidence/checkpoint-screen-2026-12-26/final154-pack.json) passed on PostgreSQL, SQLite and Redis. Per store, the consumer passed 29 checks, the group restart 50, the crash before checkpoint 50, the non-idempotent recipient 48, the timer race 50 and the run with exporter and usage disabled 47. The negative control again produced two external charges. A single saved result cannot make an uncooperative recipient idempotent.

The initial series picked up changes to the working tree after the first three builds. The assembly check caught the difference. For the last three profiles we reused the verified group feed and checked the served scripts and styles against the frozen dashboard files. That removed two shared packing checks per profile. All 13 Runwick assemblies matched the corresponding Release test binaries across all six profiles. The eight shared with the [workload](evidence/checkpoint-screen-2026-12-26/closed153-runtime.sha256) matched as well.

Using the same group feed, the [0.3.0 upgrade and rollback](evidence/checkpoint-screen-2026-12-26/final154-030.json) passed 42 checks on PostgreSQL, 42 on SQLite and 43 on Redis. The [0.4.0 workflow upgrade](evidence/checkpoint-screen-2026-12-26/final154-040.json) preserved the parked work, completed both bodies once across the upgrade and needed no second migration. These checks predate the integration with generated JSON contracts and the stricter single-run pause. No package was published.

## After integrating generated JSON contracts

On 28 December we built one private feed from the Release test build and reused it for [all six profiles](evidence/checkpoint-screen-2026-12-26/integrated154-pack.json) and both upgrades. All 13 Runwick assemblies matched the test outputs. The eight shared with the [recovery workload](evidence/checkpoint-screen-2026-12-26/integrated-runtime.sha256) matched byte for byte. This snapshot includes the stricter single-run pause and predates the subsequent dashboard lookup and history fixes.

Each store passed 27 consumer checks, 48 group restart checks, 48 before-checkpoint checks, 48 checks with a non-idempotent recipient, 50 timer race checks and 47 checks with usage and export disabled. Two shared checks ran during packing instead of being repeated in each report. The host served the frozen dashboard scripts and styles byte for byte. All three group restarts held before the ticket body. Only the deliberately non-idempotent recipient produced two charge effects.

The [upgrade from 0.3.0 and rollback](evidence/checkpoint-screen-2026-12-26/integrated154-030.json) passed 42 checks each on PostgreSQL and SQLite and 43 on Redis. All 15 jobs survived migration. Restoring the backup recovered the 14 present at backup time. The [upgrade from 0.4.0](evidence/checkpoint-screen-2026-12-26/integrated154-040.json) preserved the parked checkpoint and wait on all three stores. Both bodies executed once across the upgrade and the second migration applied no phases.

## After the final-step and navigation fixes

The [29 December feed](evidence/checkpoint-screen-2026-12-26/review154-pack.json) includes the closed-run warning and the latest dashboard changes. The same 13 assemblies passed all six profiles on every store, with the same counts as on 28 December. The eight binaries shared with the [recovery workload](evidence/checkpoint-screen-2026-12-26/review-runtime.sha256) matched its Release output. The dashboard package depends on Inertia.Net 1.15.4.

The [0.3.0 upgrade and rollback](evidence/checkpoint-screen-2026-12-26/review154-030.json) preserved all 15 jobs on upgrade and all 14 jobs in the backup on restore. In the [0.4.0 upgrade](evidence/checkpoint-screen-2026-12-26/review154-040.json), each store retained its identity, ran both bodies once, recognized the repeated signal as a duplicate and returned the expected result. The second migration applied no phases.

## Reproduce from a checkout with the matching dashboard build

Use the [consumer](../../eng/smoke-package-install.sh) and [recovery](../../eng/wf43.sh) scripts on a disposable Linux host with Docker, namespace access and strace. Each package output must be a new directory. Keep raw logs, traces and command replies private. The public file contains checks, identifiers for the synthetic runs, counts and hashes only.

```sh
out=$(mktemp -d)
export DOTNET_PROCESSOR_COUNT=1 MSBUILDDISABLENODEREUSE=1
RUNWICK_PACKAGE_DIR="$out/consumer-feed" bash eng/smoke-package-install.sh wf23 all "$out/consumer"
RUNWICK_PACKAGE_DIR="$out/recovery-feed" WF43_GROUP_RESTART=on bash eng/wf43.sh all "$out/recovery"
for store in postgres sqlite redis; do
  python3 eng/evidence/wf43-charge.py "$out/recovery/$store" checkpoint
  python3 eng/evidence/wf43-stock.py "$out/recovery/$store" --named-stop
done
```

For the other four WF43 profiles, replace `WF43_GROUP_RESTART=on` with the option in the table and choose fresh feed and evidence directories. Pass the corresponding charge profile to the checker. The `--named-stop` check applies to the partial-group restart only.

The release check enumerates tracked dashboard files. For the uncommitted build, a private Git index and object directory included the rebuilt assets. The workspace index and original package directory stayed untouched. Each package index digest covers the sorted lines `<sha256>  <filename>` with a final newline, using only `.nupkg` files. The raw evidence index uses the same convention with paths relative to each store directory.

## Upgrade and rollback

The [0.3.0 rehearsal](evidence/checkpoint-screen-2026-12-26/upgrade-030.json) started with the six published packages at `f40bec52`. The [0.4.0 rehearsal](evidence/checkpoint-screen-2026-12-26/upgrade-040.json) used six published packages at `ddf9d55c`. Both used the same development provider assemblies as the first packaged recovery drill. All old writers were stopped before migration.

| Store | From 0.3.0 | From 0.4.0 | Current | Injected upgrade refusal from 0.3.0 | 0.3.0 checks including four setup checks |
| --- | ---: | ---: | ---: | --- | ---: |
| PostgreSQL | 33 | 34 | 36 | Migration lock timeout | 42 |
| SQLite | 4 | 5 | 6 | Migration lock timeout | 42 |
| Redis | 3 | 4 | 4 | Pending write intent | 43 |

After the injected failure the old layout remained usable. The real upgrade preserved the store identity and all 15 jobs. A second backup captured three workflows, including a named stop armed on a signal wait. In both the restart and restore branches, all three original workflows finished on version 1 and a new workflow ran on version 2. The signal run executed its saved first step zero more times and the last step once after Resume. Rolling back to the original backup recovered all 14 original jobs and excluded the job added after backup. Redis also refused the deliberately misconfigured persistence profile.

Starting from 0.4.0, each worker saved a unique marker and parked. The new worker read the same run ID, revision, step ID, wait ID and timestamps. A second migration applied zero phases. The operator armed a stop, signalled twice and received one acceptance and one duplicate. The workflow held before the final step, resumed and finished with exactly one invocation of each body across both versions.

Use the [upgrade runbook](../runbooks/upgrade.md) for deployment. These rehearsals used administrative credentials and cannot validate site-specific grants on the replacement PostgreSQL renewal functions. Redis layout 4 alone cannot distinguish an old writer from one that understands named stops.

To repeat with the new feed built above, run [WF21](../../eng/rehearse-wf21.sh) and unpack the [parked workflow fixture](evidence/checkpoint-screen-2026-12-26/upgrade-040.patch) into a fresh temporary directory. The latter uses separate caches for the two different builds labeled 0.4.0.

```sh
set -e
export RUNWICK_PACKAGE_DIR="$out/recovery-feed"
SKIP_PACK=1 bash eng/rehearse-wf21.sh all "$out/from-030"
fixture=$(mktemp -d)
patch="$PWD/docs/reports/evidence/checkpoint-screen-2026-12-26/upgrade-040.patch"
candidate=$(git rev-parse HEAD)
(
  cd "$fixture" || exit 1
  git apply "$patch"
  bash prepare.sh "$RUNWICK_PACKAGE_DIR" "$candidate"
  bash build.sh
  bash run-stores.sh sqlite postgres redis
  python3 -B report.py >upgrade-040.json
)
```

## Earlier misses

The first local feed labeled 0.3.0 actually came from development commit `fa6c1df7`. It already created workflow schemas, and PostgreSQL rejected an incompatible migration checksum. That run also encountered a reporting error while its script was being edited. It provided no upgrade evidence. The revised script rejects a mismatched starting revision before migration. A separate negative SQLite run verified the rejection. The first 0.4.0 SQLite fixture compared the event wrapper instead of its value. After correcting that assertion, all three providers ran again on fresh stores.

An initial parallel pack lost an MSBuild child. The serial pack completed. A retained package comparison looked up the new assets in the base commit and failed. Fresh packs compared the bytes served to the matching working files. The old browser contract also expected a separate step page. Its replacement checks all three deep links, their selected panels, attempt outcomes and the run's steps against the CLI.

The first SQLite group checks found a difference in optional wait fields. Inertia includes a null `dependsOn` for a member where the HTTP API omits the field. The checker now treats those two representations alike, preserves non-null fields and compares the group's recorded dependency with the actual ticket ID. Both original SQLite captures passed that check on replay. The successful captures above came from fresh runs.
