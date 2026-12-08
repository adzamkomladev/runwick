# DASH-07 WebKit smoke, Linux (2026-12-08)

The host lacks WebKit system libraries, so the e2e/smoke.js flow ran in mcr.microsoft.com/playwright:v1.57.0-noble
(playwright 1.57.0 WebKit, --network host) against samples/Runwick.Dashboard.Host on PostgreSQL 18.
CSP violations recorded after each step (securitypolicyviolation listener, as in smoke.js):
```
login []
open-run []
reveal []
cancel []
```
No violations and no page errors. The two style-attribute violations from the earlier run were not reproduced on Linux WebKit;
macOS Safari is not covered by this run.
