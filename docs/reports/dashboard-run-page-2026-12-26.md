# Workflow dashboard verification, 26 December 2026

The [run-page mockup](../plans/dashboard-run-page-mockup.html) informed the layout. The [operator walkthrough](../Runwick.Docs/content/docs/dashboard.mdx) shows how to follow a run, inspect a step and stop before shipping. The [performance report](checkpoint-screen-2026-12-26.md) tracks storage experiments separately.

## Dashboard behavior

- D1 keeps the sidebar and header mounted across Inertia visits. The browser test checks both the DOM element and its scroll position.
- D2 draws the recorded workflow, including parallel steps and waits. A step link selects the step in a panel beside the map. The Steps and Waterfall tabs keep the tabular and timing views available. The first page contains up to 100 steps. Loading more preserves the existing rows.
- D3 draws possible steps from at most five completed runs with the same workflow name and version. Expired and truncated histories contribute no observations. A mount caches up to 128 aggregates for one minute, or five seconds for empty samples. The key includes the caller's visible queue set. A cold read by 20 simultaneous viewers of one scope loads the history once.
- D4 sends up to eight running step names on the normal renewal. The sample omits malformed, blank and control-containing names and names longer than 256 UTF-16 units. Even eight fully escaped names and IDs fit within 13 KiB. An observation can lag the worker. A saved step supersedes its observation and a lost or expired lease invalidates the snapshot.
- D5 holds one named stop per run. It applies to the first matching body, including a group of keyed steps sharing a name. An already started body can finish. Once the target is held, queued siblings cannot acquire its slot and start a different effect. A stop request is distinct from a confirmed hold. Upgrade the schema and every worker before using named stops. On Redis, also upgrade or stop all older workflow writers, including clients that send signals and management commands. They can drop an armed target when rewriting the run.
- D6 puts less frequent navigation under System and reveals bulk controls after selection. The waiting order has a signal action and a More menu.

## Inertia delivery

