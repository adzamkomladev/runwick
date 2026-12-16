# Runwick Workflows: handoff after v0.4.0

## Start here: move the work to another machine

Extract the portable handoff into one directory:

| File | Purpose |
|---|---|
| `workflows-after-v0.4.0.md` | This document. It covers implementation and test results, known defects, measured throughput, reproduction commands, the v0.4.1 reliability backlog, v0.4.2 performance work and remaining production qualification. |
| `runwick-0.4.0-candidate.bundle` | Git history for `workflows/b0` through the 0.4.0 candidate, plus the `v0.3.0` control tag. Approximately 24 MB (24,509,842 bytes). No existing clone is required. |
| `evidence/workflows-post-base/packages-ddf9d55c.sha256` | Checksums for the 26 files in the private candidate feed. The feed itself is separate. |

The bundle contains **387 commits after the frozen B8 handoff**. It was
verified with `git bundle verify` and a fresh clone. It is an immutable
snapshot of candidate `ddf9d55c`, not a copy of subsequent documentation
edits, a published release, or the original runner's private test directories.
Keep this copy of the handoff: the one inside the snapshot predates these
transfer instructions.

From the directory containing both files, run the following in Bash with
Git and `sha256sum` installed. Stop if the checksum or revision differs.

```bash
set -euo pipefail
echo '4d8f52e7bf63ffda7cb7c6c97c75292d38fde42cf58cb6bb0b34beb676934582  runwick-0.4.0-candidate.bundle' | sha256sum -c -
git clone -b workflows/b0 runwick-0.4.0-candidate.bundle Runwick
cd Runwick
git bundle verify ../runwick-0.4.0-candidate.bundle
test "$(git rev-parse HEAD)" = ddf9d55cc6310b676779f90f78e38b901aae5553
test "$(git rev-list --count 750d38a1..HEAD)" = 387
git status --short --branch
```

In this clone `origin` points to the local bundle. To check for a later
release, add the upstream repository separately when online:

```bash
git remote add upstream https://github.com/adzamkomladev/runwick.git
git fetch upstream --tags
git tag --list v0.4.0
```

If `v0.4.0` exists, verify it as described below, then start a follow-up
branch with `git switch -c workflows/after-0.4.0 v0.4.0`. Otherwise keep
the candidate checkout. Resolve this document's relative links from
`Runwick/docs/reports/`. For a new AI session, give it this handoff and
the checkout path. Ask it to reconcile release and test receipts first,
then take the first unresolved v0.4.1 item. Keep the original results.

## Release scope and starting point

**16 December 2026.** The owner chose `0.4.0` for personal, alpha-stage use.
Recommend PostgreSQL or Redis. SQLite Workflows are experimental. NuGet treats
`0.4.0` as stable because it has no prerelease suffix. The outstanding performance
and long-run work below is deferred, not passed. Production qualification is
still **no-go**. Never infer publication from this document.

**Verify publication.** If published,
use `git rev-parse 'v0.4.0^{commit}'` and match it to the GitHub release run
and all 13 NuGet repository revisions. Record those identifiers and the date.
If the tag is absent, follow the [alpha checklist](../release/release-checklist.md).
The remote branch alone may still be the original handoff. Do not push, merge
or tag without owner approval; pushing a `v*` tag publishes packages.

| Landmark | What it proves |
|---|---|
| `750d38a1` | Frozen [B8 handoff](workflows-base.md); compare behavior here, not against a moving branch. |
| `7990cf4b` | [Earlier Release and soak](evidence/workflows-post-base/candidate-7990cf4b.json). Release 2,836 passed, one failed, nine skipped. SQLite metadata hit the one-second deadline after 10,000 steps. |
| `67d6b2e4` | Integrated SQLite clustered layout, usage reader, retention fixes and Inertia.Net 1.13.8. Targeted SQLite Release 73/73. Packages still labelled 0.3.0; identify by revision and [hash](evidence/workflows-post-base/packages-67d6b2e4.sha256). |
| `9cfadd38` | Last pre-version-bump evidence commit. Includes refusal timing, group restart, operator denials and a private-checkout alert fixture fix. |
| `ddf9d55c` | Candidate version `0.4.0`. Locked restore passed; 28 lockfiles changed only for internal dependencies. Docs generated 39 pages; client, SSR and TypeScript checks passed. |

