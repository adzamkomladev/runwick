# 21 — Dashboard (SP-024)

**Sources:** [v1-delivery-plan.md](../v1-delivery-plan.md) §6 (SP-024 row), [00-overview.md](00-overview.md) §4, §6 (Dashboard role, `Runwick.Dashboard` package row and pins), [16-management.md](16-management.md) (session, permissions, limits, MGMT cases), [17-retention.md](17-retention.md) §7 (retention reads), [11-autoscaler.md](11-autoscaler.md) §6 (scaling history), [docs/reports/sp-023.md](../reports/sp-023.md) (the spike: what Inertia.Net 1.7.0 gives and what Runwick adds), `src/Runwick.Dashboard.Spike` (the spike code), [dashboard-integration-closure.md](../architecture/dashboard-integration-closure.md) (transport contract, DASH-01–07), [management-and-dashboard.md](../architecture/management-and-dashboard.md) (design, MGMT-01–12), [management-retention-defaults.md](../architecture/management-retention-defaults.md) (browser poll and request limits).

## In short

SP-024 ships `Runwick.Dashboard`: a web UI for people who run Runwick. It shows an overview, jobs and their attempts, queues, workers and capacity, schedules, scaling history, settings, retention and audit. It lets people with the right permission run the existing controls (cancel, retry, pause, and so on).

- **No second backend.** Every page reads through `IManagementSession` (16), in the same process. The dashboard adds one read (scaling history, §6). Everything else already exists.
- **Same login, same permissions.** The dashboard uses the authentication schemes, grant mapping and actor mapping of `AddRunwickManagement` (16 §5). A page or button is shown only when the caller's grants allow it, and the server checks again on every request.
- **Built on the spike.** Each dashboard mount is an Inertia.Net 1.15.7 named mount. Runwick keeps the six pieces the spike had to add (sp-023, "Gaps Runwick still covers"). The React client is built ahead of time and embedded in the package. Users never need Node.
- **Embedded or standalone.** Embedded: mounted at a path inside an existing ASP.NET Core app. Standalone: an app that has only Runwick, management and the dashboard, with no worker or scheduler. The code is the same.
- **Polling only.** Pages refresh by polling, at most every 5 s, paused when the tab is hidden. There is no live push channel in v1.

Not in SP-024: server-side rendering, a live push channel (SSE or WebSocket), queue depth or other counts (16 has no count reads), editing schedule definitions or payloads, dispatching jobs from the UI, pool overrides, exports, a shipped standalone executable, and SQLite or Redis support for the dashboard reads (they follow when those stores implement `IManagementQueryStore`).

## Changes

- (2027-01-01) Inertia.Net 1.15.7 includes faster held-list updates for small changes. Dashboard tests verify the final endpoint policy on command, background and page requests.
- (2026-12-31) Inertia.Net 1.15.5 adds sensitive handling for dashboard POSTs. The named dashboard mounts report page JSON above 2 MiB through `inertia.page.over_budget`. The report leaves the response intact.
- (2026-12-28) The dashboard, sample host, tests and docs site now use Inertia.Net 1.15.4. The embedded Inertia React/core client moves to 3.12.0. The terminal branch supplies the adapter’s `InertiaNoStoreAttribute` after the gate. The gate covers non-page responses as well. Background JSON reads and reveals carry `InertiaIgnoreStateAttribute` so they preserve pending state between a command redirect and its destination. Page visits and commands keep ordinary Inertia state handling.
- (2026-12-15) **Inertia.Net 1.13.5 → 1.13.8** for the dashboard, sample host, tests and docs site. The [adapter release](https://github.com/adzamkomladev/Inertia.Net/releases/tag/v1.13.8) fixes handling of double-slash paths in page URLs and dotted error keys. The embedded Inertia React/core client moves to 3.12.0. The terminal branch supplies the adapter’s `InertiaNoStoreAttribute` after the gate. The gate covers non-page responses as well. Background JSON reads and reveals carry `InertiaIgnoreStateAttribute` so they preserve pending state between a command redirect and its destination. Page visits and commands keep ordinary Inertia state handling.
- (2026-12-12, B8 coverage, browser flakes 3) A page drawn as a navigation skeleton (§4.3) sends no requests of its own: the workflow run page's one-time loads of `history` and `analysis` ran from its skeleton too, as partial reloads of the page still on screen (for example the Workflows list), which has no such prop; the server answered 403 as the partial-reload rule requires (§3, sp-023 gap 5), and Inertia covered the page with its error dialog. The rule and the server are unchanged. The client, `dist/` and `source.sha256` are rebuilt.
- (2026-12-12, B8 coverage, browser flakes 2) An Inertia request that fails at the network level and has no handler of its own (deferred props, prefetches, page visits) is now handled once for the whole client and leaves the page as it was; before, a request aborted by the page unloading surfaced in WebKit as an unhandled `HttpNetworkError`. The client, `dist/` and `source.sha256` are rebuilt.
- (2026-12-12, B8 coverage, browser flakes) A command waits for any poll already in flight before it posts (at most 3 s); before, Inertia aborted that poll when the command's visit started, and WebKit logs an aborted request as "XMLHttpRequest cannot load … due to access control checks", which Playwright reports as a page error. A dialog opened from page state returns focus on close to its opener, or, when a poll re-rendered the page and replaced the opener, to the element with the opener's test ID. The client, `dist/` and `source.sha256` are rebuilt.
- (2026-12-12, B8 coverage, WebKit CSP) The polling-interval control beside the Live pill is a menu of radio items instead of a Radix Select (§4.1), with the same choices, test IDs and stored value. Radix Select renders a hidden native `<select>` on its first render, and WebKit (Playwright WebKit 26.6; bug 322934) reports a `style-src-attr` violation each time a `<select>` is created, because its own shadow tree sets a style attribute before it is attached; with the control in the layout, every page load reported one. The CSP is unchanged. Other pages with a select (Job, Schedules, Schedule, the Runs filters, the Workflows forms) still report it in affected WebKit builds. The client, `dist/` and `source.sha256` are rebuilt.
- (2026-12-12, B6) **Workflows pages** (24 §18): a Workflows navigation group (list, definitions, compare, run, step) shown only with `Workflows.Read`; every operator action is a dialog with its preview, reason and acknowledgment; the activation job is labelled on Runs, Run and Jobs and loses its job controls; Overview, Queues, Workers, Store, Retention, Audit, the notification bell and the status pages gain their workflow parts. `can` gains `workflows`, `workflowDefinitions`, `workflowCompare` and the `wf*` abilities. The client, `dist/` and `source.sha256` are rebuilt. Poll responses and props never carry input, results, error text or reasons; they travel only in a reveal (plain JSON, kept in component state).
- (2026-12-12, D0) **Inertia.Net 1.10.4 → 1.13.5**, client `@inertiajs/react`/`core` 3.9.1 → 3.11.0; `dist/` and `source.sha256` rebuilt. Version upgrade only, no behavior change. The 1.12.1 state cookie has a new protection purpose, so a notice pending at the moment of the upgrade is lost once. `AddInertia` now registers its own startup filter (SSR prewarm); the dashboard still adds none (DASH-07 counts only filters outside Inertia.Net). The dashboard does not use the adapter's pagination (`MaxPage`).
- (2026-11-10, round 4, part 2) **Exact numbers**: every count on the dashboard comes from exact store reads (16 GetJobStats, GetScheduleStats, GetAuditStats); nothing counts a 200-row sample, and the "200+" and "newest 200" captions are gone. **Stats headers** on the list pages (§4.12). **Runs**: the page that lists job instances is now Runs (`/runs`, `/runs/{id}`); `/jobs/{id}` answers 301 to `/runs/{id}` for old links (§4). **Jobs** is now the job types: a list with figures per type and a detail page with charts, definition, handlers, schedules, error codes, runs and actions (trigger, retry failed, cancel pending, dispatch snippets; §4.11). **No visible scrollbars**; long areas fade at the edge, and no page scrolls sideways (§4.10). **Status pages**: a page visit that is refused (403), finds nothing (404) or cannot reach the store (503) gets a page in the shell saying so, with the way back (§3.7); the sample host's sign-in page matches the dashboard.
- (2026-11-10, round 4) Detail pages for queues, workers, schedules and pools, with a Pools list (§4.9); worker host and process figures on the Workers list and the worker page, from a new presence detail the worker publishes (16 WorkerSummary.Detail); two new session reads, `GetQueueStatsAsync` and `GetScheduleAsync` (16). Rows open their detail page from a name link and a labelled chevron button at the row's end, never from the whole row (§4.7). Hovers move only transform and opacity on one 200 ms curve, charts trace in and tween between polls (§4.8). The polling interval is the reader's choice (§4.1). Opening a menu, popover, select or sheet no longer moves the page: the scrollbar gutter is reserved (`scrollbar-gutter: stable`), and an e2e step checks every overlay. A revealed payload stays open across the Job page's polls (§5.1).
- (2026-11-09, micro-interactions) One press feedback on every pressable control, command buttons show their result, counts tween, pills crossfade, the sidebar labels fade instead of reflowing, and reduced motion is checked in e2e (§4.6).
- (2026-11-09, skeletons) Every page and late panel loads behind a skeleton drawn from the page's own components (§4.5), replacing the generic navigation skeleton and the fixed-height blocks; content fades in without moving; an e2e step checks layout shift.
- (2026-11-09, Overview range fix) The Overview's key figures and charts cover the range in the picker (default the last 24 hours, as the picker shows), replacing the fitted 15 min to 24 h span of entry 4 below. Figures are tallies over the range from the 200-row samples; when a sample hit the limit, the caption says "newest 200 jobs in <range> (back to <time>)", the count shows "200+" and no half-vs-half delta is shown (the delta compares the range's second half with its first only when the sample covers the whole range). "In flight now" and "Pending by queue" are live snapshots and are labelled as such. The shared textarea has no resize grip (`resize-none`).
- (2026-11-09, round 3) Dashboard updates and cleanups:
  1. **Sidebar footer.** One account button (initials, name and a second line: the subject under a display name, else the sign-in scheme; only the initials in the icon rail, with a dot when notifications are unread). It opens a menu: the same header, Notifications (with the unread count; opens a side sheet, §4.4), Settings, a three-way theme switch (light, system, dark; the menu stays open) and Log out. Log out posts an empty form to the host's route, set with the new `DashboardOptions.SignOutPath` (§2); without one the button is hidden. The theme toggle leaves the header.
  2. **Palette.** Every colour token, light and dark, comes from five Runwick scales: midnight violet, dry sage, pine blue, lime yellow and chocolate (§7.1). Every text pair meets WCAG AA.
  3. **Date range.** Overview, Jobs, Scaling and Audit take a `range` preset (5, 15 and 30 minutes; 1, 3 and 6 hours; 1, 3, 7 and 30 days) or a custom `from`/`to`, kept in the URL query (§4.2). Overview's default stays the last 24 hours.
  4. **No native widgets.** Selects, a searchable combobox, popovers, the calendar, checkboxes, a switch, number fields and text areas are Radix or our own components, with keyboard and screen-reader support (§7.1).
  5. **Side sheets.** The Jobs, Scaling and Audit filters, the capacity edit and the retention policy edit open in a side sheet. A sheet's Save sends the control at once: the sheet is its confirmation (§5).
  6. **Toasts.** Every control result is a toast (§5): applied, rejected, unknown (with Resend, the same command ID), no answer (with Try again), bulk, and "Copied". The inline result panel is gone.
  7. **Inertia props by kind** (§4.3): Overview's props are deferred in three groups with a skeleton; Settings and the Jobs queue names are once props; Jobs is a merge prop with Load more; notifications are deferred and once.
  8. **Less clutter.** Page sub-text is removed. IDs, error codes, queue and job names, schedule keys and build IDs copy on hover or focus.
  9. **Settings** shows GetSettings with readable limit names.

  New test ids: `range`, `range-<preset>`, `range-apply`, `range-popover`, `filters`, `filter-sheet`, `filter-<name>`, `apply-filters`, `clear-filters`, `load-more`, `account`, `account-menu`, `account-settings`, `theme`, `theme-<value>`, `notifications`, `notifications-panel`, `unread`, `sign-out`, `edit-capacity`, `capacity-sheet`, `edit-policy`, `policy-sheet`, `copy`, `copied`, `unknown`, `failed`, `bulk`, `bulk-summary`. Removed: `command`, the inline `bulk` list.