The dashboard uses [Inertia.Net 1.15.7](https://www.nuget.org/packages/Inertia.Net/1.15.7) and Inertia.js 3.12.0. It skips unchanged run and step payloads, sends row changes for eligible lists and defers the history pattern independently. Elapsed time still advances on an unchanged run. Cursor responses append. The custom HTTP client keeps bases in memory for the current page and limits header length, retained data and reconstructed row ranges. It checks the response against the bases that request actually sent. Following the [upgrade guidance](https://github.com/adzamkomladev/Inertia.Net/blob/v1.15.3/CHANGELOG.md), speculative early fetching stays off with this custom client. The dashboard scopes held props to the complete filtered request, component and asset version. Changing a filter on the same path discards the previous bases. No operator data or commands are queued for offline use.

On Workflows, a partial poll can ask for `workflowRows` alongside the observation time and protected cursor in `workflows`. Both come from one authorized list read. The changing metadata no longer forces another copy of unchanged rows. Full pages and partial requests for `workflows` alone still include `workflows.items`. Grant checks apply on every poll. Payload savings do not imply that the store skipped a read.

[The adapter integration test](../../tests/Runwick.Dashboard.Tests/HeldReloadTests.cs) uses `ReloadHeldAsync` to compare the transmitted changes to the complete page. After a seventeenth workflow is inserted the wire response carries one new row. The restored list matches a full visit, and the next unchanged request omits the rows. The [measured JSON sizes](evidence/checkpoint-screen-2026-12-26/dashboard-held.txt) were 6,845 bytes for a full partial reload, 684 for the insert and 252 for the unchanged poll. This comparison selects only the list and its paging metadata. It excludes statistics, HTTP headers and compression.

A preset such as the last 15 minutes moves on every poll. Next now carries the exact timestamp from the response that issued its cursor. This preserves fractional seconds and avoids silently falling back to page one. The new list receives row deltas only when explicitly requested. A missing response header or invalid delta triggers one plain reload. Permission failures are never retried as a compatibility check.

The terminal branch now supplies `InertiaNoStoreAttribute` to the adapter for every authorized page. The gate still protects errors, challenges and reveals, and hashed static assets remain immutable. The new `AssertReloadAsync` test combines `only`, `reset` and `except` and checks page identity. Before the fix a request that selected and then excluded `workflowRows` received no items in either prop. The first page now carries all items in `workflows` for that request.

[Inertia.Net 1.15.4](https://github.com/adzamkomladev/Inertia.Net/blob/v1.15.4/CHANGELOG.md) added a way to leave redirect state untouched during a background request. The [mount](../../src/Runwick.Dashboard/DashboardMount.cs) applies `InertiaIgnoreStateAttribute` to JSON workflow lookups, previews, filters, comparisons and reveals. Two [integration tests](../../tests/Runwick.Dashboard.Tests/MountIsolationTests.cs) use a host-supplied message on a Cancel redirect. On the original mount the intervening lookup deleted the message. With the new metadata the lookup and a denied reveal preserve it. The destination receives it once, including on a partial visit. Only the dashboard implementation assembly changed in this comparison.

The dashboard uses timed partial requests. The adapter's `liveReload` subscribes to an event transport. Runwick has no push endpoint. The [polling client](../../src/Runwick.Dashboard/ClientApp/polling.js) now spreads the first notification request over an extra second and coordinates it with page polls. Neither can start while the other is running. Previously an error shortened a three-minute refresh interval to one minute. Slower viewer choices now survive failures. All seven [polling checks](../../src/Runwick.Dashboard/ClientApp/e2e/polling.test.js) and thirteen [held-prop tests](../../src/Runwick.Dashboard/ClientApp/e2e/poll-props.test.js) passed.

Patterns on an open run or a selected definition refresh under the caller’s current queue grants. The server checks its short-lived cache by the exact visible queues, workflow name and version. `SkipUnchanged` keeps an unchanged example off the wire. A rescued pattern clears the prior example. The attribute search now retains the precise time range across pages. For filters that the statistics query cannot express, the UI reports the number loaded.

### Sensitive responses on Inertia.Net 1.15.5

The [31 December upgrade](https://github.com/adzamkomladev/Inertia.Net/blob/v1.15.5/CHANGELOG.md) enables sensitive handling on authenticated POST requests. Commands, lookups, previews and reveals bypass adapter diagnostics and page and prop caches. JSON reads also leave redirect state untouched. GET polls retain row differences. Each dashboard mount reports page JSON above 2 MiB without truncating responses.

A regression test disabled encryption in the mount defaults. Before the change the bulk command returned unencrypted history. The same test now verifies encrypted history, no held tags and private no-store headers. The [verification record](evidence/checkpoint-screen-2026-12-26/inertia155.json) includes 155 server and 20 client tests. The [Release host](evidence/checkpoint-screen-2026-12-26/inertia155-browser.sha256) passed [203 browser checks](evidence/checkpoint-screen-2026-12-26/inertia155-browser.txt) on SQLite. The earlier recovery workload contains no Inertia or dashboard assemblies.

The public docs report page JSON above 4 KiB and record metadata only in development diagnostics. With server rendering on and off, Home and 39 articles returned 225–299 bytes of page JSON each. These sizes exclude the separately loaded article code, styles and images. Navigation, history and the diagrams at 390 and 1,280 pixels passed in both modes.

### Endpoint and renderer checks on Inertia.Net 1.15.7

On 1 January 2027 the dashboard and docs moved to [1.15.7](https://github.com/adzamkomladev/Inertia.Net/blob/v1.15.7/CHANGELOG.md). The held-list changes apply to polling automatically. The server tests now check the final endpoint policy on command submissions, JSON lookups and the redirected page. The docs image sets an absolute Bun path and requires production renderer validation. A relative path was rejected under strict validation. Local PATH-based startup and client-only rendering remain supported.

The [verification record](evidence/checkpoint-screen-2026-12-26/inertia157.json) covers all 155 server and 20 client tests, 40 public pages in each rendering mode and diagrams at both widths. The production image passed its health check, served the dashboard guide with server rendering, and passed the same diagram and navigation checks against its own asset manifest. The [updated Release host](evidence/checkpoint-screen-2026-12-26/inertia157-browser.sha256) passed [203 browser checks](evidence/checkpoint-screen-2026-12-26/inertia157-browser.txt) on SQLite.

### Wait selection and keyboard focus after a refresh

When a selected sleep or event wait ends, Wake and Send signal explain what changed and disable submission. Accepting a new revision leaves the selection invalid until the operator explicitly chooses another eligible wait. [Both cases passed in all three browsers](evidence/checkpoint-screen-2026-12-26/dashboard-wait-selection.txt).

The full browser run passed 208 of 209 cases on the intermediate build. In Chromium, closing Pause returned focus to More, but the menu could finish its exit animation after the operator had already moved to Steps. That second focus change sent the next arrow key to More. The menu now leaves focus restoration to the dialog when it opens one.

On the [final host build](evidence/checkpoint-screen-2026-12-26/dashboard-dialogs.sha256), all 155 server tests, 20 client tests and [19 Chromium operator checks](evidence/checkpoint-screen-2026-12-26/dashboard-dialogs.txt) passed. The keyboard drill exercised Pause, Steps, Waterfall, Graph and Table. The full cross-browser run preceded the final menu change.

## Reproducing the browser run

Use an isolated SQLite file. The sample host seeds data. Install Playwright CLI 0.1.26 and its matching Chromium, Firefox and WebKit browsers.

```sh
dotnet build samples/Runwick.Dashboard.Host
RUNWICK_DASH_SQLITE="Data Source=$(mktemp -d)/browser.db" RUNWICK_DASH_SCALE=1 \
  bash src/Runwick.Dashboard/ClientApp/e2e/browser.sh
```

The [1.15.4 Release host](evidence/checkpoint-screen-2026-12-26/final154-browser.sha256) produced the same [188 passing checks](evidence/checkpoint-screen-2026-12-26/dashboard-browser-voice-153.txt) on 28 December. Chromium passed 100, Firefox 44 and WebKit 44. In a separate [request-ordering check](evidence/checkpoint-screen-2026-12-26/dashboard-poll-order.json), each browser held the workers response on a synthetic Pools page. With the earlier bundle all three sent the notification request while the workers request was pending. All three waited for the response with the new bundle. The timers were manually advanced, so this check establishes order only.

On 27 December [all 185 checks passed on Inertia.Net 1.15.3](evidence/checkpoint-screen-2026-12-26/dashboard-browser-153.txt). Chromium ran 99 and Firefox and WebKit ran 43 each. The new cases check that a narrower set of visible runs replaces the predictions and that filtered attribute pages keep their time window, counts and cursor. The Waterfall now shows closed waits at their recorded durations. All 151 dashboard server tests and 13 client protocol tests passed with the rebuilt assets.

The [keyboard and zoom drill](evidence/checkpoint-screen-2026-12-26/dashboard-zoom-153.json) used Chromium 160 with reduced motion and a local extension calling `chrome.tabs.setZoom`. The available space fell from 1,440 × 913 CSS pixels at 100% to 720 × 456 at 200% and 360 × 228 at 400%. At each setting, Tab reached Send signal, Enter opened the dialog and Escape returned focus. Opening the charge step focused the panel’s return link. Escape restored focus to the same step. Run details opened with Enter and closed with Space.

At 200% and 400% the same browser expanded the first group of 100 parcels in a saved 1,000-step run. After 100 Tab presses, focus reached the last parcel. Across all 14 observations the focused control fit in the viewport, its center was unobstructed and neither the page nor the map needed horizontal scrolling. These checks cover keyboard use in Chromium with the SQLite sample.

The [Orca comparison](evidence/checkpoint-screen-2026-12-26/dashboard-orca-153.json) found a problem that the accessibility inspector missed. Chrome supplied a link named “charge succeeded step” while Orca joined those words in speech. The updated headings and map links include punctuation and spaces that survive extraction through AT-SPI. The stop button names its target, and notifications separate the command title from the result.

In the updated Linux sample, Orca 46.1 announced “demo.order, waiting” and distinguished both shipment links. Enter opened the step panel and Escape restored focus to the selected step. The test recorded the text sent to Speech Dispatcher using a silent output device. It did not assess pronunciation or a new operator’s understanding.

The [recheck after the speech fixes](evidence/checkpoint-screen-2026-12-26/dashboard-browser-voice-153.txt) passed 100 Chromium cases and 44 each on Firefox and WebKit. It checks the raw text used by assistive technology in addition to the accessible names in the browser. The isolated build passed all 151 dashboard tests in both Debug and Release. The integrated assets rebuilt byte for byte from the same client files. A second run against a copy of the [combined Release host](evidence/checkpoint-screen-2026-12-26/closed153-browser.sha256) on 28 December produced exactly the same 188 passing lines. The copy used the Debug directory name expected by the browser runner and a new SQLite database. A separate [closed-run check](provider-regressions-2026-12-27.md#a-stop-on-a-branch-the-workflow-skips) now makes the control API agree with the dashboard when an order skips the named step.

On 27 December [all 179 checks passed](evidence/checkpoint-screen-2026-12-26/dashboard-browser.txt) on Inertia.Net 1.15.2. Chromium ran 97 checks including the operator drill, entry upgrade and restricted viewer. Firefox and WebKit each ran 41. All three checked row reuse, paging under a moving time filter, a stopped order, a 100-step parallel group on a phone and a persisted 1,000-step run across ten pages. A long label originally widened the Waterfall view by 510 pixels in WebKit at 390 pixels. A single shrinkable grid column fixed the overflow at both 390 and 640 pixels.

The first 1.15.1 run passed 156 checks. Firefox timed out waiting for the second order to appear. The SQLite database contained no such order for that session. Both starts now wait for the POST response and the new run URL, and report any command error. The full rerun passed. The original timeout remains unexplained. A later suite passed 160 checks on 1.15.1.

The first 1.15.2 run passed 167 of 169 checks. Chromium and WebKit timed out reopening the menu after a grant change. The test now waits for the previous menu to detach before revoking the grant and uses the keyboard to reopen the menu. A subsequent run added coverage for interrupted Inertia loads and revoked list actions in each browser.

### Starting the second order in Firefox

The [integration ledger](evidence/checkpoint-screen-2026-12-26/management-integration.json) retains one failure on the next host build. Firefox reported `invalid_request` while starting the second order, before the stop request. No start receipt was stored. The other 187 checks passed. The original request body was unavailable. A Firefox repeat with the same host passed all 44 checks. Both captured order requests had the expected workflow, business ID and input and received HTTP 303.

The browser can return focus to the workflow selector after its menu disappears. Filling the next field during that handoff might leave the initial empty object in place. We could not reproduce a missing field in 36 immediate fills or 36 fills after focus returned. The [order flow](../../src/Runwick.Dashboard/ClientApp/e2e/workflows.js) now waits for focus and the selected name and checks the submitted fields. The cause of the original failure remains open. On the host with strict pause validation all 188 checks passed, including 100 in Chromium, 44 in Firefox and 44 in WebKit.

### Finding a workflow and keeping its details current

The business ID form used to send the first workflow name even for an attribute search. The store rejects that combination. Find now requires a workflow name and a business ID. The separate paged filter sends only the selected attributes. The browser checks the posted fields and clears a previous result when the operator edits a field.

History can contain a fork into a different queue. The earlier browser kept the link after the operator lost access to that queue. A poll now carries a fingerprint of workflow read access and whether job access covers every queue. A change to this fingerprint, the generation or the revision invalidates the previously loaded details. Only open views request their data again. A clock update alone needs no history or analysis read. The store still checks the caller for each request.

In the first retry test, Inertia displayed a plain JSON error in a dialog over the Try again button. The run page now handles that error inline. A 503 on the first history request and one click produced exactly two reads. A denial or a missing run triggers a fresh page visit.

The [28 December follow-up](evidence/checkpoint-screen-2026-12-26/dashboard-details.json) passed all 154 dashboard tests in Release and all 20 client protocol tests. The [browser results](evidence/checkpoint-screen-2026-12-26/details-browser.txt) cover 102 Chromium, 46 Firefox and 46 WebKit checks on the [same host build](evidence/checkpoint-screen-2026-12-26/details-browser.sha256). The browser tests simulate the access change, new revision and HTTP error. The server tests change real grants on each store. This dashboard build postdates the packaged upgrade exercises.

### Keeping the run open while inspecting a step

The first implementation drew the map again on a separate step page. It lost the current tab and replaced previously loaded steps with the first 100 and a single selected record. Both URLs now render `WorkflowRun`. Selecting a step uses a partial Inertia visit for the panel, run, clock, grants and notice. A test checks that unchanged panel data can be omitted from repeated polls. The server also omits unchanged grants. A test revokes both pause and payload access and verifies that the next poll returns the new grants without resending the step. A grant can still cover another queue while losing access to this run’s queue. The shared `can` prop now checks each workflow action against the queue in the run snapshot. Navigation reflects the operator’s overall grants. A list poll also requests `can` and drops an open Start or Bulk dialog when that action becomes unavailable.

Switching between a run and a step changes the URL and can cancel in-flight Inertia requests. If history, analysis or the predicted steps are still missing, the new URL resumes the relevant requests. A link to a selected definition now restores its preview on a direct visit or refresh.

With polling off, opening a step used to update the count while leaving the map at an older revision. The browser test reproduced the missing step after simulating another save. Step visits now ask for the first page alongside the panel, and for fresh examples on a live run. Inertia can omit either prop when the browser already has its current value. Loaded cursor pages survive a visit at the same revision. If the revision changes, the client reloads from page one.

The selection clears if an operator removes a step during a retry. A direct visit to a missing step returns 404.

All three browsers loaded ten pages, opened step 1,000 by keyboard, verified that the response did not contain a replacement step list and kept all 1,000 rows on return. A direct visit to the last step also exposed the map, the panel and a working cursor from 100 to 200 rows. A separate check verifies that pending and unknown states do not receive a success checkmark. The [dashboard and provider checks](evidence/checkpoint-screen-2026-12-26/step-panel-tests.txt) cover step links, permission checks and the stop message when the target is beyond the visible page.

The two shipping steps in the [desktop](../Runwick.Docs/wwwroot/images/dashboard-run.png) and [phone](../Runwick.Docs/wwwroot/images/dashboard-run-phone.png) screenshots have individual dependency lines. A poll that changes only elapsed time leaves those lines in place. The panel uses the same numbered shipment name as the map and waterfall.

### A stop during the last step

The worker can finish a step already in progress. If that is the last step, there may be no later opportunity to hold the run. The dashboard now distinguishes a request, a confirmed pause and a closed run with a matching step record. It offers **Remove stop** before a hold and **Resume** after a hold. The closed run gives a reminder to check the step result. A skipped branch with no saved target shows no warning.

The [29 December verification](evidence/checkpoint-screen-2026-12-26/dashboard-navigation.json) includes 154 dashboard server tests, 20 client protocol tests and nine named-stop checks per store. The new store test starts the last body, requests a stop while it waits on a latch, releases it and verifies the completed run. The old projection returned an empty target even when that body was the requested step. The skipped-branch control already passed. The browser check supplies the closed-run projection to check the warning and both places that can offer a resume.

The [same Release host](evidence/checkpoint-screen-2026-12-26/nav-browser.sha256) passed [200 browser checks](evidence/checkpoint-screen-2026-12-26/nav-browser.txt) on SQLite, including 104 in Chromium and 48 each in Firefox and WebKit. Two test corrections preceded that run. The first run passed 197. All three browsers waited for **Remove stop** without opening **More** while **Send signal** was primary. The second passed 199. Chromium timed out waiting for the job detail table during the layout check. That check now picks the same seeded job with known runs on both visits. An arbitrary first job type can have an empty history. The layout and latency thresholds are unchanged.

### Reviewing a failure beyond the first page

The run could recommend reviewing a failure while showing **Pause** and no link to the step. The failure count covered the whole run, but the links came from the visible pages. The authorized metadata read now keeps the first failure while counting. It returns the step ID, position, name, keyed flag, safe code and attempt count without fetching the step detail. **Review step** opens the normal panel. The page merges later failures by step ID.

The [server regression](evidence/checkpoint-screen-2026-12-26/dashboard-review.json) reproduced the missing link on SQLite with a successful step followed by a failure and a page size of one. All 154 dashboard server tests passed across the three stores, along with 20 client checks. This change followed the [earlier solution build](provider-regressions-2026-12-27.md#frozen-build-after-the-lock-and-dashboard-corrections).

The new browser case saved 100 parallel steps, failed the next keyed step and opened it by keyboard before loading page two. **Retry** and **Supply result** were available, the private key and message stayed out of the page, and loading the second page left one review link. The [Release host](evidence/checkpoint-screen-2026-12-26/review-browser.sha256) passed [203 checks on SQLite](evidence/checkpoint-screen-2026-12-26/review-browser.txt), with 105 in Chromium and 49 each in Firefox and WebKit. The first attempt passed 199 checks. Three checks expected an underscore in the displayed state. One timed out during keyboard navigation. The repeat matched the displayed label and waited for interactive links before pressing Enter. Both runs used the same application assemblies.

### Reusing the map during polls

A Chromium diagnostic on a waiting order counted five geometry reads on a sampled node during each of three clock-only polls. The map was receiving a new run object and callback on every update. The run page now passes the held run data to a memoized map and keeps its callbacks stable until the available actions change. It renders the live clock separately. Step changes, grants and resize events can still update the diagram.

The browser regression test establishes the held fingerprints, waits for the next partial response and checks that it includes the clock but omits both the run and its steps. It then verifies that the board and its nodes remain mounted and that no node had its bounding box read. All three browsers passed. This checks work avoided during polling. The first navigation measurements below predate the polling change.

### Live steps after Load more

The old run page stopped requesting steps after loading a cursor page. It could show a completed run with the final parcel missing. A regression test simulated a two-step snapshot, loaded both pages, then exposed the real three-step run at the next revision. Chromium reproduced the stale map on the old build. All three engines passed on the updated build.

A clock-only poll still keeps merged pages. A change to the revision resets the list to its first page, preserving the selected view and step. This also covers a parallel step saved before the last cursor. Predictions and the end marker stay hidden while the visible set is incomplete.

### Overview

The failure links use the same timestamps and include the activation jobs counted in the summary. Opening the extra charts now requests only the optional `workflowOutcomes` prop. Polling refreshes that chart while it is visible. The server groups authorized deferred props so a jobs-only viewer can load counts without requesting workflow data. The Chromium scenario checks the link and chart requests. A server test checks the deferred groups and rejects a direct request for data outside the viewer's grants.

## Other checks and limits

On Inertia.Net 1.15.3 the dashboard suite passed 151 tests and the client passed all 13 protocol tests. A change to worker visibility now clears previously visible workers on the next Definitions response, including after a retry. Filtered workflow, migration and renewal suites passed 227 PostgreSQL, 224 SQLite and 247 Redis tests. Each store skipped one million-run scale case. The functional browser checks used the SQLite host. The five-second comprehension goal still needs a first-time operator.

A late request for a previously saved step takes effect at the next body boundary. Two core tests cover stops that arrive while another body is active and stops first observed when a compensatable step saves its pending record. In the latter case the worker retires the unstarted record. The control test lets charge finish, requests a stop at charge while pack runs, and checks that ship waits for Resume. It passed on PostgreSQL, SQLite and Redis. Core tests cover takeover and late checkpoint replies after a stop is withdrawn.

### Named stops and bulk controls

The [packaged restart drill](packed-recovery-2026-12-27.md) checks that the stop, pause receipt and single ticket invocation survive a worker replacement on all three providers.

The [API](../../tests/Runwick.AspNetCore.Tests/WorkflowApiTests.cs) and [dashboard](../../tests/Runwick.Dashboard.Tests/WorkflowPageTests.cs) previously discarded an unrecognized `stopBefore` field on a bulk request. That could turn a named stop into an immediate pause. Both now reject unknown fields on the bulk and preview envelopes and their items before applying any command. The regression checks put the invalid field at the top level and on a later item behind a valid pause. The [CLI](../../tests/Runwick.Cli.Tests/CliWorkflowTests.cs) rejects a named stop in a bulk file before sending any request.

The [single-run checks](evidence/checkpoint-screen-2026-12-26/management-integration.json) also caught a misspelled field. With `stop_before`, the dashboard and HTTP API paused the run immediately, and a CLI bulk file could send an unintended pause. The dashboard and API now return 400 before dispatch. The CLI rejects unknown fields on any line before sending the batch. All nine cases reproduced the old behavior and passed after the correction.

The original revision and command ID still work after the rejected requests. For a valid target the response is 202, the target appears on the run, the run remains unpaused and exactly one pause reaches the audit log. See the [operator instructions](../Runwick.Docs/content/docs/operating-workflows.mdx) for confirmation and the [upgrade instructions](../Runwick.Docs/content/docs/upgrading-to-workflows.mdx) for PostgreSQL function permissions and Redis writers.

## Documentation

The documentation includes interactive examples for missed schedules, approval deadlines, a shipping retry, stopping before or during shipping, skipping shipping for a pickup order, a six-job timeline with adjustable concurrency and rate limits, and a three-offer timeline showing how admission delays affect the oldest outstanding offer. In [Workers](../Runwick.Docs/content/docs/workers.mdx), a new interactive lease timeline lets readers compare a missing renewal, a confirmed renewal and a lost reply. At 55 seconds the store still holds the lease in all three cases, but only the worker that received confirmation can keep working. The shipping example also lets readers test what a repeated request does when the recipient ignores the operation key. Search and the plain-text export include descriptions of the diagrams. Chromium checks covered article loading, navigation and browser history with both Bun server rendering and client-only rendering. The diagram checks exercised keyboard controls at 1,280 and 390 pixels and requested reduced motion on the phone. They verified that the article selected the matching screenshot at each width.

After the rollout guide changed, one 390-pixel check timed out waiting for the schedules page to become interactive. The server returned the HTML. The browser test now reports script request failures and page errors if the page fails to mount. Both rendering modes passed on rerun. Ten more cold visits with server rendering at 390 pixels all loaded the page and changed the schedule policy by keyboard. The original timeout remains unexplained.

The Inertia.Net 1.15.4 Vite client now writes the development hot file and produces the [prefetch report](evidence/checkpoint-screen-2026-12-26/docs-prefetch.json). The Home page warms the article layout and Quick start. A direct article visit loads only its own MDX, and opening search loads the search index. The React and Bun server renderers use the same resolver for the page and its requested article. Production SSR uses `ReduceLogDetails` to keep process arguments and detailed render failures out of adapter logs. Both rendering modes passed the desktop and phone diagram checks after the 1.15.4 update.

The incremental JavaScript and CSS from Home to Quick start fell from 1,795,712 to 102,469 uncompressed bytes (94.3% less). The earlier build bundled every article with the layout on Vite 8.3.5. The split build uses Vite 8.4.4. These counts exclude files already on Home, HTTP overhead and compression. Page latency was measured separately for the dashboard. Run `bun run build` in `docs/Runwick.Docs` to regenerate `artifacts/prefetch.json`.

## Twenty simultaneous viewers

The [navigation test](runwick-performance-scorecards.md#timing-navigation-with-twenty-viewers) measured the first useful frame in Chromium 160 with 20 sessions on the active demo. Each store contributed 120 run visits and 120 list visits. Values are p95 / p99 in milliseconds. Each route needs at most 250 / 1,000 ms.

| Store and samples | Run detail | Workflow list | Visit errors |
| --- | ---: | ---: | ---: |
| [SQLite](evidence/checkpoint-screen-2026-12-26/viewers-sqlite.json) | 168.0 / 228.0 | 147.9 / 371.4 | 0 |
| [PostgreSQL](evidence/checkpoint-screen-2026-12-26/viewers-postgres.json) | 162.6 / 194.4 | 192.8 / 235.1 | 0 |
| [Redis](evidence/checkpoint-screen-2026-12-26/viewers-redis.json) | **308.0** / 552.4 | 249.0 / 307.7 | 0 |

Redis detail visits missed the p95 target. As a diagnostic, the host logged 120 JSON responses larger than 2,000 bytes for the detail URL on each store. Their server-side p95 values were 6.6 ms on SQLite, 25.0 ms on PostgreSQL and 12.9 ms on Redis. Size is a proxy for the initial payload. These are separate distributions, so subtracting their percentiles cannot establish rendering cost. The next measurement records the first matching fetch or XHR from the browser's resource timing entries for each visit.

The [Redis repeat](evidence/checkpoint-screen-2026-12-26/viewers-redis-repeat.json) used the same application hashes and recorded a matching resource for all 240 visits. Detail p95 / p99 fell to 146.2 / 188.4 ms and list to 142.3 / 211.0 ms. Detail p95 was 3.2 ms before the request, 10.5 ms in the request and 138.1 ms after the response. The last interval includes Chromium scheduling, rendering and the final animation frame. These percentiles describe different samples. The initial miss and the variation between runs leave this screen inconclusive.

### After the Inertia.Net 1.15.2 upgrade

We repeated the same 20-viewer exercise after the polling changes on 27 December. All three runs used the same application assemblies and Chromium 160.0.8195.19. Each of the 720 navigations had a matching request. The largest scheduling delay was 12.4 ms. The rows show p95 / p99 in milliseconds.

| Store | Run detail | Workflow list | Visit errors |
| --- | ---: | ---: | ---: |
| [SQLite](evidence/checkpoint-screen-2026-12-26/viewers-sqlite-1152.json) | 133.1 / 169.8 | 140.2 / 162.5 | 0 |
| [PostgreSQL](evidence/checkpoint-screen-2026-12-26/viewers-postgres-1152.json) | 170.4 / 204.5 | 176.7 / 223.3 | 0 |
| [Redis](evidence/checkpoint-screen-2026-12-26/viewers-redis-1152.json) | 154.2 / 183.1 | 158.8 / 224.5 | 0 |

Both routes met the 250 / 1,000 ms targets on every store this time. The upgrade, dashboard changes and host load all differ from the earlier samples, so this run cannot isolate the effect of the library. It predates the bulk request validation and stop message clarification. The [separate worker throughput tests](checkpoint-screen-2026-12-26.md) measure the cost of serving management reads while workers run.