### Candidate verification

**Decision: GO for personal alpha use of `ddf9d55cc6310b676779f90f78e38b901aae5553`.**
The local alpha checklist passed. On 16 December 2026 the owner approved
publication. The atomic push fast-forwarded `main` and created `v0.4.0`;
both remote refs were verified at the exact tested revision. The bundle
predates the tag. Follow the [release run](https://github.com/adzamkomladev/runwick/actions/runs/49698003359)
and [separate CI run](https://github.com/adzamkomladev/runwick/actions/runs/49698003411).
**Publication verified.** The release workflow succeeded. [GitHub v0.4.0](https://github.com/adzamkomladev/runwick/releases/tag/v0.4.0)
was published at 02:09:17 UTC on 16 December 2026 with 13 packages and
13 symbol packages. All 13 NuGet.org downloads matched the expected IDs,
version and repository commit. See `/root/runwick-handoffs/v0.4.0/publication/nuget-verification.json`.

**Follow-up for v0.4.1:** the separate [SQLite Chromium job](https://github.com/adzamkomladev/runwick/actions/runs/49698003411/job/153087992150)
reported 30-second timeouts in the page skeleton and keyboard-only Pause
dialog checks. The SQLite job's .NET suites had no failures. Reproduce
both browser failures on the tag before attributing them to timing or product code.
Do not push another tag or repeat publication. Later report-only commits are
not the tested package revision. If publishing a different commit, verify
its packages and record its own manifest. Production qualification remains
open, particularly SQLite contention and sustained-load performance.

The clean detached `ddf9d55c` build passed locked restore, Release solution
build, package graph, license and release checks. Core passed **624/624**
with no skips, including all three SP-030 defaults tests. All 13 packages and 13 symbol packages matched version
`0.4.0`, repository revision and hashes. The local CI run did not publish.

Original runner evidence: `/root/.cache/runwick-postbase/recovery/alpha-040-ci/`.
Core TRX SHA-256: `6bb8d4cfc7306b543d1b4028bc0d4bfe9991006f091c00bc048105c81543386a`.
The [feed manifest](evidence/workflows-post-base/packages-ddf9d55c.sha256)
has SHA-256 `2877f26656384f631b581b719f215eb8b41286ea1662758ce778e5d0ed3e9ed9`.
**WF23 cold installation passed 81/81** on `ddf9d55c`: PostgreSQL, SQLite
and Redis each passed 27/27. The smoke command exited 0. Both the pre-run
and post-run full-revision manifests matched all 26 files byte for byte.
Receipts: `alpha-040-wf23/` next to the CI directory. No retry needed.

The separate Linux x64 package-install smoke passed on its first run
(`5 handled`, exit 0). All 26 hashes matched before and after installation.
Receipts: `alpha-040-linux/`.

**WF21 migration and rollback passed 127/127** on `ddf9d55c` (exit 0).
PostgreSQL 33→34 and SQLite 4→5 passed 42 checks each; Redis 3→4 passed
43. Each store restored both a workflow-enabled backup and the pre-upgrade
backup. After rollback, v0.3.0 finished all pre-backup jobs; the job written
after the backup was absent as expected. Both feeds retained their original
hashes. The candidate manifests matched the CI feed before and after the
rehearsal. Receipts: `alpha-040-wf21/`.

**WF43 isolated recovery passed 141/141** on `ddf9d55c` (47 per store,
exit 0). The profile used `WF43_CUT=checkpoint`, `WF43_GROUP_RESTART=on`,
`WF43_USAGE=on`, `WF43_EXPORTER=off` and `WF43_TIMER_RACE=off`. Both
feed manifests matched the CI manifest. The single-file Linux CLI smoke
passed. The 424 peer and CLI trace files contained 455 loopback calls
and no external or DNS attempts. Receipts: `alpha-040-wf43/`.

Independent checks confirmed one charge call and one effect per store.
After a second crash at 1/2 group progress, each replacement saw the same
stock wait and deduplicated the approval. Across stores, 36 refused stock
signals preserved progress and 27 refused branch commands preserved the
four orders in each store. All corrected stock deliveries completed.
Bulk command IDs, replay receipts, decision histories and audits matched.
Do not repeat this profile just to rebuild evidence. The other payment
cut profiles below were run on earlier builds.

Use the [post-base report](workflows-post-base.md) for individual failures,
fix commits, original measurements and WF01–44 coverage, and the [test plan](../plans/durable-workflows-test-plan.md)
for acceptance criteria. The queue engine, providers, dashboard, CLI, samples,
animated docs and testing APIs are implemented. Continue with targeted gaps,
not a rewrite.

## Reproduce the build and recover evidence

From a clean checkout use the SDK pinned by `global.json` (10.0.403 here),
Docker, Python 3, jq and Bash. WF43 also needs Linux network namespaces,
`nsenter`, `strace`, curl and permission to enter the test containers. Keep
evidence outside the checkout on persistent storage. Example, from repo root:

```bash
set -euo pipefail
rev=$(git rev-parse HEAD)
out="$HOME/runwick-evidence/$rev-$(date -u +%Y%m%dT%H%M%SZ)"
mkdir -p "$out"
git status --short > "$out/status.txt"
test ! -s "$out/status.txt"
dotnet restore Runwick.slnx --locked-mode
dotnet build Runwick.slnx -c Release --no-restore
dotnet test tests/Runwick.Core.Tests -c Release --no-build --logger trx --results-directory "$out/core"
bash eng/check-package-graph.sh
bash eng/check-licenses.sh
bash eng/check-release.sh
python3 eng/evidence/workflow-feed.py "$rev" --with-symbols > "$out/feed.sha256"
cp -a artifacts/packages "$out/feed"
export SKIP_PACK=1 DOTNET_USE_POLLING_FILE_WATCHER=1
bash eng/smoke-package-install.sh linux-x64
bash eng/rehearse-wf21.sh all "$out/wf21"
bash eng/smoke-package-install.sh wf23 all "$out/wf23"
WF43_GROUP_RESTART=on WF43_CUT=checkpoint WF43_USAGE=on WF43_EXPORTER=off \
  WF43_TIMER_RACE=off bash eng/wf43.sh all "$out/wf43"
(cd artifacts/packages && sha256sum -c "$out/feed.sha256")
```

WF21 uses published 0.3.0 or `OLD_FEED` pointing at a separate authentic
0.3.0 feed. Never substitute a development package with the same version.
Back up before migration; drain and stop old writers. PostgreSQL 33→34,
SQLite 4→5, Redis 3→4. Rollback means restoring the previous backup and
reconciling later external effects, not downgrading in place. See the
[runbook](../runbooks/upgrade.md). Once shipped, freeze these layouts;
future changes need new migrations. Recreate disposable development stores
that used earlier definitions of the same revision.

**Recovering the original runner:** raw data lives under
`/root/.cache/runwick-postbase/recovery/`, not in Git. Run `python3 pending-69.py`
there, then separately inspect `qualification-67d6b2e4/queue-receipt.json`
and `status.json`. The older inventory covers `release-313d5418-v2`,
`qualification-aab2032d` and `qualification-5cd61989`. All are pre-bump
builds. `release-313d5418-v2` finished with exit 1: 2,842 passed, nine
skipped and one Core alert-fixture permission failure across nine assemblies.
All 21 workflow selections passed. The ten TRX files include a diagnostic
copy of SQLite; count it once. The later 0.4.0 Core pass includes the fix.
**Owner cancelled all three remaining pre-release runs on 16 December.**
Do not resume them. `aab2032d` stopped during Contract tests after Core
passed; `5cd61989` and `67d6b2e4` stopped while queued. All three finalized
with exit 143 and callbacks. No soak started. The benchmark lock was
released at 02:23:04 UTC. See `owner-cancel-040.json` in the recovery
directory. Treat missing processes for these runs as expected.
Verify boot ID, process start ticks, waiter pidfds, benchmark lock
and final receipts before restarting anything. Check `evidence/metadata`,
TRX, frozen validators, `DONE`, callbacks, binding witnesses and manifests.
An exit line appended to a launcher log can change its hash; account for
the exact suffix. Preserve original failures and record isolated reruns
separately. Do not infer completion from an absent PID or a partial ledger.
On a new host, transfer sanitized evidence with hashes or mark it unavailable.
Never transfer live credentials, cookies or private store data with the code.

## Throughput and measurement limits

WF22 B, commit `63a98ca783`, shared eight-core host, 16 slots, three rounds
per cell. Each round drained 20,000 already-seeded, no-op inline steps with
128-byte results. The 1/10/100-step arms started with 20,000/2,000/200 runs.
Each cell is **completed workflows/s / newly committed steps/s**, independent
medians from raw JSON. All 27 drained with expected counts and passed the
then-current safety checks. These are historical observations, not a rate
guarantee or measurements of the tagged release.

| Store and raw evidence | 1 step | 10 steps | 100 steps |
|---|---:|---:|---:|
| [PostgreSQL](evidence/wf22/postgres-b/summary.md) | 31.9 / 31.9 | 11.5 / 114.9 | 1.5 / 147.5 |
| [Redis](evidence/wf22/redis-b/summary.md) | 52.8 / 52.8 | 19.5 / 194.8 | 2.5 / 248.1 |
| [SQLite](evidence/wf22/sqlite-b/summary.md) | 136.1 / 136.1 | 57.0 / 569.7 | 9.6 / 955.0 |

Longer runs amortize activation costs. Real handlers add their own latency.
At 200 live offers/s the original C screen fell behind on every provider.
At **four total offers/s** for one hour, `26bbde78` PostgreSQL and Redis
each drained 7,200 ordinary jobs and 7,200 two-step workflows (2 workflows/s
and 4 steps/s averaged over the offered hour). Mixed offer-to-completion
p99 was 766 ms and 2,065 ms respectively. The older harness lacked the
later per-job return check. This was a low-rate screen, not peak capacity.

## v0.4.1 reliability work

1. **SQLite writer contention.** Earlier PostgreSQL and Redis soaks passed
   96/96 restart cycles (84,154 and 84,748 pairs). SQLite closed 82 cycles
   (72,869 pairs), then ordinary offer 73,682 failed at `BEGIN IMMEDIATE`
   with `transient_conflict_exhausted`. See the [failure ledger](evidence/workflows-post-base/sqlite-soak-failure-7990cf4b.json).
   The original lock owner is unknown. Use `eng/bench-compare/wf-sqlite-writer.py`
   on a fresh diagnostic database, matching inode, PID and start ticks. Do
   not trigger host maintenance, mask failures with retries or relax deadlines.
2. **Admission and authority.** [The later SQLite hour](evidence/workflows-post-base/sqlite-mixed-hour-a4ffbf87.json)
   drained 14,393 accepted offers but refused seven. An earlier hour observed
   two extra ordinary returns and two authority losses. Run the newer
   `337d41d8` or later driver with scenario C mixed, rate 4, two steps,
   four slots, eight producer calls, 3,600 seconds, 30 s warm-up, 10 ms
   bodies and 180 s drain. Inspect `reconcile.refusalSamples`, worker 1003/1004
   job and attempt IDs, and `wf-mixed-losses.py`. Require 14,400 admissions
   and completions, ≥14,138/14,280 measured in-window, no early calls,
   identity gaps, repeated returns or unresolved outcomes. Apply `wf-mixed-hour.jq`.
3. **SQLite reads and layout.** Retest the 10,000-step limit and one-second
   metadata budget across natural maintenance windows. Check primary-key
   locality against point reads, checkpoint writes, replay and retention.
   One instrumented repeat at 780 ms is not a reliability guarantee.
4. **Crash and operator safety.** The earlier [before-cut](evidence/workflows-post-base/wf43-before-67d6b2e4.json)
   and [partial-group restart](evidence/workflows-post-base/wf43-group-restart-67d6b2e4.json)
   profiles passed 138/138 each. [Branch refusals](evidence/workflows-post-base/wf43-branches-67d6b2e4.json)
   passed 144/144 including 27 denials. Keep the original [failed checkpoint capture](evidence/workflows-post-base/wf43-stock-67d6b2e4.json):
   Inertia included known optional nulls omitted by HTTP. Recheck the new
   feed with separate `WF43_CUT=checkpoint`, `before` and `nonidempotent`
   evidence directories. Expect payment calls/effects 1/1, 2/1, 2/2;
   one saved charge in every case. A payment provider must honor the key.

## v0.4.2 performance work

Use a quiet, disk-backed reference host. Record CPU, memory, disk, durability,
runtime, commit, settings and control rates before tuning. Serialize via
`/tmp/runwick-bench.lock`; keep default and tuned settings separate.
Run `bash eng/bench-compare/wf22.sh postgres b 5 --evidence "$out/pg-b"`
with fresh directories for each store. Use seven confirmation pairs for
release or suspected regressions. Use the same identity-aware harness on
both builds; never include failed or incomplete pairs. Redis command counts
include Lua-internal operations, not network round trips.

- A/B: compare ordinary job regression against `v0.3.0`; target one-step
  throughput ≥75% of job drain and multi-step committed steps/s ≥ jobs/s.
- C: find a sustainable rate by sweeping upward. Confirm with
  `WF22_RATE=<rate>` and `wf22.sh <store> c 3 --sustained` (300 s warm-up
  plus 900 s measured per arm). Require full admission, stable queues,
  ≥99% in-window completion, drain and exact persisted identities.
- D–G: remeasure 1k/100k parked wake latency, archived replay, 20-viewer
  reads, and two-worker overload recovery. PostgreSQL D previously rose
  59% vs 20% allowed. Recheck viewer p95 ≤250 ms and p99 ≤1 s. Verify
  OBS-11 telemetry throughput ≥90% and the minimum lease margin on the
  reference host; shared-host Redis measured 0.884 with enforcement off.

## Remaining qualification

- One commit: unfiltered Debug and Release, all nine assemblies and selection
  gates, including ordinary jobs. Preserve failures and explain every skip.
  Run 100 race seeds, PostgreSQL 16/17/18, Redis 8.2 AOF-always and Windows
  and macOS SQLite. For outage tests let the fixture own PostgreSQL.
- On the same build run `bash eng/bench-compare/wf-soak.sh <store> <new-dir>`
  for all stores. Require ≥86,400 seconds, 96 closed epochs, correct live
  bindings, worker logs, canaries, interventions, persisted history, pending
  IDs, pruning and zero replayed effects. Use `wf-soak.jq`, `wf-soak-workers.py`
  and `wf-soak-canaries.py` together. A quick profile cannot qualify.
- Finish WF11 fault cuts, WF14 visibility/timing, WF16/18 operator and
  accessibility checks, WF32–41 inside WF43: older-generation and unsafe cuts,
  compensation interruption, changed bulk filters, equal-time winners,
  last-member expiry, comparison retention and keyboard traversal. Preserve
  the original traced WebKit failure. Check dashboard zoom and actual assistive
  technology separately. Inertia.Net 1.13.8, SSR port and animations are in place.
- Update the report and owner decision with exact build and feed hashes,
  results, remaining risks and links. Any confirmed lost committed effect,
  unauthorized write or corruption takes priority over throughput.