- (2026-11-09, attempt usage) The job page's "CPU and memory: not recorded" card becomes **Resources used**. It shows the latest measured attempt's figures:
  - process CPU time, with its share of one core while the attempt ran;
  - process allocations;
  - working-set peak, and the working set at start and end.

  A badge says whether the attempt ran alone in the worker process or alongside N others. With two or more measured attempts the card adds two bar charts (CPU time and working-set peak per attempt), and a table lists every attempt, where an attempt without figures reads "not recorded". The labels say plainly that these are worker-process figures, not the job's alone (16 §2.2). There are new test ids `usage`, `usage-cpu`, `usage-alloc`, `usage-peak` and `usage-rows`, and a new e2e step.

- (2026-11-08) New document. Decisions taken where the inputs were silent are marked **[choice]** in the text. The list:
  1. Public API is `AddRunwickDashboard(id, ...)` plus `MapRunwickDashboard(path, id)` (§2).
  2. Permissions come from the management grant mapping, optionally overridden per mount. The spike's `ViewPolicy`/`OperatePolicy` are dropped (§3).
  3. Antiforgery stays per mount (spike gap 3), not the host-wide `IAntiforgery` the management API uses. A failed check is 403 (§3.3).
  4. Controls are posted to the mount, not to the JSON API. Success is a 303 back to the page; anything else is a 200 page with an `outcome` (§5).
  5. Dashboard requests and API requests share one management rate limiter per principal (§3.4).
  6. The client build is one entry script and one stylesheet, with no lazy chunks (§7).
  7. A source hash guards against a stale committed build (§7.3).
  8. Poll intervals per page; only the first page of a list is polled (§4).
  9. New read `ListScalingEvents` (§6).
  10. Route collisions under the mount are checked when the app has started, and stop the app (§2.2).
  11. Standalone is a host configuration, not a shipped program (§2.3).
  12. The spike project, its tests and its sample host are removed once their tests are ported (§9).
  13. The mount root shows the Jobs page.
- (2026-11-09) Client rebuilt on shadcn/ui components, with an Overview page. The list:
  1. New page Overview (`/overview`, §4): key-figure cards with small trend lines, recent failures, queues and the latest scaling events. It uses only reads that already exist. Each figure is a tally of one read's first page (at most 50 rows, shown as "50+" when the read has a next page), never a total. A prop the caller may not read is `null`, and the page polls only the props the caller may read. The `can` map gains `overview` (`Jobs.Read`). The mount root still shows the Jobs page.
  2. New client dependencies (§7.1): Tailwind CSS (compiled to the one static stylesheet), the shadcn/ui component sources written into `ClientApp/components/ui/`, `radix-ui`, `@tabler/icons-react`, `class-variance-authority`, `clsx`, `tailwind-merge`, `tw-animate-css`. `@tailwindcss/vite` is build-only.
  3. Two local shims replace `react-remove-scroll` and `aria-hidden` through npm `overrides` (§7.1). The real packages inject a `<style>` element at run time, which the CSP blocks, and depend on `tslib` (0BSD, outside the licence allow-list).
  4. Icons are Tabler (MIT), not lucide (ISC). Trend lines are small hand-drawn SVGs, not Recharts: Recharts depends on d3 packages under ISC. Both licences need an owner decision before they can be bundled.
  5. `npm:Apache-2.0` is on the licence allow-list (for `class-variance-authority`); `eng/check-licenses.sh` skips npm `link` entries, whose target is checked under its own path.
- (2026-11-09, second pass) Collapsible sidebar, job status timeline, Overview charts, new status badges. The list:
  1. The sidebar collapses to an icon rail (button or Ctrl/Cmd+B), with tooltips on the icons. The choice is kept in `localStorage` in that browser. Below `md` it is a sheet.
  2. The Job page shows the job's history as a vertical timeline, built from what `GetJob` already returns: created, each generation after the first (retry or rerun, with its actor), and each attempt reserved, started and finished (with outcome and error code). The job's audit rows add cancels with their actor once the audit is loaded. Each step shows its exact time, its relative time in a tooltip, and the time since the previous step. There is no per-job event read; `EventsSince` is application-wide.
  3. CPU and memory per attempt are **not recorded** by Runwick. The Job page says so in a "not recorded" panel and shows no numbers. Recording them is a product change outside this item.
  4. The Overview reads first pages at the largest page size (200), and adds `running`. Its charts (throughput, succeeded and failed, state mix, pending by queue, failures by job, scaling target) and its key figures with deltas are computed from those samples. Each one says the span it covers. When a read returned every row of its window, the span is the smallest of 15 min, 1 h, 3 h, 6 h, 12 h and 24 h that holds the oldest row. When the page was full, it starts at the oldest row read. Nothing is a total.
  5. Status badges: a dot and the state name on a tinted chip. Each state has one colour in both themes, and only live states pulse.
  6. The sample host has an opt-in demo load (`RUNWICK_DASH_DEMO=1`) so the charts can be seen with data. The browser flows never set it.

