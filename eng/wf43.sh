#!/usr/bin/env bash
# WF43 (Workflows B8, self-hosted independence): the open-source packages in a clean host per store, with no Runwick Cloud and
# no egress. Usage: eng/wf43.sh <postgres|sqlite|redis|all> [evidence-dir]   (default docs/reports/evidence/wf43; <dir>/<store>/)
#
# The run is the WF23 packed consumer (eng/smoke-package-install.sh, which holds the code) with the WF43 checks switched on:
# - Install first, with the network: pack, restore and publish the consumer and the single-file CLI. Then cut it off.
# - Isolation: each host runs in the network namespace of a `--network none` container that holds the store (busybox for SQLite),
#   entered with nsenter. Only loopback exists; the store is at 127.0.0.1 inside it. Every process gets `env -i` with PATH and HOME
#   only, plus the store, port and OTLP settings, so no Cloud credential can be inherited.
# - Inside: kill a one-slot peer at the charge checkpoint, recover the same order with one recorded external charge, deliver a
#   signal through the application's own webhook, then check the dashboard's workflows, compare and run pages and the run analysis,
#   CLI list, stats, compare, analyze, attribute filter, replayed pause/resume, fork and edit with fresh approval, group progress,
#   bulk retry/cancel, scoped disclosure and typed repair, and a two-version comparison through measured attempts.
#   A local OTLP/HTTP receiver counts trace and metric requests and checks the raw bodies for a private fixture marker.
# - Capture: strace (seccomp-bpf) on the host and on every CLI run records each connect, sendto and sendmsg. Any non-loopback address
#   or DNS port fails the run. A route-less connect fails before any packet exists, so tcpdump or conntrack would see nothing; the
#   system call is the attempt.
# - Cloud: grep of the environment, the output, the CLI replies and the logs for cloud, enrollment, entitlement, license key or
#   billing, and no settings file in the app.
# Needs root, docker (postgres:18, redis:8.2, busybox:musl), strace, jq, curl, python3. ~3-6 min to pack (SKIP_PACK=1 reuses
# artifacts/packages), then ~3-5 min per store. Exit code 0 only if every check passed on every store.
set -euo pipefail
exec bash "$(dirname "$0")/smoke-package-install.sh" wf43 "${1:?usage: eng/wf43.sh <postgres|sqlite|redis|all> [evidence-dir]}" "${2:-docs/reports/evidence/wf43}"
