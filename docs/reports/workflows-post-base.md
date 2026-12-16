# Workflows post-base review — 15 December 2026

**Production qualification: no-go.** The [v0.4.0 handoff](workflows-after-v0.4.0.md)
separates the alpha release from these production gates.
The [B8 handoff](workflows-base.md) is frozen at
`750d38a1d7ec1bc5d60e6e0bd3e508fb3ae3ea92`. The B and C performance gates failed on
every store. Both original one-hour mixed rounds failed admission.
On the default-admission follow-up PostgreSQL and Redis drained every
offer, but SQLite failed admission and ordinary-job safety. The three
[original soaks](#mixed-fault-soak) stopped early. The [candidate
soak](#candidate-7990cf4b-release-and-soak-checkpoint) failed on SQLite
during epoch 83; PostgreSQL and Redis passed all 96 epochs. Ordinary-job
controls, reference-host confirmation and a single qualified candidate
are still outstanding. The evidence below covers development builds.

## SQLite combined-layout candidate `67d6b2e4`

The migration and management query diff in `67d6b2e4406121b8399a7bc3b721c10e2714515f`
matches the [combined trial](evidence/workflows-post-base/sqlite-dual-offcpu-926fdc41.json)
byte for byte. The uninstrumented Release selection passed **73/73**
on its first invocation (exit 0, no skips): 21 management, 17 transaction,
15 resolution, 13 lifecycle, three store-data, three deadline and the
10,000-step limit (57.826 s overall). Coverage includes duplicate logical
IDs with changed sort keys, ordering, both revision-4 upgrade variants,
chunked retention and the replay grouping plan. Six artifact hashes
verified; the tested source and test diff matched the checkout. TRX
SHA-256 `c6d468235a2330ca69829ebfb1c40c8d3bda2539dcf4132deecb28fbbb0e8bca`.

Recreate development databases built with earlier unreleased revision 5.
At 22:40:06 UTC a separate integrated run was queued for this revision
behind the SQLite identity hour and three earlier matrices. All 22
source hashes matched the commit. The waiter held the 15 expected
predecessor process descriptors, and both callback and binding observers
held descriptors for the new driver. The frozen selection checker matches
this revision, including the ordering and step-limit gates. Receipt
SHA-256 `93445e93f668b1c0c1e0ff3f748082d6f4585d5835b5ad1bc424ea8e5a4dcb29`.
The nine Release assemblies and 21 selection checks must pass before
the three fresh 24-hour soaks start. Queue verification establishes
neither a test result nor a live store binding.

The [private package manifest](evidence/workflows-post-base/packages-67d6b2e4.sha256)
contains 13 consumer packages and 13 symbol packages. Both feed modes
produced identical manifests from the detached build and retained copy.
The 26-file manifest SHA-256 is
`251e92368a183a91202f1205a085cf43da1cfd47c71befe98d351e74faec414a`.

## Dashboard adapter `6a77bbb8`

The dashboard, sample host, tests and docs site moved to Inertia.Net
1.13.8. The NuGet repository signature verified. The three solution
lockfiles changed only for Inertia.Net and matched NuGet's content
hash. The sample host's Debug and Release adapter DLLs matched the
package's `net10.0` assembly, SHA-256
`432306049048d59faf59287eca4effaa97727f68053352b47a51df36c4bf6cf4`.

The Debug host mapped that DLL in both Chromium runs on private SQLite.
Smoke passed, including navigation, cancellation and reveal. All 24
workflow checks passed with no CSP violations, dialogs or page errors.
Smoke and workflow output SHA-256, respectively:
`13ed66be4fe8086e0214385283b5cb6d6dc47fe34bdcc685e160716779846712`,
`53605971cfc8ff511030970affdc7e6d501efe2d3d3f9e671e59aa38ba8498ee`.

Locked restore and the Release sample build passed. The first Release
dashboard test invocation hit the harness's 120-second limit after
discovery and left no TRX. It contributes no test passes. The three
queued Release matrices and the running soak predate the adapter update.

After confirming the test process had exited, the dashboard suite ran
with `--no-restore --no-build` and exited 0: **144 passed, 0 failed,
0 skipped**. This is one suite, including eight mount-isolation cases
and 23 delivery cases. Test names explicitly identified PostgreSQL in
31 results, SQLite in 32 and Redis in 32. All three dashboard selection
checks passed on that TRX. The eight result artifacts and four source
and lockfile hashes verified. TRX SHA-256:
`d34d8382c6a02e18370e86f2465db635a11c99d71fd1ac90e6c11d4e2834319f`.

The docs site's first custom-port check returned client-only HTML:
the bundle had baked in port 13715. An unversioned Inertia request
returned 409. After a TypeScript error in the first edit, `530b5418`
passed the production build and read the port at runtime. On port
49573 the renderer supplied the dashboard article with `1.13.8` in
the body. Both HTML and the Inertia request using the initial page's
asset version returned 200; JSON identified `Docs/Show`, slug `dashboard`.

## SQLite whole-run step retrieval `926fdc41`

The [failed phase capture](evidence/workflows-post-base/sqlite-phases-5cd61989.json)
on `5cd61989` stopped while reading steps. SQLite stores this table by
`(run_id, step_id)` without a rowid. Step IDs are hashes, so reading
the ordinal index and looking up the rest of each row can repeatedly
visit the same table pages in scattered order. The earlier synthetic
fixture used sequential IDs and did not model that access pattern.

A separate fixture inserted 10,000 hashed IDs in ordinal order, with
5,000 tied ordinal pairs and 100 rows for another run. On SQLite
3.45.1 with 4 KiB pages and `cache_size=-2000`, the original metadata
query made 4,279 database `pread64` calls (974 distinct full pages).
`ORDER BY +ordinal, step_id` used a primary-key range and temporary
sort, making 724 calls (723 distinct full pages). `NOT INDEXED` still
used the ordinal index. All three ordered full-row digests matched.
The 13-file experiment manifest SHA-256 is
`6c4f8f45977e3a389f3432635b9b22b101f77151d1c20861886b09ec7989e4c6`.

The implementation instead requests `ORDER BY step_id` and sorts the
existing list in place by ordinal and then step ID. The one-second
snapshot budget includes the sort. Paged reads still use the ordinal
index and limit. Database read calls do not measure physical cache
misses or establish the cause of the timeout. All previously queued
Release matrices predate this change.

Using the bundled Linux SQLite 3.53.3 library on a copy of the same
fixture, the revised query used the primary key without a temporary
sort. Database `pread64` calls fell from 4,279 to 724 (83.1%). The
traces contained 3,304 repeated full-page reads before and zero after.
Both counts include one 16-byte header read. A Python sort of the
ASCII IDs reproduced the original ordered full-row hash. The ten
native experiment artifacts verified against manifest SHA-256
`cc9fad0acac5d42c995f29061d359bf6903d85cfc72ddc99fd8d316820666870`.

The separate .NET Release selection passed **28/28**: 21 management,
three store-data, three deadline and one step-limit test. The new
store-data test verified all five projections with tied ordinals and
IDs whose storage order differs from display order. The 10,000-step
test took 63.734 s overall. The tested patch on `642b6d86` matched
the product and test diff in `926fdc41` byte for byte. TRX SHA-256:
`8f5929b4e95857247eef705de6c2c6c3b8dcdf76b93b5251beec0a166f67e032`.
This selection did not exercise the paired natural-maintenance read.

The SQLite provider TRX check now requires exactly one passing result
under each fully qualified name for the ordering and 10,000-step
cases. An extra pass cannot mask a failure. The scheduled Windows and
macOS first-proof-only lane runs a different selection. The frozen
checkers for `313d5418`, `aab2032d` and `5cd61989` each matched their
own Git revision; those queues cannot establish the new ordering proof.
All 14 offline checker cases behaved as expected. A synthetic composite
and the first-proof-only selection passed. For each required result,
the checker rejected omission, failure, skip, duplicate pass, mixed
failure/pass and a substring lookalike. The composite replaced 25
overlapping results, including the original timeout, so it is only a
checker fixture. All 19 artifacts matched manifest SHA-256
`a92da088b8bd483740f1fb2a7555249f7d44f16c6ae9143e4f11b96ff38c2d7d`.

The [instrumented `926fdc41` diagnostic](evidence/workflows-post-base/sqlite-phases-926fdc41.json)
**failed in the steps query** on 15 December. The independent
observer bound to the launcher, and its exit watcher held the matching
process descriptor. The measured steps phase includes the managed sort.
All 20 launch manifest entries verified; manifest SHA-256
`b448a718eaf708dd8ad75b380c89a0c1f0a6a3ad13f4981820c49c5d5a484286`.
The test, launcher and callback all recorded exit 1. No retry ran.
The read-only witness matched the same completed run on both reads.
The initial read passed in 165.025 ms including the assertion. The
repeat began 377.570 ms after the 17:17:05.171336 UTC kernel journal
entry and failed with `statement_timeout` / SQLite error 9 inside
`SqliteDataRecord.Read`, before the managed sort, attempts or waits.

| Measured interval (ms) | Initial | Repeat |
|---|---:|---:|
| Steps | 48.371 | 1,015.254 (interrupted) |
| Callback wall | 153.426 | 1,018.389 |
| Reader-thread CPU | 152.390 | 151.340 |

The change reduced repeated reads in the offline fixture but did not
prevent this timeout. The 867.049 ms gap between wall and CPU time
cannot be attributed to I/O or scheduling from this capture alone.

The [detached off-CPU diagnostic](evidence/workflows-post-base/sqlite-offcpu-926fdc41.json)
on `926fdc41` added Linux `/proc/thread-self`
`schedstat` and `io` snapshots immediately outside each callback and
records the native thread ID. The six pre-launch file hashes verified
against manifest SHA-256
`e58ef6d78f07d6940810bd9d88503bd3199fda3383ca4817a3e7859d256772c9`.
The 20:13 UTC launch left maintenance and the one-second deadline
unchanged. An independent observer verified the completed run ID before
the 20:17:04.978302 UTC kernel event. Both reads used native TID 2453518.
The repeat started 521.251 ms after the journal entry. It failed in
`SqliteDataRecord.Read` during steps (`statement_timeout`, SQLite 9).
Test and launcher exited 1, witness and sampler exited 0, and all 32
manifest entries verified. No retry ran.

| Reader measurement | Initial | Repeat |
|---|---:|---:|
| Callback wall (ms) | 139.102 | 1,068.988 |
| Thread CPU (ms) | 138.161 | 255.842 |
| Runnable queue delay (ms) | 0.062 | 47.247 |
| Extra time bracketed by outer samples (ms) | 0.865 | 0.374 |
| Storage reads charged to thread (bytes) | 0 | 2,220,032 |

Runnable queue delay accounts for only a small part of the 813.147 ms
wall-minus-CPU gap. Of 166 samples, 161 fell wholly inside the repeat
callback. In 90, the sampler observed uninterruptible sleep (`D`),
`folio_wait_bit_common` and `pread64` on the witnessed database inode
together; 89 fell wholly inside steps. This implicates file-page waits.
The fields were read sequentially, with gaps up to 29.939 ms between
samples. Counts are not time shares. Thread I/O counters include the
instrumentation and are not file-specific. These measurements do not
isolate device latency, prove the maintenance event caused the failure,
or attribute the earlier uninstrumented timeout.

### Bounded read-path experiments

The [cache and locality screens](evidence/workflows-post-base/sqlite-read-locality.json)
used disposable WAL databases. A larger private reader cache helped
only while the database was unchanged. With bundled SQLite 3.53.3,
the hashed 10,000-step projection had 721 repeat page-cache misses
at `cache_size=-2000` and zero at `-12288`. After a second connection
committed an unrelated change, **both had 725 misses**. The sentinel
changed from 0 to 1 and every step-row digest matched.

On the separate sequential-ID fixture with 10,000 steps and 10,000
attempts, SQLite 3.45.1 showed the same limitation. With the synthetic
attempt-order index removed, `-8192` and `-12288` reduced immediate
repeat read syscalls from 1,096 to two. After the other writer committed,
all four cache sizes recorded 1,097. All storage `read_bytes` deltas
were zero. These counters do not measure cold-storage latency. The
reader cache default stays unchanged.

A detached trial swaps the roles of the two step B-trees: the table
uses `(run_id, ordinal, step_id)` and the unique index enforces
`(run_id, step_id)`. Whole reads use page order directly. In a fixture
with 10,000 hashed IDs, 5,000 ordinal ties, 100 other-run steps and
interleaved attempts, the median absolute leaf-page jump in `dbstat`
path order fell from 423 pages to two. Forward jumps of 1–8 pages
rose from 2.95% to 99.84%. The table plus its index used 930 pages
instead of 982. Both whole-read plans used their primary keys and
produced the same ordered projection digest. A conflicting upsert
preserved the original ordinal. Point reads now need the secondary
index. This experiment measures file layout, not physical device
seeks, write throughput or the one-second deadline.

On the detached trial, the uninstrumented Release selection passed
**6/6**, exit 0: all-projection ordering, keyset page plans, both
revision-4 upgrade variants, pending-checkpoint rollback and the
10,000-step limit (52.525 s overall). All five artifact hashes verified.
TRX SHA-256 `5de0a1357105590fbb36a0c7b9d39829a9643ed85e7766081e18440d390e2420`.

The separate instrumented Release build for the 21:13 UTC diagnostic
verified all seven pre-launch hashes, including the migration. The
detached trial patch matches the hash in the locality record. A
ten-file manifest pins the launcher, independent observer, sampler,
analyzer, patch files and receipts (SHA-256
`611373465e23fcced3734fdf2be05b29ec7df90ce8f3332fb6a8bb37a804f2a4`).
The diagnostic retains the one-second snapshot deadline and requires
the same completed workflow ID in both reads and the independent witness.

**The [clustered-step repeat](evidence/workflows-post-base/sqlite-cluster-offcpu-926fdc41.json)
still timed out.** The initial callback passed in 142.663 ms. The
repeat began 479.133 ms after the 21:17:04.993816 UTC kernel entry.
Steps finished in 420.376 ms. Attempts ran for 592.900 ms before
`SqliteDataRecord.Read` was interrupted (error 9, `statement_timeout`).
Callback wall time was 1,019.591 ms, thread CPU 289.633 ms, runnable
delay 48.005 ms and reads charged to the thread 8,830,976 bytes.
Both reads used TID 2605833 and matched the completed run witness.
Of 186 in-callback samples, 72 combined state `D`, a file-page wait
and a database-inode `pread64`: one in attributes, 43 in steps and
28 in attempts. Different hourly events do not establish a speedup.
Test and launcher exited 1, both observers exited 0, and 33 manifest
files verified. The step-only trial remains detached.

The [attempt-layout screen](evidence/workflows-post-base/sqlite-attempt-locality.json)
kept steps clustered in both arms. Storing attempts in `(run_id,
started_at, step_id, attempt)` order reduced the median absolute
attempt leaf-page jump from 405 to three. Both global sorts needed
a temporary B-tree, but the actual `WHERE run_id = ?` projection
avoided that sort with the new key. The 10,000 ordered rows matched
exactly by hash. A unique `(run_id, step_id, attempt)` index rejected
a duplicate with a different timestamp and covered the replay query.

The cost was 228 additional 4 KiB pages (1,619 → 1,847 total for
both tables and their indexes). In 1,010 transactions of ten pairs,
WAL frames were 38,939 → 38,499 with auto-checkpointing disabled
on the disposable copies. This does not measure normal commit latency.
The next detached diagnostic changes only the attempt keys relative
to the step-only layout. Its uninstrumented trial patch SHA-256 is
`9c80d60fbe1572c17ec92b7762a78752aa2a0727261f06c2094bc5d494265b78`.
For the 22:13 UTC diagnostic, all seven pre-launch hashes and ten
observer-plan entries verified. Plan SHA-256:
`85308d16369c981ebaaff09f16f2ee09fe92e637d6ab55b113634c1bf3e38bf9`.

The [combined-layout diagnostic](evidence/workflows-post-base/sqlite-dual-offcpu-926fdc41.json)
passed both 10,000-step reads. The repeat started 469.369 ms after
the 22:17:04.341323 UTC kernel entry. Callback wall time went from
130.548 to 780.249 ms; the repeat spent 663.494 ms reading steps
and 110.064 ms on attempts. The full repeat marker interval was
785.629 ms. The same reader TID 2746894 and independently witnessed
completed run matched both reads. Of 128 in-callback samples, 74 still
showed `D`, a file-page wait and a database `pread64` together. The
test, launcher and observers exited 0; all 33 manifest files verified.
This one instrumented pass under natural maintenance does not establish
a reliable upper bound, invalidate the earlier failures or address
the SQLite soak's separate writer contention.

## SQLite snapshot deadlines `5cd61989`

On detached `aab2032d`, cancelling the snapshot deadline between
`SELECT 1` and a 10,000-row recursive query returned a result instead
of throwing `SQLITE_INTERRUPT`. The original timer fired while no
statement was running. `5cd61989` adds a snapshot-scoped progress
handler and checks the deadline again after mapping. The management
budget remains one second.

The Release regression failed before the patch. Afterward all four
deadline and WAL cases passed, including stopping the recursive query
early, reusing the connection and rejecting a late mapped result.
The isolated 10,000-step test passed in 43.580 s on the same build.
All 11 source, log, exit and TRX hashes matched. The workflow CI
selection checker rejected each of three synthetic deadline-test
omissions. TRX SHA-256, in execution order:

- Baseline failure: `f1d76ecb18059a9a2ef51272fc60c204b6ebff91a7f772dde80a05ce1f72c7d5`
- Deadline/WAL: `975e5f3ccf6382b4071b1ad9f275e35f545eccedea01bae7e0b943870614e70e`
- Step limit: `d87b47aed4685b004be4ee15135a3f7049a67b9182f361b6b6cb2479687580c8`

This fixes a missed interrupt. The original `7990cf4b` failure was
an interrupt **inside** a query and remains unexplained. The earlier
queued builds and packed drills predate this change.

The `5cd619897f3fdbf7b23ecc8241b87c8a2a50f0c3` qualification queued
at 14:15:06 UTC on 15 December, behind the entire `aab2032d` run.
All 15 recorded process start times and dependency descriptors matched.
The frozen TRX checker matched the candidate byte for byte. Nine
unfiltered Release assemblies and 21 selection checks must pass before
its three-store soak starts. Queue receipt SHA-256:
`3f021c29fb7838f2d43c9f964371b1df34a84ba48a602e2ea87778f1f45878cd`.

The separate clean pack exited zero. All 13 packages and 13 symbol
packages carried the full candidate revision and matched the retained
[feed hashes](evidence/workflows-post-base/packages-5cd61989.sha256).

For a complete isolated feed, verify both files for each package
before and after the drill. Keep the output outside the feed:

```bash
revision=5cd619897f3fdbf7b23ecc8241b87c8a2a50f0c3
python3 eng/evidence/workflow-feed.py --with-symbols "$revision" artifacts/packages > actual.sha256 &&
  cmp docs/reports/evidence/workflows-post-base/packages-5cd61989.sha256 actual.sha256
```

The original before-checkpoint launcher counted `*.nupkg` and expected
26 matches. That pattern selects only the 13 consumer archives. The
other 13 end in `.snupkg`. `--with-symbols` checks each package name
from the graph against both extensions, requires its DLL or PDB and
rejects unrelated entries. The default consumer-only manifest remains
appropriate for feeds without symbols.

Offline, strict output matched the pinned 26 rows byte for byte.
Both default-mode baselines emitted 13 rows. Nine altered feeds were
rejected, including a consumer renamed as a symbol package, a missing
PDB and a symbol archive from the wrong revision. Results SHA-256:
`b5a64fdb477daf1e27923f502fad3137b7fb748f91991a4c1fa0abf0cf01deae`.

The corrected before-checkpoint launcher queued at 15:07:11 UTC.
Its verified pidfd chain was `1638308 → 1629402 → 1444704` (corrected
launcher, original launcher, SQLite diagnostic). It requires the exact
package-count abort, no previous checkout or drill artifacts and a
diagnostic exit receipt. Neither launcher had run a drill at this
checkpoint. Original and corrected launcher SHA-256:
`034a0c7eaca18460b0c0ef5523e47a1d157fd72a2519e10c24c146ffc6a85e6d`,
`a9585cab905376acdf145e2f2706d057c12347ce49ce7763731ecb8a433e0c6c`.

## Attempt usage reader `aab2032d`

On detached `313d5418`, duplicate `cpuUs` fields threw `ArgumentException`
instead of returning absent usage. The [regression tests](../../tests/Runwick.Core.Tests/ResourceUsageJsonTests.cs)
passed 6/7 before and 7/7 after switching to a read-only JSON document
that rejects duplicates. SQLite attempt usage passed 2/2 and workflow
telemetry safety passed 11/11 with the patch. The first disposable
probe build failed on an xUnit import before any test ran.

After 1,000 warm-up reads, 10,000 decodes of one usage record allocated
22,400,000 bytes before and 2,080,000 after. Single-run times were
80.033 and 60.783 ms. This isolates decoding, not the database read;
it does not explain the SQLite timeout. All nine source and patch
hashes matched. Regression TRX SHA-256 before and after:
`f6568cabc8a1f1fdb31d9c8cb1b8cc7d7c7bc234c5fd95d5393a41fefda33ddd`,
`8da319e381e979a2afd687c03ca47b0ce121a0a02d13f43cc28d6d479c284538`.
The queued `313d5418` matrix predates this change.

On `aab2032d`, the isolated SQLite Release step-limit diagnostic passed
once with a peer holding `BEGIN IMMEDIATE`. The one-second metadata
read returned 10,000 steps and 10,000 attempts in 172.242 ms. All
10,000 attempts had non-null usage. The peer was still holding the
writer at assertion exit (178.482 ms) and replied at 4,002.579 ms.
This confirms usage survived the reader change at the step limit.
The original suite timeout remains unresolved. All six artifact hashes
matched; TRX SHA-256
`4e6ec898ed62c4debfa80ec9c13a481d53fb9add83e18f9580b6fc5430c987b6`.

The clean pack exited zero. All 13 NuGet packages and 13 symbol packages
carried the full `aab2032d` revision and matched the retained
[feed manifest](evidence/workflows-post-base/packages-aab2032d.sha256).
The WF43 harness scripts matched `90862f20` byte for byte.

Qualification for `aab2032d9363f6a113ae511feabdd9602669efba` was
queued on 15 December. All 11 process identities matched the waiter's
open process descriptors for the earlier soak, SQLite identity hour
and `313d5418` Release matrix. The new queue requires nine successful
Release assemblies and 21 selection checks before starting the three
24-hour soaks on that revision. No results yet. Queue receipt SHA-256:
`09aaf828c968583af4cad00c6a40c130f21ac5c3d0389c4972db8b98ee3c2e2b`.

Before execution, the external soak verifier was corrected to account
for `WorkflowBench` redacting connection arguments and `Stage2Mode`
deleting the SQLite directory at disposal. It requires a live workload
observation after the first epoch starts, matching the redacted arguments
and either the container's loopback port or the open SQLite file.
Six valid synthetic observations passed (including equivalent timestamp
offsets) and 49 invalid cases failed. Offline results SHA-256:
`97acb272eb71fb8c48cbca0e2bf74e1cc8c0849af7b5e3b2092591fd675a1d75`.
These checks do not prove live capture. A copied observation alone
is insufficient: each final verifier must exit zero.

The observer's process descriptor matched the `aab2032d` driver.
A read-only compatibility check against `7990cf4b` identified one
workload per store, confirmed redaction and a closed first epoch,
matched PostgreSQL and Redis loopback ports to Docker, and identified
the open SQLite database. It produced no witnesses for `aab2032d`.
Observer SHA-256:
`7973100601b422fd01b12bd65fdc6606c17e5f5d7a722173ca6aafcb20da1dca`.

## Integrated retention candidate `313d5418`

The [integrated Release checks](evidence/workflows-post-base/integrated-313d5418.json)
used an unmodified checkout with all three cleanup fixes. The first
contract invocation exited 1: SQLite passed 12, PostgreSQL passed 10,
and Redis rejected the server profile (`aof-load-truncated=yes`) in
all ten Redis cases. With that setting corrected to `no`, the exact
ten rejected cases passed against the unchanged contract DLL. The
Redis workflow expiry rollover regression also passed with analyzers
enabled. This covers 32 distinct contract cases across two invocations.

The fresh WF43 checkpoint drill passed 130 gates (four shared and
42 per store). All 13 packages and 13 symbol packages matched the
retained feed and full source revision. CLI, HTTP and dashboard
comparison checks passed for all three identities on every store.
The traces recorded 934 network calls, all loopback, with no DNS.
The full matrix and soak below belong to the earlier candidate.

The nine-assembly Release matrix for `313d5418` (tree
`9c89d6be3783ea4ddb572de80854b99b8b388df2`) was queued at 12:02:55 UTC
on 15 December, after the `7990cf4b` soak and `a4ffbf87` SQLite
identity hour in execution order. The first runner used relative test
paths from the queue directory rather than the detached checkout.
It was superseded at 12:12:36 UTC while waiting for dependencies.
Exit 4 was a queue setup failure: restore and build had no exit codes,
the test map was empty and no TRX was produced.

The replacement queue started waiting at 12:24:50 UTC. Both test
branches use absolute paths under the detached checkout and the SDK
check runs under `global.json`. Queue receipt SHA-256:
`0d8068e341d0503a042f3a6dc42c84eb77331630e81c59985c176941539ba8c0`.

The replacement runner's first two closed assemblies were Core
**616 passed, one failed** (exit 1) and Contract **571 passed, three
skipped** (exit 0). Both TRX hashes match `test-times.tsv`:
`367cf11bd7e31cbeef06f25e8c89e00a9cae42658d632dc69e90a789917b36f2`
and `68d5edb1a82f87f25486c7a7ff56af58352e7ac4197e974833f31a757ca8fddb`.

Core failed `Each_workflow_alert_fires_on_its_fixture_and_clears_when_it_ends`
before the rules were evaluated. The Docker fallback pulled Prometheus
v3.5.0, then `promtool` reported `stat workflow-alerts.test.yml:
permission denied`. The private checkout used mode 0700 directories
and 0600 files. The test source, fixture and rules are byte-identical
on `313d5418`, `aab2032d`, `5cd61989` and `67d6b2e4`. The original
Core failure remains part of the unfiltered result.

The full `313d5418` matrix closed on 16 December at 01:46:17 UTC
with exit 1: **2,842 passed, one failed, nine skipped**. All eight
non-Core assemblies and 21/21 workflow selection checks passed. All nine
original TRX digests matched `test-times.tsv`; the diagnostic SQLite
copy is not a tenth assembly. The step-limit test passed in 53.841 s.
All 12,949 manifest entries verified after exit (manifest SHA-256
`b256379869042e705dba8ae05da6466aac79f0112c45d804e403e41cce9bbdae`).

On a new private `313d5418` checkout, the test-only Docker fix passed
**2/2** Release alert tests (exit 0). The logged invocation mounted
only the staged fixture and rules read-only, with their original
relative paths. Checkout modes and hashes were unchanged. The applied
patch and source diff matched (`35d7961f3d66112e57475cdc1a0f931c47eaba359d6add96f7bac5c938be62d2`).
TRX SHA-256 `19ec85b46693fcc734ba6875344a24b7d12e4e5316e8c2c61f3add338e14ecff`.

The original image (`prom/prometheus@sha256:63805ebb8d2b3920190daf1cb14a60871b16fd38bed42b857a3182bc621f4996`)
reproduced the denial as `nobody` on a disposable private copy.
Its own `promtool` 3.5.0 passed the same fixture locally and rejected
malformed rules. At 00:32:45 UTC on 16 December the verified binary
(`e59210d5474e2c811a4460fb1593d708b94d58107ae62e9d44e88029bb7e5805`)
was linked at `/root/.dotnet/promtool` on the existing PATH of the
three queued runners. Their frozen tests prefer local `promtool`.
This is a prerequisite change, not a result for those assemblies.
The durable `promtool-3.5.0/local-path.json` receipt records the
runner start ticks (SHA-256 `651df54a3d5efe5c7e29cbeb5696b7fc7f29c8b8f5021a6261c5c001c3439a41`).

The SQLite identity-hour plan (`5986b2e70db711194bc1f2d61faa427dc19acebe5940d218877293e2f329504e`)
matches all ten pinned source hashes at `a4ffbf87`. Its workload tree
(`2719313c`) matches `313d5418`, but its SQLite tree (`8f9d1958`)
matches `7990cf4b`. The integrated SQLite tree (`0ad1911d`) includes
the retention correction. This hour diagnoses handler returns on the
earlier provider; it cannot qualify the integrated provider.

### SQLite identity-aware mixed hour `a4ffbf87`

The [15 December result](evidence/workflows-post-base/sqlite-mixed-hour-a4ffbf87.json)
**failed admission**. At four offers per second, three ordinary jobs
and four workflows were refused with `local_capacity_exceeded`.
All 14,393 accepted offers drained. Of 14,280 measured offers, 14,272
completed in the window (99.944%). One accepted offer finished after
the window. There were no early calls, unknown outcomes or skipped offers.

All 7,197 accepted ordinary jobs finished with one persisted execution
and one handler return per identity. All 7,196 accepted workflows
completed with 14,392 committed steps. The loss checker found no
authority losses or return mismatches. The earlier repeated returns
did not recur here. The mixed arm requires `accepted == offers.Scheduled.Count`
in `WorkflowBench.cs:1026`, so these seven refusals also fail `safety.pass`.
The workload exited 3; runner, launcher and both independent hour gates
(`c0b66de3` and the current single-document checker) exited 1.

All ten source and 12 binary hashes matched. The post-exit manifest
check matched 56/57 files. The first line of `logs/launcher.log` matches
its expected digest; the second records the launcher exit at 23:34:30 UTC.
The `313d5418` replacement runner acquired the lock at 23:34:31 UTC.

## Candidate `7990cf4b`: Release and soak checkpoint

The resumed, unfiltered Release matrix finished at 23:04 UTC on
14 December. The runner verified 73/73 existing build files. All nine
[TRX hashes](evidence/workflows-post-base/selected-runs.json) matched
the progress log. **The suite exited 1** because of the SQLite timeout,
even though all 21 `f6613940` selection checks passed.

| Assembly | Passed | Failed | Skipped |
|---|---:|---:|---:|
| Core | 617 | 0 | 0 |
| Contract | 567 | 0 | 3 |
| PostgreSQL (harness-owned) | 561 | 0 | 2 |
| SQLite | 303 | 1 | 1 |
| Redis | 399 | 0 | 1 |
| ASP.NET Core | 92 | 0 | 0 |
| CLI | 60 | 0 | 0 |
| Outbox | 93 | 0 | 2 |
| Dashboard | 144 | 0 | 0 |
| Total | 2,836 | 1 | 9 |

The original Release Contract TRX also passed the newer `8eadd34b`
selection gate for each store. Independent enumeration found exactly
one passing row with a duration for each of 21 race and nine schedule
policy combinations. These 30 rows are included in the 567 Contract
passes. This was an offline check, not a rerun of the race fixture
with the later `fcff0ee2` deadline fix.

Skips were the three telemetry overhead profiles, three million-run
fixtures, PostgreSQL pool desynchronization and two SQLite Outbox
drain benchmarks.

SQLite's WF01 step-limit test reached `WorkflowContractTests.cs:402`.
The limit error and exactly 10,000 body calls had already been asserted.
The final persisted-count check failed while reading metadata: SQLite
interrupted a query under the one-second management budget and
`SqRunner.ReadAsync` reported `statement_timeout`. The failed read
neither verifies the stored count nor shows an extra body execution.
The same test passed in isolation in 67.179 seconds, including the
persisted count. The 235-file Release output copy matched the original
SHA-256 manifest. The ten-minute result wait and one-second metadata
budget were unchanged. This separate `sqlite-limit-7990cf4b` TRX
does not replace the matrix failure or establish its cause.

The original SQLite TRX places the final five seconds of the failed
test entirely inside the `rated` first-proof test. In a separate
combined Release selection, all five tests passed and all 235 copied
files matched before and after. All four first-proof profiles overlapped
the step-limit test, but `rated` ended 23.707 s before it finished and
the last profile (`ahead`) ended 6.497 s before it finished. The run
therefore missed the original overlap near the final metadata read.
TRX timestamps describe test lifetimes, not query boundaries. The
combined TRX SHA-256 is
`63949de7fc0f860d7ce013544e15cc250bd56a4a625b65f1cdcbdf014dc53a7b`.

The original test ended at 22:17:03.509 UTC. The surrounding Release
host samples at 22:16:56 and 22:17:11 show one-minute loads of 5.21
and 6.40 with over 17 GiB available memory at both points. Neither
sample falls in the final five seconds. The inner trace shows
`SqliteDataRecord.Read` inside `SqTx.Query`, but the optimized frame
points to the start of the projection, not a particular query. The
one-second deadline starts on the reader thread, after dequeue, and
covers the entire snapshot. Queue delay before that callback cannot
by itself consume this budget.

The [host journal timeline](evidence/workflows-post-base/sqlite-hourly-7990cf4b.json)
places the original test end **818.505 ms after** the kernel's
`drop_caches: 1` entry at 22:17:02.690500 UTC on 14 December. This
host runs hourly maintenance at minute 17; the configured scripts
drop the page cache and request filesystem trim. Journal receipt
times do not establish syscall boundaries, the duration of trim, or
the start of the failed metadata read. This is a timing correlation,
not proof that either operation caused the timeout.

The [natural-maintenance diagnostic](evidence/workflows-post-base/sqlite-hourly-7990cf4b.json)
on detached `7990cf4b` **reproduced the timeout** on 15 December,
exit 1, no retry. The initial read returned 10,000 steps in 219.940 ms.
The kernel journal recorded a cache drop at 15:17:05.367517 UTC.
The test observed it at 15:17:05.738982 and began the repeat read
377.835 ms after the journal timestamp. That read failed after
1,120.762 ms with the same `statement_timeout`, SQLite error 9 and
`SqliteDataRecord.Read` → `SqTx.Query` frames as the original failure.
The one-second snapshot budget was unchanged. These stopwatch intervals
include marker and assertion overhead, not just SQL execution.

The test observed scheduled maintenance without initiating it. One
paired observation cannot isolate cache eviction from trim, scheduling
or other host activity, or identify which projection query timed out.
Both production diffs were empty, all four pre/post hashes matched
and the 15-file diagnostic manifest verified. This failure is separate
from the missed interrupt between statements fixed in `5cd61989`.

This is a same-source diagnostic, **not** a rerun of the original
Release binaries. The two SQLite test output trees had the same 235
paths and 216 byte matches. Nine DLLs, their PDBs and the coverage
source mapping differed. The provider DLLs embed different CodeView
paths. Their `.text` bytes from the end of the CLI header to the start
of CLI metadata matched, as did those of the runtime and contracts.
That comparison excludes metadata and does not establish full assembly
equivalence. The test DLL's corresponding region changed as expected.

| Pre-run evidence | SHA-256 |
|---|---|
| Original Release `Runwick.Sqlite.dll` | `1860c24f10ad69a5766c2d7e21edd578682631f669b0613726d49885dacb45a9` |
| Rebuilt `Runwick.Sqlite.dll` | `bd32523ad4177a5510e7b329529d592aafc2f70d252e1b62c3f6fd3252975be8` |
| Both provider byte ranges `[592, 230596)` | `f77a2a41e80f15def5b2ad1060f9227dd6341d4c65047882d9bc576f9baa6e02` |
| Test-only diff | `7395032c549f1c073dfc1f62e0026680d4d46afce9378c15601b37c80aad42df` |
| Diagnostic launcher | `379b6bd59e41015b7cdee260dfeff0e6486cf1cbc989525a168e208ded6b93f7` |
| Four-file pre-run manifest | `9bef91fa13cc3de66d8e95bb43ae9ded2283d42080dfe2a80fc67f7e59ecc5b6` |

The [instrumented follow-up](evidence/workflows-post-base/sqlite-phases-5cd61989.json)
on detached `5cd61989` **failed in the steps query** on 15 December.
The test and launcher both exited 1. No retry was run. It used the
same test change except for the journal window.
The disposable provider records elapsed time for the head, attributes,
steps, attempts and waits, and reader-thread CPU for the **whole**
projection callback. It writes the timing log after the budgeted read
unwinds. Removing the timing calls and indentation changes leaves the
original projection and mapping logic. `SqRunner` is unchanged.

Interpret the last failed phase as the point of interruption, not
necessarily the largest contributor to the deadline. A failure before
or after the callback cannot be assigned to a query. Callback wall time
minus thread CPU does not distinguish disk waits from scheduling.
All six pre-run hashes matched. Instrumentation patch and manifest:
`77464251027d85b51d02e280ba60a5e8dbb87ec2f12d7e2292b9893741faad95`,
`2a4b64b1c2b4461db362f22191e1315814ce5b5033e3e7944f002c1b1df733ce`.

The initial offline analyzer accepted an extra metadata timing outside
the marker windows and two matching but incorrect run IDs. Its revision
requires exactly two metadata records and an independent completed-run
UUID observed between the initial read and the kernel journal entry.
Without that witness the pair remains unverified. A failure before
callback entry has no callback duration. An error between phases can
legitimately have fewer than five completed phases.

The revised analyzer matched **16/16 synthetic expectations**: three
interpretable captures (success, interrupted steps, error after four
phases) and 13 rejected captures. Accepting a capture means its timing
is interpretable, not that the underlying test passed. Analyzer and
synthetic result SHA-256, respectively:
`b0bce3bb5921bfa7668feac0c87db69b67f32df4086282ade58349708de691b4`,
`e841c211721ad06dbcd000ccb6665a70a044049ba6d199f03f05baf8272bfe4d`.

The independent read-only observer matched the apphost's open SQLite
file and found one completed workflow between reads. Both metadata
timings carried that UUID. The initial assertion returned 10,000 steps.
The kernel journal entry was at 16:17:06.155545 UTC, observed by the
test at 16:17:06.509837. The repeat started 356.460 ms after the
journal entry, measured on the monotonic clock.

| Measured interval (ms) | Initial | Repeat |
|---|---:|---:|
| Head | 2.938 | 0.508 |
| Attributes | 0.133 | 1.371 |
| Steps | 68.651 | 1,002.246 (interrupted) |
| Attempts | 84.111 | Not reached |
| Waits | 0.173 | Not reached |
| Entire callback, wall | 158.102 | 1,004.133 |
| Entire callback, reader-thread CPU | 156.042 | 130.277 |

SQLite error 9 arose in `SqliteDataRecord.Read` during the step
projection. The callback's wall time exceeded reader CPU by 873.856 ms.
This narrows the next investigation to step retrieval and mapping,
including off-CPU time. It does not distinguish scheduling from I/O
or establish the query interrupted in the original Release run.
The attempt-order index cannot address this particular interruption.
The 33-file manifest covers the failure, timing records, patches,
observer, independent witness and analyzer.

The synchronized Release diagnostic on `7990cf4b` passed **2/2**.
Only the test harness changed: step 9,500 released the `rated` test,
and the final count assertion waited for worker B to start. At
09:31:06 UTC on 15 December, the read and assertion took 241.1 ms
under the original one-second budget. Both markers fell after worker B
started and before the test observed its run parked. This confirms
overlap with the recovery phase, not the exact work in flight during
the original timeout. The failure remains unexplained. All eight
diagnostic hashes matched; TRX SHA-256
`47383f4c04802b4922de831f49926c7ec9c62d1013bea38a120377324f2d59c0`,
marker log `d2d94c8057f48e77bb1e92e10a41e8adecc07ba033886593135cd1020289e08f`.

In a separate Release diagnostic on `7990cf4b`, a peer acquired
`BEGIN IMMEDIATE` and held the SQLite writer for four seconds. After
the peer confirmed acquisition, the original one-second metadata
read returned 10,000 steps and 10,000 attempts in 163.892 ms. The peer
replied at 4,005.042 ms. The test passed once and all four artifact
hashes matched (TRX `05ed94d11d379ff4cf2244ba070de43b462e6a3d22ab7c33ca22f160cc0fa270`).
The held writer alone did not reproduce the timeout on this WAL snapshot.

A separate Debug fixture on `7990cf4b` expanded one real successful
step and attempt to 10,000 of each, retaining usage JSON. All 12
`ReadRunMetadataAsync` calls returned both counts under the original
one-second budget. Six baseline calls took 178–312 ms. A fixture-only
index on `(run_id, started_at, step_id, attempt)` removed the temporary
sort for attempts; six calls then took 182–401 ms. Both phases used
`runwick_wf_steps_page`. These sequential synthetic reads did not
reproduce the Release timeout or establish a benefit from the index.

The candidate soak acquired the benchmark lock at 22:29:35 UTC.
All three prebuilds exited zero and the drivers launched at 22:31:59 UTC
on 14 December. The frozen wrapper, jq checker, `WorkflowSoak.cs`
and `WorkflowBench.cs` matched Git objects at `7990cf4b` byte for byte.
All three workload processes were live at inspection. The requested
86,400 seconds, 900-second epochs and 1,000-checkpoint canary are
launch settings only. Final ledger, cleanup and pruning results are
still required.

At 22:38 UTC, all three first-worker logs showed `ready`, `disconnected`,
then `prefix 1000 spans 0`. Each replacement logged `ready`. This
confirms progress through the offline signal and paused-state check in
`WorkflowSoak.cs`, not an entire 900-second epoch. No epoch ledger or
final result existed yet. The Release runner was still executing Redis;
the `DEFERRED` marker at 20:28:44 UTC preceded the successful 20:40:34
launch and is not the final run status.

The [first complete epoch](evidence/workflows-post-base/candidate-7990cf4b.json)
matched the frozen per-epoch rules and both worker logs on each store.
Each pair is one ordinary job and one two-step workflow.

| Store | Elapsed seconds | Pairs | Checkpoint spans | Cleanup batches |
|---|---:|---:|---:|---:|
| PostgreSQL | 900.307 | 875 | 1,751 | 44 |
| SQLite | 901.337 | 889 | 1,779 | 45 |
| Redis | 900.124 | 884 | 1,769 | 45 |

Each store refused the stale intervention. No prefix body ran again,
no repeated body was reported and no cleanup batch skipped a lock.
The 134 batches deleted zero rows before the one-hour retention horizon.
This first epoch does not verify final counters, pruning or 24-hour duration.

The second epoch added 877 PostgreSQL, 889 SQLite and 884 Redis pairs.
Both rows per store passed the frozen epoch checks. The replacement
logs matched the second rows, with zero reexecutions. At 30 minutes
the three stores had completed 5,298 pairs with zero cleanup skips.

At 45 minutes the three valid epochs per store totaled 7,917 pairs:
2,617 PostgreSQL, 2,658 SQLite and 2,642 Redis. Epoch three recorded
`control_wait` pressure stops on SQLite (1,151 ms) and Redis (1,132 ms).
The replacement logs still matched the ledger counts, with zero
reexecutions and no prefix replay. No cleanup skips were recorded.

The [first soak hour](evidence/workflows-post-base/candidate-7990cf4b.json)
completed 10,522 pairs across 12 validated epochs. The first four
ledger rows per store matched the recorded prefix hashes and replacement
logs. PostgreSQL completed 3,477 pairs, SQLite 3,535 and Redis 3,510.
There were no reexecutions, prefix replays or lock skips. Across 533
cleanup batches SQLite reported one affected row, PostgreSQL and Redis
zero. This does not yet establish expiration and pruning of the first
canary. A file-event logging error interrupted only the milestone
watcher; its replacement verified epoch four without restarting a store.

At 75 minutes, [epoch five](evidence/workflows-post-base/candidate-7990cf4b.json)
confirmed cleanup activity on every store. PostgreSQL reported 1,103
rows in 44 completed batches, SQLite 1,780 in 45 and Redis 135 in 45.
PostgreSQL also recorded two `skipped_locked` attempts. Both retried
within the permitted bound and neither counted as a completed batch.
The first-hour ledger hashes still matched. All 13,170 pairs across
five epochs per store reconciled without a repeated body or prefix.
Final canary expiration and zero remaining records are still required.

The [90-minute checkpoint](evidence/workflows-post-base/candidate-7990cf4b.json)
records SHA-256 hashes of the first six ledger rows on each store.
All 18 epochs reconciled: PostgreSQL 5,229 pairs, SQLite 5,314 and
Redis 5,280, with no repeated bodies or prefix replays. PostgreSQL
had six locked skips across 264 completed batches, four skips in
epoch six. Its elapsed time exceeded the original 3,948-second
failure point. SQLite and Redis had not yet reached theirs.

At [105 minutes](evidence/workflows-post-base/candidate-7990cf4b.json)
SQLite reached 6,304 seconds, 171 seconds beyond the earlier write-lock
failure. The seventh worker logs matched 875 PostgreSQL, 890 SQLite
and 884 Redis pairs. PostgreSQL recorded one more locked cleanup skip.
All 18,472 pairs through epoch seven reconciled without reexecution.
Crossing the earlier failure time does not establish a locking fix.

At [two hours](evidence/workflows-post-base/candidate-7990cf4b.json),
Redis reached 7,201.78 seconds, 322.78 seconds past its earlier timeout.
All three stores had now passed their previous stopping points. Eight
epochs per store accounted for 6,984 PostgreSQL, 7,096 SQLite and 7,051
Redis pairs. The 42,286 checkpoint spans include one canary per epoch.
No bodies reexecuted or replayed the disconnected prefix. PostgreSQL
recorded three more locked cleanup skips, ten in total. The 24-hour
duration, final pruning checks and manifest remain outstanding.

At [10 hours 30 minutes](evidence/workflows-post-base/candidate-7990cf4b.json),
all three two-hour ledger prefixes still matched. The next 102 epochs
matched their worker logs and the frozen epoch rules. Through epoch 42,
PostgreSQL completed 36,774 pairs, SQLite 37,290 and Redis 37,070.
The 111,134 pairs and 126 canaries accounted for 222,394 checkpoint
spans, with zero reexecutions or prefix replays. The harness completed
5,625 cleanup batches and recorded 69 locked skips, all on PostgreSQL.

Epoch 43 brought the verified duration to 10 hours 45 minutes.
All three worker log pairs matched 878 PostgreSQL, 890 SQLite and
883 Redis pairs. The cumulative total was 113,785 pairs without
reexecution. PostgreSQL recorded three more locked skips. SQLite
reported one presence publication failure (`store_unavailable`).

At [12 hours](evidence/workflows-post-base/candidate-7990cf4b.json),
all three epoch-43 prefixes still matched. Epochs 44–48 added 13,166
pairs, bringing PostgreSQL to 42,004, SQLite to 42,611 and Redis to
42,336. Across 144 epochs, 126,951 pairs and 254,046 checkpoint spans
reconciled without repeated bodies or prefix replay. The harness
completed 6,424 cleanup batches with 79 locked skips on PostgreSQL.
The only new worker warning was a SQLite presence publication failure
in epoch 47. Halfway progress does not establish final pruning.

At 12 hours 30 minutes the epoch-48 hashes still matched. The next
two epochs added 5,301 pairs with no new worker warnings. PostgreSQL
reached 43,759 pairs, SQLite 44,391 and Redis 44,102. Across the three
stores, 132,252 pairs and 264,654 checkpoint spans reconciled with
zero reexecutions and zero prefix replays. The harness counted 6,692
completed cleanup batches and 91 locked skips. PostgreSQL recorded ten
skips in epoch 50; this is an epoch total, not a consecutive retry count.
The [retry limit](../../tests/Runwick.Workloads/WorkflowSoak.cs) applies
separately to each cleanup call.

At 13 hours, all 52 epochs per store reconciled against the epoch-50
prefixes. The totals reached 137,546 pairs, 275,248 checkpoint spans,
6,960 cleanup batches and 93 locked skips without repeated bodies or
prefix replay. SQLite's replacement worker in epoch 51 reported the
same presence and retention warnings as epoch 31 (events 1006 and
1501). The harness recorded 45 cleanup batches and 1,642 rows in
epoch 51. Epoch 52 had no warnings; its new worker cannot establish
whether the previous worker retried. The raw epoch-51 log hashes are
in `soak780Minutes.sqlite` in the candidate evidence.

Across the [first 104 SQLite worker logs](evidence/workflows-post-base/candidate-7990cf4b.json)
(`sqliteWarningWindow52`), all five presence warnings were in replacement
workers for epochs starting at minute 02 or 03 UTC: 31, 39, 43, 47 and
51. That is five of 13 epochs in that quarter of the hour and zero of
39 elsewhere. Both retention warnings followed a presence warning in
the same log. The other two warning logs (epochs 3 and 42) reported
control pressure. These are epoch start times, not event timestamps;
the clustering suggests a window to inspect, not a cause.

At 13 hours 30 minutes the epoch-52 prefixes still matched. Epochs
53 and 54 had no worker warnings. Across 162 epochs, the stores
recorded 142,837 pairs, 285,836 checkpoint spans, 7,228 completed
cleanup batches and 98 locked skips, with no repeated bodies or
prefix replays.

Epoch 55 brought the total to 145,481 pairs. The SQLite replacement
reported two consecutive presence failures: `transient_conflict_exhausted`
then `store_unavailable`. The file observer received them at 12:17:14.229
and 12:17:25.750 UTC, 11.521 seconds apart on its monotonic clock.
These are log reception times, not store call durations. Both line
and prefix hashes matched the closed log (`soak825Minutes.sqlite`).
SQLite completed 889 pairs and 45 harness cleanup batches that epoch.

At 14 hours all 56 epochs per store reconciled against the epoch-55
prefixes. Epoch 56 added 2,625 pairs without worker warnings. The
cumulative totals were 148,106 pairs, 296,380 checkpoint spans,
7,495 cleanup batches and 105 locked skips, with no reexecutions or
prefix replays.

At 14 hours 15 minutes, all three epoch-56 prefixes still matched.
The six epoch-57 worker logs showed no warnings. PostgreSQL added
877 pairs, SQLite 891 and Redis 882. The 171 closed epochs accounted
for 150,756 pairs, 301,683 checkpoint spans, 7,629 cleanup batches
and 105 locked skips, with zero reexecutions or prefix replays.

At 14 hours 30 minutes the epoch-57 prefixes matched. Epoch 58
added 2,636 pairs without worker warnings. Cumulative totals:
153,392 pairs, 306,958 checkpoint spans, 7,762 cleanup batches,
110 locked skips and no reexecutions or prefix replays.

At 14 hours 45 minutes all three epoch-58 prefixes matched. Epoch 59
brought the totals to 156,051 pairs, 312,279 checkpoint spans, 7,897
cleanup batches and 111 locked skips with no repeated executions or
prefix replays. The SQLite replacement reported `transient_conflict_exhausted`
for presence, then `command_expired` for `receipts_ownership` retention.
The observer received these at 13:17:36.668 and 13:17:37.269 UTC,
600.3 ms apart. Both lines and prefixes matched the closed log.
Unlike the earlier generic retention warnings, this one names an
expired command. It does not identify a lock holder or prove a retry.
The separate harness cleanup completed 45 batches and 1,754 rows.

At 15 hours all epoch-59 prefixes matched. The six epoch-60 logs
contained no warnings. Across 60 epochs per store, PostgreSQL completed
52,510 pairs, SQLite 53,283 and Redis 52,908. These 158,701 pairs
accounted for 317,582 checkpoint spans including the canaries. The
harness recorded 8,031 cleanup batches and 112 locked skips. No
reexecutions or prefix replays were recorded.

At 15 hours 15 minutes the epoch-60 prefixes matched. Epoch 61
added 2,653 pairs with no new warnings. The cumulative totals were
161,354 pairs, 322,891 checkpoint spans, 8,165 cleanup batches and
113 locked skips with zero reexecutions or prefix replays.

Epoch 62 added 2,643 pairs with no new warnings. At 15 hours 30
minutes the three stores had 163,997 pairs, 328,180 checkpoint spans,
8,299 cleanup batches, 113 locked skips and no reexecutions or prefix
replays. The preceding ledger prefixes matched.

At 15 hours 45 minutes, epoch 63 added 2,652 pairs. All prior
prefixes matched. Totals: 166,649 pairs, 333,487 checkpoint spans,
8,433 cleanup batches, 114 locked skips and no reexecutions or prefix
replays. The SQLite replacement reported `store_unavailable` for
presence at 14:17:17.643 UTC (observer reception). The line, prefix,
inode and closed log hash matched.

Across the first 63 SQLite epochs, the 126 worker logs contained nine
presence warnings, all from replacement workers. Eight of the 16 epochs
containing a kernel page-cache drop had warnings; none of the other 47
had presence warnings. Epoch 55 had two. Across the 34 same-boot cron
and kernel journal entries for Release and soak, the difference between
realtime and monotonic clocks varied by only 2 µs. This checks journal
clock stability, not synchronization with the test process.
The four timestamped warnings in epochs 55, 59 and 63 were received
7.135–24.749 seconds after the corresponding journal entries. Earlier
logs establish only the epoch. The hourly schedule also selects the
same phase of every fourth restart drill, so these observations cannot
separate host maintenance from workload effects.

At 16 hours, all three ledger prefixes matched through epoch 64.
PostgreSQL completed 56,019 pairs, SQLite 56,838 and Redis 56,442:
169,299 pairs, 338,790 checkpoint spans, 8,567 cleanup batches and
116 locked skips. No body reexecutions or prefix replays were recorded.
The worker checker verified 384 closed logs. Cumulative warnings were
1 PostgreSQL, 14 SQLite and 3 Redis; none were new in epoch 64.
SHA-256 of the filename-sorted `sha256sum` manifest using paths
`<store>/<before|after>-<epoch>.log`:
`9878b7c646b1c5e0a8eecfa8faa95c921f0ea36a1855a7498c4c537ac5f88714`.

At 16h15, epoch 65 added 875 PostgreSQL, 886 SQLite and 883 Redis
pairs, with no new worker warnings. The three verified prefixes total
171,943 pairs, 344,081 checkpoint spans, 8,701 cleanup batches and
117 locked skips, with zero reexecutions or prefix replays.

At 16h30, epoch 66 added 2,647 pairs and no worker warnings.
PostgreSQL reached 57,769 pairs, SQLite 58,613 and Redis 58,208.
The three ledger prefixes total 174,590 pairs, 349,378 checkpoint
spans, 8,835 cleanup batches and 118 locked skips. Reexecutions
and prefix replays remained at zero.

At 16h45, epoch 67 added 2,633 pairs. Totals reached 177,223 pairs,
354,647 checkpoint spans, 8,968 cleanup batches and 122 locked skips,
with zero reexecutions and prefix replays. The only new warning was
SQLite presence `transient_conflict_exhausted`. The observer received
it at 15:17:25.169194146 UTC, 19.802 seconds after the same kernel
journal entry seen by the separate SQLite diagnostic. The log inode,
prefix, warning line and closed log hashes matched. Reception time
does not identify when the conflict began or which writer held a lock.

At 17 hours, epoch 68 added 2,653 pairs and no worker warnings.
The three verified prefixes total 179,876 pairs, 359,956 checkpoint
spans, 9,102 cleanup batches and 123 locked skips. Reexecutions and
prefix replays remained at zero.

At 17h15, epoch 69 added 2,656 pairs without new worker warnings.
PostgreSQL reached 60,399 pairs, SQLite 61,278 and Redis 60,855.
The verified totals are 182,532 pairs, 365,271 checkpoint spans,
9,237 cleanup batches and 123 locked skips, with zero reexecutions
or prefix replays. All three replacement workers reached readiness
for epoch 70. This is a partial result for `7990cf4b`.

At 17h30, epoch 70 added 2,646 pairs and no worker warnings.
PostgreSQL reached 61,274 pairs, SQLite 62,167 and Redis 61,737.
The [verified prefixes](evidence/workflows-post-base/candidate-7990cf4b.json)
total 185,178 pairs, 370,566 checkpoint spans, 9,371 cleanup batches
and 125 PostgreSQL locked skips. Reexecutions and prefix replays
remained at zero. All three epoch 71 replacement workers reached
readiness; their partial work is excluded.

At 17h45, epoch 71 added 2,657 pairs. The totals reached 187,835 pairs,
375,883 checkpoint spans, 9,506 cleanup batches and 125 locked skips,
with zero reexecutions and prefix replays. The only new warnings were
SQLite presence `store_unavailable` and `job_detail_completed` retention
`command_expired`. The observer received them 15.253 and 17.708 seconds
after the same kernel journal entry as the separate phase diagnostic.
Both warning lines, prefixes, inode and closed log hashes matched.
The soak ran `7990cf4b` against a different database. Reception times
do not establish a common cause or a retry outcome.

At 18 hours, all three stores closed epoch 72. PostgreSQL reached
63,036 pairs, SQLite 63,950 and Redis 63,509. The 2,660 new pairs
brought the total to 190,495 with 381,206 checkpoint spans, 9,641
cleanup batches and 128 locked skips. All 216 canaries were distinct.
There were no new warnings, reexecutions or prefix replays. All three
epoch 73 replacement workers reached readiness.

At 18h15, epoch 73 added 2,660 pairs without new worker warnings.
PostgreSQL reached 63,918 pairs, SQLite 64,841 and Redis 64,396.
The [closed prefixes](evidence/workflows-post-base/candidate-7990cf4b.json)
total 193,155 pairs, 386,529 checkpoint spans, 9,776 cleanup batches
and 134 PostgreSQL locked skips. All 219 canaries were distinct, with
zero reexecutions and prefix replays. The three epoch 74 replacements
reached readiness; the totals exclude their work.

At 18h30, epoch 74 added 2,659 pairs without warnings. PostgreSQL
reached 64,799 pairs, SQLite 65,733 and Redis 65,282. The totals
were 195,814 pairs, 391,850 checkpoint spans, 9,911 cleanup batches
and 135 locked skips. All 222 canaries were distinct.

At 18h45, epoch 75 added 2,662 pairs, bringing PostgreSQL to 65,682,
SQLite to 66,625 and Redis to 66,169. The 198,476 pairs produced
397,177 checkpoint spans with 10,046 cleanup batches, 135 locked
skips and zero reexecutions or prefix replays. The only new warning
was SQLite presence `store_unavailable`, received 15.783 seconds after
the 17:17 kernel entry. The inode, prefix, line and closed log hashes
matched. This was the `7990cf4b` soak, separate from the `926fdc41`
diagnostic.

Epochs 76–78 added 2,664, 2,666 and 2,666 pairs respectively, with no
new worker warnings. At 19h30, PostgreSQL reached 68,335 pairs,
SQLite 69,303 and Redis 68,834.
The [verified prefixes](evidence/workflows-post-base/candidate-7990cf4b.json)
total 206,472 pairs, 413,178 checkpoint spans, 10,451 cleanup batches
and 136 PostgreSQL locked skips. All 234 canaries were distinct.
Reexecutions and prefix replays remained at zero. All three epoch 79
replacement workers reached readiness; their partial work is excluded.

At 19h45, epoch 79 added 2,663 pairs. PostgreSQL reached 69,218,
SQLite 70,195 and Redis 69,722: 209,135 pairs, 418,507 checkpoint
spans, 10,586 cleanup batches and 136 locked skips. All 237 canaries
were distinct, with zero reexecutions and prefix replays.

The only new worker warning was SQLite `command_expired` for
`job_detail_completed` retention. The observer received it at
18:17:25.799067046 UTC, 23.112 seconds after the same-boot kernel
journal entry at 18:17:02.687309 UTC. The inode, prefix, line and
closed log hashes matched. The separate SQLite harness completed
45 cleanup batches covering 1,764 rows with no locked skips in this
epoch. That does not establish a successful worker retry or the cause
of the warning. All three epoch 80 replacement workers reached readiness.

At 20 hours, epoch 80 added 2,662 pairs and no warnings. PostgreSQL
reached 70,101 pairs, SQLite 71,086 and Redis 70,610. The totals were
211,797 pairs, 423,834 checkpoint spans, 10,721 cleanup batches and
139 PostgreSQL locked skips. All 240 canaries were distinct, with
zero reexecutions and prefix replays. All three epoch 81 replacement
workers reached readiness.

All 480 closed worker logs verified, including a byte-for-byte match
to the earlier 420-entry manifest through epoch 70. Cumulative warnings:
one PostgreSQL, 19 SQLite and three Redis. The 480-entry manifest in
the same relative filename order hashes to
`868e4db1319b268f2ad9847bb99d3d5b585f9762165613a682144cfc63283f12`.

Epochs 81 and 82 added 2,665 and 2,637 pairs without new worker warnings.
At 20h30, PostgreSQL reached 71,858 pairs, SQLite 72,869 and Redis 72,372.
The [verified prefixes](evidence/workflows-post-base/candidate-7990cf4b.json)
total 217,099 pairs, 434,444 checkpoint spans, 10,989 cleanup batches
and 143 PostgreSQL locked skips. All 246 canaries were distinct, with
zero reexecutions and prefix replays. All three epoch 83 replacement
workers reached readiness; their partial work is excluded.

**SQLite failed during epoch 83.** The [failure record](evidence/workflows-post-base/sqlite-soak-failure-7990cf4b.json)
binds the raw result to the 82 closed ledger rows. Both the wrapper
and workload exited 1, `safety.pass` was false, and both frozen and
current jq validators rejected the result. The wrapper ended at
19:17:51 UTC after 74,752 seconds. The failure manifest verified 186
files and all 12 recorded binary hashes matched.

The partial row records 812 pairs and 40 cleanup batches. During
dispatch of the next ordinary job (`WorkflowSoak.cs:197`), SQLite
returned error 5, `database is locked`, on `BEGIN IMMEDIATE` in
`SqRunner.BeginWrite`. The dispatch surfaced `transient_conflict_exhausted`
before the harness recorded a pending job ID or started its paired
workflow. The worker did not report final body or checkpoint counts.
The partial row is excluded from all closed totals. The harness did
not retry or restart the failed workload.

The counters locate the refusal at ordinary offer **73,682**:
72,869 closed pairs + 812 partial pairs + one failed send matches
`spans:send`. The paired workflows plus 83 canaries account for all
73,764 workflow start spans. The earlier `12e98b76` failure occurred
one operation later in the loop, at workflow start.

The frozen source implies **four provider attempts** for this send.
`JobDispatcher.SendAsync` passed the epoch token directly to the store
(line 188). `SqRunner.WithRetriesCoreAsync` retries a busy write up to
three times; expiry instead returns `command_expired`. Cancellation
could also stop retries early, but the same cancelled token would map
the refusal to `OperationCanceledException` in `JobDispatcher.Translate`,
not the observed `StoreUnavailableException`. The four attempts are
inferred from those branches, not individually timed. Only the final
error identifies `BEGIN IMMEDIATE`; the trace cannot establish that
one transaction held the lock continuously.

The new SQL-02 test
`Exhausted_dispatch_lock_retries_leave_no_job_or_receipt_and_allow_same_operation_retry`
held an independent SQLite write transaction until the prepared dispatch
returned. It observed four busy conflicts, error 5 and the same public
refusal. After release the store contained no job and resolution returned
`NotObserved`. Retrying the prepared operation created one job; replay
and resolution returned its original receipt. Release passed 1/1 in
9.846 s, exit 0, TRX SHA-256
`557e0d8cf04d95dac201a1ab78c27468c0eaf5e4d24f3c5c4ac7345daa3ff865`.
This verifies the refusal and recovery contract under a controlled
lock. It does not resolve the soak's availability failure.

The observer received two `store_unavailable` presence warnings and
one intervening `StoreNotAppliedException` retention warning at
5.983, 12.732 and 23.238 seconds after the 19:17:06.564296 UTC kernel
journal entry, respectively. All three line and prefix hashes matched
the original worker log and inode. These observations do not identify
the lock holder or establish the cause of the contention.

For a future **diagnostic** capture, run this from a separate process
against the bound SQLite path while the worker is live:

```sh
python3 eng/bench-compare/wf-sqlite-writer.py "$db" --seconds 60 >writer.jsonl
```

On Linux x86-64 the observer asks `F_GETLK` about the default Unix
WAL write byte (120 in `-shm`), without acquiring the lock. Match
device/inode, boot ID, PID and start ticks to the parent or replacement
worker. A null sample means no conflicting writer was seen at that
instant. Samples cannot identify the SQL statement or prove continuous
ownership. Discard a capture if the observer exits nonzero.

An isolated WAL exercise passed 11 checks: each of two successive
writers matched its PID and start ticks in 24 samples. All 90 idle,
reader-only and between-writer samples returned null. Both writes
committed. A missing WAL and a replaced WAL were rejected. Raw JSONL
SHA-256 `83503e6dc1ed4c182875bf33dec4d4f8c8958da26ff933136c2db5c9bd4fab19`.

A second exercise used `Runwick.Harness.Peer` with a 2,500 ms
`holdWriter`. Its mapped Linux x64 `libe_sqlite3.so` byte-matched the
`7990cf4b` soak library. The 233 samples showed 20 unlocked, 97 with
the peer's PID and start ticks, then 116 unlocked. A third connection's
zero-timeout `BEGIN IMMEDIATE` returned `SQLITE_BUSY` (5) between
the first and last peer samples and succeeded after the peer replied.
Both processes exited 0. Nine-file evidence manifest SHA-256:
`abe5ac7b9949b8c93708696e506b0ce270bb52244a46eda2e551e7bd91707c82`.

The common checkpoint remains 82 epochs. In `survivors83`, PostgreSQL
reached 72,739 pairs and Redis 73,259 with no new warnings, reexecutions
or prefix replays. At 21 hours, `survivors84` added 882 PostgreSQL
pairs (73,621 total) and 884 Redis pairs (74,143 total), again with
no new warnings, reexecutions or prefix replays. Across the two 84-row
prefixes and SQLite's 82 rows, all 250 closed canaries were distinct.
Epoch 85 added 883 PostgreSQL pairs (74,504 total) and 886 Redis
pairs (75,029 total) without new warnings, reexecutions or prefix
replays. At 21h30, epoch 86 added 877 PostgreSQL pairs (75,381 total)
and 883 Redis pairs (75,912 total), with no new warnings, reexecutions
or prefix replays. Epoch 87 added 882 PostgreSQL pairs (76,263 total)
and 887 Redis pairs (76,799 total), also without new warnings,
reexecutions or prefix replays. At 22 hours, epoch 88 added 880
PostgreSQL pairs (77,143 total) and 884 Redis pairs (77,683 total).
Neither store reported new warnings, reexecutions or prefix replays.
Epoch 89 added 875 PostgreSQL pairs (78,018 total) and 883 Redis
pairs (78,566 total), again with no new warnings, reexecutions or
prefix replays. At 22h30, epoch 90 added 883 PostgreSQL pairs (78,901
total) and 888 Redis pairs (79,454 total) without new warnings,
reexecutions or prefix replays. All 262 closed canaries were distinct.
Epoch 91 added 880 PostgreSQL pairs (79,781 total) and 883 Redis
pairs (80,337 total) without new warnings, reexecutions or prefix
replays. At 23 hours, epoch 92 added 882 PostgreSQL pairs (80,663
total) and 887 Redis pairs (81,224 total), again without new warnings,
reexecutions or prefix replays. Epoch 93 added 883 PostgreSQL pairs
(81,546 total) and 888 Redis pairs (82,112 total) with no new warnings,
reexecutions or prefix replays. At 23h30, epoch 94 added 880 PostgreSQL
pairs (82,426 total) and 888 Redis pairs (83,000 total), also without
new warnings, reexecutions or prefix replays. All 270 closed canaries
were distinct. Epoch 95 added 886 PostgreSQL pairs (83,312 total)
and 890 Redis pairs (83,890 total), again without new warnings,
reexecutions or prefix replays. All 272 closed canaries were distinct.
The final epoch 96 replacement workers reached readiness after the
disconnected prefixes.

### Final 24-hour results for `7990cf4b`

The [final ledger](evidence/workflows-post-base/candidate-7990cf4b.json)
records **overall exit 1** at 22:33:09 UTC. Both frozen and current
validators passed PostgreSQL and Redis and rejected SQLite. All 1,036
manifest entries matched at creation. **After launcher exit, 1,035
matched and `launcher.log` failed.** Its first line still matches the
recorded digest exactly. The outer launcher appended its exit-1 line
at 22:33:11 UTC. Both digests are recorded; the original manifest was
preserved. All 12 binary hashes per store verified.

| Store | Closed epochs | Completed pairs in closed epochs | Checkpoint spans | Final elapsed seconds |
|---|---:|---:|---:|---:|
| PostgreSQL | 96 | 84,154 | 168,404 | 86,400.328 |
| Redis | 96 | 84,748 | 169,592 | 86,400.392 |
| SQLite | 82 | 72,869 | 145,820 | Failed in epoch 83 |

All 274 closed canaries were distinct UUIDv7s. Each surviving store
had zero live activations, reexecutions and prefix replays, 96 accepted
and 96 duplicate signals, 192 applied and 96 refused interventions.
The first run's detail expired with zero records remaining on each.
All 384 survivor worker logs verified, with one PostgreSQL and three
Redis warnings. PostgreSQL recorded 170 locked cleanup skips; Redis
recorded none.

SQLite's result includes an incomplete 83rd row absent from its
closed ledger. Its two extra worker logs correctly failed the log
check. The observer reconciled 13 warnings from eight logs against
their original file offsets and hashes. The separate SQLite identity
hour acquired the benchmark lock at 22:33:28 UTC.

The 420 closed worker logs through epoch 70 contain one PostgreSQL,
15 SQLite and three Redis warnings. Reconstructing the first 384
entries reproduced the epoch-64 digest above. The full 420-entry
manifest, sorted by relative filename in the same format, hashes to
`04301add1b78402cbf16b75d0b46af78803b0aa28024e2ad629854f2190b6961`.

To check canary identity across stores against recorded ledger prefixes:

```sh
python3 eng/bench-compare/wf-soak-canaries.py "$soak_root" \
  docs/reports/evidence/workflows-post-base/candidate-7990cf4b.json --epochs 70
```

The workload records `startedUtc` before launching the first worker.
After that worker disconnects from the collector, `StartAsync` allocates
the canary ID with `Guid.CreateVersion7()`. The checker compares its
millisecond timestamp with that epoch's start and, when available, the
next start. The interval includes worker setup; it does not measure
store latency. The check rejects a reused canary even when each store
ledger is internally consistent. It does not prove which physical
database served a worker or whether the final pruning checks passed.

All **210 canaries were distinct** through epoch 70. Start-to-ID
intervals were 919–2,848 ms on PostgreSQL, 556–1,407 ms on SQLite
and 724–2,291 ms on Redis. Ten mutated copies failed for the expected
reasons, including a reused store ledger and a duplicate ID with
recomputed prefix hashes. A partial 71st line did not change the
70-epoch result. Output and offline results SHA-256, respectively:
`668b81df1eb499655d249eb92fe929a4317ad391bd198b0033f9fc6f92d4a106`,
`7eba38466f30ed88261ba9005a5df4f3642ba1f0af312d6bebdf37845ac8388c`.

As a separate check on the original host, all 210 `before-N.log`
modification times followed their canary ID timestamps. For epoch 70,
which has no subsequent start in this prefix, the differences were
19,931 ms on PostgreSQL, 8,059 ms on SQLite and 14,630 ms on Redis.
File copies may change modification times, so the portable checker
does not depend on them.

Epoch 55's `transient_conflict_exhausted` does not prove that all
three retries ran. SQLite's
[retry loop](../../src/Runwick.Sqlite/Store/SqRunner.cs) retries a busy
transaction only while the call token is live. A busy exception after
token cancellation but before the store deadline also maps to
`transient_conflict_exhausted`. A cancelled submission can instead
produce `store_unavailable`. The [worker deadline](../../src/Runwick/Worker/WorkerEngine.cs)
starts before background-slot acquisition. Presence uses the default
five-second control timeout, while the SQLite presence command has a
ten-second deadline. The heartbeat delay of 4.5–5.5 seconds starts
after the previous call returns. Neither the warning codes nor their
spacing identify which operation held a lock.

A [held-writer diagnostic](evidence/workflows-post-base/PresenceDeadlineProbe.cs)
on detached `7990cf4b` reproduced `transient_conflict_exhausted`
in one Release run. A separate process held the SQLite writer for
8.5 seconds. The presence call used a five-second cancellation timer
and returned after 6,663.766 ms with cancellation requested and a
`SqliteException` inside `StoreNotAppliedException`. Three `BEGIN
IMMEDIATE` attempts took 2,219.1175, 2,092.7161 and 2,081.412 ms.
That is the initial attempt plus two retries, not the maximum three
retries. Publication succeeded after the peer released the writer.
The timer did not bound this synchronous lock wait. This reproduces
the first warning code, not the second or the original metadata read
timeout. All four hashes matched; TRX SHA-256
`a3ffcbf327513a0cec2c75934c972cb884440210470bdbe7f0b201f2e42f83e5`.

**SQLite retention warning.** The replacement worker in epoch 31
reported a failed `job_detail_completed` batch (`StoreNotAppliedException`,
event 1501). The worker's `RetentionLoop` schedules backoff independently
of `WorkflowSoak.CleanupAsync`. The latter completed 45 batches and
1,670 rows that epoch. Those counts do not prove the worker retried
successfully. The warning gives no underlying store code. The evidence
also preserves SQLite presence failures (31, 39), control-wait pressure
stops on SQLite (42) and Redis (39), and producer health cancellations
on PostgreSQL (42) and Redis (26). SQLite did not reach final pruning.

The candidate's [SQLite cleanup implementation](../../src/Runwick.Sqlite/Store/SqliteStore.Retention.cs)
normally converts `StoreNotAppliedException` to a failed result with
the store code, but its catch filter excludes a cancelled call token.
The [worker loop](../../src/Runwick/Worker/RetentionLoop.cs) records
the exception type if an exception escapes while control is still
running. The default 500 ms batch target gives a 2 s statement limit
and a 12 s worker call deadline. Event 1501 alone cannot identify
the underlying code or how long the batch waited.

The original [Release Contract TRX](evidence/workflows-post-base/selected-runs.json)
(`8819d169…57bdf3e`) records SQLite CLN-03 passing in 1.024 s and
CLN-04 in 1.773 s. CLN-03 injected a failure before commit and
verified rollback, error recording and subsequent cleanup without
double counting. CLN-04 checked worker drain. Neither injected
cancellation while waiting for the writer.

The [queued cleanup probe](../../tests/Runwick.Sqlite.Tests/QueuedRetentionProbe.cs)
passed on detached `7990cf4b` in Release (1/1, 904 ms). With the
writer held, cancelling a queued cleanup raised `StoreNotAppliedException`
with code `store_unavailable` and an inner `OperationCanceledException`.
After releasing the writer, a new batch returned `done`. This reproduces
one path to the logged exception type, not the cause of epoch 31 or a
successful automatic retry. The probe cancels explicitly and calls the
store directly. The first invocation rejected `--source` before testing;
the corrected invocation used the local package cache. All five artifact
hashes matched, including the TRX SHA-256
`b76ee6de61b21e863a4540a035de7dae0a7d64b3ac63b9bce3b62a5cee5575e6`.

### Cleanup errors across a UTC day boundary

A separate [worker retry test](../../tests/Runwick.Contract.Tests/RetentionCleanupContractTests.cs)
injected a single pre-commit failure into the first cleanup batch.
On detached `7990cf4b`, both SQLite and PostgreSQL recorded one
worker failure and a later catch-up timestamp for the same class,
but reported `TodayFailures = 0` instead of 1. No test code issued
the retry. This proves automatic recovery for this injected fault,
not the outcome of the cancelled-call hypothesis for epoch 31.

The failure writer incremented a counter without setting its UTC
summary date. With no prior success, the read hid the counter and
the retry reset it. With an older summary date, the failure could
instead enter the previous day's audit. The SQL fixes share the
progress lock and day rollover with successful cleanup, then record
the failure without advancing the cursor, batch timestamp or row count.
The rollover fixture preserves yesterday's five rows, two batches
and three failures in one audit record and credits only one failure
to today. The ongoing `7990cf4b` soak predates these fixes.

[Release results and TRX hashes](evidence/workflows-post-base/cleanup-day.json):
SQLite passed 12/12 contract checks. PostgreSQL passed 14/14 provider
checks and both new tests among ten contract passes. The PostgreSQL-only
contract invocation exited nonzero: two SQLite/Redis theories reported
`No data found`. Provider-specific cleanup theories now skip explicitly
when the selected store is outside their scope. With `4662bd1e`'s changes
the cleanup class passed 3 with 2 explicit skips on PostgreSQL alone
and 8/8 on PostgreSQL and SQLite together.

Redis reproduced the same zero-instead-of-one count on `7990cf4b`
using the cleanup script's failure operation with a backdated summary.
The [Redis fixture](../../tests/Runwick.Redis.Tests/RedisWorkflowTests.cs)
includes pending workflow expiries for both days. The fix reads only
the field for the day being closed, so its two expiries join the five
existing rows in yesterday's audit. Today's four expiries remain
pending for a successful sweep. The first build stopped on CA2026
before running tests; the Redis probe used SDK 10.0.403 with analyzers
disabled. The patched Release run passed 5/5 provider cases, including
the failure operation, interrupted expiry counts spanning 1, 3 and 16
days, and the existing cleanup write-prefix test. The Redis contract
run passed 10 with two SQL-only skips.

## Workflow-only Debug matrix and restart checkpoint

The `6bd81702` workflow-only Debug matrix produced two complete
[TRX files](evidence/workflows-post-base/selected-runs.json) before the
restart. Core passed 127/127. Contract passed 32, skipped three and
failed two: SQLite timed out reading the operator step ID, and the Redis
timeout race dereferenced an absent deadline in `Seed.DueAsync`. The
PostgreSQL project was interrupted. The separate `7990cf4b` Release
matrix had built but had no completed project TRX at the restart.

The resumed `6bd81702` run verified all 73 built DLLs and ran only
the seven unfinished assemblies, without rebuilding. PostgreSQL passed
203, SQLite 217 and Redis 230. Each skipped the million-run fixture.
ASP.NET Core passed 72, CLI 39, Outbox 14 and Dashboard 81. Including
the original Core and Contract files gives **1,015 passed, two failed,
six skipped** across nine assemblies. The other three skips were
the opt-in Contract telemetry overhead cases. All 22 selection checks
from that snapshot passed; they did not require the failed race rows.
The later gate below catches both omissions. These results belong to
the older Debug snapshot, not the `7990cf4b` Release build.

The timeout script has one timed `go` event followed by an untimed
`finish` event. Reading the open wait after `go` resolved reproduced
`Nullable object must have a value` on Redis seed 1. `Seed.DueAsync`
now selects the timed record, even after resolution. The timeout and
pause sweeps recheck that deadline after the transition. The Debug
solution build had zero warnings or errors; both sweeps and the
two-operator race passed 9/9 across the three stores with three seeds
each (`sweep-deadline` TRX).

The [100-seed confirmation](evidence/workflows-post-base/selected-runs.json)
reused that Debug build with Contract sources matching `fcff0ee2`.
Signal versus timeout and pause versus timer passed on every provider.
SQLite also passed the two-operator sweep. This covers 700 seeded
executions in seven provider/scenario rows without retries: SQLite
3/3 in 8m15s, PostgreSQL 2/2 in 8m11s and Redis 2/2 in 9m41s.
The original SQLite read timeout remains unexplained.

The Contract gate now requires all seven race scenarios for the
selected store. Offline, the `3c805468` Contract TRX passed all three
store gates. Each of 21 single-row omissions failed only the affected
store. The `6bd81702` result passed for PostgreSQL and failed for
SQLite and Redis on their respective missing passes. A stubbed runner
confirmed that the CI wrapper rejects single-seed overrides and counts
of zero, one or nonnumeric text before launching tests. Three, 100
and the default 100 reached the runner. Use `dotnet test` directly
for single-seed diagnosis.

The [post-soak comparisons](evidence/workflows-post-base/restart-screen.json)
finished before the restart. All 24 raw JSON hashes match the execution
ledger. All 12 SQLite B runs stored 250 completions each and all 12
PostgreSQL F runs stored 120 each. **Zero eligible pairs:** neither
historical harness recorded seeded workflow ID equality, and SQLite
also lacked an authority-loss count. This excludes both warm-ups and
all five alternating pairs per comparison. No performance ratios apply.

## Independent reproduction (P0)

The requested Astra/Terra review used detached checkouts of the frozen commit.
For regressions, copy only the indicated test bodies into the frozen tree first.
Use fresh databases for the patched build: PostgreSQL 34, SQLite 5 and Redis 4
are unreleased layouts edited in place. Do not reuse a B8 development database
or an old PostgreSQL test template across these builds.

The initial Debug filter covered the killed-worker one-slot proof, five
lost-reply transitions, queue-scoped permissions, cancellation of a parked run,
cleanup during a running body and upgrade from the previous layout:

```sh
filter='FullyQualifiedName~First_proof_charge|FullyQualifiedName~A_reply_lost_after_each_workflow_transition|FullyQualifiedName~Queue_scoped_grants_hold|FullyQualifiedName~Cancelling_a_parked_run|FullyQualifiedName~Cancellation_runs_the_checkpointed_cleanup|FullyQualifiedName~A_revision_33_store_upgrades_in_place|FullyQualifiedName~A_revision_4_store_upgrades_in_place|FullyQualifiedName~A_layout_3_store_upgrades_in_place'
dotnet test "tests/Runwick.$store.Tests" -c Debug -m:2 --filter "$filter" --logger 'console;verbosity=normal'
```

| Store | Frozen results | Interpretation |
|---|---|---|
| PostgreSQL | 10/10 | Includes revision 33 upgrade. The injected lost-reply case does not test the wire-level ambiguity below. |
| SQLite | 10/11; isolated lost replies 5/5 | `wf.Finish` saw `Fired = 0`, expected 1. A reader can see the commit before the worker reaches the after-commit hook. The test now waits for the hook and still requires exactly one firing. |
| Redis | 11/11 with AOF always | The first fixture used an incompatible server configuration. The corrected run includes layout 3 upgrade. |

### Frozen Debug suite after host restart

The recovered `750d38a1` run passed Core 599/599 and SQLite 250 with one
gated skip. PostgreSQL had 498 passes, eight failures and two gated skips.
The million-run WF44 fixture timed out during setup, before the management
queries. The group-restart and cancellation/cleanup cases timed out.
Five ordinary-job cases failed: Begin recovery invoked a body twice,
shutdown took 6.7 s against 0.5 s, the late Finish receipt and killed-host
checks timed out, and a batch expected to be blocked was applied. These
are failures on the frozen tree; the cause is not established.
All seven non-scale methods passed individually on the unchanged frozen
commit and a private PostgreSQL 18 instance (10/10 including all four
shutdown phases). The isolated passes do not clear the original failures.

The Redis fixture stopped during Core. The six projects using that fixture
had connection failures and their first runs cannot establish conformance.
The [selected TRX ledger](evidence/workflows-post-base/selected-runs.json)
keeps the three independent projects under `full-base/attempt1/trx`.

The six invalidated Debug projects were rerun with private stores. Adding
only those reruns to the three valid results gives **2,527 passed, nine
failed and six gated skips** in 2,542 tests. Contract passed 558, HTTP
69, CLI 36, Dashboard 114 and Outbox 87 (two skips). Redis passed 316,
skipped one and failed `Thirty_two_starts`: 32 replies agreed on one ID
and business lookup found the run, but the name-filtered list was empty.

The separate frozen Release archive (`frozen-release-trx`) contains
**2,502 passed, 34 failed and six gated skips** in 2,542 tests. Failures
were PostgreSQL 12 (including the separate Docker selection), Redis 17,
SQLite one and Dashboard four. Fourteen Redis crash cases reported
connection or profile-read failures. The same empty Redis list also
occurred in Release. The isolated rerun files contain 156 passes:
each of the 34 failed test names passed three times, plus 54 other
results selected by the filters. Shared-host load and the reported
inotify limit change complicate interpretation. These retries do not
supersede either whole-project result.

### Redis list omission during state changes

The empty list is reproducible on `750d38a1` and `20ebafaa` without
load. The test stops the reader after Redis returns the state-cell
registry. A second host finishes the only ready run. Its name and
queue still match, but its new cell was missing from the reader's
list. A second regression moves the oldest ready run past a full
200-member page into an already visited cell. Both omitted the ID on
the old reader. These are demonstrated failure mechanisms; the frozen
whole-project runs did not trace the exact interleaving.

Redis now checks the registry and reads all matching ranges in one
script per page, retrying discovery if a matching cell appeared. The
next page advances every range through the same complete prefix.
The [worker-transition regressions](evidence/workflows-post-base/selected-runs.json)
and adjacent index, resolution and management tests passed 40/40.
An earlier cancellation-only fixture did not force the transition:
cancellation of a ready run only latched the reason. With overlapping
suffix reads also charged to the scan budget, the final index,
query-budget, analysis and 32-start selection passed 24/24, including
20,050 indexed runs. This does not imply a snapshot across pages.

The WF44 PostgreSQL fixture expanded a volatile `jsonb_populate_record`
call in the select list, evaluating it once per column. `e5e085aa` uses
one lateral function scan per generated run and isolates the scale test
from other test collections. The test now checks the affected counts of
1,000,000 runs and 2,000,000 attributes. It passed on PostgreSQL 18 with
one CPU and 2 GiB, `fsync` and synchronous commit enabled, using the
original 600 s setup timeout and 1 s management budget. The original
failure occurred in the setup loop; the TRX doesn't identify which
statement timed out. This is a functional result, not a paired timing.

### Integrated Debug snapshot `3c805468`

The [nine original TRX files](evidence/workflows-post-base/selected-runs.json)
contain **2,765 passed, nine failed and 11 skipped**. Core passed 615,
Contract 567, HTTP 83, CLI 51, Dashboard 132, Outbox 93, SQLite 298,
PostgreSQL 549 and Redis 377. Passing the required workflow selection
checks does not clear unrelated failures in the same assemblies.
Skips were three OBS-11 arms, three million-run tests, two Outbox
timings, one work-pool stress test and two Docker-only tests.

PostgreSQL failed six: three restart tests needed a harness-managed
container rather than the supplied server; renewal pressure recorded
`pressureStop:controlWait`; and the two process-usage rows counted
four extra attempts each. Redis failed three: a `SCAN` connection
timeout in the forced-budget case, an `EVALSHA` timeout with unknown
commit outcome in the 20,050-run case, and the script-ordering check.
The cleanup script sorted numeric UTC days without an explicit
comparator. With explicit numeric conversion and comparison the
ordering check and the 1-, 3- and 16-day cases passed 4/4. The
original finding was a script policy violation, not evidence that
numeric days had been sorted as locale-dependent strings.

The locked restore and Debug analyzer build passed with zero warnings
or errors. The three outage tests passed separately on a harness-owned
PostgreSQL container. On unchanged `3c805468`, the renewal-pressure
test and both Redis timeout cases passed individually. The Redis `SCAN`
timeout was during fixture disposal. These isolated results do not
resolve the original timing failures or the unknown commit outcome.

On `237f1f88`, running all four `Host_token_in_each_phase` rows
before the two usage rows in one process reproduced both failures:
0 expected versus 4 observed and 1 versus 5. Each shutdown case
left one intentionally unresponsive handler alive, including its
process usage meter. Releasing those handlers **after** the shutdown
and lease-recovery assertions and joining their runners passed 6/6
in the same order. No overlap allowance was added to the tests.

For a complete PostgreSQL assembly run with Docker available, let
the harness own the server from the outset. The external-server
loop in B8 §19 cannot exercise restart and clock cases together:

```sh
env -u RUNWICK_TEST_PG -u RUNWICK_TEST_STORES RUNWICK_TEST_PG_IMAGE=postgres:18 \
  dotnet test tests/Runwick.Postgres.Tests --no-build -c Debug \
  --logger 'trx;LogFileName=Postgres.trx' --results-directory "$evidence/trx"
```

## Findings and regression evidence (P1)

Counts refer to separate runs, not a combined pass count. Each name below is a
substring accepted by `dotnet test --filter FullyQualifiedName~…`.

| Severity / invariant | Frozen observation | Change and evidence |
|---|---|---|
| High — undo must replay the target's history | `An_undo_cannot_skip` returned `(Completed, null)` for both a removed refund and a removed approval. | Persist a wait's scope through park and immediate resolution. Check only the current undo target before admitting an effect or saving its marker. Both variants now require `workflow_replay_mismatch` and no marker. |
| High — child dispatch must match the recorded intent | `A_child_job_uses_the_payload` captured 7 but staged 42 after mutation of a nested array. | Stage an independent job decoded from the bytes used for the digest. The test now reads 7. |
| High — PostgreSQL checkpoint commit ambiguity | `A_lost_checkpoint_commit_reply` failed with `NpgsqlException` / `EndOfStreamException`. A first experiment with worker services enabled passed on frozen code; a poll could take the drop. | Claim a real lease with services stopped, drop only the checkpoint COMMIT reply. Verify the saved rows under the live owner lock on a new connection before any retry. The passing case checks two bodies, two attempts, two revisions and the result. |
| High — control receipts outlive step metadata | `Retry_gives_a_fresh_budget` returned `VersionConflict/ObservedNoEffect revision_conflict` on a supply resend after rerun deleted the step. | Fingerprint the caller's canonical JSON independently of the current type. The original generation replays, changed JSON conflicts and generation 2 has no supplied rows. PostgreSQL paired run with checkpoint case: 0/2 frozen → 2/2 patched. |
| High — cancellation versus delayed retry | `Cancellation_before_a_delayed_retry_save` found `retry\|\|open` instead of `retry\|\|resolved` on all three providers. | Retire the handler's retry under the write fence, retaining cleanup retries. |
| Medium — continuation deduplication | `A_message_consumed_before_continue` expected `Duplicate`, got `RunClosed` on Redis when resending to the predecessor. | Consult the chain's live business binding. Initial safety/control/lifecycle/group selection including cancellation and absolute sleeps: Redis 34/34, SQLite 48/48, PostgreSQL 35/35. |
| Medium — admission drain | `A_clock_failure_while_checking` timed out at five seconds. | Complete the admission promise exceptionally. The patched test observes the fault rather than a hung drain. |
| Medium — history bounds and wait intent | `A_patch_reserves_one` and `Negative_event_timeouts` both faulted their assertion-bearing handlers on frozen code. | Reserve capacity once per patch and per undo marker. Reject negative timeouts before consuming history; zero remains an immediate cutoff. |

The frozen five-case core selection (undo ×2, child, patch and negative timeout)
failed 5/5. The subsequent Core `FullyQualifiedName~Workflow` run passed 118/118,
including the clock regression and `A_caller_transaction_result` (no second
serialization after a committed transactional step). This run used an external
artifact root populated with the repository assets needed by asset tests.
Four selected ordinary worker tests passed; the initial broader worker-only
attempt timed out. On clean `8e86477b` the complete Core `WorkerEngineTests`
selection passed 65/65 with normal Debug output. The longest test took
64.5 seconds. The earlier timeout's cause is unknown.

`56cf2ff5` contains the recovery, replay and receipt fixes. The next provider
selection passed PostgreSQL 41/41, SQLite 40/40 and Redis 31/31. It included
both cleanup-approval variants, the supply resend, transitions with lost
replies, all three layout upgrades and both PostgreSQL proxy faults.

The unsupported paused claim and cancellation from `needs_attention` failed
on all three frozen stores. The Redis child-repair page bound also failed.
After the fixes the lifecycle/control selection passed 29/29 on PostgreSQL
and 29/29 on SQLite. Redis passed 45/47, including the three targeted fixes.
The tied-due and wraparound timer repairs returned one repair too few. The
isolated retry passed 3/3; the cause of the original failures is unresolved.

After requiring the fixture to cancel exactly one pending job per wait and
setting tied deadlines after shutdown, the shared three timer tests passed
on PostgreSQL and SQLite and in ten fresh Redis runs (30/30). The broader
Redis rerun passed 47/47. A separate Redis-only wraparound test failed in
three of those ten repetitions (4, 6, 8). Its original 500 ms spacing did
not ensure that only the first timer was due at the first page.
`8e11d3fa` makes each deadline cross after the preceding page, checked
against the Redis clock. Ten further fresh AOF-always servers passed all
four timer cases each (40/40). [Selected TRX summaries](evidence/workflows-post-base/selected-runs.json)
include both series, their input TRX hashes and failed case names.

| Case / commit | Evidence |
|---|---|
| WF01 `02d970d3` | HTTP start refused submitted definitions, a handler, an unknown name and version 9 of a registered name. The list stayed empty until the valid request created a single run with the registered charge step. Including the adjacent route checks, 2/2 per store. |
| WF01 `d55dfe95` | A runtime `System.Type` in either the start input or a signal failed serialization before reserving an ID. A valid start and signal with the same IDs completed. Including the producer-only and version-filter check, 2/2 per store. |
| WF02 `1f53d831` | After a worker restart and a change to the routing source, 0, 1 and 18 saved items replayed in reverse key order with one body per original key. A renamed step or changed result type parked before publication. Including concurrent identical starts, 6/6 passed per store. PostgreSQL and Redis each had six initial fixture connection failures before fresh-container retries. |
| WF03 `cd4a0537` | Start proof after ordinary receipt cleanup, including changed intent from a fresh host, plus a Redis revision rewind observed through workflow calls: PostgreSQL 4/4, SQLite 4/4, Redis 5/5, Contract 3/3. Start receipts live as long as bindings and do not have the ordinary command TTL. |
| WF06 `91f8631b` | At 255 buffered messages two senders raced for one slot. One stored its message; the other got `InboxFull` and later reused the same ID. A duplicate and a direct wake still worked when full. Core harness 32/32; SQLite query-plan test 1/1 after 10,000 consumed and 256 pending messages. |
| WF07 `cab29289` | Default, claim-ahead 1, buffered finish and one activation per 5 s: 12/12 on three stores. Each kills the first owner after the charge, verifies one unrelated job while parked, then checks the exact stored history. The rated arm also requires a real deferral. |
| WF06–08 `9c044c51` | The selection including inbox capacity, signal cutoff, duplicate delivery, one-slot wake versus timer, cancel versus finish and pause/resume versus cancel passed 6/6 per store. Six additional contract cases covered signal versus park and timeout (24/24 total). |
| WF09 `349b2c98` | The first park dispatches a job to `children`; a child workflow finishes on `default`. Losing either reply left one job, one child workflow and three parent activations. Initial SQL assertions used a Redis-only probe; after switching to management reads both cases passed per store (6/6). |
| WF09 `f0e6b447` | A waiting child prevents a parent rerun. After cancellation the child can complete independently. After a successful parent rerun the previous child cannot rerun or wake the replacement with a duplicate reply. Both variants passed per store (6/6). |
| WF10/11 `4321cc38`, `3159f178` | Redis: 6/6 transition cases including continuation at five write cuts and a lost final reply. The successor received one pending delivery and retained deduplication. Expiry mark, record deletion and purge marker removal each recovered after the first write, preserved attributes and counted the expiry once (4/4 including adjacent retention coverage). |
| WF10/11 `3472561f` | The store wrapper dropped the response after `Continue` committed. A fresh client found one successor at the original business ID. Both addresses rejected the duplicate, the successor consumed the original payload once and the result followed the chain. Passed 3/3 across PostgreSQL, SQLite and Redis. This injects loss at the store boundary, not on the wire. |
| WF12 `aa75d42a` | Skip, RunOnce and CatchUp × three stores: 9 workflow cases plus 9 adjacent schedule cases passed. Replaying materialization and resending a trigger with a different proposed job ID produced no extra jobs; completed runs matched the job IDs. |
| WF25/27 `22a8f283` | An approval arrived after the charge checkpoint but before its correlated wait. The first peer died with the message unconsumed. A changed retry was a duplicate; the replacement consumed the original once without recharging. In a separate check, replay under a different trace ID reused the saved step and child job. Including the existing one-slot recovery drill, 3/3 per store. |
| WF28 `8988e5b4` | All three stores initially allowed a cut that retained a sender and discarded its correlated wait. Preview and command now block that cut. The adjacent selections passed 8/8 PostgreSQL, 8/8 SQLite and 9/9 Redis. The strengthened check passed 3/3: an in-place rerun after the reply reused it without sending again; a fork at that point remained blocked. The rule is conservative because history cannot identify the sender. |
| WF16/28/34 `79c875f9`, `6e5bdb52` | The session and each of HTTP, CLI and dashboard POST endpoints exercised retry, typed supply, void skip, early wake and rerun. A generation-one receipt replay preserved generation two's failed quote. All nine store/transport cases passed, then 9/9 passed with compensation added: one refund, one undo marker, no eligible repeat, exact command history and audit counts. |
| WF19 `5b305c4c` | Management type rejection increments the rejected signal counter. The initial Redis selection passed 22/23: the process-wide `later` counter saw 3 instead of 2. A concurrent management fixture uses that name too. Isolated listener collection with exact body and metric counts: Redis 23/23, PostgreSQL and SQLite 6/6 each. |
| WF31 `2cd1266e` | A rerun, a receipt replay and a stale command emitted one decision each (`applied`, `replayed`, `refused`) but only one rerun start, one history row and zero scanner repairs. Passed 3/3. |
| WF32/33 `381309b5` | Session versus HTTP, CLI and dashboard POST endpoints: fork and edit-and-rerun returned the same branch ID on resend, one audit and one history row per operation, and the expected original and replacement charge results. Including adjacent pause/resume/cancel cases, 18/18 passed. Nine initial CLI/dashboard host starts hit the inotify limit; both suites were rerun with the polling file watcher. These are endpoint tests, not browser coverage. |
| WF33 `c2266546` | Invalid replacement input and a conflicting business ID left the source revision and history intact. Correcting the input with the original command ID created one branch, and replay returned it with one audit. All nine session/transport comparisons passed across the three stores. |
| WF34 `c64301c8` | The peer was killed after the refund service recorded the effect but before the undo checkpoint. The replacement called it again with the same undo key, distinct from the charge key. Two calls produced one refund, one saved undo and one completion marker. Including the adjacent one-slot drill, PostgreSQL and SQLite passed 2/2 each. Both Redis cases timed out starting peers, then passed 2/2 on a fresh instance with unchanged binaries and timeout. The original cause is unresolved. |
| WF37 `2cd1266e` | Partial and duplicate member delivery produced no wait duration. After restart the other member resolved the group. Replaying it on the next wake left exactly one `all` duration and one `single` duration. Passed 3/3. |
| WF38 `198548fb` | The session delivered a typed approval, its duplicate, a rejected webhook and a corrected webhook using the same message ID. HTTP and CLI reads passed 6/6 across the three stores. The dashboard fixture initially issued a versionless Inertia request (409 on all three); loading the full page passed 3/3. Each view showed 0/2, then 1/2 through the invalid payload, then no open waits, without exposing the approval. Only the corrected dashboard TRX survived the host restart. |
| WF41 `9f51e68b` | With recording on and off, both full and restricted dashboard readers followed the comparison to the slow run and its failed and successful step attempts. Process CPU, allocations, peak working set and overlap counts matched stored history when enabled and were absent when disabled. Dashboard endpoint tests passed 6/6 across the stores. |

### Reusable steps, host registration and pruning

`e686aa4b` adds injected reusable steps (WF04/27). A mutable quantity was
restored on retry; replay reused both the quote and a handled rejection.
Changing the quantity stopped the run before another quote. The initial
provider selection passed 4/4 per store, and Core passed 104/104, including
canonical property reordering during backoff. After the latch and retry
lookup changes, Core passed both backoff variants, SQLite passed both
injection variants, and each store reloaded the 64-byte retry digest intact.
The independent generator verified six vector files and the contract digest
test passed. Locked restore and the analyzer-enabled Debug solution build
passed with zero warnings and errors on the vector snapshot.

`e237975e` checked the 256 KiB boundary, unsupported JSON, identical numeric
JSON with a changed declared type, and three exhausted retries without a
second handler invocation (Core 2/2). `0a37c0f7` replaced the worker during
a five-second retry. The first attempt and open due time survived with no
step row. The second worker either resumed no earlier than due with the
same key, or stopped at `workflow_replay_mismatch` without a second try
after a quantity change. With the injected step cases, 4/4 per store passed.

The isolated operator drill then exposed a supply-result defect: all four
stores tried to reconstruct an inline step digest from the declared result
type. A reusable step also binds its input. Core and SQLite reproduced the
rejection of a valid integer; `a3fd3474` checks the recorded type and
original failed-step digest under the write fence. Receipt replay still
uses the caller's canonical JSON after the failed row is gone. Core passed
36/36, PostgreSQL and SQLite 37/37 each, Redis 36/36, and the adapter
selection 36/36. The strengthened case also rejects a different digest
at the correct revision, accepts a corrected value and replays after
completion without another step invocation. On `362bc85a` plus the fix
and strengthened tests, locked restore and the full Debug build passed,
as did eight provider cases including Redis lost replies, nine branch
replays and nine repair replays. `99c6403b` requires both replays in CI:
nine combined samples passed, and all 18 individual omissions failed.

`5187f409` compared a mounted worker, a registered workerless dashboard
and a host without the contract (WF14/17). All saw the same completed
revision and charge without raw values. Only registered hosts advertised
typed starts and edits. The unregistered POST returned
`workflow_not_registered`; replay on either registered host returned the
same run. Including the adjacent start test, 6/6 passed across the stores.

`0fecf7d8` checks queue visibility before loading detail, step detail,
steps, history or analysis. SQLite initially recorded management history
reads for requests that ended in 404. Hidden and missing IDs now stop at
the filtered head lookup for scoped readers. A visible control still
records a successful history read. SQLite and PostgreSQL passed 26/26
each. Redis passed 24/25 before isolating the process-wide listener from
concurrent management tests, then 25/25. The isolated check also passed
on both SQL stores. This checks work performed, not constant response time.

The [scoped baseline checks](evidence/workflows-post-base/selected-runs.json)
passed on all three stores. With the source on queue A and five completed
peers on B, the administrator saw five peers and a median. The A-only
reader saw zero peers. The B-only reader inspecting the replacement saw
four other peers, no source ID or source step, and no median. Hidden runs
therefore did not push either reader past the five-peer threshold.

`1a2a5207` reproduced a past sleep parking and a zero-timeout stream
read consuming a message at equality with the clock fixed halfway through
a millisecond. Immediate requests now check the unrounded instant. Future
sleeps still round up for storage. Sleep checks passed Core 97/97 and
2/2 on each store. With the event fix included, suspension tests passed
62/62 and resolution tests passed 15/15 per store. The partial all-group
and empty read timed out in the first invocation. A later message resumed
the next stream read once, with the original partial match preserved.

`c0e6507b` validates a management signal against the exact eligible wait
selected for delivery on all four stores. The SQL stores no longer make
a second eligibility query or scan retired addresses for a direct wake.
Duplicate detection still precedes binding, a stale binding still wins
over retirement, and an unbound buffered message still checks capacity.
Harness, management, resolution and lifecycle selections passed Core
36/36, PostgreSQL 49/49, SQLite 50/50 and Redis 48/48.

`b2c58c68` ran prune-first, rerun-first and concurrent WF13 cases on each
store (9/9). Expiry won with no steps remaining or the next generation
kept the charge and ran only the shipment again. `3150768c` withheld
outbox acknowledgments through workflow expiry. Both SQL sources recovered
the original job ID on each destination and a business-ID retry found the
original expired run. Outbox passed 14/14, including these six cases, and
the SQLite retention check passed 1/1.

`3b7ba64e` counts residual Redis step, history and signal sorted-set entries
alongside the detail hashes and purge marker. Independent fork pruning,
expiry between pages, control refusal during purge and post-purge editing
passed 4/4.

`943a97b9` also checks the physical run head for leftover input, result,
errors and compensation targets. The Redis check covers both the old inline
result and the new length and result fields. PostgreSQL and SQLite passed
4/4 each, Redis 7/7 including three interrupted expiry/purge cases.

`c4b08fa1` held one step open while a sibling ran, parked, then replaced the
worker with resource recording toggled. The two measured siblings each
reported one overlapping attempt; a measured serial step reported zero.
Unmeasured attempts had no readings. The management API preserved the
earlier measurements across restart. Both directions passed on each store.

`1552ae7d` attached a fresh listener only after the first worker stopped
and a signal arrived offline. The observer saw one wake linked to the
original caller trace, no baggage, one completion, no step or checkpoint
spans and no repeated start or attempt counters. History contained both
activations and one attempt. Including the adjacent success/backoff test,
2/2 passed on each store. This replaces a worker host in process; the
separate peer-kill cases cover process death.

### PostgreSQL snapshot and write fence

`cf4c7fb0` held the parent row while a child finished (WF11). PostgreSQL
reported the blocked transaction and a `SKIP LOCKED` probe could not lock
the child. Readers still saw a running child and open parent wait.
Releasing the parent published the result once. This and the checkpoint
lease-expiry case passed 2/2.

`7871809d` batches the seven claim snapshot reads. The checkpoint still
locks the owner first and checks the live job in the following statement.
The first PostgreSQL selection passed 23/23, including lease expiry while
blocked and older attribute snapshots arriving late. The next selection
passed 57/59. A cancellation's cleanup could advance the revision before a
test read it; the all-group test could race a still-uncommitted timer when
resuming. Comparing the command with its committed history and waiting for
the paused group's resolution yielded 11/11 resolution cases plus 2/2
repeats per store. The first Redis fixture rejected `aof-load-truncated=yes`;
the passing runs used `no`.

The broader optimized snapshot predates those race barriers. SQLite passed
171 with one skip; PostgreSQL passed 155 with one skip and one `stale_revision`
in the paused all-group case. That case passed on an isolated rerun. Both
skips were opt-in million-run checks. These are separate runs, not a clean
matrix on the latest tree.

### PostgreSQL read gates and SQL retention

`b3eacb39` applies the management statement timeout before locking the
store and application controls. The original held-gate case exceeded the
10 s test deadline; committing the concurrent update instead exposed SQLSTATE
40001. The patched reader either returned `query_budget_exceeded` or retried
the whole snapshot and returned the expected ID. Management and query-budget
tests passed 19/19.

`a089e8ca` batches the record sets requested after the application-scoped
head read on the same repeatable-read snapshot. The first run passed 45/47:
the compensation fixture exhausted its management query budget and concurrent
starts hit SQLSTATE 57014 at the gate. Each passed alone, then 47/47 passed
with collection parallelism disabled on fresh PostgreSQL 18 containers.
The one-second budget is unchanged. The serial pass does not explain the
timeouts or establish a viewer latency improvement.

`dccc9b55` fixes superseded JSON byte accounting. A pair of compressible
36 KiB documents fit in a single 64 KiB cleanup on both old SQL builds:
PostgreSQL counted compressed storage and SQLite counted characters.
Both now charge decoded bytes, inspecting at most eight such documents at
a time. Each deleted one document per batch and passed the adjacent large
run cleanup case (4/4).

`36757d8d` removes Redis history sizing before marking heads expired. The
old build marked one of two eligible heads. A corrected fixture with 201
32 KiB values also exceeded the purge page limit on the old build. Both
cases passed after switching to field names and lengths with a 200-field
cap. The initial wider run passed 14/15 before correcting fixture registration.

`5422e51b` hides partial counts and preview targets after detail expiry.
Editing with replacement input preserves the source audit and receipt without
recreating purged history. Both cases failed before and passed after on all
three providers. Broader management/control results were SQLite 34/34,
PostgreSQL 33/34 (the paid run missed completion before its deadline), Redis
32/33 (the timer claimed before pause, returning `pause_requested`).

`68f0b625` skips partially purged records in management projections and
pages, retaining the head and requested attributes. The internal full read
still inspects purge progress. The new regression failed on leftover steps
and then passed on all three providers. Before the reveal-race fixture
change, management and analysis passed SQLite 31/31, Redis 30/30 and
PostgreSQL 30/31. A PostgreSQL reader failed to see expiry within a fixed
100 ms delay. The revised test requires a prior audited value, races reads
with cleanup until it observes expiry, and checks the audit count.
The corrected case passed once on each store.

`000bb552` holds the queue before the sleep parks, then releases it after
the run is paused. The compensation case now sets the completed run's former
deadline relative to its recorded completion and checks that store time has
passed it. The five focused cases and two repeats passed on each provider.
Combined management/control passed PostgreSQL 34/34 and Redis 33/33.

`0d268adf` omits superseded records from polling but requests them for step
detail. The SQLite baseline returned four archived records to polling. On the
patched builds polling returned none, while step detail for generation three
showed both older generations and only the current attempt. Rerun, management
and analysis passed PostgreSQL 32/32, SQLite 32/32 and Redis 31/31, excluding
million-run cases.

`4e0aa93f` stops reading every step ID and wait on each SQL step page.
A page resolves local edges directly and follows off-page dependencies
through waits to steps in the same snapshot. The first page in the fan-out
test previously returned unrelated IDs on both stores. The last, one-step
page now resolves the approval wait to exactly three packing steps. Both
first post-copy runs used stale binaries (17/18 each); forced rebuilds
passed 18/18 each. SQLite 3.45.1 `EXPLAIN QUERY PLAN` on 1,000 steps and
1,000 waits used composite-key point lookups for the recursion and both
final joins. Redis still reads step and wait hashes for a step page.

### Redis recovery and retention

`362bc85a` separates a run's final result from the Redis JSON header.
A 96 KiB string produced a 131,518-byte metadata header before the fix.
The same check now requires at most 4,096 bytes, verifies full result
and client reads, then removes the field and verifies a read fails.
Claims, forks and expiry request the input without the result. Rerun and
expiry remove the result in the same commit as the header update.
The Redis selection passed 74/74 including all three interrupted purge
transitions. Older inline results remain readable, so the bound is for
newly written results.

`625c7c65` waits for the armed call and checks Redis's injected error at
each write prefix, or the simulated connection loss after publication.
The stronger check passed five transitions but exposed that the charge
checkpoint had already finished by cut 8. The corrected `wf.SaveStep` case
passed at writes 1–5 plus lost reply. Start, park, finish, pause and
continuation exercised writes 1, 2, 3, 5 and 8 plus lost reply. This is
selected-prefix coverage, not an exhaustive cut at every possible write.

`fb94abc0` exercised Cluster and Sentinel with a replacement host, and
every-second AOF with a Redis process kill and restart. All three kept
the business binding, reused the charge and rejected a duplicate signal
after completion. The first run failed before any case reached its topology:
the assembly fixture needed an AOF-always instance. With that fixture
supplied, unchanged binaries passed 3/3 on separate profile stores. This
does not test machine power loss, promotion or slot movement.

The first timer fixture suspended on one sleep. The corrected fixture parks
three waits under one real lease with equal due times and loses the second
and third jobs. With a page size of one the old scanner repaired both jobs
on its first call, even though the first timer was healthy. `6f08d80d`
indexes `(due ticks, run ID, wait ID)` separately from the overdue run gauge.
Successive pages repaired 0, 1 and 1 timers, then cancellation removed all
three entries. The selection passed 19/20 before the pause barrier above
and 20/20 with it. Recreate development Redis stores for this layout change.

`0f435c04` attributes pending expiry counts to their original UTC days.
The old script passed the midnight case but emitted a single summary for
three closed days. The new script emits at most 14 summaries per batch and
leaves excess fields for the next cleanup. The 1-, 3- and 16-day cases
and adjacent expiry, purge, retention and cleanup tests passed 30/30.

### Workflow telemetry cost (OBS-11)

With enforcement off, the first SQLite Release screen ran 30 warmup workflows
then 300 per off/on/on/off arm. Throughput was 80.19, 66.76, 55.30 and 52.39
workflows/s. The paired ratios were 0.833 and 1.055 (geometric mean 0.937).
Minimum settlement margin exceeded 49 s against a 25 s stop margin. PostgreSQL
timed out waiting for warmup settlements after five minutes, before producing
measurements. The first screen stopped there. These data do not qualify OBS-11.

The instrumented retry recorded 30 PostgreSQL executions and staged finishes
but only 22 confirmed settlements. Eight ordinary Finish attempts reported
`InvalidState` after ownership ended. This is a settlement observation gap;
it does not establish that eight stored workflow results were lost. Redis
ratios were 1.188 and 0.658 (geometric mean 0.884, below target); SQLite
ratios were 1.626 and 1.054 (1.309). Neither store crossed the 25 s stop
margin. Enforcement was disabled on this shared host.

`4ce4ac42` fixes a reproducible PostgreSQL cause. With a one-connector pool,
the handler committed its staged finish, disposed its connection and started
an unrelated transaction before returning. Npgsql reused the transaction
object. The worker mistook that second transaction for the caller's open
transaction and skipped receipt resolution. The focused case observed zero
`completionCommitted` events instead of one on the old code. Checking the
original connection identity as well yielded 9/9 transactional completion
cases, including rollback, an open caller transaction and a lost commit reply.

The `9359fb26` workflow screen then completed on PostgreSQL 18 with **1,230
unique settlements** across five arms. Off/on/on/off throughputs were
16.58/19.70/20.13/25.63 workflows/s; ratios 1.188 and 0.785 (geometric mean
0.966), minimum margin 47.61 s. To reproduce, run the Release Contract test
`Workflow_activation_telemetry_overhead_and_lease_margin` with
`RUNWICK_WF_OBS11=1`; reserve `RUNWICK_OBS11_ENFORCE=1` for the reference host.

### Reordered recovery

`4f0f5fc3` covers a saved 18-step chain replayed in reverse. Both inline and
deferred result cases previously produced a cut dependency list for the
next effect. A result already replaced by a descendant now retires its own
incoming dependencies without becoming a new frontier entry. Both cases
recorded the one expected edge; all 60 suspension tests passed. This does
not remove incidental edges between independent branches.

### Interrupted bulk controls

`850132aa` passed 9/9 combinations of HTTP, CLI and dashboard with the three
stores. Each case applied the first item, retried the list, then repeated the
whole request after settlement. A stale cancellation was rejected in place;
the other pause, retry, cancellation and subsequent resume each had one
history and audit entry. A run added after selection was untouched.

`bbed2de8` reads current steps and attempts for Compare, adding waits and
activation intervals for critical paths. These projections skip superseded
history, inbox and stored step results. The management/analysis selection
passed 29/29 on each provider, excluding the opt-in million-run case.

### WF21 package upgrade, restore and rollback

The earlier fixture ignored the result of its seed and post-backup
job waits. Its workflow wait could also time out without throwing,
and the shell accepted a forced kill after requesting a graceful stop.
For the retained `7990cf4b` rehearsal, each store's `ids.txt` contained
20 distinct IDs in the expected categories. The logs showed 5, 1, 15
and 14 successful jobs at seed, smoke, upgrade and rollback respectively,
with no failed-job or forced-shutdown markers. All eight completion
records matched the original v1 IDs and the two distinct v2 IDs, with
two accepted signals and two duplicate replies. These logs do not
independently prove the timer was still parked at shutdown.

The revised fixture requires the exact ID population, successful
job waits, two waiting v1 runs and one running v1 step before emitting
its marker. The shell checks exit 137 for the killed seed and 0 for
the workflow host after SIGTERM. In isolated SQLite checks, real
seed kills and graceful workflow shutdown passed. A separate read
confirmed both open waits and the running step. Malformed, truncated,
duplicate and wrong-kind ledgers failed. Missing input initially
aborted the fixture; the correction returned 1 on both package builds.

The first queue and shell-stub injections failed during setup. In
the corrected experiment a missing job lookup still let the baseline
announce `SEEDED` and smoke success on both builds. The patch returned
1 in all four cases. An impossible workflow state also returned 1
without announcing readiness. Executable stubs verified rejection of
exit 42 and an ignored SIGTERM; the unexpected seed exit used a signal
substitution. These are targeted harness checks, not a new migration
rehearsal. The `5cd61989` rehearsal used the earlier fixture.
Diagnostic report SHA-256, initial and corrected:
`9d556eb9e66555b85bc1e2692297b78ab90cad56ec28aa29c757744ea34cd59b`,
`6c7659853dbbeab6f9c1c81bfbd5d8336ca03a246c5ae62a2d135f01c4aef217`.

The `5cd61989` dual-backup rehearsal exited zero and both feeds
matched before and after. `SKIP_PACK=1` omitted the shared packing
check. Independent reconciliation on each store matched 20 unique
IDs, the 5/1/15/14 job counts, eight exact workflow results, both
accepted/duplicate signal pairs and one store ID across all six status
snapshots. The first v2 run and the post-backup job were absent after
their respective restores. The original fixture did not capture the
SIGTERM exit code or independently confirm the timer's parked state.

| Store | Revision path | Checks including setup | Summary SHA-256 |
|---|---|---:|---|
| PostgreSQL | 33→34→33 | 42/42 | `0de43489ac459265aa53e827e927b6b8302d60b51d8ecb511d86e693f4fac9c6` |
| SQLite | 4→5→4 | 42/42 | `3030ba33a67517d68034e69001ce54e4cbdadada114d25c0a73f005b644255ad` |
| Redis | 3→4→3 | 43/43 | `9a76666d9adb72b324c9b5e71649a00bd7baf5dd5176a8106ee97762fbaee827` |

The [fresh `7990cf4b` candidate](evidence/workflows-post-base/candidate-7990cf4b.json)
passed both backup rehearsals: PostgreSQL 43/43, SQLite 43/43, Redis
44/44, including shared setup. All 13 packages identified the same
commit. Verify the feed before and after each rehearsal, using the
expected full revision even when the harness is newer:

```bash
revision=7990cf4b99174c78f2aa12bd3d4e2625ec808e4b
python3 eng/evidence/workflow-feed.py "$revision" artifacts/packages > before.sha256
# Run the retained-feed rehearsal with SKIP_PACK=1.
python3 eng/evidence/workflow-feed.py "$revision" artifacts/packages > after.sha256
cmp before.sha256 after.sha256
```

Independent `sha256sum` output matched both the candidate and the
`cf8224f0` feed. Disposable copies failed for omitted, mixed-revision,
duplicate, renamed and unexpected packages, and for wrong or malformed
expected revisions. Version alone cannot distinguish these feeds.

The [dual-backup rehearsal](evidence/workflows-post-base/wf21-dual.json)
used packages from `4f0f5fc3` with the fixture and script later committed in
`9e32bae5`. PostgreSQL 33 → 34 and SQLite 4 → 5 passed 43 checks each; Redis
3 → 4 passed 44, including refusal of a server without AOF-always.
The released v0.3.0 binary was refused after migration. After restoring
the workflow-enabled backup, the original v1 signal wait was open and the
post-backup v2 run absent. The original signal ID was accepted, all three
v1 workflows and a fresh v2 returned their expected results, and resending
the signal after completion returned `Duplicate`. Restoring the separate
legacy backup preserved store identity, allowed v0.3.0 to finish the original
jobs and removed the post-backup job. Rerun on the release candidate.

The [integrated package rehearsal](evidence/workflows-post-base/integrated-packages.json)
at `3c805468` repeated the same checks in the same order: PostgreSQL
43/43, SQLite 43/43, Redis 44/44, including five shared setup checks.
The old and new feeds both use version 0.3.0; the ledger identifies
their packages by SHA-256. Graph, canonical vectors, snippet sync and the
workflow sample passed. The Linux single-file publish left six portable
lock files modified in the detached checkout, adding runtime-specific
entries and the CLI's ILLink dependency.

`8bdbf609` isolates the CLI smoke publish's intermediate outputs and
per-project lock files by runtime. On Linux x64 the Release build and
single-file smoke passed. All 13 portable lock files and six portable
assets files retained their original hashes. A subsequent locked restore
with `CI=true` passed.

`c02c4b2e` also plants a pending dispatch, payload and policy snapshot in a
revision-4 SQLite fixture and executes the job once after migration. Both
audit-sequence variants passed. The fixture copies unchanged job tables
from a current producer; the package rehearsal exercises the actual legacy
producer.

### WF23 cold installation

The `5cd61989` cold installation exited zero on 15 December at
14:42:13 UTC. The 13 consumer packages matched the WF21 feed before
and after installation, and all 26 package and symbol hashes matched
the [pinned manifest](evidence/workflows-post-base/packages-5cd61989.sha256).
Each store passed 27 checks including four shared setup checks. The
consumer restored with an empty NuGet cache and used the embedded
dashboard and single-file CLI. The unmodified SQLite sample ran, the
packaged Grafana and Prometheus assets matched `ops/`, and ordinary
jobs ran without workflow registration or telemetry exporters.

| Store | Checks | Retained CLI responses | Summary SHA-256 |
|---|---:|---:|---|
| PostgreSQL | 27/27 | 12 | `c2f702955c64030f5cfcf5f263ca41a0a441ff0ef2159a991a6f0b4f61be5eb8` |
| SQLite | 27/27 | 14 | `ff3cbdd3720c38fc09c0a5cdf67e0841b13fdfc2ab57db9d30342314149cfc9b` |
| Redis | 27/27 | 12 | `a5e85961ad7c49cc1ed7611c96fc9760c5db70e5bb894d543525c3a7f5c560ae` |

All 41 files matched the independent summary and CLI inventory,
SHA-256 `d6537fbdf2535405857c4af821da4ac9cd0f018a74846dffd7b31f3e18a58b24`.

The [order CLI checker](../../eng/evidence/wf-order-cli.jq) validates
one response per invocation before any branching. It checks the
original run ID, the completed population, charge and ship alignment,
final analysis and a `forbidden` viewer response without run data.
Applied offline to WF23 and the non-idempotent, checkpoint and
before-checkpoint WF43 captures, all 72 responses passed (six per
store per profile). All 12 negative cases failed, including an extra
JSON document, wrong coverage, duplicated steps and a leaked run ID.
Positive and negative result SHA-256:
`1b55ddf60e54287828cc64bc1fab4d73c77f7ba7049153fa5bc6e2bc385d199f`,
`bb81a290a7b2d6522252330c71eba356624339bd0544f8747205a81c584a99bf`.

The [retained `7990cf4b` feed](evidence/workflows-post-base/candidate-7990cf4b.json)
passed 27/27 checks on each store, including setup and the dashboard
step-link walk. All 13 hashes matched the WF21 manifest after installation.

The [same 13 packages](evidence/workflows-post-base/integrated-packages.json)
from the `3c805468` upgrade rehearsal matched by hash before and after the
fresh-store installation. All three stores passed 26/26 checks, including
four shared setup checks. The clean consumer restored into an empty cache,
then ran with only loopback available. The webhook, CLI, dashboard,
packaged assets and jobs-only defaults passed. The unmodified packaged
sample ran on SQLite. This feed predates the SQLite claim change.

### WF43 isolated package drill

The [same `7990cf4b` packages](evidence/workflows-post-base/candidate-7990cf4b.json)
passed the checkpoint drill 44/44 per store with usage and local export
enabled. All 13 hashes matched before and after. Killing the first peer
after the charge checkpoint left one call, one key and one effect per
store. Settlement showed three pings, one receipt, four activations and
no outstanding ownership or eligible work. Across 355 trace files all
1,038 network calls were loopback, with no DNS. The receivers recorded
101 trace and 556 metric requests; the private marker check passed.

Both pre-save controls passed 45/45 per store on the same packages
with timer competition enabled, usage off and export off. The charge
logs showed two calls with one key on each store. Deduplication left
one external effect; ignoring the key left two. Both paths saved one
charge. The stopped spans for the order identified by the CLI reported
`Duplicate` for the signal and `stale` for the timer. The final snapshot
had one receipt, five activation jobs and no open ownership. The two
profiles recorded 387 and 386 loopback calls, respectively, and zero
external or DNS calls.

The matching **post-checkpoint** kill with timer competition and export
and usage off passed 45/45 per store. Each run retained one call, key
and effect, consumed the approval once and matched the stored order
model. The obsolete timer settled while paused with no extra wake.
The 361 trace files contained 386 loopback calls and no external or
DNS calls. An earlier timeout-wrapper syntax error stopped before the
drill launched. Across the four profiles the 13 package hashes stayed
fixed, and all 2,197 captured calls were loopback.

A separate [direct dashboard access drill](evidence/workflows-post-base/candidate-7990cf4b.json)
used the same 13 packages, checkpoint cut, local exporter, usage off
and no timer competition. PostgreSQL and SQLite passed 44/44 each.
For both run and step URLs the scoped reader got 200 with no actions,
the other queue got 404, and a viewer without workflow grants got 403.
Neither denied response exposed the attention code or private marker.

Redis passed 41/44 and **did not reach the URL checks**. After a
successful partial bulk replay, the final replay and the first quote
start returned `rate_limited`. Expiry then lacked a repaired run.
The three stores recorded 237, 234 and 177 loopback calls respectively
and no external or DNS attempts. The original matrix exited 1.

The Redis-only follow-up paced admin CLI mutations two seconds apart
to respect the default 30/minute limit, including command replays.
All 13 package hashes matched before and after. Redis passed 44/44
with no rate-limit responses. Both direct URLs returned 200, 404
and 403 for the same three identities as on PostgreSQL and SQLite.
All 276 captured calls stayed on loopback; the local receiver counted
121 metric and 23 trace requests.

The subsequent [packed comparison drill](evidence/workflows-post-base/candidate-7990cf4b.json)
used pacing on all stores and the same 13 `7990cf4b` packages, verified
before and after. All **128 gates passed** (two shared, 42 per store).
For `consumer.quote` v1 versus v2, CLI, HTTP and dashboard agreed on
each store: admin and reader saw one run per version, `legacy` removed,
`quote` changed and `rate` added. The other queue saw zero runs on both
sides, empty state and attention counts, and no aligned steps. All 27
identity/transport/store assertions passed. The traces recorded 315
PostgreSQL, 350 SQLite and 310 Redis network calls, none external or
DNS. This drill predates the cleanup accounting fixes.

[Packed consumer checks](evidence/workflows-post-base/wf43-packed.json)
passed 30/30 on each store using `b0cd3942` with the product patches from
`7cbdc8bc` and `c48a7693` and the script from `120186d9`. The CLI resent
pause and resume at their original revisions. Each returned the saved
receipt and left one history row. The webhook approval reached a paused
order, which stayed ready until resume; the retry after completion was
`Duplicate`. All three local receivers recorded metrics and traces.
Across 59 trace files, none of 116 observed network calls targeted DNS
or a non-loopback address. Full isolated operator drills and WF32–41
coverage are still outstanding.

The [packed harness](../../eng/smoke-package-install.sh) covers only
part of the [WF43 matrix](../plans/durable-workflows-test-plan.md#self-hosted-independence).
Use these distinctions when interpreting a passing store summary:

| Cases | What the isolated checks show | Evidence still needed on the isolated feed |
|---|---|---|
| WF32–33 | Fork and edit replay, inherited versus fresh charge, new approval, [API permission denials, invalid edits and business-ID conflicts](evidence/workflows-post-base/wf43-branches-67d6b2e4.json) | Older-generation fork through independent pruning; unsafe and expired cuts; equivalent negative cases through CLI and dashboard |
| WF34–35 | Cancellation cleanup and replayed bulk decisions with stale items | Kill after undo before acknowledgment, automatic cleanup race and unregistered refusal; hidden and settled targets under a changed filter |
| WF36–38 | Any/all progress, duplicate webhook, early wake, obsolete single-event timer, [stock refusals on three routes](evidence/workflows-post-base/wf43-before-67d6b2e4.json) and [restart after approval](evidence/workflows-post-base/wf43-group-restart-67d6b2e4.json) | Same-timestamp group ordering, exact cutoff and final-member expiry race |
| WF39–41 | Version alignment, queue visibility, stored critical path and retry detail | Period and retention comparisons, independent overlap and tie calculations, keyboard traversal from comparison to nested child and resource views |

For WF32–35, reconcile every action across session, HTTP, CLI and
dashboard, including refusal, stale preview, lost reply and audit.
The dashboard checks here read responses; they do not exercise browser
focus or keyboard navigation.

The packed WF38 check targets the remaining `stock` member after
approval has advanced the group to 1/2. It submits the same `inventory`
message ID as a read-only caller (403), a caller restricted to another
queue (404), and an administrator with a stale revision (409) and then
an invalid payload (400). For each refusal, retain the request, HTTP
status and response, and compare the run ID, state, revision and complete
open waits with the original snapshot. The CLI must then deliver the
correct integer with that same ID and receive `accepted`, not `duplicate`.
Earlier packed passes did not exercise this sequence.

Offline review of harness `1f6e403d` confirmed **54/57** checks: six
valid paths and 48 rejected mutations using retained fixtures and a
mock HTTP endpoint. The remaining three `multi_before` cases returned
nonzero only because the mock raised `JSONDecodeError` on a POST with
two bodies. Each recorded two calls instead of one. The harness now
requires exactly one initial JSON document before constructing a
request. The original results file (SHA-256
`5a277c36ed3ba0c87d35a7aafb41f74b7c46848a30dd7b4d14ad519ba56d5317`)
counts exits only; those three rows are excluded.

The corrected `2f22853e` guard passed **15/15** focused offline checks.
Each store's valid fixture produced five GETs and four POSTs. Duplicate
documents, invalid then valid, valid then invalid, and empty input each
stopped after one GET with no request file or POST. All 15 stderr files
were empty. The raw request logs, call counts, extracted function and
three fixture hashes matched the results record (SHA-256
`3ee8ae4212dbf1230b3c75bb182d327b324870e0823f8efed526ddaf719a40d0`).
The live checkpoint drill launched with `1f6e403d`; it cannot verify
this later guard.

For the earlier four-refusal captures, run the matching verifier with
`git show 67d6b2e4:eng/evidence/wf43-stock.py | python3 - "$store_dir"`.
The verifier uses the partial group's run ID and stock wait ID, checks
the request bindings and subsequent wait snapshots, and follows that
run through the accepted delivery, sleep, wake receipt and replay,
history decision, completion and single ticket attempt. It rejects
duplicate JSON fields and multiple documents. Its inputs are saved
responses and the harness's actor/status log, not an independent
capture of the HTTP authorization headers.

The current harness checks the same four refusals by run ID, by
`consumer.release` plus business ID `packed-stock`, and through the
dashboard. A lookup must identify the partial run before the first
refusal. The dashboard uses a UUID command header as its message ID;
only the two API routes share `inventory` with the corrected CLI signal.
Run `python3 eng/evidence/wf43-stock.py "$store_dir"` on new captures.
The verifier requires an unchanged group after every refusal and checks
the rendered run and command ID for both administrator outcomes.

Offline at `053b07f4`, each store fixture sent eight mock API signals
in the expected actor and route order, with a run read after each.
A mismatched lookup stopped all three before any signal. The API-only
verifier rejected nine mutations per fixture. SQLite and Redis used
normalized history and step records; these checks exercise the harness,
not the stores or their permission enforcement.

The dashboard function completed 16 mock requests per fixture. The
checker accepted three synthetic positives and rejected 36 mutations;
the shell rejected eight injected faults. All 3,000 files in the
durable copy verified against the source captures (manifest SHA-256
`5e8ca896f64f0872cdeac4dafd195a86d2d3b9bda84113c3ced364d01e1214d8`).

**The [live checkpoint drill](evidence/workflows-post-base/wf43-stock-67d6b2e4.json)
exited 1** on packages `67d6b2e4` with harness `67614460`. Each store
passed 46 of 47 checks. All three failed at `stock-dashboard-stale:
wrong outcome or run`. The dashboard correctly returned `stale_wait`.
Its wait objects included explicit nulls for optional `WorkflowOpenWait`
properties that the API omitted. The same difference appears in all
three invalid-payload outcomes. All 36 post-refusal API reads retained
the initial wait list and revision.

The verifier now omits only null `eventName`, `dueAt`, `members` and
`received` on dashboard waits. API snapshots still compare exactly.
All 104 package-hash comparisons passed across the original and copied
feeds before and after the drill. Rechecking 420 trace files counted
1,023 loopback calls and no external or DNS attempts. Both local
telemetry endpoints received data on all three stores.

Offline, the original checker reproduced all three failures. The
corrected checker accepted all three unchanged captures, including
the invalid-payload outcome, corrected `inventory` delivery, sleep,
wake replay, history and single ticket attempt. It also accepted all
three variants omitting the optional nulls and rejected 39 mutations,
including an unexpected null key and a changed API snapshot. All 993
capture hashes matched before and after. The live drill was not retried.

The separate [before-checkpoint drill](evidence/workflows-post-base/wf43-before-67d6b2e4.json)
on the same packages with harness `7f9d2f15` passed **138/138** (46 per
store). With usage recording and export off, all 18 exit receipts were
zero and 104 package comparisons matched. Independent checks of 418
trace files found 443 loopback calls and no external or DNS attempts.
Each provider recorded two payment calls with the derived key and one
effect, four audited bulk decisions with matching history and five
replays, plus the expected fork and edit branches. All 36 stock refusals
preserved group progress. Each store accepted the corrected `inventory`
message, replayed the wake and completed with one successful ticket
attempt. This verifies the corrected checker in a live pre-checkpoint
profile; the original checkpoint exit remains 1.

### WF37: restart after partial group progress

Harness `6ca8bf6a` adds `WF43_GROUP_RESTART=on`. Use a fresh evidence
directory for each profile. The charge cut and partial-group cut occur
in different processes. After approval, the second peer must show 1/2
progress with only `stock` outstanding. The harness stops that consumer
with SIGKILL and requires exit 137. A third peer opens the same store
without seeding another order or dispatching new pings.

Before any further delivery the run and its open waits must match
the pre-kill snapshot. The application webhook must return HTTP 200
and `Duplicate` for the same approval. After that replay the stock
refusal checks must still see the same group. The trace check requires
a separate listener bind from the third peer, even on file-backed
SQLite with export disabled. Recheck a retained store with:

```sh
python3 eng/evidence/wf43-stock.py "$store_dir" --restart
```

This cut tests persistence and duplicate delivery. It does not race
the last member with expiry or establish same-timestamp ordering.

The offline guards met **54/54** expectations across three stores:
nine positive cases and 45 rejected mutations. The restart witnesses
and third-peer traces were synthetic. The complete guard manifest
verified (SHA-256 `0776fd78b64436a7a971463079bfc9f94c45cc77ec60283b5f404f0cef013728`).

The [live restart profile](evidence/workflows-post-base/wf43-group-restart-67d6b2e4.json)
passed **138/138** on packages `67d6b2e4`, with usage on and export off.
All 18 exit receipts were zero and all 104 feed comparisons matched.
On each store the killed consumer exited 137. The replacement saw the
same run and waits, and the approval replay returned `Duplicate`.
The complete run summary and wait list still matched the pre-kill
snapshot after each of 36 refusals. Each corrected delivery completed
the release. Each original order had one charge call and one effect.
Independent trace verification counted 417 files, 448 loopback calls,
three replacement listener binds and no external or DNS attempts.

### WF32–33: isolated branch refusal checks

Harness `3fd99edc` checks the four completed orders against the CLI
receipts, then submits nine API requests. For both fork and edit it
separates missing source permission from a start grant on the wrong
destination queue, checks hidden-source handling and reuses an occupied
business ID. The ninth request supplies an invalid edit. Each refusal
must preserve all four order summaries. Recheck the retained evidence
with `python3 eng/evidence/wf43-branches.py "$store_dir" --check-refusals`.

Mocked capture verified 19 requests per store using saved CLI summaries.
Offline verification rejected all 42 mutations. The guard manifest
verified (`a349926bfbeb2579eb03746c2d19d18cdaa405c5b8ffac41ee059699c1d124d2`).

The [live non-idempotent profile](evidence/workflows-post-base/wf43-branches-67d6b2e4.json)
passed **144/144** on `67d6b2e4` with usage and local export enabled.
All 18 exit receipts were zero and all 104 feed comparisons matched.
The 27 refused commands had distinct IDs. All four completed orders
on each store retained their exact summaries after every refusal.
Independent verification matched the branch histories and audits.
Across 421 traces, all 985 network calls were loopback and none used DNS.
The payment control deliberately ignored the key: on every store two calls
with the same key produced **two external effects** but one saved charge.

### Earlier stock fixture selection

For offline composites, intersect the run IDs in `consumer.release`
CLI start receipts with the runs showing 1/2 progress. This identifies
one ordinary group per store without selecting on its eventual outcome.
The dashboard-started repair also reaches 1/2, but its history includes
retry and supply-result decisions. The initial composite used that
repair on SQLite and Redis. Only **37/45** outcomes matched expectations:
both baselines failed on multiple history replies, masking the history,
completion and ticket mutations on each. Retain the PostgreSQL 15/15;
exclude both misidentified sets in full. Original results SHA-256:
`1f56d821506fd65ba81313f897d8d3c8449688077cefabf513ebbfcf4f65a77c`.

The corrected SQLite and Redis composites passed **30/30** with the
unchanged verifier. Including the original PostgreSQL fixture gives
three accepted baselines and 42 mutations rejected for the expected
reasons. All 35 CLI files matched the retained originals and each run
had a CLI start receipt. The HTTP responses were simulated. Each new
fixture used five GETs and four POSTs with empty stderr. Corrected
results and mock record SHA-256, respectively:
`5a3dca73d1d0f17932031eaee7fb33b878ad88cef16959b2e8703232069c5cb4`,
`201923356076464a4cb801c9ed9c82dd379c8f116de4131abc5de424a48388c8`.

The original shell checks accepted a missing wait list, a different
paused run, an extra step at recovery and duplicate shipping step IDs
in all nine tested WF43 store/profile combinations. The revised
[order checker](../../eng/evidence/wf-order-cli.jq) rejected those 36
cases. Across the retained WF23 and WF43 fixtures, 99 saved replies
passed and all 207 mutations were rejected, including those 36.
This was offline verification. Results SHA-256:
`de065af2937cc11aea6077356a2f135de9e5c283a9817f1d6b6d75c5fc8272d9`.

The [branch checker](../../eng/evidence/wf43-branches.py) derives the
`ship` step IDs from the SKU and the canonical workflow identity
format. Counting one successful shipment alone cannot distinguish
the fork's `book` from the edit's replacement `map`. The checker also
compares both command receipts with source history, checks the source
revision before and after each command, and requires a fresh approval
wait before each branch completes. Only the fork inherits its charge.

New WF43 captures read the administrator's audit for both sources.
The recorded target, command, actor, revisions, effect, generation
and destination must agree with history and the receipt. For captures
that predate these two audit reads, use `--legacy-no-audit` explicitly.
Those captures cannot establish branch audit parity.

The initial legacy check passed all 12 retained store/profile pairs
on `aab2032d` and `5cd61989`. Its exact script hash was not retained.
With audit rows synthesized from history, the strict checker accepted
three baselines and rejected 33 altered fixtures. It also accepted
three unexpected `sku` fields. The real `WorkflowStepSummary` exposes
`keyed`, not the business key. Those injections tested an extra field,
not a change to an existing SKU. The step IDs identify the declared
keys; they cannot prove what a warehouse actually shipped.
All 7,294 input, fixture and case manifest entries matched.
Legacy log and initial strict results SHA-256:
`6952e07e0f5e3117b8c1973dc2980bdd8fc53e76ba86409292fe6f11889f4846`,
`4837e0a4c6a790a4e4cd22909c87e6018131fb0964bfbc48ea7dc8ed5cf928db`.

The `ff44606e` correction passed all 42 targeted offline checks.
The three synthetic-audit baselines passed and all 39 mutations failed,
including the three previously accepted `sku` injections. On each store
both branches rejected swapped `book`/`map` step IDs, an exposed `key`,
false `keyed` and incorrect ordinal, occurrence or kind. The tested
checker matched the committed file byte for byte. Results SHA-256:
`359fa8d6cd79feb950241bb0240e443320b1810b055dfddaf1008c7143e2a6f2`.

The `90862f20` drill adds a stale cancellation before each bulk pause
and resume. Its audit snapshot predates cancellation. Use
`python3 eng/evidence/wf43-bulk.py <evidence-dir>/<store> --legacy-90862f20`
only for that partial evidence: four derived command IDs, five replays
and three audited decisions.

New drills capture both histories and audits after cancellation and
before supply. They run `python3 eng/evidence/wf43-bulk.py <evidence-dir>/<store>`
without the legacy flag. It derives each item command ID from the
batch and run UUIDs, compares interrupted and complete submissions,
and requires matching history and audit entries for all four actions.
The actor, operation, effect and both revisions must agree; the receipt
must identify the same command, generation and resulting revision.
The paused target stays at `needs_attention` until cancellation, so
resume and cancel must each use the preceding decision's revision.

Offline, all three retained retry/cancel fixtures passed after adding
synthetic pause/resume records. The initial checker missed an extra
decision with a different command ID. Checking the bulk-operation
count on the two targets rejected all 27 mutations while allowing
the recorded `RevealPayload` entries. The fixture hashes were unchanged.
Offline results SHA-256:
`00c68a7308690162dc6f385c8e60c77aa1df751213c38d8d8f2363b96535060c`.

The four-decision checker initially accepted synthetic pause/resume
revisions later than cancellation. After enforcing continuity, it
rejected all three inconsistent baselines, accepted the three corrected
chains (7→8→9→10) and rejected 33 mutations. Six broke a revision
link while keeping the audit and history consistent with each other.
These are offline fixtures, not a live four-decision drill. Results
SHA-256: `82e72f27119201ab15a183b7c8aa7561e3381c2b5c05981fc4b47c741d373b76`.

#### Checking the original order's payment key

Run `python3 eng/evidence/wf43-charge.py <evidence-dir>/<store> <profile>`
on a saved drill. The external order UUID identifies the charge, while
the workflow run UUID identifies the execution. The checker reads the
run bound by both peers and the charge step ID in the parked and
completed CLI snapshots. It independently encodes the effect key for
application `consumer`, that run and step, and generation 1 using
[spec 02 §§7–8](../spec/02-serialization-and-wire.md) and
[spec 24 §13.5](../spec/24-workflows.md). It compares the hash of
the hex key with every call, so two calls with the same **wrong** key
cannot pass just because they agree.

| Profile | Calls after recovery | External effects | Saved charges |
|---|---:|---:|---:|
| `checkpoint` | 1 | 1 | 1 |
| `before` | 2 | 1 | 1 |
| `nonidempotent` | 2 | 2 | 1 |

These are the expected counts for the original order, before any
branching. The effect file present at the cut must survive recovery,
including when the fake payment service ignores the key.

Offline verification passed on 12 retained store/profile captures:
the `aab2032d` checkpoint and before drills and two historical
non-idempotent controls across three stores. All eight corrupted
copies were rejected, including a consistent replacement of the key
in both ledgers and a non-idempotent control that lost the original
effect but still had two files. Offline results SHA-256:
`0dfab6a7cc6da2eb9e8f82bf6b0f498061543109de43dc63635860678e118345`.

#### Packed recovery results

The [ordinary `5cd61989` checkpoint drill](evidence/workflows-post-base/wf43-checkpoint-5cd61989.json)
passed **138/138** checks on harness `1f6e403d` with usage and local
export on and the timer race off. The drill and launcher both exited
zero, with all 14 exit receipts verified. The source and copied feeds
matched the 26-row package and symbol manifest before and after the
drill. Across 417 trace files, all 1,059 network calls stayed on
loopback and none targeted DNS. Each store exported traces and metrics;
the receivers recorded no uninspected bodies or private-note matches.

The [24 branch captures](evidence/workflows-post-base/wf43-checkpoint-branches-5cd61989.sha256)
cover the original and replay receipts, source audit and source history
for six distinct commands. Each store recorded a fork at 13→14 and an
edit at 18→19. The administrator, destination and source revisions
agreed, and the strict branch checks passed on all three stores.

The PostgreSQL summary closed at
15:47:44 UTC on 15 December: **46/46**. The charge ledger showed one
call and one effect. The bulk ledger matched four commands, five
replays, four audits and four history decisions. Rechecking 137 trace
files found 329 network calls, all loopback, none to DNS.

The independent stock verifier matched the live run
`01a27a61-8603-77aa-8368-8eb72ca03413` to its CLI start. The 403,
404, 409 and 400 refusals preserved revision 7 and 1/2 progress.
The corrected `inventory` delivery was accepted. The sleep at revision
10 was woken once (10→12), replayed and followed by completion at 14.
All 27 stock and run-specific CLI files matched the saved manifest.
Summary and manifest SHA-256, respectively:
`b2c97f23a4b4333c26fff4a7335136581e24eb728cbdab246aa3fba742e348aa`,
`560694c0cdd9541778e985e56f76ad490f9dd6002a3674718641548dc3b37a85`.

SQLite also passed **46/46** on this profile. Run
`01a27a66-a164-7f47-b54d-23eda48e32e8` matched its CLI start and
preserved the partial group through all four refusals at revision 7.
The corrected delivery was accepted, wake advanced 10→12 with one
history decision and an identical replay, and the run completed at 14.
The payment key matched one call and one effect. The four bulk command
IDs matched five replays, four audits and four history decisions.
All 365 observed calls in 144 trace files stayed on loopback with no
DNS attempts. All 28 stock and run-specific CLI files verified.
SQLite summary and manifest SHA-256, respectively:
`d51d89d6d4a274eae6f06bcd5edbed3d50e0fb3ceea010bc10540448d7d2bbb2`,
`f6ecbca1d2fb9c19d6fe7207c5bd99e56049d73ff9ca5c03b661ac27bcc3fab3`.

Redis passed **46/46** with one payment call and one effect. The four
bulk decisions matched five replays, four audits and four history
decisions. All 365 calls in 136 trace files stayed on loopback with
no DNS attempts. Redis completed the same signal sequence on
`01a27a6c-6da4-726d-9526-f8f767c0cbd1`. The [three-store record](evidence/workflows-post-base/wf43-stock-5cd61989.json)
binds each business ID to its CLI start command. All 12 refusals left
the full run summary and open waits unchanged at revision 7. Each
corrected delivery reused `inventory`, led to the sleep at revision 10
and completed at 14 after the wake and its replay. The group and member
IDs matched across stores; the three run IDs were distinct. All 82
files in the three manifests verified. These checks cover one partial
group per store, independently of the combined drill exit.

The `5cd61989` idempotent before-checkpoint drill passed **135/135**
checks with harness `bfed061e`, exit zero. The first launcher stopped
at the package-count check before checkout. The corrected launcher
ran one drill. Both source and copy matched all 26 hashes and the
13-package consumer manifest before and after. Usage and export were
off. All 442 observed network calls across 419 traces stayed on
loopback, with no DNS attempts.

On each store, two payment calls used one key and produced one effect.
The [six live branch audits](evidence/workflows-post-base/wf43-before-5cd61989.json)
agreed with source history and replay receipts, including the branch
destination. Fork advanced source revision 13→14 and inherited the charge;
edit advanced 18→19 and charged anew. Both required fresh approval.
The shipment step IDs matched `book` and `map`, respectively. This
establishes parity for these two successful actions, not the remaining
denial, pruning and failure cases in WF32–33.

| Store | Checks | Trace files | Calls |
|---|---:|---:|---:|
| PostgreSQL | 45/45 | 136 | 147 |
| SQLite | 45/45 | 147 | 145 |
| Redis | 45/45 | 136 | 150 |

The `5cd61989` checkpoint timer race with harness `4b606a24` passed
**138/138** checks, exit zero. The 26 package hashes still matched
after teardown. All three captures showed `Duplicate` for the signal
and `stale` for the wake on the original order. Five activation jobs
produced four recorded activations (`start`, `wake`, `timer`, `wake`).
SQLite initially showed one lease and one active job; both cleared
before the settled race snapshot. Each store recorded one payment call
and one effect, four matching audit/history decisions and five replays.
All nine order CLI predicates passed offline per store, including the
recovered, held and completed step checks. Usage was on and export off.
Across 413 trace files, none of 436 calls targeted external addresses or DNS.

| Store | Trace files | Calls | Summary SHA-256 |
|---|---:|---:|---|
| PostgreSQL | 137 | 148 | `3a9022305adbf63c513ac0baef8528cedb18899c7158c1e1477d755e8deab926` |
| SQLite | 142 | 140 | `a2fcfbcc78ac93341c29127c83daf2a99042cfd7d426e631715434ad07adef47` |
| Redis | 134 | 148 | `7866f56487bd303bbd80750b4a463696aed4fdbae3ee37bddf9c9eb516b97fd8` |

The `5cd61989` non-idempotent control passed **132/132** gates, exit
zero. On each store an independent check with `4b606a24` matched both
calls to the key derived from the original run and step. The first
effect survived and the fake created a second effect, while the CLI
showed one saved charge with one attempt. Four control decisions matched
their audit and history entries. Across 407 trace files there were 980
network calls, none external or DNS. Usage and local OTLP were on.

| Store | Gates | Trace files | Calls | OTLP metrics / traces | Summary SHA-256 |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 44/44 | 134 | 329 | 152 / 30 | `cbe4aaa595f21c1b6ea4d5b698ba82e51dc91f1d2d38549add9a580ed65d672d` |
| SQLite | 44/44 | 139 | 322 | 153 / 32 | `2a0b0cd7fb13d788dd744ceab3bfd5238969026c233a79c91ab173280f784526` |
| Redis | 44/44 | 134 | 329 | 151 / 30 | `a5fcdcf6758aa82c1cd88e41d65e16fecab1f2afe15647394c3bac4bd2d693dc` |

The checkpoint drill on `aab2032d` with harness `90862f20` exited
zero, **132/132** gates. Rechecking all 399 trace files found 966
network calls and no non-loopback or DNS attempts. Local OTLP counts
are requests, not individual metrics or spans.

| Store | Gates | Trace files | Calls | OTLP metrics / traces | Summary SHA-256 |
|---|---:|---:|---:|---:|---|
| PostgreSQL | 44/44 | 130 | 322 | 151 / 30 | `f47126cd61d7b4ad27976f2538b5d043192d377ec1c179a3158ae6d7bb9623c5` |
| SQLite | 44/44 | 139 | 321 | 152 / 32 | `101a781920abdd22cdb37be92946533c189da913a0f598316baebdc19eb463ff` |
| Redis | 44/44 | 130 | 323 | 151 / 28 | `6d8f6da6aad1c247024bfb3dd462fae4d955d81d63a1acfd91701e725e5629d3` |

On each store, seven bulk responses reconciled four applied command
IDs, five replays and three audited decisions in legacy mode. Separately,
both stale command IDs matched their batch and run; both submissions
of each returned identical `stale_revision` results. PostgreSQL pause
and resume audits recorded revisions 7→8→9. Cancellation returned
revision 12 and a later read showed `cancelled` at 14. The later
read cannot substitute for the missing cancellation audit.

The separate `aab2032d` before-checkpoint drill with `63ef6c6c`
passed **129/129** gates (43 per store), exit zero. With usage and
export off, each store recorded two identical charge calls and one
unchanged effect file across recovery. The strict checker reconciled
four derived command IDs, five replays, four audits and four history
decisions per store, including cancellation. Rechecking all 413 trace
files found 437 calls, no OTLP connections and no external or DNS
attempts.

| Store | Trace files | Calls | Summary SHA-256 |
|---|---:|---:|---|
| PostgreSQL | 136 | 148 | `ce662d238cd571a5bb58ada80f4c3bab1cb08e9c7935d10f9a29dea973d99e12` |
| SQLite | 143 | 141 | `681f5aa8b9274f25c8d6f75b3343e5e007730c23d7c8278a89a43443c34088b2` |
| Redis | 134 | 148 | `bc7778bee1b7cd40d68eaf712c2509971155976016898ca746f3129cec526327` |

The [extended consumer](evidence/workflows-post-base/wf43-operators.json)
used packages built from `c4b08fa1` with the dashboard update in `dab20b35`.
First, PostgreSQL rejected the fork twice across two runs, while SQLite and
Redis passed. In the first PostgreSQL run shipment ordinal 2 finished 127 µs
before ordinal 1. That makes a cut at ordinal 1 ambiguous under §13.5;
the original CLI response only identified `workflow_fork_blocked`.
`1e330926` keeps the parallel order and starts a separate one-line order
for the fork. Reusing the package feed with fresh stores, all 31 checks
passed per store (the two package-build checks were omitted). Fork inherited
the charge, edit charged anew, and both required fresh approval. Repeated
commands returned the original receipts with one history entry each.
The CLI and dashboard agreed at 1/2 group members, the reusable ticket ran
once and early wake replayed. All 346 network calls across 176 trace files
were loopback with no DNS.

The `repair` run on the older packages failed the same check on each
store: after the interrupted retry/cancel file and both expected refusals,
the valid integer was rejected too. The `supply` run packed `1a2a5207`
with the supply fix and `7afc559d` fixture (hashes in the extended consumer
ledger). All 34 checks passed per store. The replay flags progressed from
`[true,false]` to `[true,true]`; stale revision and invalid JSON type left
the current revision unchanged. Supplying 7 then resumed the release.
The three receivers recorded local traces and metrics; all 478 network
calls across 270 trace files stayed on loopback with no DNS. This feed
predates the scoped-read and separate Redis result changes.

`2eec6285` reused the `supply` feed with fresh stores. All 33 checks
passed per store, including the consumer and CLI builds. With one run
per pinned version, the CLI and dashboard agreed on removed, new and
changed-contract steps and withheld p95 for both sparse samples. The
dashboard critical path included the new rate step. Its failed and
successful tries both showed process usage and no overlapping attempt.
All 534 observed network calls stayed on loopback with no DNS.

The `roles` run also passed 33 checks on each store using that feed. A
default-queue reader saw the failed run; a reader scoped elsewhere got
404. Reader and controller got 403 on direct disclosure. Support alone
retrieved the private fixture value, with one `RevealPayload` audit row
for its identity and reason. The controller had only read and supply
permissions on the default queue. It handled both expected refusals and
the successful supply and replay. No private marker appeared in the
checked dashboard response, host log or CLI responses. All 536 recorded
calls stayed on loopback with no DNS.

`a1e03a64` also checks that the operator run ID is present exactly once
and that each CLI response has a trace with parsed network calls. All
three `supply` captures passed. Missing, empty or unmatched traces,
unparseable addresses, DNS, external addresses and missing, malformed
or repeated IDs failed. Synthetic trace and metric exports passed; an
empty, encoded or marker-containing body failed the new receiver check.
That check searches raw uncompressed bytes, not decoded telemetry fields.

The `restart` run packed `c0e6507b` with the consumer changes through
`eaffd266`. An initial runner timeout interrupted the rehearsal. The
completed run passed 40/40 checks on each store, including four shared
setup checks. The first one-slot process started the same business order
twice and killed itself in the synchronous checkpoint stop callback,
after the charge was saved but before the handler could publish the wait.
The replacement saw the same run ID, reached approval and handled three
ordinary jobs. The external fixture saw one charge call and one effect;
the CLI showed one saved charge. Both shipments succeeded on their first
try, the receipt ran once, and the post-completion signal was a duplicate.
The 297 traces recorded 715 loopback calls and no DNS. This version
appended both peers' calls to one host trace per store. The local receiver
counted 73 trace and 319 metric requests without the private marker.

The `before` run used the same 13 packages as `restart` (identical hashes)
and killed the first process after the external effect but before saving
its result. Each store passed 38/38 checks. The replacement called the
payment service again with the original key. Each ledger recorded two
calls but **one external effect**; the CLI showed one saved charge.
There were 685 loopback calls across 299 traces and no DNS.

The `shipping` control in `ab4252ed` used the earlier `supply` feed
and a fake payment service that **ignores** idempotency
keys. Each store passed 38/38 checks. Killing the worker after the effect
but before the save produced two calls with the same key, **two external
effects**, and only one saved charge. The durable result cannot guarantee
an external service charged only once. The webhook aborted the accepted
approval response; the immediate retry returned `Duplicate`. One shipment
remained in flight until the other's second try, and the receipt ran once.
All 729 observed network calls were loopback with no DNS.

The `stale-tab` SQLite run passed 37/38 checks. The dashboard returned
the same run on both start requests. After the bulk retry the controller's
older step page reported `stale_revision`. The API and CLI agreed on the
failure, and audit showed one admin retry and one controller supply.
Egress verification **failed**: the separate first-peer trace contained
only SIGKILL records. With a file-backed store and no exporter on that
peer, no outgoing call was required. The ledger leaves network totals
unknown for this attempt.

The `ledger` checkpoint drill on the unchanged `3c805468` WF21/WF23
feed passed 38/38 on PostgreSQL and Redis and 37/38 on SQLite. SQLite
failed the same first-peer trace requirement. All three kept snapshots
of one charge call and one effect at the cut and at completion. The
approval reply was dropped, its retry deduplicated and both shipments
depended on the saved charge. The network requirement remains part of
the verdict even when all recovery checks pass.

`cfef729a` requires the first peer's successful loopback HTTP bind on
port 5800. The replacement and every CLI invocation still need outbound
observations. Twelve gate checks included rejection of the killed-only
trace, a failed bind, a wrong address, DNS and missing evidence. With
fresh packages from `8bdbf609`, `bind` passed 40/40 per store at the
before-save cut. First peers made 4 PostgreSQL, 0 SQLite and 8 Redis
outbound calls. Across all 301 traces, all 697 calls were loopback and
none used DNS. Each replacement reused the original binding and key,
with two payment calls and one effect. The dashboard start replayed its
redirect; the stale controller tab lost to bulk retry, and the API and
CLI identified the same failure.

The matched `bind-control` drill deliberately ignored the provider key
on the same 13 packages. All three stores passed 38/38 checks with two
same-key calls, **two external effects**, and one saved charge. The
309 traces contained 631 loopback calls and no DNS.

The `settled` checkpoint run used those same packages and passed 40/40
checks per store. Direct store snapshots agreed across providers:

| Phase | Permits | Leases | Child links | Eligible or active jobs | Pings done | Receipts done | Activations done | Future timers |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Parked | 0 | 0 | 0 | 0 | 3 | 0 | 1 | 2 |
| Completed | 0 | 0 | 0 | 0 | 3 | 1 | 4 | 2 |

The approval timeout and whole-run deadline were scheduled in the
future. The two snapshots establish quiescence at those points, not
permit acquisition during the body. The 304 traces recorded 623 loopback
calls without DNS. Each charge ledger contained one call and one effect.

A [publication-only drill](evidence/workflows-post-base/operator-recovery.json)
on those packages passed on all stores. The preview kept `prepare` and
invalidated `publish` and `notify`. Generation 2 used a different key,
held the publishing body through cancellation, then drained it before
checkpointing `withdraw`. Only generation 1 sent a notification. Both
commands replayed with one history entry each; the old publish attempt
was listed separately. This targeted host skipped the initial peer cut.

The [exporter-free WF23 run](evidence/workflows-post-base/operator-recovery.json)
with the same feed and `5c0312b8` order-page checks passed 27/27 on
each store. The list linked to the completed order. The run, empty
operator history and all three step pages matched the CLI and expected
charge → two shipments. These were HTTP visits to dashboard routes.

The fresh `pages` checkpoint drill (`5055fb82` plus the `5c0312b8`
harness) passed 44/44 per store, including setup. It combined the
one-slot restart, settlement snapshots, dashboard route walk, stale tab
and publication cancellation in one installation. Each store recorded
one charge call, one key and one effect. The [package and trace ledger](evidence/workflows-post-base/wf43-operators.json)
records the 13 packages, 361 traces, 770 loopback calls and zero DNS
or external calls. The local collector received 75 trace and 313 metric
exports. This feed used `app-0DkEzKCv.js`, before the editor change.

The `model` before-save drill on the retained `bind` feed passed 43/43
per store. `eng/evidence/wf43-order.py` reads the isolated store after
settlement. The [normalized observations](evidence/workflows-post-base/operator-recovery.json)
agreed on all three providers: one consumed approval, two keyed shipments
depending on it, one exception then a successful retry for `pen`, a
sleep depending on both shipments and a receipt depending on the sleep.
The four activations were start, wake, sleep timer and wake. Two charge
calls used one key and produced one effect. The 360 traces recorded 775
loopback calls, no external calls and no DNS.

The clean `26bbde78` pack (`reconciled`) brought the physical model
into the checkpoint drill. All 45 checks passed on each provider,
including setup. The 13 package hashes, 362 traces, 759 loopback calls,
zero DNS or external calls, 73 trace exports and 301 metric exports
are recorded in the [WF43 ledger](evidence/workflows-post-base/wf43-operators.json).
The dashboard asset was `app-DR7nGU6w.js`.

The [same-feed installation and restore rehearsal](evidence/workflows-post-base/reconciled-install.json)
used `SKIP_PACK=1` and checked all 13 hashes before and after each
drill. WF21 passed 42 checks each on PostgreSQL and SQLite and 43
on Redis, including both legacy rollback and workflow-enabled restore.
WF23 passed 27 checks on each store. Counts include shared setup.
The old feed matched the earlier v0.3.0 rehearsal. These packages
predate the Redis moving-cell and dashboard pagination fixes.

The same 13 packages were copied and rechecked for three more profiles:

| WF43 profile | PostgreSQL | SQLite | Redis | Charge calls / effects per store |
|---|---:|---:|---:|---:|
| Checkpoint, exporter and usage off | 42/42 | 42/42 | 42/42 | 1 / 1 |
| Before save, key honored | 42/43 | 43/43 | 43/43 | 2 / 1 |
| Before save, key ignored | 43/43 | 43/43 | 43/43 | 2 / 2 |

All three profiles saved one charge. The order model and settlement
counts matched. CLI and both dashboard readers agreed on the version
changes. The `rate` attempts were `retry`, then `succeeded`, with
measurements absent in the off profile. That profile had no receiver,
exporter configuration or connections to ports 4317/4318.

The original PostgreSQL before-save gate rejected a successful bind
split across two strace lines (thread 1526016, lines 280 and 283).
The parser now pairs a pending bind only with its own thread's successful
return. Five invalid pairings were rejected and an interleaved valid
one passed. Rechecking all nine unchanged captures counted 383, 785
and 793 loopback calls respectively, with zero external or DNS attempts.
The ledger retains the original failure and separate recheck hashes.

The `expired` and `race` checkpoint runs on that feed **failed** the
asset check on all three stores (42/43 and 45/46 per store). The
`60b4e302` harness compared the served `app-DR7nGU6w.js` with its
own checkout, which had already replaced that file. Both runs passed
the new expiry check. After a completed repair was backdated 30 days,
the installed worker expired it. Reader and controller got 403 on
reveal, support got 410, dashboard detail was empty and exactly the
original support disclosure remained in audit.

In `race`, the retry met the timer's job-processing span while paused.
The obsolete job settled: two successful activation jobs and one
future job before resume, five successful activation jobs and one
receipt after completion. The physical history still had four workflow
activations. These totals distinguish job settlement from handler
execution; that first barrier did not identify the wake span itself.
The two profiles recorded 387 and 978 loopback calls respectively
and no external or DNS calls.

The [non-idempotent timer control](evidence/workflows-post-base/packed-timer.json)
on the same 13 packages checked the stopped wake and signal spans
against the order ID. PostgreSQL passed 45/45, including `stale` and
`Duplicate`, two external charges with one key and one receipt.
SQLite passed 23/45 and Redis 39/45. Both recorded only a duplicate
signal that timed out waiting for the barrier. Their paused ready
snapshots were updated 174 ms and 419.853 ms after the approval
deadline respectively. Each completed with two steps and no receipt;
Redis still had one pending message. A paused ready run with no open
waits did not prove consumption. The drill now requires the stored
message to point to the resolved approval wait before resume.

The SQLite host later exited with an unhandled `ObjectDisposedException`
in `SqRunner.ReadAsync`'s `sqlite3_interrupt` callback. This is separate
from the missed barrier. The three capture sets recorded 276 loopback
calls, no external or DNS calls. The retained-feed check now compares
both asset types at the dashboard package's repository commit.

The matching idempotent `claim-race` profile on the older packages
passed 45/45 each on PostgreSQL and Redis. Two same-key charge calls
produced one effect, the stopped spans recorded `Duplicate` and `stale`
for the same order, and the final model matched. SQLite passed only
11/45: its replacement host also crashed in `sqlite3_interrupt`, this
time before the approval race. All 423 captured calls were loopback.

The [fresh `cf8224f0` package run](evidence/workflows-post-base/packed-timer.json)
with the SQLite interrupt fix passed 47/47 checks per store, including
setup. All 13 package repository revisions and hashes were verified.
With exporters and usage recording off, all 382 calls were loopback.
Each non-idempotent charge was invoked twice with the same key and
produced two external effects but one saved charge. The original
approval was consumed before resume. The competing retry and timer
reported `Duplicate` and `stale`; five activation jobs settled, four
ran the workflow, and one receipt was sent. SQLite did not crash.

The test host buffered the successful controller supply response,
logged the serialized decision and closed the connection without
sending it. A fresh CLI process submitted the same command. Its
decision matched every field except `replayed`; history and both
audit reads showed one supply by the controller. Worker-driven
expiry subsequently closed disclosure on every store.

The matched `drop-before` control reused the same 13 packages and
harness patch. Package hashes matched before and after the drill.
It passed 45/45 checks per store with two same-key charge calls,
**one external effect** and one saved charge. The stopped spans,
held approval, settlement snapshots, physical history, lost supply
reply and both audit reads matched the non-idempotent drill. All
388 network calls across 365 traces were loopback, with no DNS.

The SQLite reader now disposes a deadline registration before ending
the snapshot or returning the handle. Unlike stopping a `Timer`, this
also waits for an interrupt already running. The [SQLite selection](evidence/workflows-post-base/selected-runs.json)
passed 3/3: firing an old deadline inside the next statement did not
abort it, the active deadline interrupted with code 9, and failed reads
left no armed callback after close. The forced workflow timeout and
long WAL readers with concurrent renewals also passed. This selection
does not repeat the packed host failure under the original load.

### Comparison regressions and transport setup

The `compare-coverage-red` barrier inserted a second ready run between
the count and the duration sample. All three stores reported coverage
2 instead of 1. `compare-state-red` returned `charge` and `legacy` from
a completed run for a waiting-only comparison on PostgreSQL and Redis.
SQLite first exceeded the query budget during setup; its unchanged
binary reproduced the alignment failure in `compare-red-isolated`.

The first adapter builds omitted the shared comparison source and
failed with CS0103. The provider version cases passed once per store.
After linking the source, `linked-parity` passed all nine start/group
cases and six CLI comparisons. The other twelve comparisons failed in
the test helper because HTTP and dashboard tests disable reflection
serialization. These [original results](evidence/workflows-post-base/selected-runs.json)
do not establish a transport discrepancy.

`compare-population-scale` passed 6/6 on each store. A short page
now supplies its own counts and completed-run IDs. Identical sides
reuse the observation. The concurrent start produced two ready runs
and 100% coverage; neither waiting nor failed filters aligned any
steps. With one old completion behind 1,000 newer ready runs, the
duration sample had zero completions but still aligned the older
run's two steps. Full pages use an independent count and can reject
incompatible denominators; this is not a cross-query snapshot.

With source-generated comparison JSON, `typed-parity` passed 27/27
across the three stores and HTTP, CLI and dashboard. Period and version
cases compared the entire typed result with the session except the
observation clock, including sparse data and unequal retention. Group
cases started through each transport, reused the implicit command
binding through the session, rejected a different input and returned
the original run after completion without adding control history.

`baseline-parity` passed 9/9. For a completed target with two keyed
steps and four tries, each surface matched the session's entire analysis
except its observation clock. Active and backoff totals matched durable
attempt intervals. The baseline excluded the target, a waiting peer and
another version. Four completed peers withheld the median; adding the
fifth gave 3,000 ms for durations of one through five seconds.

The additional `fork-compare` cases passed 9/9. Five real forks
per case inherited `charge` and ran only `legacy`. Each side counted
five charges; the source median matched the middle stored attempt
time, and the fork median was zero on every surface.

### Critical paths across child snapshots

The [fixed-history tests](evidence/workflows-post-base/selected-runs.json)
on both `750d38a1` and `6bd81702` produced 9,000 and 8,000 ms of path
for a 7,000 ms parent. The child's lifetime ended before the wait or
started after it. Expansion attributed time outside the wait to result
delivery or child startup. The analyzer now keeps the six-second wait,
reports `child_interval_mismatch` and withholds rankings. A child
spanning both boundaries still contributes exactly six seconds.
The corrected analyzer and hand-calculated fixtures passed 14/14.
These synthetic snapshots test arithmetic, not the frequency of
inconsistent child clocks on any provider.

### Operator receipts after sender replacement

On each store `Every_operator_control_whose_reply_was_lost` now
interrupts nine requests before store entry, verifies the source revision
and history are unchanged, then drops the answer after commit. A fresh
service provider replays the original command and expected revision.
Retry, typed supply, pause, resume, fork, cancel, edit and rerun, wake
and in-place rerun each left one command row. The three
[provider cases](evidence/workflows-post-base/selected-runs.json)
passed. The pre-dispatch interruption does not exercise a rollback
inside a database transaction.

`5c2b66a0` added the tenth control, compensation. A fresh caller recovered
the original receipt after the refund and undo marker were saved. All
three provider cases passed. The first SQLite invocation ended at the
runner's 120-second limit before returning a result.

The subsequent SQL-only variant installed an `AFTER INSERT` trigger
on workflow audit rows in each private database. All ten controls
reached that injected exception, after the effect and history writes.
Each rollback left the original revision and zero history, audit and
receipt rows for that command. Removing the trigger allowed the same
command to commit, lose its reply and replay. PostgreSQL 18 and SQLite
each passed both cases (`operator-rollback` TRX). Redis uses separate
write-prefix tests for all ten control actions.

### Redis publication across producer replacement

The extended `redis-all-prefixes` selection now advances the injected
write number until Redis explicitly reports publication, then loses
the final connection reply separately. All eight fixtures passed:
start 20, charge save 7, park 22, finish 21, pause 10, continuation 39,
direct signal 23 and buffered signal 5. This covers 147 positive cuts
and eight connection losses for these specific payloads and paths.

The [branch and control TRX](evidence/workflows-post-base/selected-runs.json)
add **254 write cuts and nine final reply losses**. The first selection
passed 7/7 (two branches and the previous five transition cases); the
second passed all seven remaining actions. Publication occurred at write
30 for fork, 27 for edit, 22 for resume, 29 each for cancel and wake,
31 each for retry and supply, 32 for rerun and 23 for compensation.
The interrupted sender was disposed before replay. Branches retained
one business binding and the original branch ID in history and audit;
only the fork inherited the first step. Other cases checked the receipt,
one decision per command, body counts, generation and, where applicable,
the supplied value or one refund and undo marker. These are specific
fixture paths, not all state and payload combinations.

The Redis CI gate now requires the five transition rows, continuation
and both moving-cell cases alongside the two signal paths, admission
profiles and control proofs. The [16 required cases](evidence/workflows-post-base/selected-runs.json)
passed together on `60b4e302`. The checker accepted the real TRX
and rejected each of 16 copies with one required result removed.

The expanded checker requires the nine additional operator rows.
An offline composite of 393 distinct passing results from multiple
builds passed the gate; removing any one new action failed with the
expected action name. This verifies selection, not a 393-test run.

The [WF11 signal checks](evidence/workflows-post-base/selected-runs.json)
interrupt both delivery to an open wait and early inbox delivery at
writes 1–5, then separately lose the final connection reply. Each
replacement producer resends the ID with a different value. On both
paths it received `Duplicate`; the original value reached the handler
and one matching inbox row named the consuming wait. The application
step ran once per case.

The separate `ack-timer` proof on all three providers dropped an
approval reply while the workflow was paused. It released the due
timer claim and a changed-value retry together at store entry. The
retry returned `Duplicate`; the obsolete timer settled without
re-entering the handler. Resume delivered the original value and
produced one shipment, two workflow activations in total and one
consumed message. All three [cases](evidence/workflows-post-base/selected-runs.json)
passed. This test uses the harness, not the packed installation.

The initial early-delivery test expected a partial publication at write
5. That is the **last** write on that path: the Lua script reports
`INJECTED reply lost after write 5` instead. The corrected test requires
that exact distinction. Both rows passed (12 cuts total) with Redis
AOF-always. This samples the direct wake's prefix, not every write.

## CI and browser checks

The shared branch and repair scenarios now compare each submitted ID,
actor, reason, operation, effect and revision pair with its management
audit and workflow history, including generation and visible branch ID.
They run each scenario through the session and then the selected
transport. The first audit assertion incorrectly assumed a revision
increment of one. All nine repair cases observed 8 rather than 7:
returning a run to ready can advance its revision before the control
is recorded. Requiring a strict increase and an exact audit/history
match passed [18/18](evidence/workflows-post-base/selected-runs.json)
across HTTP, CLI and dashboard on the three stores. These are endpoint
checks; the browser drill is separate.

The [bulk and disclosure selections](evidence/workflows-post-base/selected-runs.json)
each passed nine cases across the same transports and stores.
For bulk, the session and transport operated on fresh targets. The
test independently derived the CLI's per-run command IDs, verified
pause, resume, retry and cancellation against audit and history, and
found no decisions for stale or unselected targets. For disclosure,
each transport returned the same protected group result as the
session. The two disclosures had distinct audit IDs and command IDs,
the expected actors and reasons, and no private value in audit details
or subsequent run reads. Neither changed generation or revision.
HTTP and dashboard responses carried `private, no-store`.

The follow-up `signal-parity` selection passed all nine combinations.
Each transport delivered the approval. The session retried with a
different value after partial delivery and the transport retried after
completion. Both HTTP and CLI returned `duplicate`; the dashboard
redirected to the same run. HTTP and dashboard sent the original wait
and revision, while CLI used its run and message ID options. The
audited result contained the original value.

`ea615b06` makes the provider gate require operator and compensation
reply recovery as well as all four first-proof profiles. Redis must
also exercise both interrupted signal paths. The scheduled SQLite
portability lane explicitly requests first-proof only. SQLite and Redis
gate checks used assembled passing TRX rows and rejected individual
omissions. An initial PostgreSQL checker exercise used substitute
profile rows. A subsequent [single PostgreSQL 18.7 run](evidence/workflows-post-base/selected-runs.json)
passed all six real cases and the gate rejected each omission.

`4358685a` requires the expiry retry as well as the lost-acknowledgment
proof for both SQL outbox sources. The checker accepted the 14-case
run for each destination. It rejected all 12 individual omissions, each
with the other 13 passing cases still present.

`399b00e7` addresses a CLI-only bulk conflict: two spellings of the same
run ID produced the same item command ID, even for different actions.
SQLite advanced the revision from 1 to 2 on a pause/cancel file before
the second command could succeed. The CLI now rejects the file before
submission. A corrected file with the same command ID applied normally.
Including interrupted bulk replay, the selection passed 2/2 per store.

`dab20b35` keeps open waits in the waterfall after the analysis response.
The ranked delays intentionally omit approval waits. The old assets failed
`open approval missing or duplicated after analysis` in Chromium.
On SQLite the workflow flow passed 13/13 in Chromium, Firefox and WebKit
separately, including removal after completion. For the three-day label
check only, the browser advanced the observation timestamp in the read
response and blocked external requests. This is rendering evidence, not
three days of timer operation. The build and permissions suite passed
8/11 initially (three Redis connection failures), then 11/11 on retry.

The [integrated browser matrix](evidence/workflows-post-base/integrated-browsers.json)
at `3c805468` passed 279 checks without retries using Playwright CLI
0.1.22. Each store passed 65 Chromium, 14 Firefox and 14 WebKit checks,
including the synthetic three-day duration and stale cursor on each
engine. Three informational notes are excluded: Chromium reloaded on
back navigation rather than using a bfcache entry on each store.

The later `5c0312b8` [unfiltered Dashboard assembly](evidence/workflows-post-base/selected-runs.json)
passed 135/135 without skips. The locked restore, Debug analyzer build
and all three provider-specific TRX checks passed. This covers the
`5055fb82` run-page expiry change, including the packaged client assets.

The [combined flows](evidence/workflows-post-base/operator-recovery.json)
at `5c0312b8` passed 34 Chromium checks per store (workflows then the
operator drill with usage off). The additional bfcache note on each
store is excluded. Firefox and WebKit passed the 16 workflow checks on
PostgreSQL and Redis. The first launch exceeded the local socket-path
limit before any browser ran; the working launch used shorter paths.

The SQLite rerun regression returned a 303 to `/steps/{stepId}` even
though the command had just removed that step. `2bc534ed` redirects to
the run, which remains readable while the worker recreates the step.
The four-rerun and stale-tab cases passed on PostgreSQL and SQLite.
Redis initially refused the fixture's `aof-load-truncated=yes`; after
correcting the profile, the full selection passed 6/6.

The browser drill in `c582ac65` passed 15/15 checks on SQLite Chromium,
Firefox and WebKit and PostgreSQL and Redis Chromium. The rerun preview
warned about repeated effects, required acknowledgment and returned to
one new charge and a fresh approval. The previous attempt stayed in the
archive. Cancellation and rerun appeared once each in history.

SQLite Chromium reproduced a missing signal button for a parked
`ReadEventAsync` wait. With `53291b77`, the bound recipient signal and
manual void recovery passed on Chromium on all three providers. A
non-null result was refused; explicit JSON `null` completed the run with
one supply audit. The first PostgreSQL fixture lacked its database and
was recreated before running the browser. Build and permission tests
passed 11/11.

`f30cb397` tested real retention with three open cookie sessions on each
store. The reader and controller received 403 before and after cleanup.
Support could read the result only before cleanup, then received 410.
One disclosure audit remained. All three provider cases passed.

In the browser, a synthetic expiry on the next poll left the old
analysis visible on SQLite Chromium. A fresh expired visit could also
show indefinite loading because the deferred requests were suppressed.
`5055fb82` hides previously loaded rows and timings as soon as the head
or step page reports expiry. Both poll and fresh-visit checks passed
in the [five 16-check browser runs](evidence/workflows-post-base/operator-recovery.json):
all three engines on SQLite and Chromium on PostgreSQL and Redis.

The replacement editor held a separate copy of the input after an
audited load. On SQLite Chromium the old client failed `expired input
retained in replacement editor`; the still-open dialog then intercepted
the next check. `cceefaa9` resets the editor when disclosure becomes
unavailable, including a reveal still in flight. All three SQLite
engines passed 16/16 with the editor populated before the expiry poll
and empty afterwards. The [browser ledger](evidence/workflows-post-base/operator-recovery.json)
keeps the initial failure and the three corrected runs.

`81ae1f03` corrected the edit preview to describe replacement input.
Chromium verified a fork kept the original input and an edit used the
new value, each through a separate audited reveal. Both started at
generation 1 and linked back to the cancelled generation 2 source.
All three providers passed the 18-check workflow flow.

`b1631a4b` adds an undo handler to the sample order. In the
[20-check Chromium flow](evidence/workflows-post-base/operator-recovery.json)
on every store, the operator previewed and cancelled both new runs
together. Each showed one cancellation. The source compensation dialog
disabled submission with no target selected. Selecting the charge
produced one successful refund and one compensation decision while
the order remained cancelled.

`RUNWICK_DASH_SCALE=1` enables the [Chromium scale flow](evidence/workflows-post-base/operator-recovery.json)
in `f0412359`. On each provider the parked run showed no future steps.
The first 100 keyed siblings collapsed into one graph node and expanded
into 100 bars. Ten pages contained 1,000 distinct links and Enter opened
the last step. The first SQLite test assumed a single join, but seven
nodes still referenced parcels because §19.8 records at most 17 IDs
per call. The corrected test compared all 900 checkpoint dependencies
against the paged responses; all three stores passed.

The [additional browser runs](evidence/workflows-post-base/browser-paging.json)
separate scale, label and pagination results. WebKit passed the older
scale drill on all stores. Firefox failed on all three: PostgreSQL
timed out counting rows, and SQLite and Redis checked the destination
URL before it reflected the selected step. The PostgreSQL timeout's
cause is unknown.

The stronger SQLite Chromium check found distinct keyed siblings
with the same occurrence number. `8d4dfd5d` uses their recorded
ordinal in table, graph, waterfall and accessible names. The label
checks passed in Chromium on every store and SQLite WebKit and
Firefox. SQLite Firefox still failed the immediate URL check. With
an explicit wait for the intended URL and the first pagination fix,
Firefox passed on all stores, including Enter on step 1,000.

Separately, holding a first-page poll while appending the second
page reproduced the loss of merged steps in SQLite Chromium. The
third row never appeared. Disabling the table's Load more button
during a poll and suspending polling during page loads passed 21/21
checks per run in SQLite Chromium, Firefox and WebKit and PostgreSQL
and Redis Chromium. This first check covered the table only.

The [expanded browser drill](evidence/workflows-post-base/browser-layout.json)
held a poll over each Load more control. SQLite Chromium on `60b4e302`
failed both disabled-button checks and the long-label bar collapsed at
390 CSS pixels. An intermediate build still overflowed by 482 pixels
because a timeline title could not wrap. Its Steps test also used the
wrong accessible name. The corrected test checks both views and
synthetic long labels at 390 and 640 pixels, including graph, bars,
state text and keyboard-accessible table links.

With `app-BKwml8KS.js` the two races and layout passed in SQLite Chromium
and Firefox. Both full flows failed later, including a Chromium target
crash. WebKit passed the Steps race but timed out opening Waterfall and
never measured layout. No complete pass is inferred from those runs.

After stopping idle test databases, the unchanged build passed 23/23
checks in each of five serial runs: SQLite WebKit 26.6, Firefox 156.0
and Chromium 155.0.8059.12, plus PostgreSQL and Redis Chromium.
The [serial captures](evidence/workflows-post-base/browser-layout.json)
verify each engine and the served JavaScript hash against `babf2602`.
These 115 passes cover both pagers and both widths; they do not
establish why the earlier browsers timed out or crashed.

At [200% Chromium zoom](evidence/workflows-post-base/browser-zoom.json)
the original SQLite flow passed 18/23. Five checks expected a desktop
sidebar at a width where navigation opens in a sheet. Opening the
sheet before checking links and grants passed 23/23 at both 100% and
200% on the same served asset. The tab zoom API confirmed the setting
before and after the flow; 1280 × 800 at DPR 1 became 640 × 400 at
DPR 2. At 200% the runner doubled the requested viewport dimensions
for the label checks and verified actual widths of 390 and 640 CSS pixels.
PostgreSQL and Redis on `7990cf4b` each passed 23/23 at 200% in
Chromium 155.0.8059.12. Both retained the same tab zoom, measured
widths and DPR, and served the expected JavaScript hash.

The [SQLite shipment drill](evidence/workflows-post-base/browser-shipment.json)
on `7990cf4b` used Space and Enter to collapse and reopen the fan-out.
All three engines exposed distinct shipment names, state and duration
labels, and matching step destinations in the bars, graph and table.
These are browser accessibility checks, not a human screen-reader session.
Chromium and Firefox passed 24/24 each. WebKit passed 13/24. Its first
failure was the later Waterfall `Load more` click: trace `amwv@337`
recorded 30,286 ms against a 30,000 ms timeout. Subsequent navigation
and dependent checks failed, including the final page-error check.
An isolated WebKit retry passed 24/24 with the same build and timeout,
a fresh SQLite file and browser profile, and tracing disabled. The
cause of the original timeout remains unresolved.

`fc6d04fa` adds the store matrix and checks for an executed first proof. The
SQLite lane passed 217 tests, skipped one and failed none across six projects;
locked restore and Debug solution build passed. The separate SQLite Chromium
smoke produced 62 pass lines, including a navigation note.
`58c74757` requires the four admission profiles and three schedule policies
on each store. All 21 single-case omissions failed the gate as intended.

The comparison gate requires the population, coverage and older-completion
proofs on each store, the SQLite interrupt lifetime test, and group,
period, version and baseline checks on each transport. All 17 source
TRX hashes matched [the ledger](evidence/workflows-post-base/selected-runs.json).
Synthetic composites passed three provider and nine adapter gates;
all 10 new provider omissions and 54 adapter omissions were rejected.
The four-row SQLite portability gate still passed. These offline checks
verify the selection rules, not a single candidate run.

`6d561658` requires a lost-reply outbox case from each SQL source and a
branch replay through each management transport for the selected destination.
All eight outbox tests passed, including all six source/destination pairs.
The gate accepted three relay and nine management results and rejected all
15 individual omissions even with an unrelated passing test left in place.

`c88c5f59` adds PostgreSQL 16 and 17 to the scheduled matrix. Local expansion
gave five scheduled and three push jobs with distinct artifact names. With
Testcontainers selecting each additional major, the correlated-request cut
and rerun telemetry cases passed 2/2 on each. These are targeted checks;
the complete scheduled lanes have not yet been verified.

`b6e992ca` schedules the same four SQLite admission proofs on Windows
and macOS. Their command and shared TRX checker passed locally on Linux
(4/4 cases; four omissions rejected). Neither hosted OS has a result yet.

On frozen B8 the nine browser/store combinations produced 251 pass lines
(including three notes) and one failure. SQLite Chromium timed out waiting
for `main [data-skeleton]`. Firefox and WebKit each passed 11 checks on each
store. `BuildAndPermissionTests` passed 11/11. These runs used the pinned
Playwright CLI 0.1.22. A later pass alone does not clear the original timeout.

With navigation responses held, a synthetic partial finish dismissed the
overview skeleton on the earlier assets. This reproduction required waiting
for route handlers during teardown. The updated assets ignored partial finishes
but initially timed out on Workers; a fresh retry passed. Hover prefetch can
serve a cached visit without reaching the route gate.

`0c974eb5` reloads the page and uses keyboard navigation so each visit
reaches the gate. The same test failed on `fc6d04fa` assets when a partial
finish dismissed the overview skeleton. The old host later aborted; seven
subsequent failures are inconclusive. Two fresh SQLite Chromium runs with
the new assets each produced 62 pass lines including one informational note,
zero failures. The harness now reports host exit and tails its log.

`93eb20c8` resets stale full-page workflow links to page one and removes
the cursor. A partial response returns no rows pending a client reset so
the dashboard cannot append another generation to the current page. On
`9e32bae5` the stale link omitted `charge`. The corrected SQLite page and
build/permissions selection passed 12/12; Chromium passed 11/11 including
cursor removal and loading the next page.

`7f8689d1` adds Chromium checks for measured CPU, allocations, peak working
set and the process overlap explanation. A second host with recording
disabled showed an em dash on failed attempts. SQLite Chromium produced
65 pass lines, including one back-navigation note, and no failures.

## WF22 measurement integrity

The Redis claim trace on `237f1f88` showed two `wf_read` calls even
for an obsolete attempt. Reading job state, attempt and lease alongside
the run reduced this to one script call for stale, fresh and retaken
claims. Replacing the attempt after the read still prevented publication;
the fresh claim and retake together recorded one activation. The
[Redis selection](evidence/workflows-post-base/selected-runs.json)
passed 28/28. This measures read calls, not elapsed throughput.

On `86d997ae` cancellation read the full Redis wait hash with
`HGETALL` for one open retry among 100 closed events. Cancellation,
finish, continuation, child delivery and repair now read the open
wait index; retry saves check their own wait ID. The expanded trace
found no closed-event reads, all 100 resolutions survived, and
resubmitting the retired retry with a different deadline preserved
the original deadline. The Redis selection passed 75/75.

`a19a1c83` checks each A–G plan against the wrapper, including the
baseline and arms, before comparing it with the ledger. Synthetic quick,
full and sustained C checks caught omissions even when a plan and its
ledger lost the same arm. B and F now share exact finish checks. E checks
the number of resumes in both phases against the checkpoint and fan-out
profile. G validates both offer phases, the interruption window and the
restart delay. An explicit provider refusal counts toward offered demand;
an offer skipped at the harness concurrency cap does not. Quick and full
G fixtures accepted reconciled refusals and rejected skips, invalid rates,
counts and timings. These are harness checks, not recovery measurements.

`26bbde78` checks the underlying safety counts even when the pass flag
is true. The checker rejected 52 mutations, including missing counts,
booleans in place of zeros, failed runs, and unmatched completions.
It accepted archived B–F samples including ordinary-job controls and
rejected an older G result that had no persisted step sample. A two-run
SQLite E canary with `--safety-sample 0` exited 3; the default sampled
both and exited 0. The Release analyzer build passed.

`8885bdb8` gives each wrapper invocation a private PostgreSQL or Redis
container on a dynamic loopback port by default. With a stub workload, real
PostgreSQL 18 and Redis 8.2 started, passed readiness, supplied the mapped
ports and were removed by container ID. Simulated readiness failures exited
2 before launch and removed both fixtures. Explicit `WF22_PG` and `WF22_REDIS`
targets bypassed Docker. These checks measured setup only.

`2246a365` reconciles seeded jobs and workflows with observed finish IDs
in B and F, and takes the latest observed timestamp across concurrent
callbacks. The B summary checks all four arms, counts, checkpoint samples,
rates and safety. Quick and full synthetic ledgers passed 48 checks.
The [SQLite canaries](evidence/workflows-post-base/drain-canaries.json)
include a failed setup: five starts competed for two producer permits and
one was refused. The zero-sample retry drained but correctly failed safety.
`6d88bcf7` caps fixture callers at the configured permit count. At one permit,
B jobs, B workflows, F alone, D and E passed. At two, the negative control
completed 5/5 then exited 3 for missing samples. These small fixtures do
not resolve open-loop admission failures.

The frozen PostgreSQL C example `r2-steady-r200-body0-wf.json` recorded 34,279
accepted, 4,815 completed in storage, 29,456 ready and 8 running. The final
observed count was 4,913; the reported loss was 23, not 98. The harness read
the changing counter at different times. This proves inconsistent sampling,
not the eventual fate of those runs. Keep the original result failed.

The corrected check takes one ID snapshot before each store read. Intentional
short-drain runs on all three providers still failed safety with exit 1 and
zero inferred lost effects. SQLite drained 240/240 in the positive control.
The history sampler paged through 1,000 checkpoints on two runs. The recovery
smoke completed 420/420, measuring 4 s after overload and 1 s after worker
loss. These are harness checks on a shared host, not performance qualification.
The refreshed `cd2aad0e` harness passed quick SQLite B, G and E; G finished
420/420 and recorded 7 s and 4 s respectively. Reusing an evidence directory
was refused without changing its hashes. Missing or duplicate ledger rows,
reused result filenames and invalid G metrics failed validation. Failed B
samples were excluded from medians and from both sides of paired ratios.

The [development evidence](evidence/workflows-post-base/) contains the run JSON
with command-line arguments removed. The mixed C screen alternated jobs and
two-step workflows on four slots at 6 offers/s for 12 seconds, 10 ms bodies,
2 s warmup, 45 s drain. All stores finished 36 jobs and 36 workflows with 72
step attempts each. PostgreSQL finished 61/72 within the window. SQLite also
finished 18/18 in each single-kind control.

### C: completed IDs after drain

`b492640f` compares accepted and observed workflow IDs with every completed
page after drain. At 30 offers/s for 8 s, 8 slots and 1 s warmup, each store
completed 240/240 with zero missing or repeated/unexpected IDs, crossing the
200-row boundary. The first Redis configuration was refused before startup
because `aof-load-truncated` was enabled. SQLite job completed 238/238
accepted. Mixed SQLite failed with 75 refusals despite completing 165/165;
at 4/s it completed 32/32 with no refusals. An undrained run with 234 still
outstanding failed, as did an invalid arm. See [counts and raw result
hashes](evidence/workflows-post-base/c-identities.json).

For new C job and mixed runs, the handler records each successful
return against the offer sequence in the payload. After shutdown the
harness joins those sequences to accepted job IDs. This catches a
missing return offset by a duplicate even when aggregate counts match.
`ordinaryReturnMismatches` counts affected sequences; `ordinaryReturnSamples`
retains up to 20 with the return count and accepted job ID, if known.
The summary requires zero mismatches and an empty sample list alongside
the persisted execution checks. Older results lack this evidence.

The `valid_steady` predicate passed 21 offline checks across job,
mixed and workflow-only arms. With matching totals, job and mixed
records failed for missing, nonzero or Boolean mismatch counts and
missing or nonempty samples. These synthetic checks exercise the
predicate only; they are not performance samples.

Six-second SQLite Release probes passed with 24/24 ordinary returns
in the job arm and 12/12 in mixed. A detached negative control
attributed sequence 2's return to sequence 4. The aggregate still
matched 12/12 and persisted executions remained valid. The harness
reported both job IDs with counts zero and two, failed safety and
exited 3. Both analyzer builds had zero warnings and errors. This
validates detection, not the cause of the earlier SQLite failure.

### Mixed C: one-hour development screen

For an identity-aware default-admission hour, check one raw workload
JSON file per invocation, separately from the launcher's exit and build
evidence:

```sh
jq -e --arg store sqlite -f eng/bench-compare/wf-mixed-hour.jq sqlite-hour.json
```

New C results retain up to 20 known refusals in `reconcile.refusalSamples`,
sorted by zero-based offer sequence. In a mixed arm, even sequences are
jobs and odd sequences are workflows. `dueMs`, `startMs` and `endMs`
are offsets from the monotonic offer clock, not UTC timestamps. These
distinguish scheduling lag from call duration. The `a4ffbf87` hour only
has aggregate refusal timing. Its outstanding series peaked at 25 and
includes refused offers permanently; that peak does not locate the
seven refusals. Older captures without samples remain subject to all
existing checks. A nonempty sample list contradicts full admission.

Detached SQLite probes injected 24 and six refusals; they recorded
20 and six samples respectively and both exited 3. The four-offer
control recorded none and exited 0. Sequence, kind, code and clock
ordering verified. Both the hour gate and the extracted summary
functions accepted absent and empty sample lists and rejected five
contradictory or malformed variants each. The fixture labelled
`real-failed-a4ffbf87.json` in the offline checks was the compact
report, so the updated hour gate was also run directly on the original
raw result (`84941aa1…9603`); it returned false, exit 1.

For a failed hour, correlate sampled returns with the worker log:

```sh
python3 eng/bench-compare/wf-mixed-losses.py sqlite-hour.json sqlite-hour-run.log
```

This diagnostic joins only the `of job` field to the accepted job ID.
It groups messages by job and attempt, so a settlement warning (1004)
can explain an authority loss (1003) without counting as another loss.
`returnSamples: null` means the old harness did not record identities.
An empty `loggedLossAttemptIds` list means no matching 1003 was logged;
warnings are rate-limited. Use the independent jq check for the verdict.

Eight offline tests passed. In the retained `26bbde78` SQLite log,
four warnings resolved to two distinct job/attempt pairs, each with
one 1003 and one 1004. The two logged losses matched the counter.
Both return fields remained null. Diagnostic output SHA-256:
`9efe0fe7114bfa3a52802651174eb0171297cc20391543a9654390a84e6a38e9`.

Both attempt UUIDs encode 19:42:53.402 UTC on 14 December. In
`26bbde78`, both SQLite claim paths use `Guid.CreateVersion7(tx.Now)`
via the local `now`. That decision time is over 25 minutes after the
hour's only kernel page-cache drop (19:17:05.843 UTC). The hourly
coincidence seen in the later soak does not extend to these claims.
The UUIDs do not timestamp handler returns or settlement failures.

The four-offer/s profile must admit and drain 14,400 offers. After
30 seconds of warm-up, at least 14,138 of 14,280 measured offers
must finish in-window. The checker reconciles the final outstanding
count with that window, charges drain time to throughput and requires
7,200 ordinary jobs, 7,200 workflows and 14,400 committed steps.
Earlier hours without per-job return evidence cannot qualify under
this check. This development screen does not replace sustained windows.

All 44 offline checker cases matched expectations. The synthetic
14,138-completion case passed and 14,137 failed. All four historical
raw files were rejected. Treat any nonzero jq exit as rejection,
including parse and type errors. These checks do not count as a new
mixed hour.

The original checker returned `false` then `true` and exited 0 when
the failing 14,137 fixture was followed by a valid result in the same
file. `jq -e` uses the last output. The revised checker consumes the
input stream and rejects multiple results before evaluating the hour.
All 51 offline cases matched expectations: the original 44 plus seven
stream and whitespace cases. The checker SHA-256 is
`ec247f7e9cf6bdd3c5d8b0e1615dd4db5192b97d779da6ebbbbb8b0e2252e08e`.

The [default-admission follow-up](evidence/workflows-post-base/restart-screen.json)
on `26bbde78` used eight producer calls. SQLite exited 3: 11,662 of
14,400 offers accepted and completed, 2,738 `local_capacity_exceeded`
refusals, no unknowns, 80.819% of measured offers completed in-window.
All 5,829 workflows matched stored IDs. **Ordinary-job safety failed:**
5,833 jobs accepted and finished, but 5,835 body returns. The log
records two distinct `completion_unresolved` authority losses after
41,188 and 41,439 ms. This build lacks per-job execution reconciliation,
so the counts cannot identify which bodies repeated. PostgreSQL failed
setup with `3D000` in both preflight and measurement. Redis passed
preflight but the restart interrupted measurement. Neither is an hour
result.

The resumed hours reused the same `26bbde78` Release binaries. PostgreSQL
used a lowercase database name after the original setup failure. Both
stores accepted and completed 14,400/14,400 offers with no refusals,
unknowns or skips. Each matched 7,200 workflow IDs and counted 7,200
ordinary jobs finished and 7,200 body returns. The 102-file resume
manifest verified. These are development results on an older harness,
without the later ordinary-job ID and execution checks.

| Store | Completed in window after warm-up | Offer → completion p99 | Hour verdict |
|---|---:|---:|---|
| PostgreSQL | 14,279 / 14,280 | 766 ms | Passed this screen |
| Redis | 14,280 / 14,280 | 2,065 ms | Passed this screen |
| SQLite | 11,541 / 14,280 | 51,273 ms | Failed admission and safety |

The original PostgreSQL `3D000` came from unquoted setup DDL folding
the timestamp's `T` and `Z` to lowercase while Npgsql requested the
original spelling. The workload now quotes the database identifier for
drop and creation. Two six-second probes using the original mixed-case
name completed 24/24 offers each. PostgreSQL recreated the target
(OID 16385 → 17573) and left the lowercase control untouched (OID
16384 throughout). The Release analyzer build passed with no warnings
or errors. The successful lowercase hour predates this fix.

The two earlier rounds below used different builds.

**All three failed.** [Snapshot and counts](evidence/workflows-post-base/mixed-hour.json)
are from tree `bfbe88f3`, before `39d9016b` and identity-level C reconciliation.
The stores ran concurrently for 3,600 s, 4 offers/s alternating ordinary jobs
and two-step workflows, 4 slots, 10 ms bodies, 30 s warmup, 180 s drain.

| Store | Accepted and observed complete / 14,400 | Refused | Stored completed workflows | Exit |
|---|---:|---:|---:|---:|
| PostgreSQL | 14,298 | 102 | 7,200 | 3 |
| Redis | 14,344 | 56 | 7,200 | 3 |
| SQLite | 13,846 | 554 | unverified | 1 |

All refusals were ordinary job `local_capacity_exceeded`. No offer had
unknown disposition or hit the harness in-flight cap. PostgreSQL and Redis
had zero reported lost effects, repeated bodies, duplicate completions,
stuck runs and orphan activations, but failed the all-offers admission gate.
SQLite observed 7,200 workflow settlements and 14,400 successful steps.
The final `CountRunsAsync` exhausted its query-budget retries, so those
observations lack a store safety check. These screens do not cover P2 faults.

**Round two also failed on every store.** [The repeat](evidence/workflows-post-base/mixed-hour-r2.json)
used tree `a984b4db` with identity checks and the same workload. All accepted
offers completed. All three stores reported zero missing, repeated or unexpected
workflow IDs, stuck runs, orphan activations, lost effects and double resolutions.
The preserved SQLite database passed `integrity_check` and contained 7,200
completed workflows and 14,400 succeeded steps.

| Store | Accepted / 14,400 | Local capacity refusals | Reported unknown | Completion p99 |
|---|---:|---:|---:|---:|
| PostgreSQL | 14,229 | 171 | 0 | 45.7 s |
| Redis | 14,285 | 114 | 1 | 29.3 s |
| SQLite | 12,470 | 1,930 | 0 | 144.1 s |

The Redis report classified a `StoreNotAppliedException` as unknown.
[Storage protocol §9](../spec/03-storage-protocol.md) defines that type
as known not applied. The harness did not retain the reason code. Keep the
original classification in the evidence; either way the all-offers gate
fails. Concurrent host load averaged 53.6 on eight reported CPUs.

The preserved SQLite database contained all 7,200 odd workflow sequences
and 5,270 distinct even ordinary job sequences. The 1,930 missing even IDs
exactly match refusals, with no unknowns or harness skips. Grouping by
scheduled minute (zero-based), minutes 26–33 account for 879 missing jobs
and minute 29 for all 120 of its offers. The longest gap covers 167
consecutive ordinary offers. These are scheduled times, not measurements
of when admission ran. They show bursts but do not establish their cause.

`0123ed0f` separates scheduling lag from producer call duration and records
peak concurrency by offer type. In [SQLite diagnostics](evidence/workflows-post-base/c-producer-timing.json)
the 4/s mixed arm completed 32/32 with two producer calls configured. A
deliberate 200/s burst with one producer call completed 102/200 and refused
98 ordinary jobs. Median scheduling lag for refused jobs was 3.714 ms;
median time in the call was 1,000.999 ms. The latter is consistent with the
one-second local admission timeout. This short burst cannot explain the
hour runs. The gate failed as required. A zero in-flight limit failed before
offering. A separate injected check classified `store_unavailable` as a
refusal and `StoreOutcomeUnknownException` as unknown, alongside one real
local capacity refusal; it exited 3. No timing inference uses that check.

On both hour snapshots, workflow starts went directly to the store while
ordinary jobs took local producer admission first. This explains why
workflow starts could not report the same local gate refusal, not why
ordinary producers stalled. With the only slot occupied and no waiters
allowed, the old SQLite client started a workflow instead of refusing it.
`c48a7693` shares the gate for client mutations and management writes.
The regression checks refusals, unchanged revision and successful reuse
of the same IDs after release. Core harness passed 32/32; management
passed PostgreSQL 19/19, SQLite 19/19 and Redis 18/18. Neither historical
hour measures this admission policy.

`22055e5b` separates the schedule-window rate from end-to-end throughput,
which includes drain and outstanding submissions. Historical C rates above
use the old definition. The summary now excludes arms with refusals,
unknowns, skipped offers, inconsistent counts or rates, or fewer than 99%
of measured offers completed by the cutoff. The cutoff check uses exact
counts, not the rounded percentage. A passing safety check alone does not
make a saturation sample eligible for a ratio.

`WF22_RATE=<target> bash eng/bench-compare/wf22.sh <store> c 3 --sustained`
runs three independent windows per arm with five minutes of warm-up and
15 minutes of measurement each. [Synthetic ledger checks and a SQLite
functional run](evidence/workflows-post-base/c-windows.json) exercised
the gates: 8/8 completed, including 6/6 post-warm-up offers. The longer
profile was checked with synthetic data only. Queue growth, the matched
sustainable-rate ratio and reference-host confirmation remain open.

`de0be129` reconstructs outstanding demand each second from scheduled offers
and confirmed completions, including producers waiting for admission. The
sustained screen rejects strictly increasing medians across the three
five-minute measurement blocks. A flat median alone cannot establish
queue stability. The [functional check and synthetic ledgers](evidence/workflows-post-base/cd-ledgers.json)
include a SQLite run with 7 of 8 complete at cutoff, one outstanding and all
8 drained. The synthetic rising series failed even with a final zero.

`7eb8f242` pins the producer concurrency in C plans and checks each sample
against it. The sustained wrapper uses the public `MaxConcurrentCalls`
default of 8. Quick and standard screens keep the workload default of 2.
Set `WF22_PRODUCER_CALLS` for a separate tuned run. Stubbed plans checked
2, 8 and 12 slots across every arm; the synthetic summary rejected missing
or mismatched concurrency and excluded a mismatched baseline. These checks
did not measure throughput at the new setting.

The [offer-clock checks](evidence/workflows-post-base/c-measured-clock.json)
separate post-warm-up acceptance latency from the full run. Dispatch
now waits through fractional milliseconds and counts early calls. The
three SQLite functional arms accepted and finished 24/24 each, with
16 measured acceptance and completion samples each. Only 15/16 workflow
offers finished in-window. A 110-offer burst at 1,100/s had 93 local
capacity refusals and finished the other 17 during drain. All four
recorded zero early calls. Quick, screen and sustained synthetic ledgers
passed; the checker rejected all 36 mutations of counts, latency order,
measured acceptance and early-call evidence.

The [ordinary-job ledger](evidence/workflows-post-base/c-job-ledger.json)
now pages persisted jobs after drain, excluding activation jobs, and
requires every accepted ID exactly once, succeeded in one execution.
C also checks authority losses and committed step counts. The small
mixed cases on each store finished 12 jobs and 12 workflows with
24 checkpoints. SQLite workflow-only finished 24 with 48 checkpoints.
The SQLite paging case reconciled 504 jobs across the 500-row boundary
but refused 96 of 600 offers; this fails admission. The summary accepted
three synthetic controls and excluded all 72 missing or inconsistent
counter mutations. These runs do not establish sustainable rates.

The old checker also accepted three synthetic rounds made by copying
the first round's six files twice under new names. The sustained check
now uses each process's offset-qualified `startedUtc` and elapsed time
to reject overlapping windows in ledger order. It rejected all 12
copies, an overlap, missing and naive timestamps, and a run ending
before its last scheduled offer. Independent windows 1,300 seconds
apart passed, as did quick and screen controls. The failed rows did
not enter metrics or paired ratios. This is checker evidence only.

### SQLite E: keyed fan-out

`9919ba66` keeps handler continuations on the workflow pump. Two runs per
width, 100 checkpoints each, two slots and 10 ms bodies passed safety. All
three widths recorded 9 cold and 10 warm history reads per run. These figures
include process-wide work during the measured phase; peak RSS is cumulative.

| Width | Allocated bytes/run cold / warm | CPU ms/run cold / warm | Peak RSS bytes |
|---:|---:|---:|---:|
| 1 (serial) | 3,201,856 / 3,534,484 | 88.84 / 68.17 | 104,235,008 |
| 32 | 4,741,324 / 4,735,248 | 100.04 / 61.66 | 104,144,896 |
| 100 | 3,252,588 / 4,327,432 | 92.34 / 37.54 | 100,540,416 |

Width 101 was rejected for 100 checkpoints. A synthetic ledger verified
round pairing and rejection of missing phase evidence, negative numbers
and booleans. A separate mixed C smoke finished 32/32 after the pump change.

### E: archived attempts with a fixed active prefix

`111bf361` reruns only the tenth step while parked, then verifies each
superseded generation and the single current attempt before restarting.
Both arms hold ten active checkpoints. The [functional cases](evidence/workflows-post-base/e-archive.json)
ran two workflows per arm on each provider. One versus ten archived
attempts yielded 26 versus 44 distinct bodies, including two resume
markers per run. All six arms had three cold and four warm history reads
per run with no repeated effect. The ordinary SQLite control passed and
an incompatible keyed profile was rejected. Twenty synthetic summary
cases checked the eight-arm plan and paired cold and warm ratios. The
10% p99 target still requires measured pairs.

### Redis E: server work versus replay reads

The `redis-e-frozen` files use the B8 read script on the same instrumented
development build as `redis-e-current`. The latter batches adjacent fields
from one hash, up to 16 per HMGET. These are Redis 8.2 AOF-always runs.

| Checkpoints × runs | Server commands/resume, cold / warm, before | After | History reads/run, both variants |
|---|---:|---:|---:|
| 100 × 4 | 312.25 / 287 | 221.25 / 228.25 | 9 / 10 |
| 1,000 × 2 | 1,598 / 1,563.5 | 714.5 / 608.5 | 65 / 66 |

All four safety checks passed. `INFO commandstats` includes Lua-internal
commands. At 1,000 checkpoints cold HGET calls fell from 2,325 to 330 across
two runs, but EVALSHA calls rose from 169 to 183. This demonstrates less
server command work, not fewer network trips or a latency win. Redis safety
and provider tests passed 29/29. The separate WF44 pass used one million
attribute-index entries and three real runs.
The revised fixture also writes completed documents, attribute hashes and
management indexes. A reduced 10,000-document check passed list, stats and
Compare, including the 10 → 5 intersection. The full synthetic fixture
(`3f93a5fe` over `85f10980`) passed 1/1 in 4m 51s on an isolated
2,400 MiB Redis container with AOF always, snapshots and automatic rewrite
disabled. The container exited without an OOM kill. This measures indexed
queries over one million documents, not execution of one million workflows.
The separate sparse replay check in `24d5a806` passed with 35 requested
fields, five present across batch boundaries, and a rejected non-owner.

`a3993634` avoids fetching consumed payloads merely to carry deduplication
IDs across a continuation. A pause/resume reads the header without any run
record hashes. The operator trace, continuation, control and resolution
selection passed 33/33. Enumerating message IDs still scales with chain
history, and rerun still reads consumed records to relink them.

`7cbdc8bc` reads open waits and at most one closed wait for the exact
signal address. With 100 closed records the old path made three full-hash
reads for a retired address, a different correlation and a duplicate.
The new trace read no full wait hash and at most two individual records
across the three calls. Redis passed 55/55, including interrupted expiry
and removal of the new index; the separate correlated lifecycle case
passed 1/1. This bounds the closed-history contribution, not the number
of open waits.

`15e70348` derives attempt maxima from Redis hash field names. The old
claim trace showed a full hash read; the new trace showed a keys-only read,
with maxima 12 and 3 for `one|two` and `one`. The management read still
returned all 15 attempts. Reclaim, resolution and safety passed 26/26.
The number of fields read still grows with the number of attempts.

### A: ordinary-job controls

The [frozen report](workflows-base.md#12-wf22-performance) marked A as
passing. Its [PostgreSQL](evidence/wf22/postgres-a/),
[SQLite](evidence/wf22/sqlite-a/) and [Redis](evidence/wf22/redis-a/)
raw files are from `63a98ca7`. At 200 offers/s, all three control builds
refused work in rounds two and three. The table shows `failedDispatch` by
round; every recorded refusal was `local_capacity_exceeded`.

| Store | v0.3.0 control | Unregistered | Registered, idle |
|---|---|---|---|
| PostgreSQL | 0 / 104 / 34 | 0 / 0 / 0 | 0 / 0 / 0 |
| SQLite | 0 / 104 / 214 | 0 / 0 / 0 | 0 / 0 / 9 |
| Redis | 0 / 103 / 37 | 35 / 0 / 13 | 0 / 404 / 588 |

Independent reconciliation of the 81 raw samples agreed with the updated
summary on every rejection and eligible pair. All 54 drains were complete.
Eleven of 27 live arms refused at least one offer. Only round one can
support any matched comparisons. Redis has no refusal-free unregistered
pair. Its registered-idle arm had 404 refusals against **103** in round
two and 588 against **37** in round three. Comparing 404 with 37 mixes
rounds. The 64-slot SQLite drain medians (0.874 and 0.782) also fall below
the proposed 0.95 threshold, as do the PostgreSQL 16-slot idle and 64-slot
unregistered medians. **A remains unqualified**: three noisy pairs and
an unsustained live control cannot establish the overhead budget.

`b4d276ed` makes the candidate report whether workflows were registered
and how many producer calls were allowed. The checker now requires the
matching flag and eight calls, and rejects a candidate in the control
position. Older A samples lack these fields: use the `a19a1c83` checker
for the historical reconciliation above. Two eight-job SQLite drains
verified the flags. A synthetic profile based on the first PostgreSQL
round passed; missing or swapped flags, a wrong producer count, a candidate
as control and zero rounds failed. The wrapper rejected both profile
overrides and aborted before execution on a failed lock acquisition.

The frozen A plan used 16 and 64 slots for drain but only 16 for live
traffic. `025dbbe7` adds the missing 64-slot live group. Each round now
has 12 samples: two modes × two slot counts × three registration arms.
Repeat with `WF22_EXTRA=--trace` in a separate directory for pickup p99;
tracing also enables additional server measurements on PostgreSQL.
Finish p99 is available on live samples. Ratios divide each candidate
by its own round's control before taking the median.

Quick and standard synthetic plans passed with tracing off and on.
Removing the 64-slot live group, changing worker or producer settings,
mixing trace profiles or dropping a pickup observation failed. In a
two-round test, failing the first control left only the second pair
(pickup ratio 4, finish ratio 5). B still used committed steps per second
against jobs per second. Tiny SQLite probes using the `2eec6285` build
with the registration patch and the tagged control each returned eight
pickup observations for eight drained jobs and ten for ten live jobs.
A clean analyzer-enabled Release build of `025dbbe7` then repeated the
probes with workflows registered. Pickup and finish trace counts matched
8/8 and 10/10 respectively, with ten live finish latency observations.
These probes verify the output format only.

### SQL B: short drain comparison

The [two-pair screen](evidence/workflows-post-base/sql-b.json) compared
`56cf2ff5` to PostgreSQL snapshot batching and the SQLite covering index,
before the later PostgreSQL fence change. Each arm drained 250 workflows at
eight slots with 128-byte step results. All 16 arms passed safety. Host load
was 46.7–76.7. Pair 2 reversed execution order; values below are baseline →
candidate workflows/s in both columns.

| Store | Steps | Pair 1 | Pair 2 |
|---|---:|---:|---:|
| PostgreSQL | 1 | 8.5 → 12.2 | 9.5 → 10.9 |
| PostgreSQL | 10 | 3.7 → 3.3 | 3.4 → 4.0 |
| SQLite | 1 | 34.6 → 22.9 | 24.7 → 19.5 |
| SQLite | 10 | 8.1 → 9.0 | 21.1 → 13.2 |

SQLite's one-step regression needs a quiet-host repeat. Neither this
comparison nor the directionally positive PostgreSQL one-step figures
establish the target ratio to ordinary jobs.

`74dac14f` combined SQLite checkpoint ownership and attribute ordering.
Group tests passed 14/14. Transaction, safety and fault tests passed 43/45:
two worker-kill cases timed out starting the peer. The isolated kill selection
passed 8/8 with the same timeout (4.8–33.9 s per case). No stack was
captured explaining the original timeouts.

`c8ce84f6` combines four SQLite reads on a fresh claim: the run, its
activation sequence and live job lease, the pre-claim eligibility time,
and the waits that caused the wake. `EXPLAIN QUERY PLAN` on the migrated
schema showed primary-key searches for both the run and job. Group and
resolution tests passed 15/15 each. The new case rejects the wrong
sequence and attempt, reports the original eligibility time, then refuses
a retake after lease expiry without advancing the revision. The first
lifecycle runner was terminated by a 120 s process timeout. The rerun
passed 13/13, telemetry 6/6 and the remaining non-million-scale selection
161/161, for 210 distinct passing test IDs across the five TRX files. This change
postdates the `3c805468` integrated snapshot and has no paired result yet.

### D: parked-run statistics and wake latency

The B8 failure stack stops in `CountRunsAsync` before sampling. In isolated
SQLite 3.45.1 scratch measurements with 100,000 waiting runs, 1 KiB inputs
and no writers, adding an expression index alone still took 2,308 ms median.
Including the raw state columns made the expression index covering and
avoided a temporary grouping tree: 42 ms median versus 401 ms for a plain
covering index. These are five warmed queries per variant. They do not prove
the end-to-end D gate, collector budget under writes or acceptable write cost.
`39d9016b` passed 18/18 SQLite tests including the covering plan, 100,000
waiting runs with zero then 1,000 overdue, and a forced management timeout.

All three frozen PostgreSQL 100,000-run samples had `seeded: false` and
`sleepsParkedBeforeDue: false`. They measured an outstanding initial backlog,
not latency at equal parked populations. D now stops before adding due work
on incomplete setup, records `seedParked`, and fails a missed deadline even
when safety later passes. The background waits retain timers but expire in
24 hours instead of one, beyond the observed 3,943 s setup. A 100-parked
SQLite check finished 13/13; deliberate incomplete seeding and missed lead
both exited 1. The latter drained 120/120 with passing safety.

`6f1d60d7` checks the D arm size, due and early wake sample counts, remaining
waiting population and completions against the intended profile. All 118
[synthetic ledger checks](evidence/workflows-post-base/cd-ledgers.json)
passed, including exclusion of invalid baselines and candidates from ratios.

The [PostgreSQL 18.7 pair](evidence/workflows-post-base/d-postgres.json)
at `85f10980` reached both populations before the synchronized burst.
Both arms completed all 100 timers and 20 early signals, leaving exactly
980 and 99,980 waiting runs. Neither reported a safety violation.

| Parked | Setup seconds | Timer due → claim p99 | Due → resume p99 | Signal → resume p99 |
|---:|---:|---:|---:|---:|
| 1,000 | 55.53 | 2,818 ms | 2,830 ms | 2,526 ms |
| 100,000 | 10,166.48 | 4,481 ms | 4,499 ms | 3,917 ms |

Timer p99 increased **59.0%**, above the 20% target. The historical
`wakeToReadyMs` field measures `runwick.workflow.wake.delay` (telemetry
§18): eligibility to claim, including dispatch and worker contention.
There is no separate ready timestamp in that histogram. This was one
small-first pair on a loaded shared host with 16 slots and 30 s lead.
The large arm logged 35 worker warnings and PostgreSQL logged a cancelled
renewal statement. The 7,200 s seed timeout bounded only the wait after
submission. Neither the cause of the slowdown nor idle wake latency is
established by this burst.

D now reconciles completed IDs against the due and signalled sets,
checks the signal dispositions, samples persisted marker steps and
requires exact checkpoint and park counts with zero authority loss.
The historical pair predates those checks. A small SQLite run with
ten parked runs, four timers and two signals completed and sampled
all six markers. Disabling the sample exited 3. The shared completed-ID
check also passed a 24-offer mixed C run. A synthetic quick D ledger
passed and all 19 mutations were rejected. The Release analyzer build
had zero warnings and errors.

### F: viewer load and telemetry

Run F once with the default workflow listeners and once with
`WF22_EXTRA=--listeners-off` in separate evidence directories. Both
profiles time confirmed worker settlements, including transactional
completions. Each run has one activation and must return after all
its distinct step bodies checkpoint. The listener-on profile also
requires matching successful-step and checkpoint-span counts.
Listener-off reports `readErrors: null` because it has no history
meter; viewer exceptions and incomplete pages still fail that arm.
Do not pair older activation-span timings with these measurements.

The [functional probes](evidence/workflows-post-base/f-settlement.json)
on PostgreSQL and Redis used 60 three-step runs, four slots, 10 ms
bodies and 20 viewers polling every 500 ms. PostgreSQL completed both
profiles and Redis completed listener-on. Redis listener-off timed
out after 180 seconds without a result; the log included a 2,199 ms
worker lag stop and producer cancellations. An unchanged-binary
retry on a fresh instance completed within the same cap. Each
completed probe confirmed all 60 settlements and 180 steps. No
throughput or latency verdict follows from those short probes.

The initial SQLite settlement observer missed `completionCommitted`
and reported zero settlements against 120 stored completions in each
of four probes. Including this worker event passed all four: listeners
on/off, each alone and with 20 viewers. Each confirmed 120 settlements
and 360 steps. Both synthetic quick ledgers passed and 14 mutations
failed, including inverted percentiles and a mismatched listener profile.

`9a582def` exercises two versions, staggered viewers, timeline pages,
comparisons and statistics. The initial end-of-drain cancellation coincided
with 12 PostgreSQL and four Redis management history read errors, despite
empty viewer error maps. Stop scheduling polls and allow those in progress
to finish instead. Both kinds of error now fail the viewer arm. Synthetic
ledgers also rejected missing call types, wrong viewer or checkpoint counts,
lost authority and missing error counts.

[Short development runs](evidence/workflows-post-base/f-operators.json)
used 120 workflows, 4 slots, 10 ms bodies, 20 viewers and 1 s polls. Each
had zero read errors, viewer errors and authority losses. These runs used the
projected reads but predate `b3eacb39` and the Redis first-page optimization.
They do not measure throughput retention against matched controls.

| Store | Steps per run | List p95 / p99 ms | Detail p95 / p99 ms |
|---|---:|---:|---:|
| SQLite | 1 | 35 / 121 | 35 / 115 |
| SQLite | 3 | 25 / 70 | 37 / 114 |
| PostgreSQL | 3 | 443 / 596 | 407 / 572 |
| Redis | 3 | 888 / 1,120 | 247 / 381 |

PostgreSQL exceeded both 250 ms p95 targets; Redis exceeded the list p95
and 1,000 ms p99 targets.

`9760c30a` reduced the first unfiltered Redis page from two `wf_read`
requests to one, with a fallback for a page splitting an equal-time group.
The old request-count assertion failed at two. Index and management tests
passed 19/19, including the split-tick ordering, scoped queue exclusion and
20,050-run cases. The change in request count does not establish a latency
improvement.

[Follow-up diagnostics](evidence/workflows-post-base/f-projected.json) on
`85f10980` used the same three-step profile. Both stores drained all 120
runs with 360 committed steps, 20 active viewers and no read errors or
authority losses. List/detail p95 was 788/815 ms on PostgreSQL and
460/364 ms on Redis, above both targets. Compare p95 was 20,378 ms
(7 calls) and 3,035 ms (9 calls) respectively. With so few calls these
percentiles are maxima. Host load averages of 58–71 rule out attributing
the differences to a particular change.

`8e86477b` replaces up to 20 sequential PostgreSQL history reads per
Compare side with one grouped query per nonempty side. It rechecks expiry
and completion and sums attempt durations across keys without returning
the keys. The five-run fixture compared the median with persisted timings
for two keys and four attempts per run. Core passed 5/5, PostgreSQL 17/17,
SQLite and Redis 2/2 each. These tests establish correctness, not a new
latency measurement.

`b126249e` added Redis current-step and history indexes. On the prior
product, two traces found full-hash reads and a dependency assertion saw
unrelated IDs. The updated matrix passed 83/83 including interrupted
purges. An undo marker has ordinal −1, so index and cursor both encode
ordinal plus one. Resuming after the marker also passed on both SQL stores.

`12e98b76` skips input on Redis checkpoint, signal and status reads.
With a 32 KiB input the old headers were 33,387 / 33,440 / 33,440 bytes.
The new reads each fit 4 KiB and reclaim returned the original input.
The wider selection passed 46/48; two synthetic midnight cases saw
duplicate summary dates. `48a2e111` registers the application without a
background cleaner during backdating. All three day counts then passed.
The combined input, pagination, undo and control checks passed 4/4 on
the clean `12e98b76` snapshot.

### G: overload and recovery

`7a4a626d` samples saved steps by reconciled ID. The producer's worker
hooks previously had no completions to sample. Both surviving processes
must report and the summary rejects missing or inconsistent evidence.
In a [SQLite quick check](evidence/workflows-post-base/g-sqlite-quick.json)
all 420 offers completed, 20 sampled runs had all three steps and the
survivors reported 834 and 96 bodies with zero local repeats. The killed
worker cannot supply a final report; these counts do not exclude repeats
across processes. Ready depth reached the five-sample threshold 4 s after
overload and 1 s after the kill. The latter precedes replacement readiness;
this measures queue depth, not restoration of worker capacity. Two invalid
profiles failed before spawning and the summary rejected 32 mutated cases.

The [post-drain SQLite check](evidence/workflows-post-base/g-confirmed-sqlite.json)
offered 420, completed all 358 accepted runs and recorded 62
`local_capacity_exceeded` refusals. No offer was skipped or unknown.
The queue first met the recovery threshold at 10 s, before the
replacement was ready at 12.8 s. Separately, five consecutive
observations at 75–79 s confirmed 358 completed runs, no open work
and positive RSS for both workers. Both survivors reported zero local
repeats. The checker recomputed both recovery times and maximum ready
age from the samples and rejected 14 altered ledgers. This confirms
the drain check, not sustainable admission or a long-term memory bound.

### Mixed fault soak

`0606b3b5` adds `bash eng/bench-compare/wf-soak.sh STORE NEW_DIR [--quick]`.
The 60-second checks each completed two restart epochs: SQLite 50 pairs,
PostgreSQL 42 and Redis 48. A separate SQLite canary committed 1,000 prefix
bodies with the listener disconnected, recorded zero checkpoint spans
during that interval and repeated zero prefix bodies after restart. Both
workflows completed and no live activation remained.

The final physical-pruning assertion was present on the Redis quick run
and SQLite canary only. They retained 37 and 2,013 records respectively,
as expected before the one-hour retention horizon. Only a full 24-hour
run can pass the extended profile, which requires the first completed
canary to be marked expired with zero remaining detail records. These
closed-loop checks do not qualify open-loop admission.
The extended run snapshot `12e98b76` predates the comparison query,
signal index and shared producer gate; it cannot qualify those changes.

**All three full attempts failed.** The [frozen results](evidence/workflows-post-base/failed-soak.json)
match the original 513-file manifest. On each store the independent
epoch ledger matched every finished epoch and the current `wf-soak.jq`
rejected the result. Pair counts below exclude the interrupted epoch.

| Store | Runtime | Finished epochs | Pairs in finished epochs | Failure in next epoch |
|---|---:|---:|---:|---|
| PostgreSQL | 3,948 s | 4 | 3,474 | Cleanup returned a status other than `done` |
| SQLite | 6,133 s | 6 | 5,289 | `transient_conflict_exhausted` at workflow start; `SQLITE_BUSY` opening the write transaction |
| Redis | 6,879 s | 7 | 6,094 | `store_unavailable` polling canary state; read `EVALSHA` timed out at 5,093 ms |

The PostgreSQL harness did not distinguish `skipped_locked` from
`failed` or retain the error code. SQLite dispatched the ordinary job
before the failed workflow start. Redis stopped before confirming
epoch eight's prefix. Available memory fell to about 1 GiB late in the
run; the Redis server also logged an AOF rewrite. Neither establishes
causation. No store reached final identity, activation or pruning checks.

`11de5b45` reconciles the final JSON against every independently appended
epoch, including unique canaries, increasing timestamps, exact body,
checkpoint, intervention and signal counts, and cleanup frequency.
The [quick ledgers](evidence/workflows-post-base/soak-ledger.json)
passed with two epochs each: 38 PostgreSQL, 41 SQLite and 43 Redis
pairs. The initial checker accepted malformed resource, timestamp and
counter fields. After correction a synthetic full-duration ledger
passed and 53 mutations were rejected. These checks do not establish
24-hour retention behavior.

The [cleanup contention probe](evidence/workflows-post-base/soak-lock.json)
distinguishes a zero-row `skipped_locked` from a failed batch. It
allows five retries of a locked skip, never counts it as progress,
and preserves pending pair IDs and partial counters on failure.
Two quick epochs each completed 32 PostgreSQL, 30 SQLite and 35 Redis
pairs, with zero live activations. All 15 malformed ledgers were
rejected even when both copies were changed together. The first
lock injection missed worker readiness. With the PostgreSQL progress
row actually locked, the sixth skip failed the run after 16 pairs
and left the row unchanged. This demonstrates a possible source of
the old generic error, not what happened in the original run.

The period checker also rejected a synthetic 24-hour ledger made
of two oversized epochs that the previous checker accepted. It checks
the wrapper settings, elapsed-time bounds, one-pair-per-second cap
and agreement between UTC starts and cumulative monotonic time
within five seconds. All three quick captures and a synthetic
96-epoch full ledger passed. Truncation, excessive pair counts,
clock disagreement and the wrong profile failed even with matching
ledger copies. This does not substitute for a full soak.

The soak checker now requires one JSON result per invocation. The
separate `epochs.jsonl` ledger still contains one record per epoch.
For `7990cf4b`, retain the frozen checker result and apply the new
check independently to the same final files. Report any disagreement;
the live driver uses the original checker.

Offline, the frozen checker passed 12/15 cases. It accepted three
concatenated streams: invalid then valid, two valid results, and
valid then `false` then valid. The revised checker passed 15/15,
including the three recorded quick results and synthetic 96-epoch
fixture. Its SHA-256 is
`977902a7bdc74b7493a85eec63f81a40991c2695f2def47740ba16c266a27d33`.

Full qualification also requires **96 restart drills per store**.
The harness starts each 900-second period after the preceding cleanup,
so accumulated overruns can consume a period even when the ledger
covers 86,400 seconds. The count check applies only to the full profile.
At epoch 56 the accumulated overruns were 21.015 seconds on PostgreSQL,
30.607 on SQLite and 18.454 on Redis. Check the final files separately
with the count-aware validator (SHA-256
`4437e7036af23db3e52c0f734d00a4c3bfb15c7d509db31413ca56e117a08a08`).

Offline, `4ba9c03a` accepted a synthetic 95-epoch ledger with
910-second periods capped at 86,400 seconds and matching counters.
The count-aware checker rejected it (exit 1). Both accepted the
96-epoch fixture and all three recorded quick runs and rejected
concatenated results. The evidence manifest verified (SHA-256
`2049c11994796b93858aa24e9d3fd9673e4e8ac7ceca3d39463fdb8055ea75df`).

For new runs `wf-soak.sh` copies both validators into the evidence
directory at launch and checks their SHA-256 hashes before using them.
After the result and ledger agree, `wf-soak-workers.py` requires one
before/after log pair per epoch. It compares ordered stdout markers for
collector disconnection, checkpoint recovery and body counts. Warnings
are reported separately; stderr cannot substitute for a worker marker.
For the already-running `7990cf4b` driver, run this check separately on
each final `epochs.jsonl` alongside the count-aware jq check.

Offline checks matched all 336 logs through epoch 56 and all 12 quick
logs. The cumulative `soak840Minutes.*.workerWarningsByEpoch` fields
record 15 warnings: PostgreSQL 1, SQLite 11 and Redis 3. The previously
empty maps covered only epoch 56, which had no warnings. All 27
corrupted copies were rejected and three injected warnings were reported
without changing the verdict. The wrapper rejected a modified validator.
Offline results SHA-256:
`f5d840222c0632492bd8571fee2c58520f35bf0563baf9bedf8bdd73679e929b`.

## Handoff gap coverage by provider

This table tracks the specific missing checks in [B8 §8](workflows-base.md#8-conformance-verdicts-per-store-wf01wf44).
**Base** means that handoff already reported a pass. **Added** means
the missing scenario has development evidence here, often on separate
commits. **Partial** means the listed evidence covers only part of the gap.
None of these is a pass on a single release build.

| Case | PostgreSQL | SQLite | Redis | Evidence or open clause |
|---|---|---|---|---|
| WF01 | Added | Added | Added | Unknown version and unsupported runtime input/signal, `02d970d3`, `d55dfe95` |
| WF02 | Added | Added | Added | Saved routing, reversed keys and changed contract, `1f53d831` |
| WF03 | Added | Added | Added | Retry after receipt cleanup, Redis rewind, `cd4a0537` |
| WF04 | Added | Added | Added | Reusable step, delayed retry, changed input and supplied result, `e686aa4b`, `0a37c0f7`, `a3fd3474` |
| WF05 | Base | Base | Base | Process kills, not power loss |
| WF06 | Added | Added | Added | Capacity and message-ID reuse, `91f8631b` |
| WF07 | Added | Added | Added | Four admission profiles and wake race, `cab29289`, `9c044c51` |
| WF08 | Added | Added | Added | Pending retry, finish and manual resume races, `56cf2ff5`, `9c044c51` |
| WF09 | Added | Added | Added | Cross-queue replies and child lifetime, `349b2c98`, `f0e6b447` |
| WF10 | Added | Base | Added | Lost continuation reply and fresh client, `3472561f` |
| WF11 | Partial | Partial | Partial | Ten controls with pre-dispatch failure and lost replies, SQL audit-trigger rollback, [Redis publication cuts](#redis-publication-across-producer-replacement); not all transitions × faults |
| WF12 | Added | Added | Added | All misfire policies, materialization and manual trigger replay, `aa75d42a` |
| WF13 | Added | Added | Added | Rerun and relay retry through expiry, `b2c58c68`, `3150768c`; physical detail counts |
| WF14 | Partial | Partial | Partial | Unregistered host and scoped history reads, `5187f409`, `0fecf7d8`; timing equivalence unproven |
| WF15 | Base | Base | Base | Command safety |
| WF16 | Partial | Partial | Partial | Matched repair, branch, bulk and disclosure audits; changed-value signal replay, `547d08b6`; browser two-run cancellation and compensation |
| WF17 | Added | Added | Added | Workerless versus mounted, `5187f409` |
| WF18 | Partial | Partial | Partial | Three-day rendering and cursor recovery; 1,000 steps and 100 keyed siblings in all three engines on development builds; see browser paging evidence |
| WF19 | Added | Added | Added | Recording toggles, overlap and fresh listener, `c4b08fa1`, `1552ae7d`; earlier Redis timeout retained |
| WF20 | Base | Base | Base | Telemetry safety |
| WF21 | Added | Added | Added | [Both restores](#wf21-package-upgrade-restore-and-rollback) passed on `5cd61989`; later fixture guards tested separately on SQLite |
| WF22 | **Fail** | **Fail** | **Fail** | B/C budgets and mixed admission failed; A controls inadequate |
| WF23 | Added | Added | Added | [Cold install](#wf23-cold-installation) passed 27 checks per store on the `5cd61989` WF21 feed; integrated suite pending |
| WF24 | Base | Base | Base | Pump item replaces the 1 ms handover delay, `56cf2ff5`; submillisecond checks, `1a2a5207` |
| WF25 | Added | Added | Added | Approval before wait, then peer death, `22a8f283` |
| WF26 | Added | Added | Added | Wake recovery and a lost approval reply retried against the timer claim, `62da1f40` |
| WF27 | Added | Added | Added | Trace-only change, `22a8f283` |
| WF28 | Added | Added | Added | Correlated cut and endpoint rerun replay, `8988e5b4`, `79c875f9` |
| WF29–30 | Base | Base | Base | Cancellation/refund and provider-specific transaction contracts |
| WF31 | Added | Added | Added | Replayed/stale command repair counts, `2cd1266e` |
| WF32–33 | Added | Added | Added | Branch replay, invalid input and correction on all endpoints, `381309b5`, `c2266546` |
| WF34 | Added | Added | Added | Compensation replay and peer death before refund save, `6e5bdb52`, `c64301c8` |
| WF35 | Added | Added | Added | Interrupted bulk, audit counts and duplicate targets, `850132aa`, `399b00e7` |
| WF36 | Base | Base | Base | Any-group winner |
| WF37 | Added | Added | Added | One duration per resolved group, `2cd1266e`; earlier Redis race failure retained |
| WF38 | Added | Added | Added | Absolute sleep and group progress, `1a2a5207`, `198548fb` |
| WF39 | Added | Added | Added | Period and version transport parity, filtered alignment and coverage race; see [comparison evidence](#comparison-regressions-and-transport-setup) |
| WF40 | Added | Added | Added | Shared analyzer: [child snapshot bounds](#critical-paths-across-child-snapshots) |
| WF41 | Added | Added | Added | Usage panel on/off, `9f51e68b`, `7f8689d1`; Chromium rendering on all stores at `3c805468` |
| WF42 | Partial | Partial | Partial | Forced timeout and development OBS-11 measurements; reference lease margin and overhead open |
| WF43 | Partial | Partial | Partial | [Candidate recovery and operator drills](#wf43-isolated-package-drill) passed four profiles; full WF32–41 coverage on the isolated feed remains open |
| WF44 | Added | Base | Added | PostgreSQL fixture passed after setup timeout, `e5e085aa`; million-document Redis fixture, `3f93a5fe` |

## Remaining gates

**Reference-host prerequisite.** The handoff reports no frozen B0
per-store scorecard, and this review found none in the repository.
The proposed A–G ratios remain the comparison targets. Before measuring
the candidate on a quiet disk-backed host, record the control commit,
machine, runtime, durability, workload and the rationale for each live
profile's minimum starts/s and maximum p99 start, pickup and settlement
times. Derive those limits from the control and expected workload,
separately for each store and default or tuned configuration. The
shared-host candidate observations cannot supply those limits. Retain
five alternating screen pairs and seven confirmation pairs separately.

Follow [handoff §18](workflows-base.md#18-known-gaps-and-residual-risks) and the
[qualification plan](../plans/durable-workflows-test-plan.md). Outstanding
work includes the complete same-build matrix, management surfaces and audit
coverage, retention and restore, telemetry cost,
provider-specific B–F bottlenecks, mixed-load and fault soaks, reference-host
pairs, packaging, upgrade and rollback. A passing subset or a retry does not
clear these gates.