## 1. Package

| Item | Value |
|---|---|
| Project | `src/Runwick.Dashboard/Runwick.Dashboard.csproj`, packable, `net10.0` |
| Runwick dependency | `Runwick.AspNetCore` only (00 §6) |
| External dependency | Inertia.Net 1.15.7 (raised from 1.15.5 on 2027-01-01, from 1.15.4 on 2026-12-31, from 1.13.8 on 2026-12-28, from 1.13.5 on 2026-12-15, from 1.10.4 on 2026-12-12, from 1.9.4 on 2026-12-03, from 1.7.0 on 2026-11-17; contentHash pinned in `packages.lock.json`) |
| Embedded resources | `dist/**`, logical name `runwick-dashboard/{path}` |
| Client source | `src/Runwick.Dashboard/ClientApp/` (not packed) |
| Namespaces | `Runwick.Dashboard` for types; extension methods in `Microsoft.Extensions.DependencyInjection` and `Microsoft.AspNetCore.Builder`, as `Runwick.AspNetCore` does |

Layout:

```
src/Runwick.Dashboard/
  Runwick.Dashboard.csproj
  DashboardServiceCollectionExtensions.cs   AddRunwickDashboard
  DashboardApplicationBuilderExtensions.cs  MapRunwickDashboard
  DashboardOptions.cs
  DashboardMount.cs        gate, routing, root view, antiforgery (from the spike)
  DashboardAssets.cs       embedded build, asset version (from the spike, unchanged)
  Pages/*.cs               one class per page: reads, props, actions
  ClientApp/               package.json, package-lock.json, vite.config.js, app.jsx, pages/, e2e/
  dist/                    committed build output: manifest.json, assets/, source.sha256
```

The DEP-01 package-graph declaration replaces `Runwick.Dashboard.Spike` with `Runwick.Dashboard` (edge to `Runwick.AspNetCore`, external `Inertia.Net`). The packed `.nupkg` contains no `ClientApp/` file and no `node_modules`.

## 2. Public API

```csharp
// Services. Requires AddRunwickManagement (16 §5).
services.AddRunwickManagement(m => m
    .AuthenticationSchemes("Cookies")
    .MapGrants(p => ManagementRoles.Operator));

services.AddRunwickDashboard("default", d =>       // mount id
{
    d.Title = "Runwick";                            // optional, default "Runwick"
    d.AuthenticationSchemes("Cookies");             // optional; default: the management schemes
    d.MapGrants(p => ManagementRoles.Viewer);       // optional; default: the management grant map
    d.Actor(p => new ManagementActor(...));         // optional; default: the management actor map
    d.SignOutPath = "/account/logout";              // optional; the host's sign-out route, see below
});

// Pipeline. Before the host's own app.UseInertia(), if it has one.
app.MapRunwickDashboard("/runwick", "default");
```

```csharp
public static IServiceCollection AddRunwickDashboard(this IServiceCollection services, string mountId,
    Action<DashboardOptions> configure);
public static IApplicationBuilder MapRunwickDashboard(this IApplicationBuilder app, PathString path,
    string mountId = "default");
```

`SignOutPath` is an absolute path on the same origin, PathBase included (it must start with one `/`; anything else throws). The account menu's Log out item posts an empty form to it, with no dashboard antiforgery token since it is the host's route; the CSP's `form-action 'self'` allows it. The host's route must accept that POST, or the host leaves `SignOutPath` unset and the button is hidden.

**[choice]** Two steps, as in the spike: Inertia.Net needs a named mount's options at service registration, and the path is only known when the pipeline is built. The second step is called `Map…` to match `MapRunwickManagement` and `app.Map(path, …)`, which it uses.

### 2.1 What registration does

`AddRunwickDashboard` registers, for mount `{id}`:

- the keyed `DashboardMount` and its keyed `IInertiaRootView`, then `AddInertia("runwick-{id}", o => { o.Version = assets.Version; o.EncryptHistory = true; })`;
- `AddDataProtection()` and `AddAuthorization()` (idempotent).

It registers no startup filter, no global MVC filter, no shared props on the host's default Inertia mount, and no hosted service of its own. It does not change the host's default authentication scheme, `AntiforgeryOptions`, `HttpJsonOptions` or default Inertia options. (Inertia.Net and Data Protection add their own registrations; sp-023 DASH-07 lists them.)

### 2.2 Validation

| Check | When | Result |
|---|---|---|
| Mount id matches `^[a-z0-9-]{1,32}$` | `AddRunwickDashboard` | `ArgumentException` |
| Mount id registered twice | `AddRunwickDashboard` | `InvalidOperationException` |
| Path matches `^(/[a-z0-9][a-z0-9-]*)+$` (no trailing slash) | `MapRunwickDashboard` | `ArgumentException` |
| Mount id not registered | `MapRunwickDashboard` | `InvalidOperationException` |
| `AddRunwickManagement` not called | `MapRunwickDashboard` | `InvalidOperationException` |
| No schemes or no grant map (neither mount nor management sets them) | `MapRunwickDashboard` | `InvalidOperationException`. No anonymous mode |
| A host endpoint whose route lies under the mount path | when the app has started | **[choice]** logged as Critical with the route pattern, then `IHostApplicationLifetime.StopApplication()`. Until the check has run, the mount answers 503 `starting` |

The route check reads every `EndpointDataSource` once, on `ApplicationStarted`. It is the follow-up sp-023 asked for ("host routes under the mount path become unreachable").

**Order rule (sp-023 gap 1).** `MapRunwickDashboard` must run before the host's `app.UseInertia()`. Runwick cannot detect the wrong order from inside the mount. The XML doc of `MapRunwickDashboard` says so, and the getting-started text says so.

### 2.3 Standalone

**[choice]** Standalone is a host configuration, not a separate program:

```csharp
builder.Services.AddRunwick(r => r.Application("billing").UsePostgres(cs));   // no AddWorker, no AddScheduler
builder.Services.AddAuthentication().AddRunwickBasic(o => o.Verifier = verifier);
builder.Services.AddRunwickManagement(m => m.AuthenticationSchemes(RunwickBasicDefaults.Scheme).MapGrants(...));
builder.Services.AddRunwickDashboard("default", _ => { });
var app = builder.Build();
app.MapRunwickDashboard("/runwick");
```

This process writes no worker presence row and runs no Runwick hosted service. The shipped Basic setup is `AddRunwickBasic` from `Runwick.AspNetCore` (16 §5): explicit verifier, no default credentials, HTTPS only, 10 failures per minute per bucket. The spike's own Basic handler is a test helper and is not shipped.

## 3. Requests through a mount

Order inside the mount's branch (as in the spike):

1. **Gate** (Runwick): headers, assets, authentication, grants, request limits, rate limits.
2. **`UseInertia("runwick-{id}")`** (Inertia.Net): asset-version check, state cookies, redirects.
3. **Router** (Runwick): pages, controls, reveals.

### 3.1 Headers on every response

- `X-Content-Type-Options: nosniff`, `Referrer-Policy: same-origin`.
- Everything except assets: `Cache-Control: no-store, private`, `Vary: X-Inertia`.
- HTML: `Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'`. No inline script or style anywhere; the client keeps `progress: false` and `modulePreload.polyfill: false`.

### 3.2 Authentication and grants

