# Browser runs for the WebKit CSP fix on 17a90c6c (Sonnet: run and report only)
Worktree: /root/work/Spindle/.claude/worktrees/agent-a270e4b81d7604e70 (commit 17a90c6c). Do not edit or commit anything. Run every command in the FOREGROUND, as a normal Bash call with timeout 600000. Never use run_in_background, nohup or `&` (browser.sh starts its own host; that is fine). If the harness moves a command to the background anyway, wait for it by checking its log, and never start a second copy. Report only when the cleanup is done. Logs go in /tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf/wk5-logs/<name>.log. Another long test suite runs on this host on other ports; leave its containers (rw10-*) alone.

Setup:
- `dotnet build tests/Runwick.Dashboard.Tests -c Debug`, then `dotnet build samples/Runwick.Dashboard.Host -c Debug` (one after the other).
- `docker run -d --name rw-wk-redis -p 127.0.0.1:56399:6379 redis:8.2 redis-server --appendonly yes --appendfsync always --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no`
- `docker run -d --name rw-wk-pg -p 127.0.0.1:56499:5432 -e POSTGRES_PASSWORD=postgres postgres:18 -c max_connections=500`, then wait until `docker exec rw-wk-pg pg_isready` succeeds.

Runs:
1. Dashboard.Tests `--no-build -c Debug --filter "FullyQualifiedName~BuildAndPermissionTests"` with `RUNWICK_TEST_REDIS=127.0.0.1:56399 RUNWICK_TEST_PG="Host=127.0.0.1;Port=56499;Username=postgres;Password=***" RUNWICK_TEST_TEMPLATE=rw_template_wk` (checks the committed source hash).
2. Browser runs, from the worktree root. Before each run, check that nothing listens on 5799. Do 3 rounds, n = 1, 2 and 3. In each round, run the three stores one after the other, each with `chromium webkit`, and in round 1 also with `firefox`. The browser list in round 1 is `chromium firefox webkit`; in rounds 2 and 3 it is `chromium webkit`.
   - PostgreSQL: `docker exec rw-wk-pg psql -U postgres -c "DROP DATABASE IF EXISTS rw_dash_wk" -c "CREATE DATABASE rw_dash_wk"`, then `RUNWICK_DASH_PORT=5799 RUNWICK_DASH_PG="Host=127.0.0.1;Port=56499;Username=postgres;Password=***;Database=rw_dash_wk" bash src/Runwick.Dashboard/ClientApp/e2e/browser.sh <browsers> > <logs>/browser-pg-<n>.log 2>&1`
   - SQLite: `rm -f /tmp/rw-dash-wk.db*`, then `RUNWICK_DASH_PORT=5799 RUNWICK_DASH_SQLITE="Data Source=/tmp/rw-dash-wk.db" bash src/Runwick.Dashboard/ClientApp/e2e/browser.sh <browsers> > <logs>/browser-sqlite-<n>.log 2>&1`
   - Redis: `docker exec rw-wk-redis redis-cli FLUSHALL`, then `RUNWICK_DASH_PORT=5799 RUNWICK_DASH_REDIS="127.0.0.1:56399" bash src/Runwick.Dashboard/ClientApp/e2e/browser.sh <browsers> > <logs>/browser-redis-<n>.log 2>&1`

Cleanup: kill only leftover Runwick.Dashboard.Host processes that you started, `docker rm -f rw-wk-redis rw-wk-pg`, `rm -f /tmp/rw-dash-wk.db*`, `dotnet build-server shutdown`.

Report:
- run 1 counts;
- pass and FAIL counts per store, browser and round;
- every FAIL line in full, with every line of its call log that follows it (`grep -E "FAIL|note" <log>`);
- every line containing "csp" from the WebKit parts.
