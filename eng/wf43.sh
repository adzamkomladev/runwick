#!/usr/bin/env bash
# WF43 (Workflows B8, self-hosted independence): the open-source packages in a clean host per store, with no Runwick Cloud and
# no egress. Usage: eng/wf43.sh <postgres|sqlite|redis|all> [evidence-dir]   (default docs/reports/evidence/wf43; <dir>/<store>/)
#
# The run is the WF23 packed consumer (eng/smoke-package-install.sh, which holds the code) with the WF43 checks switched on:
# - Install first, with the network: pack, restore and publish the consumer and the single-file CLI. Then cut it off.
# - Isolation: each host runs in the network namespace of a `--network none` container that holds the store (busybox for SQLite),
#   entered with nsenter. Only loopback exists; the store is at 127.0.0.1 inside it. Every process gets `env -i` with PATH and HOME
#   only, plus the store, port, drill fixture and OTLP settings, so no Cloud credential can be inherited.
# - WF43_CUT=checkpoint (default): kill after saving the charge. Use before to kill after the effect but before saving it,
#   or nonidempotent for the same cut with a fake that ignores the key. Use fresh evidence directories for each profile.
#   Recheck retained payment evidence with python3 eng/evidence/wf43-charge.py <dir>/<store> <profile>.
# - Inside: kill a one-slot peer, recover the same order, compare charge invocations and effects, drop the accepted webhook reply,
#   retry the approval, and hold one shipment through its sibling's retry. Check dashboard workflows, compare and run pages, analysis,
#   CLI list, stats, compare, analyze, attribute filter, replayed pause/resume, fork and edit with fresh approval, group progress,
#   run- and business-addressed API refusals plus dashboard refusals on the same outstanding stock wait,
#   dashboard start replay, stale-first bulk pause/resume, interrupted bulk retry/cancel, receipt/history/audit parity
#   for all four decisions, stale controller tab, scoped disclosure, typed repair and version comparison.
#   Drop the API's committed supply receipt, then recover the exact decision from a new CLI process as the scoped controller.
#   Reconcile the parked and completed job records, walk each original step link, and cancel a held publication during suffix rerun.
#   A local OTLP/HTTP receiver counts trace and metric requests and checks the raw bodies for a private fixture marker.
#   WF43_EXPORTER=off runs the same recovery and operator checks without a receiver or exporter. Both OTLP ports must stay unused.
#   WF43_USAGE=off disables worker usage recording. Check both attempts as administrator and queue-scoped reader in either mode.
#   WF43_TIMER_RACE=on shortens the copied order's approval timeout to 45 seconds. The retry meets the old timer at a barrier
#   while paused; the extra activation job must settle without invoking the handler or adding a workflow activation.
#   WF43_GROUP_RESTART=on kills the peer after approval at 1/2 progress. A new one-slot peer must see the same stock wait
#   and reject the replayed approval as a duplicate before processing stock. Its network trace is required too.
#   A second run carries an armed stop through that kill. The replacement replays the pause receipt, accepts the signal,
#   holds before the ticket body, and runs the ticket exactly once after Resume.
# - Capture: strace (seccomp-bpf) records each peer's bind and every connect, sendto and sendmsg of both peers and the CLI.
#   The first peer must bind its HTTP listener even on SQLite, where it may never connect out. Any non-loopback destination
#   or DNS port fails the run. A route-less connect fails before any packet exists, so tcpdump or conntrack would see nothing; the
#   system call is the attempt.
# - Cloud: grep of the environment, the output, the CLI replies and the logs for cloud, enrollment, entitlement, license key or
#   billing, and no settings file in the app.
# Needs root, docker (postgres:18, redis:8.2, busybox:musl), strace, jq, curl, python3. ~3-6 min to pack (SKIP_PACK=1 reuses
# artifacts/packages), then ~3-5 min per store. Exit code 0 only if every check passed on every store.
# Set RUNWICK_PACKAGE_DIR to a new absolute path to leave an earlier package feed untouched.
set -euo pipefail
exec bash "$(dirname "$0")/smoke-package-install.sh" wf43 "${1:?usage: eng/wf43.sh <postgres|sqlite|redis|all> [evidence-dir]}" "${2:-docs/reports/evidence/wf43}"