- The gate authenticates with the mount's schemes only. No principal: challenge those schemes. Basic gives 401 with `WWW-Authenticate: Basic`. A cookie scheme gives its redirect to the host's login page.
- A principal with **no grant at all** gets 403 (forbid on the mount's schemes).
- The caller (`ManagementCaller`) is built from the principal with the mount's grant and actor maps. Nothing in a request (body, header, query) supplies actor or grant facts.
- Authentication runs before the adapter's asset-version check: a logged-out request with an old version gets 401 or the login redirect, never 409.
- **Leaving the mount (sp-023 gap 4).** For an Inertia request (`X-Inertia: true`), any redirect whose target is outside the mount path becomes `409` with `X-Inertia-Location: <absolute target>`. The client then loads the login or access-denied page in full.
- Each page and prop has a fixed permission (§4). The server checks it with `IManagementSession`, which throws `ManagementDeniedException` (403) or `ManagementNotFoundException` (404). Hiding a button is never the check.

### 3.3 Antiforgery

**[choice]** The dashboard keeps the spike's per-mount token (sp-023 gap 3), not the host-wide `IAntiforgery` that `MapRunwickManagement` uses. Reason: the host-wide service has one cookie and one option set per app, so two mounts (or a mount and the host) would share a token, and a host change to `AntiforgeryOptions` would change the dashboard.

| Part | Value |
|---|---|
| Cookie | `rwk.{id}.csrf`, `Path` = the mount's full path (PathBase + mount), `HttpOnly`, `SameSite=Strict`, `Secure` when the request is HTTPS |
| Request token | written by the root view into `<meta name="runwick-csrf">`; never in page props, so never in history state |
| Header | `X-Runwick-Csrf` |
| Binding | Data Protection purpose `Runwick.Dashboard.Csrf.v1` + mount id; bound to the actor's scheme, issuer and subject |
| Needed for | every POST (controls, bulk cancel, reveals, retention edit) |
| Failure | 403, no session call. `X-Inertia`, `Authorization` or any other header never replaces it |
| GET on a POST route | 405 with `Allow: POST` |

Replicas of one mount must share a Data Protection key ring, as for management cursors (16 §2.1).

### 3.4 Request and rate limits

Reused from `Runwick.AspNetCore` (16 §5, 06):

- POST bodies: `application/json` only (else 415), at most 64 KiB (else 413).
- **[choice]** The same `ManagementLimiter` instance as the JSON API, keyed by principal. A page load, partial reload or poll counts as one read; a control as one mutation; a reveal as one reveal. Asset requests are not counted. Limits are process-local (120 reads, 30 mutations, 10 reveals per minute; 16 active requests per instance). Over a limit: 429 with `Retry-After`, or 503 `busy`.
- Each session call keeps its own 1 s query budget; a timeout is 503 `query_budget_exceeded`.

### 3.5 Path base and proxies

Runwick reads `PathBase`, `IsHttps` and the principal only. Trusting `X-Forwarded-Prefix`, `-Proto` and `-Host` is the host's `UseForwardedHeaders` with known proxies. Asset URLs, the page `url`, the `base` prop, cookie paths and every redirect carry `PathBase` + mount path. Redirect targets are built from the mount path plus escaped IDs (`Uri.EscapeDataString`), never from request input.

### 3.6 Props

- Props are serialized with Runwick's own JSON options (web defaults, camelCase) and handed to Inertia.Net as `JsonElement`s, so the host's `HttpJsonOptions` cannot rename them (sp-023 gap 2).
- Every page has the shared props `base` (mount URL), `title`, `user` (actor display name), `userDetail` (the actor subject when a display name is shown, else the scheme), `can` (a map of page and action names to booleans, derived from the grants; a display hint only), `signOut` (the `SignOutPath`, or null) and `notifications` (§4.4).
- Props carry the safe DTOs of 16 §2 as they are. No payload, error text, lease token, uniqueness key, resource key, connection string or antiforgery token is ever a prop. `EncryptHistory` stays on as an extra layer, not as the protection.
- **Partial reloads (sp-023 gap 5).** Each page lists its props. A partial reload (`X-Inertia-Partial-Data`) naming a prop the page does not have, or one the caller may not read, is 403 before anything is read.

### 3.7 Status pages

A page visit (a GET or HEAD for HTML or an Inertia visit, not a partial reload) that ends in 403, 404 or 503 renders the Status page inside the shell with that status code, instead of the JSON problem body that API clients and partial reloads still get. It says in plain words what happened (no access, nothing there, the store not answering), shows the page path and, for 403, the permission the page needs, both copyable. Its main button goes to the first page the caller can read; 503 adds "Try again"; 403 adds "Sign in as someone else" when a `SignOutPath` is set. It shows no data and reads nothing from the store. The sample host's sign-in page uses the dashboard's stylesheet and theme, lists its three demo accounts with what each role may do, says where the reader will continue, and confirms a sign-out.

## 4. Pages

Routes are relative to the mount. All pages are `GET`. "Poll" is the interval while the tab is visible (§4.1).

| Page (component) | Route | Session reads (permission) | Actions (permission) | Poll |
|---|---|---|---|---|
| Overview (`Overview`) | `/overview?range\|from&to` | `GetJobStatsAsync` by queue and job name (default the last 24 h), the 6 newest failed runs, `ListQueuesAsync`, every live worker, `ListScalingEventsAsync` (page: `Jobs.Read`; each prop its own read permission, `null` without it) | none | 10 s |
| Jobs (`Jobs`) | `/jobs?range\|from&to` | `ListJobTypesAsync`, `GetJobStatsAsync` by job name (`Jobs.Read`); live workers (`Capacity.Read`) | none | 15 s |
| Job (`Job`) | `/jobs/{name}?queue&state&range\|from&to&cursor` | `ListJobTypesAsync`, `GetJobStatsAsync`, `ListJobsAsync` (`Jobs.Read`); live workers (`Capacity.Read`) | trigger (`Jobs.Dispatch`); retry failed (`Jobs.Retry` per run); cancel pending (`Jobs.Cancel` per run) | 10 s |
| Runs (`Runs`) | `/`, `/runs?queue&state&jobName&range\|from&to&cursor` | `ListJobsAsync`, `GetJobStatsAsync` (`Jobs.Read`) | bulk cancel of selected rows, ≤ 100 (`Jobs.Cancel` per item) | 5 s |
| Run (`Run`) | `/runs/{id}` (`/jobs/{id}` redirects here, 301) | `GetJobAsync` (`Jobs.Read` on its queue) | cancel, retry, rerun (`Jobs.Cancel`/`Retry`/`Rerun`); reveal payload (`Jobs.ReadPayload`); reveal an attempt's error (`Jobs.ReadError`) | 5 s |
| Queues (`Queues`) | `/queues?cursor` | `ListQueuesAsync` (`Queues.Read`) | pause, resume (`Queues.Control` on that queue) | 10 s |
| Workers and capacity (`Workers`) | `/workers?expired&cursor` | `ListWorkersAsync`, `ListScopesAsync` (`Capacity.Read`) | set scope capacity (`Capacity.Edit`) | 10 s |
| Schedules (`Schedules`) | `/schedules?cursor` | `ListSchedulesAsync` (`Schedules.Read`) | pause, resume with policy (`Schedules.Control`); trigger (`Schedules.Trigger`); revalidate (`Schedules.Edit`) | 10 s |
| Scaling (`Scaling`) | `/scaling?instance&pool&range\|from&to&cursor` | `ListScalingEventsAsync` (`Capacity.Read`, §6) | none | 15 s |
| Store (`Store`) | `/store` | `GetStoreSnapshotAsync` (`Settings.Read`) | none | 10 s minimum |
| Settings (`Settings`) | `/settings` | `GetSettingsAsync` (`Settings.Read`) | none | none |
| Retention (`Retention`) | `/retention` | `GetRetentionAsync` (`Settings.Read`) | edit policy (`Retention.Manage`) | 30 s |
| Audit (`Audit`) | `/audit?targetKind&targetId&range\|from&to&cursor` | `ListAuditAsync` (`Audit.Read`) | none | 15 s |
| Queue (`Queue`) | `/queues/{name}?range\|from&to` | `GetQueueStatsAsync`, `ListJobsAsync` (10 rows) (`Jobs.Read`); `ListWorkersAsync` (`Capacity.Read`); page: `Queues.Read` | pause, resume (`Queues.Control`) | 5 s |
| Worker (`Worker`) | `/workers/{instance}` | `ListWorkersAsync` with expired, `ListScalingEventsAsync` (`Capacity.Read`) | none | 5 s |
| Schedule (`Schedule`) | `/schedules/{key}` | `GetScheduleAsync`, 100 occurrences (`Schedules.Read`) | as on Schedules | 10 s |
| Pools (`Pools`) | `/pools` | `ListWorkersAsync` (`Capacity.Read`) | none | 10 s |
| Pool (`Pool`) | `/pools/{name}` | `ListWorkersAsync`, `ListScalingEventsAsync` (`Capacity.Read`) | none | 10 s |

Rules for every page:

- **[choice]** The mount root (`/`) shows the Jobs page. The navigation lists only the pages the caller's grants allow. A page the caller may not read is 403.
- Filters and limits are those of 16 §2: page size 50, keyset cursors, no totals, time range 7 days by default and 31 at most. A list page shows "Next" when the page has a `next` cursor (Jobs shows "Load more", §4.3); there is no page count.
- A cursor that is rejected (`invalid_cursor`, for example expired after 15 minutes) renders the first page with a notice. It is not an error screen.
- Each list with a pager shows its `observedAt` ("as of 12:04:31").
- A job whose detail expired shows `detailExpiredAt`; its reveal button answers "detail expired" (410 from the session).
- Queues show paused state, revision, pending now and runs in the range per queue (exact, 16 GetJobStats by queue).
- Job, attempt and error data are shown as text nodes. Error detail is shown as error **code** only until revealed.

### 4.1 Polling

- Runs resets its `jobs` merge prop on a poll. WorkflowRun merges `steps` only for a cursor request. Its first page uses `SkipUnchanged`. After Load more, the browser keeps merged pages while the run revision is unchanged. An advancing revision refreshes from the first page because parallel steps can finish before the cursor (§4.3).
- Inertia.Net 1.15.7 can omit unchanged tagged props and return row differences for eligible arrays. A partial GET advertises the tags held for that component and URL. The client restores each response against the values held when it sent that request. A full visit or command clears the in-memory base. Permission checks run on the server for every reload. The workflow run sends its elapsed time and observation time in a separate `runClock` prop from the same authorized read. This lets `SkipUnchanged` omit the rest of the run while it waits. Plain lists such as workflow types can use `SendChangedRows`. Cursor pages retain their merge behavior.
- A poll of an open workflow run or selected definition refreshes the predicted steps using the current queue grants. Unchanged examples can stay off the wire. A rescued prediction clears the prior example.
- Jobs stops polling after "Load more", as it did for a cursor in the URL; a new visit (filter, range, navigation) resumes it.
- The notifications interval is the longer of 60 seconds and the reader's chosen interval. Off disables it. The first call waits an extra 0–999 ms to spread requests across viewers.
- A poll is an Inertia partial reload of the page's list props (`router.reload({ only: [...] })`): one request per page, even on the Workers page with two lists.
- **[choice]** Only the first page of a list is polled (no `cursor` in the URL). Later pages are history and do not move.
- The page and notifications share one poll at a time. When both are due, the second waits for the first to finish.
- Polls pause while `document.hidden`. On becoming visible, the page refreshes immediately. Notifications keep their slower schedule.
- On a network error, 429 or 5xx, intervals below 60 seconds double up to 60 seconds. Longer intervals never shorten on failure. The first success restores the original delay. The Inertia client handles a 409 asset-version answer with a full reload.
- Polls stop while a control or reveal request is in flight on the page, so a refreshed revision cannot change under a submitted command.
- No interval is below 5 s (management-retention-defaults, "Browser poll").
- **Reader's choice.** Beside the Live pill a menu of radio items (not a select: WebKit reports a CSP violation whenever a `<select>` is created, WebKit bug 322934, and this control is on every page) offers 5 s, 30 s, 1 min, 3 min, 15 min, 1 h and Off; the default is 5 s. The choice is kept in `localStorage` (`runwick-dashboard-poll`; without storage it lasts until reload). Each page polls at the longer of the choice and its own interval in the table above; the pill shows the interval in use ("Live · 30 s") or "Off". The notifications prop follows the choice too, never more often than 60 s. Off stops every poll; a page visit still loads fresh data.

### 4.2 Date range and filters

- **Range.** `range` is one of `5m`, `15m`, `30m`, `1h`, `3h`, `6h`, `1d`, `3d`, `7d` and `30d`: the span before each read, so polls move it forward. Otherwise `from` and `to` (ISO 8601) fix it; the picker sends them in UTC from the local times chosen. Any other `range` is `invalid_request`. `range` wins over `from`/`to`. The 31-day cap of 16 §2 still applies.
- The range control is a button showing the current range; its popover has the presets and a calendar with from and to times. Overview's default is the last 24 hours; the other pages default to no range (Jobs and Scaling then use the session default of 16 §2).
- **Filters** open in a side sheet: queue (a searchable combobox of the queue names, which also takes typed text) and job name on Jobs; instance and pool on Scaling; target kind (combobox) and target ID on Audit. The button shows how many are set; an x next to it clears them. Jobs keeps its state chips on the page. Applying a filter keeps the range, and choosing a range keeps the filters; both drop the cursor.

### 4.3 Prop kinds

Props use Inertia.Net 1.15.7's factories; the permission check of §3.6 runs first on every request.

| Page | Prop | Kind |
|---|---|---|
| Overview | `stats`, `failed`, `workflows` | deferred in `charts` when readable |
| Overview | `queues`, `workers`, `events` | deferred in `side` when readable |
| Overview | `workflowOutcomes` | optional, loaded when expanded and polled while open |
| Workflow run | `steps` | first page skips unchanged results, cursor pages append by `stepId` |
| Workflow run | `pattern` | deferred in its own group, with failure recovery |
| Workflow run | `analysis`, `history`, `audit` | optional, loaded on demand |
| Jobs | `jobs` | merge, appending `items` matched on `jobId`: "Load more" is a partial reload with the next cursor and `preserveUrl` |
| Jobs | `queueNames` | once, 5 minutes (null without `Queues.Read`) |
| Job | `audit` | optional (unchanged) |
| Settings | `settings` | once, 5 minutes |
| every page | `notifications` | deferred, group `notifications`, once for 1 minute |

The rest load with the page. Overview shows a skeleton until `charts` arrives; each side panel shows one until `side` does. **[choice]** Live props are not used: they need a broadcaster (`IInertiaLiveBroadcaster`) and a push channel the dashboard does not have, so polling stays (§4.1).

### 4.4 Notifications

The Notifications item in the account menu opens a side sheet that lists, from the `notifications` prop: failed jobs and scaling changes of the last 24 hours (the newest 20 of each, `Jobs.Read` and `Capacity.Read`) and the queues paused now (`Queues.Read`); a part the caller may not read is null. Each item links to its page. The unread count is what arrived since the sheet was last closed in this browser (a time and the paused queues seen, in `localStorage`); nothing about it is stored on the server.

### 4.5 Skeletons

A skeleton is the real page drawn with stand-in props, never a separate outline, so it cannot drift from the page:

- **Mode.** `SkeletonScope` renders its children inert and hidden from assistive tech (one "Loading" label instead) under a `.skeleton` class. There, text keeps its box but is transparent, and a bar in the `--muted` token is drawn over each text run (a 0.6em line-through), so every line has the width and line height of the text that replaces it. Icons and chart drawings are hidden; badges, buttons, bars, charts and palette-filled pieces take a soft muted fill. The scope pulses gently; under `prefers-reduced-motion` it is static. Hooks with side effects (polling) do nothing inside it.
- **Stand-in props.** The props the page last rendered with in this tab (memory only, never stored), else a small per-page placeholder of the right shape (`components/placeholders.js`). One visit's props replace the previous visit's; props that arrive later in the same visit (deferred, on demand) are added. A revisit therefore draws the same rows and sizes; a first visit is close but not exact.
- **Where.** A page visit slower than 150 ms draws the destination page's skeleton inside the shell (the sidebar highlights the destination), not a generic one. Overview draws its body as a skeleton until its deferred groups arrive, and the Workers and Scaling panels until theirs; the notifications sheet draws its list as a skeleton until the prop arrives.
- **Loading in.** Content replacing a skeleton fades in over 150 ms (opacity only, no movement). Charts reserve their height before they are measured.
- **Test.** The Chromium flow opens each page with page visits and deferred props slowed by 1.2 s and checks that the heading and every card keep their box within 2 px from skeleton to loaded page, and that the summed `layout-shift` entries stay below 0.02.

### 4.6 Micro-interactions

Each one is quick (120 to 200 ms) and quiet, and needs no library beyond Tailwind and tw-animate-css:

- **Press.** Every pressable control (buttons, nav items, menu items, pills, preset rows, copy buttons, checkboxes, switches, tabs) uses the `press` utility in `app.css`: its colours ease over 150 ms and it scales to 0.97 while pressed. The Overview cards, which are large links, lift on hover and scale to 0.99.
- **Copy.** The copy icon morphs into a check for 1.2 s, then back, next to the "Copied" toast.
- **Counts.** KPI numbers and counts (`AnimatedNumber`) tween to each polled value over 200 ms in tabular figures, so their width holds.
- **State pills.** A pill crossfades its colour over 200 ms when a job's state changes live. Changed rows keep their key and flash by switching between two keyframe names, so the row is not remounted.
- **Sidebar.** The width animates; labels stay in place, never wrap and fade out, so nothing reflows. The range picker's and selects' chevrons turn when they open.
- **Commands.** A command button shows a spinner while its control is sent, then a check or a cross for 1.2 s; on Pause/Resume it shows on whichever twin is now on screen. The Save buttons in sheets are command buttons: the sheet closes half a second after the change is applied and stays open when it is not.
- **Focus.** Table rows tint on hover and while something in them has keyboard focus; focus rings use the `ring` token (pine blue).
- **Reduced motion.** With `prefers-reduced-motion: reduce`, every animation and transition is cut to nothing, presses do not scale, the Overview cards do not lift, and numbers change at once. The Chromium flow checks this: a held press scales to 0.97 normally and not at all under reduced motion, and no element has a running transition or animation.

### 4.7 Rows and links

A row is not a link. Where a row has a page of its own, its name is a link (underlined on hover) and the row ends with a chevron button labelled for screen readers ("Open job sample.flaky"). The row itself keeps only the hover tint of §4.6. Other names in a row link to their own pages: a job's queue, an event's worker and pool.

### 4.8 Hovers and chart motion

- **Hovers** move only `transform` and `opacity` (the `lift` and `tint` utilities draw their ring, shadow and wash on pseudo-elements that fade in), on one curve (`--ease-glide`, cubic-bezier(0.2, 0.8, 0.2, 1)) over 200 ms, so nothing reflows.
- **Charts.** Lines trace in, areas fade up, bars grow from their base, staggered a little per bar or series; horizontal bars and meters grow with `scaleX`. On each poll the values tween over 450 ms (requestAnimationFrame) instead of jumping. The tooltip, crosshair and hover dots glide with `transform`. Sparklines do the same.
- Under `prefers-reduced-motion` none of this runs (§4.6).

### 4.9 Detail pages and pools

- **Queue.** State, the exact counts by state of runs created in the range and the live pending and running counts (16 GetJobStats), a throughput chart in 24 buckets (created, succeeded, failed), the failure rate of jobs that ended, the age of the oldest eligible pending job (live), the newest 10 jobs, and the pools and workers that serve the queue. Pause and resume as on Queues.
- **Worker.** Host, process ID, version, start and heartbeat; CPU (process share of the machine and the CPU count), working set, GC heap and machine memory; its pools with queues, weights, concurrency and in-flight counts; its running attempts (at most 20 listed) and its last 10 finished attempts; its worker settings; its scaling changes of the last 24 hours. A worker of an older version publishes no detail; the page says so and shows the presence row only. Expired workers are found too.
- **Schedule.** Expression (or the one-off time), dialect, zone, job, queue and policies; next and last occurrences; a chart of the newest occurrences by what became of their job; the occurrence history with each job's state. Pause, resume with policy, trigger and revalidate as on Schedules.
- **Pools** are worker configuration, not stored rows. The Pools page groups the live workers' published pools by name: queues and weights, mode and limits, the summed target and in-flight count, and the workers. The Pool page adds each worker's CPU and memory, the settings and the pool's scaling changes. Read only.
- **Limits.** Pools, fleet figures and a queue's workers read every live worker, a page of 200 at a time, up to 5,000; beyond that the page answers 503 `too_many` rather than show a partial fleet. The worker page looks through at most 2,000 presence rows.

### 4.10 Scrollbars and overflow

No scrollbar is drawn anywhere (`scrollbar-width: none` and `::-webkit-scrollbar { display: none }` on every element); the wheel, trackpad, touch and keyboard still scroll. Long scroll areas (the sidebar, sheets, select lists, the combobox and wide tables) fade at the side with more content, driven by the area's own scroll timeline in CSS: an area that does not overflow has no fade, and browsers without scroll timelines show none. No page scrolls sideways at 1440 or 390 px; wide tables hide columns as the width shrinks. The Chromium flow checks both widths on every list page.

### 4.11 Jobs: the job types

- **List.** One row per job name known to the system: registered in this host's registry, handled by a live worker (worker detail `handlers`), seen in stored runs or used by a schedule (16 ListJobTypes). Each row shows the default queue, runs, success rate, failed and p95 duration in the range, the last run and its outcome, a sparkline of runs, whether a live worker has a handler (a warning when none does), the schedules that use it, and a View button.
- **Detail.** Header figures (runs, succeeded, failed, retries, success rate, median and p95 duration, throughput), charts of runs by outcome and of duration, the definition as the registry knows it (queue, priority, payload version and type, execution policy, uniqueness, rate scopes, capacity), the pools and workers that handle it, its schedules, its top error codes, and its runs with the state chips, a queue filter, View buttons and pages.
- **Trigger.** A side sheet with a JSON payload editor (checked for syntax here, against the job's contract by the session), queue, priority, a delay and a reason; it posts `POST /jobs/{name}/dispatch` to `DispatchAsync`, and an applied trigger opens the new run. The command ID is the idempotency key; a job with a uniqueness rule reuses the run holding its key.
- **Retry failed / cancel pending.** The confirm dialog shows the exact count from the stats. The server lists those runs (this type, failed and created in the confirmed range; or pending now) and sends them to `RetryJobsAsync` / `CancelJobsAsync` in batches of 100, at most 1,000 runs (`too_many_runs` above that). Each run is checked and audited as a single control would be; each gets a command ID derived from the request's, so a resent request replays rather than repeats. The answer is the page with an outcome listing each run's status.
- **Snippets.** Copy a C# (`IJobDispatcher.DispatchAsync`) or CLI (`runwick dispatch`) line for the job.

### 4.12 Stats headers

Each list page opens with a row of compact cards: an exact figure that tweens, a line under it and, where a series exists, a sparkline; they follow the page's range (default the last 24 hours) and filters.

| Page | Cards |
|---|---|
| Runs | runs, success rate, failed (and cancelled), retries, p95 and median duration, throughput per minute (and pending now) |
| Jobs | job types, runs, success rate, failed (and retries), p95 duration, types with no live handler |
| Queues | queues, paused, pending now, oldest pending, busiest queue, failed; the table adds pending and runs per queue |
| Workers | live workers and hosts, concurrency in use of capacity, busiest host, mean process CPU, working set, machine memory |
| Pools | pools, auto / fixed, slots in use, workers |
| Schedules | schedules (needing review), active and paused, runs in the range, missed or misfired, next run |
| Audit | actions, top actor, top action, denied or rejected |
| Retention | rows kept, removed today, batches and failures today, classes behind |

Queue, paused and schedule totals and the fleet figures page through every item of their list (at most 5,000; above that the prop answers `too_many`). Scaling has no header: its list is the history itself.

### Store status

The Store page links from Overview, Settings and store-related outage pages when the caller has `Settings.Read`. It shows this host’s connection observation and role readiness separately from application admission, logical store metadata and provider-node facts. An outage still allows the Store page to render its bounded last-known snapshot with an explicit stale state. The Store page uses its cached snapshot for polling and omits the shell’s live notification queries. The recent observations list labels each compatibility-check change with its source, status and timestamp. A recent samples table displays the authorized gauge readings and unavailable samples in newest-first order. The history describes the dashboard process’s observations and clears on restart. The generic 503 page describes the failed request and links to Store status when available.

The compatibility probe supplies PostgreSQL's server version and SQLite's loaded library version. The page labels their provider-node and process scope respectively and retains them under the same freshness and expiry rules as the store descriptor.

SQLite diagnostics show database and WAL file sizes and this process's committed writes and exhausted busy waits. The management host samples them with the background health check. The page labels a denied field when the caller lacks `StoreDiagnostics.Read` or the host lacks filesystem access.

PostgreSQL diagnostics group current-database sessions, lock waits, disk usage and Runwick jobs-table statistics separately from the connected server's WAL, recovery and replication observations. The replay backlog measures bytes between a sender's sent and replayed WAL positions. The page shows the last successful diagnostics sample time, labels unavailable and denied fields independently, and marks retained values stale when a refresh fails or the sample is at least 30 seconds old.

Redis diagnostics show memory, server command activity, append-only file state and replication observations for the configured standalone node. Commands per second and evictions cover the whole server. Replication offsets measure stream positions in bytes. The page shows the diagnostics sample time and labels stale, unavailable and denied values.

Under `StoreDiagnostics.Read`, the Redis diagnostics also show whether the current application has a pending intent. A pending observation includes the next after-image index when valid. The section reports its own availability and permissions. It can remain available while the application compatibility check reports a recovery failure.

## 5. Controls

A control is a `POST` to the mount, sent by the Inertia client (`router.post`) with the antiforgery header.

| Route (relative to the mount) | Session call | Body |
|---|---|---|
| `POST /jobs/{id}/cancel`, `/retry`, `/rerun` | `CancelJobAsync`, `RetryJobAsync`, `RerunJobAsync` | `expectedGeneration`, `expectedRevision`, `reason?` |
| `POST /jobs:cancel` | `CancelJobsAsync` | `items[]` (`jobId`, `commandId`, `expectedGeneration`, `expectedRevision`), `reason?` |
| `POST /queues/{name}/pause`, `/resume` | `PauseQueueAsync`, `ResumeQueueAsync` | `expectedRevision`, `reason?` |
| `POST /scopes/{kind}/{key}/capacity` | `SetScopeCapacityAsync` | `capacity`, `expectedPolicyRevision`, `reason?` |
| `POST /schedules/{key}/pause`, `/resume`, `/trigger`, `/revalidate` | schedule controls | `expectedRevision`, `policy` (resume), `reason?` |
| `POST /retention/policy` | `EditRetentionPolicyAsync` | `expectedRevision`, the seven values, `reason?` |

- **Command IDs.** The client makes a UUID (`crypto.randomUUID()`) when the person confirms an action and sends it in `X-Runwick-Command-Id` (bulk: one per item, in the body). If the request fails without an answer, the "Try again" button resends **the same** command ID and body. The server never makes a command ID. Missing or not a UUID: 400.
- The expected revision and generation come from the props the page was rendered with.

Answers:

| Session result | Answer |
|---|---|
| Applied, replayed, or cancel requested (16: 200/202) | `303 See Other` to the resource's page (job, or the list page). The browser never resends the POST. The client shows "done" (or "cancel requested") from the request's success callback, not from a prop |
| Store rejection (16: 409), not found (404), validation (400), `outcome_unknown` or `store_unavailable` (503) | `200` Inertia page of the same resource, with prop `outcome = { code, commandId, actualRevision? }`. Not a 409, so it cannot be mistaken for an asset-version 409 |
| Denied (403) | 403 |
| Bulk | `200` Jobs page with `outcome = { items: [{ jobId, status, code? }] }` in request order (16 §4) |

An `outcome_unknown` page says the result is not known yet and offers "Check again", which resends the same command ID. It never says the action failed or succeeded.

Every result is shown as a toast: applied ("done", or "cancel requested"), rejected (with the code and the current revision), `outcome_unknown` (a warning that stays until dismissed, with **Resend**, the same command ID and body), no answer (`store_unavailable`, a network error, 429 or 5xx: stays, with **Try again**, the same command ID) and bulk (how many applied, and the codes of the others). Row actions (cancel, retry, rerun, pause, resume, trigger, revalidate, bulk cancel) ask in a confirm dialog first. **[choice]** A form in a side sheet (capacity, retention policy) sends on Save without a second dialog: the sheet shows what changes and against which revision, and takes an optional reason.

An asset-version 409 on a POST never replays the POST: the client reloads the page and the person acts again (sp-023 DASH-06).

### 5.1 Reveals

| Route | Session call |
|---|---|
| `POST /jobs/{id}/payload:reveal` | `RevealPayloadAsync` |
| `POST /attempts/{id}/error:reveal` | `RevealErrorAsync` |

- Sent with plain `fetch` (not an Inertia visit), with the antiforgery header and an optional `reason`. They are POST because the session writes an audit row first (16 §3).
- Answer: JSON, `Cache-Control: no-store`, the stored value as a JSON value. 410 `detail_expired` and 403/404 use the error body of 16 §5.
- The client keeps the value in component state only: not in props, history, flash or remembered state. It shows it as formatted text and clears it on navigation (a page visit or a control; the page's own polls keep it open).

## 6. Management addition: scaling history

The Scaling page needs a read that 16 does not have.

```csharp
Task<ManagementPage<ScalingEventSummary>> ListScalingEventsAsync(ManagementCaller caller, ScalingEventQuery query,
    CancellationToken cancellationToken = default);

public sealed record ScalingEventQuery(Guid? InstanceId = null, string? Pool = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, int? Limit = null, string? Cursor = null);

public sealed record ScalingEventSummary(Guid EventId, Guid InstanceId, string Pool, int OldTarget, int NewTarget,
    int? Desired, int? Candidate, string Reason, DateTimeOffset? SnapshotAt, DateTimeOffset CreatedAt);
```

| Item | Value |
|---|---|
| Permission | `Capacity.Read` (application-wide, as `ListWorkers`) |
| Route | `GET {prefix}/v1/scaling-events?instance&pool&from&to&limit&cursor` in `MapRunwickManagement` |
| Order | `created_at DESC, event_id DESC`, keyset |
| Range | default last 7 days, at most 31 days (as `ListJobs`) |
| Page | 50 default, 200 max; cursor rules of 16 §2.1 with read name `ListScalingEvents` |
| Fields | as the record above; `membership_digest` is not shown |
| PostgreSQL | `IManagementQueryStore` read over `scaling_events`, served by the existing index `scaling_events_retention (application, created_at, event_id)` read backwards. No schema change, no new revision |

16 records this addition in its Changes section.

## 7. Client and assets

### 7.1 Client

- React 19.3.1, `@inertiajs/react` and `@inertiajs/core` 3.12.0, Vite 8.3.4, `@vitejs/plugin-react` 6.1.2 (exact versions in `package.json`; hashes in `package-lock.json`, as in the spike).
- SPA only: no SSR, no Vite dev-server discovery, no runtime TypeScript generation, no external fetch (no CDN; the fonts are self-hosted with the assets).
- No `dangerouslySetInnerHTML`, `eval`, `new Function` or HTML parsing of job data in `ClientApp/` sources.
- **[choice]** UI: shadcn/ui components (sources in `ClientApp/components/ui/`, adapted to plain JSX) on `radix-ui` 1.8.1, Tailwind CSS 4.3.3 (with `@tailwindcss/vite`, build-only), `tw-animate-css` 1.4.0, `class-variance-authority` 0.7.1, `clsx` 2.1.1, `tailwind-merge` 3.7.0 and `@tabler/icons-react` 3.49.0. Fonts: Space Grotesk (text) and Geist Mono (IDs, code) from `@fontsource-variable` 5.3.0, self-hosted woff2 under `font-src 'self'`; OFL-1.1, allowed for these two font packages by name (docs/release/licenses.md).
- `react-remove-scroll` and `aria-hidden` are replaced by the local shims in `ClientApp/shims/` (npm `overrides`). The shim locks page scroll by setting `data-scroll-locked` on `<body>`, which `app.css` turns into `overflow: hidden`, so no `<style>` element is ever created.
- Colours: only the five Runwick scales (`@theme` in `app.css`: midnight violet, dry sage, pine blue, lime yellow, chocolate). Violet is the dark background and text, sage the light surfaces, pine the primary, lime the sparing live and success highlight (text on light surfaces uses the 800 shade), chocolate warnings and failures. Every text pair meets WCAG AA (4.5:1) in both themes.
- No native form widgets: selects, the combobox, popovers, the calendar (`react-day-picker` 10.0.2 with `date-fns` 4.4.0 and `@date-fns/tz` 1.5.0, all MIT, without their stylesheet), checkboxes, the switch, number fields and text areas are Radix or our own, with keyboard and screen-reader support. Text inputs are styled `<input>` elements.
- Toasts are Radix Toast styled like Sonner. **[choice]** Sonner itself is MIT but creates a `<style>` element at runtime, which the CSP forbids.
- Light and dark themes, plus the system setting; the choice is kept in `localStorage` in that browser only. Every animation and transition is cut to nothing under `prefers-reduced-motion: reduce`.
- No new npm dependency beyond those above without a spec change.

### 7.2 Build and embedding

```
cd src/Runwick.Dashboard/ClientApp
npm ci            # or: npm ci --offline, from a warm npm cache
npm run build     # vite build → ../dist, then writes ../dist/source.sha256
```

- `vite.config.js` as in the spike: `base: './'` (the mount path is known only at run time), `publicDir: false`, manifest `manifest.json`, `modulePreload.polyfill: false`.
- **[choice]** One entry script and its stylesheet, no lazy chunks (dynamic imports inlined). This removes the rolling-deploy limit sp-023 noted: an old tab can never ask a new server for a chunk it does not have.
- `dist/` is **committed**. `dotnet build` and `dotnet pack` never run Node; they embed `dist/**` as resources. Consumers never need Node or npm (00 §6).
- `DashboardAssets` (unchanged from the spike) reads the embedded files, finds the entry and stylesheets from the manifest, and sets the asset version to the first 16 hex digits of SHA-256 over every file's path and bytes. Any changed byte gives a new version.
- Assets are served at `{mount}/assets/{file}` only (other build files such as `manifest.json` are never served), with `Cache-Control: public, max-age=31536000, immutable`, a content type from the extension (`.js` → `text/javascript`, `.css` → `text/css`), `nosniff`, and no authentication (they hold no data). An unknown file is 404.

### 7.3 Offline builds and the stale-build guard

- On the reference machine (2026-11-08) `node` v26.13.0 and `npm` 11.20.0 are installed (vite-plus toolchain) and the npm registry was reachable. The spike has no `node_modules`; its `dist/` is committed. Vite 8 needs Node 20.19 or later.
- Without npm or network, nothing in the .NET build or tests breaks: the committed `dist/` is the build. Only changing the client needs npm.
- **[choice]** `npm run build` writes `dist/source.sha256`: SHA-256 over every file under `ClientApp/` except `node_modules/` and `e2e/`, in ordinal path order, each as `path \0 bytes \0`. A .NET test (`Committed_build_matches_client_sources`) recomputes it and fails when a source changed without a rebuild. This needs no Node.
- A byte-identical rebuild on another machine or Node version is not promised. The committed `dist/` is the build of record.

## 8. Acceptance cases

### 8.1 DASH-01–07 against the real UI

These are the cases of dashboard-integration-closure, made concrete for SP-024. They rerun the 30 spike tests against `Runwick.Dashboard` over the real PostgreSQL store and real management session, and add the cases below.

| Case | Required proof |
|---|---|
| DASH-01 | Two mounts in one app (`/ops/a`, `/ops/b`) with different schemes and grant maps, and two apps in one process both at `/runwick`. Each mount has its own asset version, state cookie (`.Inertia.State.runwick-{id}`) and root view. A principal of A gets 401/403 from B; A's antiforgery cookie and token sent to B get 403 and no audit row; the props of one never appear in the other |
| DASH-02 | A host with its own Inertia page: its HTML, Inertia JSON and stale-version responses are byte-identical with and without the dashboard. Dashboard pages contain none of the host's shared props, root view or version. A host fallback route does not capture the mount. A host `HttpJsonOptions` naming policy does not change dashboard prop names. A host that calls `UseInertia()` before the mount still gets the reload loop (pinned test, documents the order rule) |
| DASH-03 | Basic (`AddRunwickBasic`), host cookie and an OIDC-style external challenge. Logged out: 401 / 302 to login / 409 `X-Inertia-Location` for Inertia requests, never data and never 409 for version first. Every control and reveal: missing, forged, other-user or other-mount token is 403 and no store change; GET is 405. A Viewer's partial reload of an operator-only prop, and a reveal without `Jobs.ReadPayload`, are 403 |
| DASH-04 | A job whose name, queue, reason and error code carry `</script><script>alert(1)</script>"'&<img src=x onerror=…>` and U+2028, seen on the Jobs, Job, Audit and Scaling pages, initial HTML and partial reloads: shown as text, no dialog, no `<img>` element, data round-trips unchanged. No CSP violation on any page. HTML, JSON, 401 and reveal responses are `no-store, private`; assets immutable. `history.state` holds no payload or token |
| DASH-05 | Behind `UsePathBase("/ops")` and a known proxy's `X-Forwarded-Prefix`: asset URLs, page `url`, `base`, cookie paths and every 303 carry the full prefix; a prefix from an unknown address is ignored; an ID like `\\evil.example` stays inside the mount when redirected |
| DASH-06 | Old client, new build: a visit gets 409 with an absolute `X-Inertia-Location`, the old asset is 404, the next click loads the new entry. A retry posted by an old client runs once and returns 303; the follow-up GET gets 409 and never resends the POST. The same command ID sent twice gives one transition and one audit row. Stale revision and `outcome_unknown` answer 200 with `outcome` and the original command ID |
| DASH-07 | Standalone (§2.3): every page and control works; no worker presence row; every hosted service comes from the web host, Inertia.Net or Data Protection. Embedded: no startup filter, host default Inertia options unchanged. Startup refusals of §2.2, including the route collision |

### 8.2 MGMT-01–12 across every response path

"Every path" means: initial HTML, Inertia JSON visit, partial reload, poll, control POST, bulk POST, reveal POST, and asset GET where it applies.

| Case | What the dashboard tests add to 16 §7 |
|---|---|
| MGMT-01 | No credentials, wrong scheme, bad Basic password: every page path returns no data (401 or challenge); assets still load; the host's default scheme and its own routes are unchanged |
| MGMT-02 | §3.3 on every POST route for cookie and Basic principals; `X-Inertia: true` alone grants nothing |
| MGMT-03 | A queue-scoped caller: another queue's job is 404 on the Job page, partial reload, poll, every control and reveal; lists and next pages show only allowed queues; a tampered cursor in the URL renders the first page with a notice; an actor field in a POST body is ignored |
| MGMT-04 | Retry from a page whose revision went stale: 200 with `outcome.code = stale_revision` and `actualRevision`; cancel racing Finish: one transition, one audit row |
| MGMT-05 | "Try again" after a dropped reply resends the same command ID: one transition, one audit row; after the grant is removed the resend is 403 and shows no receipt data |
| MGMT-06 | The DASH-04 hostile strings through initial HTML, partial reload, poll and reveal (shown as text); no payload, error text or token in props, history state, or logs at Information or above |
| MGMT-07 | Two mounts and the JSON API in one process with different grant maps, and two browsers in parallel: no shared props, `can` map or caller; an unrelated host MVC route under a sibling path is unchanged |
| MGMT-08 | As DASH-05, plus Basic over plain HTTP refused on every path, and HTTPS only from a known proxy's `X-Forwarded-Proto` |
| MGMT-09 | Audit insert made to fail: a control answers 200 with `outcome.code = store_unavailable` (or 503 for the reveal) and the job is unchanged; the reveal shows no data |
| MGMT-10 | Polling stays at or above each page's interval and at one request in flight; a hidden tab sends none; 429 doubles the interval up to 60 s; a 101-item bulk is 400; 200-row and 31-day caps on the Jobs, Audit and Scaling pages |
| MGMT-11 | After detail expiry the Job page shows `detailExpiredAt` and the reveal shows "detail expired" (410); after purge the Job page is 404; the Retention page shows policy and progress; an edit with a stale revision shows `revision_conflict` |
| MGMT-12 | The standalone dashboard (no worker, no scheduler) and the JSON API offer the same reads and controls to the same caller, with the same results and audit rows |

### 8.3 Other dashboard cases

| Case | Test |
|---|---|
| DSH-01 | `Committed_build_matches_client_sources` (§7.3) |
| DSH-02 | `ListScalingEvents`: order, keyset pages, 31-day cap, `instance` and `pool` filters, `Capacity.Read` required (403 without) |
| DSH-03 | Every page's nav and `can` map for Viewer, Operator and Administrator presets match the permissions of §4 |
| DSH-04 | The packed `Runwick.Dashboard.nupkg` contains `dist` resources and no `ClientApp/` or `node_modules` file; DEP-01 graph declares the edge |

DSH-01 … 04 are new IDs for checks the source cases do not name.

## 9. Tests and how they run

| Part | Where | Notes |
|---|---|---|
| Protocol and service tests | `tests/Runwick.Dashboard.Tests` | TestServer over the real PostgreSQL store (`RUNWICK_TEST_PG` or Testcontainers, 00 §7). Traits `Item=SP-024` and `Case=DASH-0x` / `MGMT-xx` / `DSH-0x`. Ports the 30 spike tests |
| Management addition | `tests/Runwick.AspNetCore.Tests` | DSH-02 over HTTP |
| Browser host | `samples/Runwick.Dashboard.Host` | Replaces `samples/Runwick.Dashboard.SpikeHost`: a host with its own Inertia page at `/ops/`, the dashboard at `/ops/runwick` before `UseInertia()`, PostgreSQL, seeded jobs including the hostile name |
| Browser runs | `src/Runwick.Dashboard/ClientApp/e2e/browser.sh` with `playwright-cli`, against the sample host on PostgreSQL, SQLite or Redis (`RUNWICK_DASH_PG`, `RUNWICK_DASH_SQLITE` or `RUNWICK_DASH_REDIS`) | Chromium: every flow (each page, each control, reveal, polling and hidden-tab pause, upgrade, login redirects, CSP report check, the workflow operator drill with three identities). Firefox and WebKit: smoke flow (load, navigate, one control, one reveal) and the workflows flow |

- **[choice]** After the tests are ported and pass, SP-024 removes `src/Runwick.Dashboard.Spike`, `tests/Runwick.Dashboard.Spike.Tests` and `samples/Runwick.Dashboard.SpikeHost`, and their entries in the solution and the package graph.
- WebKit could not run on the spike machine (missing system libraries). DASH-07 is closed only with a WebKit smoke result from a machine that has the Playwright WebKit dependencies. Until then the SP-024 report says "WebKit not run".
- The browser run pins its `playwright-cli` version in `e2e/browser.sh` and takes the port from an environment variable (default 5791); the spike assumed both.

## 10. Must not claim

- that hiding a page or button is authorization; the server checks every request;
- live updates: the dashboard polls; a list can be up to one interval (or 60 s after failures) old, and every list says when it was read;
- a count it did not read exactly: every figure comes from an exact store read (16 GetJobStats and friends) or from paging a whole list;
- that a cancel stopped a handler (00 §9 rule 5); "cancel requested" is shown as requested;
- that an `outcome_unknown` action failed or succeeded;
- that a revealed payload can be taken back from the browser, a screenshot or memory;
- isolation finer than application plus queue grants (no tenant isolation);
- that the order rule (mount before `UseInertia()`) is enforced; it is documented only;
- that rate limits hold across replicas; they are per process;
- WebKit support before the WebKit smoke run passes;
- that a rebuild of the client is byte-identical to the committed `dist/`;
- dashboard support on SQLite or Redis before those stores implement the management reads.
