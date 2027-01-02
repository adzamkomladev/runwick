#!/usr/bin/env bash
# WF21 (Workflows B8): upgrade rehearsal from the v0.3.0 layouts (PostgreSQL 33, SQLite 4, Redis 3), following
# docs/runbooks/upgrade.md and docs/runbooks/restore.md with real binaries.
# Usage: eng/rehearse-wf21.sh <postgres|sqlite|redis|all> [evidence-dir]   (default docs/reports/evidence/wf21; <dir>/<store>/)
#
# Binaries, all from packages (no ProjectReference): eng/evidence/Wf21Fixture.cs built twice, once on Runwick $OLD_VERSION
# (default 0.3.0) and once on this branch's packages (artifacts/packages, packed by eng/check-release.sh unless SKIP_PACK=1); the
# old CLI is the Runwick.Cli $OLD_VERSION tool, the new CLI the single-file publish (eng/smoke-cli-publish.sh).
# Set RUNWICK_PACKAGE_DIR to a new absolute directory for a separate build, or an existing feed with SKIP_PACK=1.
# Old packages: by default from nuget.org. Offline (or before the release is on nuget.org), point OLD_FEED at a local feed: the
# WF22 control tree packed with its own eng/check-release.sh, i.e.
#   OLD_FEED=$HOME/.cache/runwick-wf22/control-v0.3.0/artifacts/packages
# Third-party packages still come from nuget.org (or the NuGet cache). The old CLI is a framework-dependent tool: DOTNET_ROOT is
# set to the dotnet on PATH unless already set.
# Per store, in order:
#  1. v0.3.0 creates the store and seeds finished, pending, scheduled and running jobs; the worker holding the running job is killed.
#  2. Runbook: status, drain (a new old process is refused), backup (pg_dump -Fc / file copy / AOF directory copy of a stopped
#     Redis), maintenance (refused again).
#  3. A failed migration, injected as the migration tests do: PostgreSQL a transaction holding a lock on runwick.management_audit
#     (migration_lock_timeout after 5 s), SQLite a held write lock (migration_lock_timeout after 60 s), Redis a pending intent in
#     the application's meta hash (intent_pending). The store must stay at the old revision; after reopening, v0.3.0 runs a job.
#  4. The real migration with the new CLI. The v0.3.0 binary and CLI are refused; every seeded job survives and finishes on the new
#     binary; the upgraded schema equals a freshly migrated one (PostgreSQL catalog, SQLite objects and columns, Redis stamps).
#  5. Workflow fixture on the new build: parked runs (signal, timer) and one inside a step, then SIGTERM. There is no revision after
#     this one, so the forward change is: migrate again (applies nothing) and restart with version 2 deployed beside version 1.
#     Take a second backup while parked. Finish v1 and start v2, then restore this workflow-enabled backup, verify the v2
#     run and the signal are absent, and replay the same signal against the restored v1 run. Both times the armed stop
#     must hold before the last step until Resume, and the checkpoint saved before the backup must not run again.
#  6. Rollback: drain, maintenance, restore the backup over the store (identity kept), then the restore runbook's checks: old
#     revision and store ID, the new binary and CLI do not take it as ready, v0.3.0 reopens it and finishes every pre-backup job, and
#     what was written after the backup is gone (listed for reconcile). Redis also: a server without the AOF-always profile is
#     refused by migrate and by doctor.
# Needs docker (postgres:18, redis:8.2), jq, python3, network for the restores. Uses rw-ev-wf21-* containers, removed at the end.
# Writes <evidence-dir>/<store>/log.txt and summary.md, plus setup-log.txt. Exit 0 only if every check passed. ~5-8 min to pack and
# build, then ~6-9 min per store (the lease of the killed worker, the scheduled jobs, the SQLite lock wait and the 40 s timer).
set -euo pipefail
cd "$(dirname "$0")/.."
stores=${1:?usage: eng/rehearse-wf21.sh <postgres|sqlite|redis|all> [evidence-dir]}
case $stores in
  all) stores="postgres sqlite redis" ;;
  postgres|sqlite|redis) ;;
  *) echo "unknown store $stores" >&2; exit 2 ;;
esac
evid=${2:-docs/reports/evidence/wf21}
export PATH="$HOME/.dotnet:$PATH" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
# The Runwick.Cli $OLD_VERSION tool's apphost finds the runtime only through DOTNET_ROOT when dotnet is not in a default location.
DOTNET_ROOT=${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}
export DOTNET_ROOT
nuget_org=https://api.nuget.org/v3/index.json
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)
old_version=${OLD_VERSION:-0.3.0}
old_feed=${OLD_FEED:-$nuget_org}
feed=${RUNWICK_PACKAGE_DIR:-"$PWD/artifacts/packages"}
[[ $feed = /* ]] || { echo "RUNWICK_PACKAGE_DIR must be absolute" >&2; exit 2; }
if [[ $old_feed != *://* ]]; then
  old_feed=$(realpath -m "$old_feed")
  # The default pack cleans artifacts/packages before writing the new feed.
  if [[ ${SKIP_PACK:-0} != 1 && $old_feed/ == "$(realpath -m "$feed")/"* ]]; then
    echo "Packing would replace OLD_FEED. Set RUNWICK_PACKAGE_DIR to a separate new directory." >&2
    exit 2
  fi
fi
sdk=$(sed -n 's|.*"version": *"\([^"]*\)".*|\1|p' global.json | head -1)
work=$(mktemp -d)
containers=()
cleanup() { for c in "${containers[@]}"; do docker rm -f "$c" >/dev/null 2>&1 || true; done; rm -rf "$work"; }
trap cleanup EXIT
mkdir -p "$evid"
export RUNWICK_CONFIG="$work/runwick-cli.json" # neither CLI reads or writes the user's contexts
log="$evid/setup-log.txt"
: >"$log"
results=()

check() { # check "<what is expected>" command...: output to the log, PASS or FAIL recorded
  local name=$1; shift
  echo "--- $name" >>"$log"
  if "$@" >>"$log" 2>&1; then results+=("PASS $name"); echo "PASS $name"; else results+=("FAIL $name"); echo "FAIL $name"; fi
}
rc_is() { local want=$1 rc=0; shift; "$@" || rc=$?; echo "exit $rc (expected $want)"; [ "$rc" = "$want" ]; }
note() { echo "$*" | tee -a "$log"; notes+=("$*"); }

fixture_project() { # $1 dir, $2 Runwick version, $3 feed for Runwick*, $4 extra properties
  mkdir -p "$1"
  # Runwick* from its own source unless that is nuget.org itself: NuGet merges two keys with one URL, and the mapping would then
  # name a key that no longer exists.
  local source="" mapping=""
  if [ "$3" != "$nuget_org" ]; then
    source="<add key=\"runwick\" value=\"$3\" />"
    mapping='<packageSource key="runwick"><package pattern="Runwick*" /></packageSource>'
  fi
  cat >"$1/global.json" <<EOF
{ "sdk": { "version": "$sdk", "rollForward": "disable" } }
EOF
  cat >"$1/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    $source
    <add key="nuget.org" value="$nuget_org" />
  </packageSources>
  <packageSourceMapping>
    $mapping
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
  cat >"$1/Wf21Fixture.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    $4
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Runwick.Postgres" Version="$2" />
    <PackageReference Include="Runwick.Sqlite" Version="$2" />
    <PackageReference Include="Runwick.Redis" Version="$2" />
    <PackageReference Include="Microsoft.Extensions.Hosting" Version="10.0.14" />
  </ItemGroup>
</Project>
EOF
  cp eng/evidence/Wf21Fixture.cs "$1/Program.cs"
}

# ---- setup: packages, both fixtures, both CLIs
[ "${SKIP_PACK:-0}" = 1 ] || check "this branch packs (eng/check-release.sh)" bash eng/check-release.sh
if [[ ${results[*]} == *"FAIL "* ]]; then
  echo "Package setup failed. See $log." >&2
  exit 1
fi
for provider in Postgres Sqlite Redis; do
  package="$feed/Runwick.$provider.$version.nupkg"
  [[ -f $package ]] || { echo "Missing $package" >&2; exit 1; }
done
# Same version number as the old release possibly: each build has its own NuGet cache and source mapping, so they cannot mix.
fixture_project "$work/old" "$old_version" "$old_feed" ""
fixture_project "$work/new" "$version" "$feed" "<DefineConstants>\$(DefineConstants);WORKFLOWS</DefineConstants>"
check "the fixture builds on Runwick $old_version packages" env NUGET_PACKAGES="$work/nuget-old" dotnet build "$work/old" -c Release -o "$work/old/out" --nologo -v quiet
check "the fixture builds on this branch's packages (with workflows)" env NUGET_PACKAGES="$work/nuget-new" dotnet build "$work/new" -c Release -o "$work/new/out" --nologo -v quiet
check "the Runwick.Cli $old_version tool installs" env NUGET_PACKAGES="$work/nuget-old" \
  dotnet tool install Runwick.Cli --version "$old_version" --tool-path "$work/old-cli" --configfile "$work/old/nuget.config"
check "the new single-file CLI publishes (eng/smoke-cli-publish.sh)" bash eng/smoke-cli-publish.sh linux-x64 "$work/new-cli"
if [[ ${results[*]} == *"FAIL "* ]]; then
  echo "Fixture setup failed. See $log." >&2
  exit 1
fi
for b in old new; do FIX_STORE=x FIX_CONN=x dotnet "$work/$b/out/Wf21Fixture.dll" version | tee -a "$log"; done
"$work/old-cli/runwick" version | tee -a "$log" || true
"$work/new-cli/Runwick.Cli" version | tee -a "$log" || true
setup=("${results[@]}")

# ---- per store
fx() { env FIX_STORE="$store" FIX_CONN="$conn" FIX_IDS="$dir/ids.txt" dotnet "$work/$1/out/Wf21Fixture.dll" "${@:2}"; } # fx old|new <mode>
fx_old() { fx old "$@"; }
fx_new() { fx new "$@"; }
ocli() { RUNWICK_STORE=$conn "$work/old-cli/runwick" --agent "$@" --provider "$store" --connection-env RUNWICK_STORE; }
ncli() { RUNWICK_STORE=$conn "$work/new-cli/Runwick.Cli" --agent "$@" --provider "$store" --connection-env RUNWICK_STORE; }
free_port() { python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])'; }
psql_() { docker exec -i "$ctr" psql -U postgres -v ON_ERROR_STOP=1 -Atq "$@"; }
rcli() { docker exec "$ctr" redis-cli "$@"; }
app_meta='rw:{77663231}:meta' # the Redis meta hash of application "wf21" (RxClient.Meta: hex of the name)

wait_store() {
  for _ in $(seq 60); do
    case $store in
      postgres) docker exec "$ctr" pg_isready -q -h 127.0.0.1 -U postgres && return 0 ;;
      redis) [ "$(rcli ping 2>/dev/null)" = PONG ] && return 0 ;;
      *) return 0 ;;
    esac
    sleep 1
  done
  return 1
}

start_store() {
  local name="rw-ev-wf21-$store-$$"
  ctr=""
  port=$(free_port) || return 1
  case $store in
    postgres)
      ctr=$(docker run -d --name "$name" -p "127.0.0.1:$port:5432" -e POSTGRES_PASSWORD=pg postgres:18 -c max_connections=500) || return 1
      containers+=("$ctr")
      wait_store && psql_ -c "CREATE DATABASE wf21" || return 1
      conn="Host=127.0.0.1;Port=$port;Username=postgres;Password=pg;Database=wf21" ;;
    redis)
      mkdir "$work/redis-data" || return 1
      ctr=$(docker run -d --name "$name" -p "127.0.0.1:$port:6379" -v "$work/redis-data:/data" redis:8.2 redis-server --appendonly yes \
        --appendfsync always --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no) || return 1
      containers+=("$ctr")
      wait_store || return 1
      conn="127.0.0.1:$port" ;;
    sqlite)
      conn="Data Source=$work/wf21.db" ;;
  esac
}

revision() { "$1" store status | jq -er 'select(.ok) | .result.storeRevision'; }
store_id() { "$1" store status | jq -er 'select(.ok) | .result.storeId | select(test("^[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}$"))'; }
revision_is() { local r; r=$(revision "$1"); "$1" store status; echo "revision $r (expected $2)"; [ "$r" = "$2" ]; }
# Not `tee /dev/stderr`: inside check() stderr is log.txt, and tee reopening it through /dev/stderr truncates the whole log.
ok_json() { local out rc=0; out=$("$@") || rc=$?; echo "$out"; [ "$rc" = 0 ] && jq -e '.ok' >/dev/null <<<"$out"; }

seed() {
  env FIX_STORE="$store" FIX_CONN="$conn" FIX_IDS="$dir/ids.txt" dotnet "$work/old/out/Wf21Fixture.dll" seed >"$dir/seed.txt" 2>&1 &
  local pid=$!
  for _ in $(seq 180); do grep -q '^SEEDED' "$dir/seed.txt" && break; kill -0 "$pid" 2>/dev/null || break; sleep 1; done
  cat "$dir/seed.txt"
  grep -q '^SEEDED' "$dir/seed.txt" || { kill -9 "$pid" 2>/dev/null; return 1; }
  local rc=0
  kill -9 "$pid" || return 1
  wait "$pid" 2>/dev/null || rc=$?
  [ "$rc" = 137 ] || { echo "unexpected seed exit $rc"; return 1; }
  echo "killed the v0.3.0 worker (pid $pid) while it held the running job's lease"
  cut -d' ' -f1 "$dir/ids.txt" | sort | uniq -c
}

backup() {
  local dest="$work/$store-${1:-legacy}-backup"
  mkdir "$dest" || return 1
  case $store in
    postgres) docker exec "$ctr" pg_dump -U postgres -Fc wf21 >"$dest/backup.dump" && ls -l "$dest/backup.dump" ;;
    sqlite) cp -v "$work"/wf21.db* "$dest/" ;;
    redis) docker stop "$ctr" >/dev/null && cp -a "$work/redis-data" "$dest/data" && docker start "$ctr" >/dev/null && wait_store \
      && ls -lR "$dest/data" ;;
  esac || return 1
  touch "$dest/complete"
}

restore() {
  local src="$work/$store-${1:-legacy}-backup"
  [[ -f $src/complete ]] || { echo "No complete backup at $src"; return 1; }
  case $store in
    postgres) psql_ -c "DROP DATABASE wf21 WITH (FORCE)" -c "CREATE DATABASE wf21" \
      && docker exec -i "$ctr" pg_restore -U postgres -d wf21 --no-owner <"$src/backup.dump" ;;
    sqlite) rm -f "$work"/wf21.db* && cp -v "$src"/wf21.db* "$work/" ;;
    redis) docker stop "$ctr" >/dev/null && rm -rf "$work/redis-data" && cp -a "$src/data" "$work/redis-data" \
      && docker start "$ctr" >/dev/null && wait_store ;;
  esac
}

failed_migration() { # inject one failure the way the migration tests do; the new CLI's migrate must fail with the expected code
  local out rc=0 holder="" injected=0
  case $store in
    postgres)
      # 0002's expand alters this table; its 5 s lock_timeout expires. Waited for, not killed (the lock lives in the container).
      docker exec "$ctr" psql -U postgres -d wf21 -Atq -c "BEGIN; LOCK TABLE runwick.management_audit IN ACCESS SHARE MODE; SELECT pg_sleep(15); COMMIT;" >/dev/null &
      holder=$! ;;
    sqlite)
      python3 -c 'import sqlite3, sys, time
c = sqlite3.connect(sys.argv[1], isolation_level=None); c.execute("BEGIN IMMEDIATE"); print("write lock held", flush=True); time.sleep(75); c.execute("ROLLBACK")' "$work/wf21.db" &
      holder=$! ;;
    redis)
      [ "$(rcli HSETNX "$app_meta" intent wf21-injected)" = 1 ] && injected=1
      echo "pending intent in $app_meta: $(rcli HGET "$app_meta" intent) (injected by this script: $injected)" ;;
  esac
  sleep 2
  out=$(ncli migrate) || rc=$?
  echo "$out"
  [ "$store" = sqlite ] && kill "$holder" 2>/dev/null
  [ -n "$holder" ] && { wait "$holder" 2>/dev/null || true; }
  [ "$injected" = 1 ] && [ "$(rcli HGET "$app_meta" intent)" = wf21-injected ] && rcli HDEL "$app_meta" intent
  local want=migration_lock_timeout
  [ "$store" = redis ] && want=intent_pending
  echo "exit $rc, code $(jq -r '.error.code' <<<"$out") (expected $want)"
  [ "$rc" != 0 ] && [ "$(jq -r '.error.code' <<<"$out")" = "$want" ]
}

migrate_for_real() { # runbook step 4; retries the codes the runbook says to wait out
  local out code
  for _ in $(seq 18); do
    out=$(ncli migrate) && { echo "$out"; return 0; }
    echo "$out"
    code=$(jq -r '.error.code' <<<"$out")
    case $code in intent_pending | migration_lock_timeout | migration_lock_unavailable | migration_connection_lost) sleep 5 ;; *) return 1 ;; esac
  done
  return 1
}

old_cli_refused() { local out rc=0; out=$(ocli migrate) || rc=$?; echo "$out"; [ "$rc" != 0 ] && [ "$(jq -r '.error.code' <<<"$out")" = migration_unknown ]; }

pg_shape() { psql_ -d "$1" <<'SQL'
SELECT 'relation ' || c.relkind::text || ' ' || c.relname FROM pg_class c WHERE c.relnamespace = 'runwick'::regnamespace
UNION ALL SELECT 'options ' || c.relname || ' ' || array_to_string(c.reloptions, ',') FROM pg_class c WHERE c.relnamespace = 'runwick'::regnamespace AND c.reloptions IS NOT NULL
UNION ALL SELECT 'column ' || c.relname || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod) || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END
  FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid WHERE c.relnamespace = 'runwick'::regnamespace AND c.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped
UNION ALL SELECT 'index ' || pg_get_indexdef(i.indexrelid) || CASE WHEN i.indisvalid THEN '' ELSE ' INVALID' END
  FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE c.relnamespace = 'runwick'::regnamespace
UNION ALL SELECT 'constraint ' || conrelid::regclass::text || ' ' || conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint WHERE connamespace = 'runwick'::regnamespace
UNION ALL SELECT 'function ' || p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ') ' || md5(p.prosrc) FROM pg_proc p WHERE p.pronamespace = 'runwick'::regnamespace
ORDER BY 1;
SQL
}

same_as_fresh() { # the upgraded store has every object a fresh migration of this build creates, and nothing else
  local fresh
  case $store in
    postgres)
      # Both catalogs and their diff are kept beside log.txt: schema-fresh.txt, schema-upgraded.txt, schema-diff.txt.
      psql_ -c "CREATE DATABASE wf21_fresh" || { echo "CREATE DATABASE wf21_fresh failed"; return 1; }
      local out
      out=$(RUNWICK_STORE="${conn/Database=wf21/Database=wf21_fresh}" "$work/new-cli/Runwick.Cli" --agent migrate --provider postgres \
        --connection-env RUNWICK_STORE) || true
      echo "fresh migrate: $out"
      jq -e .ok <<<"$out" >/dev/null || { echo "the fresh migration failed"; return 1; }
      pg_shape wf21 >"$dir/schema-upgraded.txt" || { echo "reading the upgraded catalog failed"; return 1; }
      pg_shape wf21_fresh >"$dir/schema-fresh.txt" || { echo "reading the fresh catalog failed"; return 1; }
      echo "$(wc -l <"$dir/schema-fresh.txt") catalog lines in a fresh store, $(wc -l <"$dir/schema-upgraded.txt") after the upgrade," \
        "$(grep -c '^relation r wf_' "$dir/schema-upgraded.txt" || true) workflow tables after the upgrade"
      local rc=0
      diff "$dir/schema-fresh.txt" "$dir/schema-upgraded.txt" >"$dir/schema-diff.txt" || rc=$?
      echo "diff (< fresh, > upgraded), also in schema-diff.txt:"; cat "$dir/schema-diff.txt"
      [ "$rc" = 0 ] ;;
    sqlite)
      RUNWICK_STORE="Data Source=$work/fresh.db" "$work/new-cli/Runwick.Cli" --agent migrate --provider sqlite --connection-env RUNWICK_STORE | jq -e .ok || return 1
      python3 - "$work/wf21.db" "$work/fresh.db" <<'PY' | tee "$dir/schema-diff.txt"
import sqlite3, sys
def shape(path):
    c = sqlite3.connect(path)
    out = set()
    for typ, name, tbl in c.execute("SELECT type, name, tbl_name FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'").fetchall():
        out.add(f"{typ} {name} on {tbl}")
        if typ == "table":
            out |= {f"column {name}.{r[1]} {r[2]} notnull={r[3]} pk={r[5]}" for r in c.execute(f'PRAGMA table_info("{name}")')}
    return out
upgraded, fresh = shape(sys.argv[1]), shape(sys.argv[2])
for x in sorted(fresh - upgraded): print("MISSING after the upgrade:", x)
for x in sorted(upgraded - fresh): print("EXTRA after the upgrade:", x)
print(f"{len(fresh)} objects and columns in a fresh store, {len(upgraded)} after the upgrade, "
      f"{sum(1 for x in upgraded if x.startswith('table runwick_wf_'))} workflow tables")
sys.exit(0 if upgraded == fresh else 1)
PY
      ;;
    redis)
      # shortcut: Redis creates an application's workflow keys on first use, so there is no key set to diff; the layout stamps and the
      # manifest digest are what the migration writes, and step 5 then uses every workflow key path. Fresh store: database 15.
      fresh="$conn,defaultDatabase=15"
      RUNWICK_STORE=$fresh "$work/new-cli/Runwick.Cli" --agent migrate --provider redis --connection-env RUNWICK_STORE | jq -e .ok || return 1
      local up fr meta
      up=$(rcli HMGET rw:store layout digest | tr '\n' ' '); fr=$(rcli -n 15 HMGET rw:store layout digest | tr '\n' ' ')
      meta=$(rcli HMGET "$app_meta" layout digest | tr '\n' ' ')
      echo "upgraded rw:store: $up; fresh rw:store: $fr; application meta: $meta"
      rcli FUNCTION LIST | grep -A1 library_name
      [ "$up" = "$fr" ] && [ "$meta" = "$up" ] && [[ $up == 4\ * ]] ;;
  esac
}

wf_start() {
  env FIX_STORE="$store" FIX_CONN="$conn" FIX_IDS="$dir/ids.txt" dotnet "$work/new/out/Wf21Fixture.dll" wf-start >"$dir/wf-start.txt" 2>&1 &
  local pid=$!
  for _ in $(seq 180); do grep -q '^WF_STARTED' "$dir/wf-start.txt" && break; kill -0 "$pid" 2>/dev/null || break; sleep 1; done
  grep -q '^WF_STARTED' "$dir/wf-start.txt" || { cat "$dir/wf-start.txt"; kill -9 "$pid" 2>/dev/null; return 1; }
  kill -TERM "$pid" || return 1
  for _ in $(seq 40); do kill -0 "$pid" 2>/dev/null || break; sleep 1; done
  if kill -0 "$pid" 2>/dev/null; then
    echo "still running 40 s after SIGTERM: killed"
    kill -9 "$pid" 2>/dev/null
    wait "$pid" 2>/dev/null || true
    return 1
  fi
  local rc=0
  wait "$pid" 2>/dev/null || rc=$?
  cat "$dir/wf-start.txt"
  echo "workflow fixture exit after SIGTERM: $rc"
  [ "$rc" = 0 ]
}

forward_noop() { local out; out=$(ncli migrate) || { echo "$out"; return 1; }; echo "$out"; jq -e '(.result.appliedPhases | length) == 0' <<<"$out"; }

redis_profile_refused() { # a Redis server without the AOF-always profile: migrate fails and doctor does not pass
  local c p out1 out2 rc1=0 rc2=0
  p=$(free_port) || return 1
  c=$(docker run -d --name "rw-ev-wf21-redis-noaof-$$" -p "127.0.0.1:$p:6379" redis:8.2) || return 1
  containers+=("$c")
  for _ in $(seq 30); do [ "$(docker exec "$c" redis-cli ping 2>/dev/null)" = PONG ] && break; sleep 1; done
  out1=$(RUNWICK_STORE="127.0.0.1:$p" "$work/new-cli/Runwick.Cli" --agent migrate --provider redis --connection-env RUNWICK_STORE) || rc1=$?
  out2=$(RUNWICK_STORE="127.0.0.1:$p" "$work/new-cli/Runwick.Cli" --agent doctor --provider redis --connection-env RUNWICK_STORE) || rc2=$?
  docker rm -f "$c" >/dev/null
  echo "migrate: exit $rc1 $out1"; echo "doctor: exit $rc2 $out2"
  [ "$rc1" != 0 ] && [ "$rc2" != 0 ] &&
    jq -e '.error.code == "store_profile_mismatch"' <<<"$out1" &&
    jq -e 'any(.result.checks[]; .name == "store.settings" and .status == "fail" and (.detail | contains("store_profile_mismatch")))' <<<"$out2"
}

restored_ok() { # restore runbook step 3: the old revision and the original store ID; no workflow tables
  local r id
  r=$(revision ocli); id=$(store_id ocli)
  ocli store status
  echo "revision $r (expected $old_rev), store ID $id (before the upgrade $orig_id)"
  [ "$r" = "$old_rev" ] && [ "$id" = "$orig_id" ]
}

reopen_and_run() { ok_json ocli store admission --mode open && fx_old smoke; }
quiesce() { ok_json "$1" store admission --mode drain && ok_json "$1" store admission --mode maintenance; }
migrated_ok() { local id; id=$(store_id ncli); revision_is ncli "$new_rev" && echo "store ID $id (before $orig_id)" && [ "$id" = "$orig_id" ]; }
# 19 §7: a store revision below the CLI's is a store.migration warn "run migrate" (ok stays true), never a pass.
new_doctor_warns() {
  local out rc=0; out=$(ncli doctor) || rc=$?; echo "$out"; echo "exit $rc"
  [ "$rc" = 0 ] && jq -e '.ok and any(.result.checks[]; .name == "store.migration" and .status == "warn" and (.detail | contains("run migrate")))
    and all(.result.checks[]; .name != "store.migration" or .status != "pass")' <<<"$out"
}

rehearse() {
  store=$1 dir="$evid/$1"
  mkdir -p "$dir"
  rm -f "$dir/ids.txt"
  log="$dir/log.txt"
  : >"$log"
  results=("${setup[@]}") notes=()
  case $store in postgres) old_rev=33 new_rev=36 ;; sqlite) old_rev=4 new_rev=6 ;; redis) old_rev=3 new_rev=4 ;; esac
  echo "== WF21 $store: commit $(git rev-parse --short HEAD), Runwick $old_version -> $version, $(date -u +%FT%TZ)" | tee -a "$log"
  start_store >>"$log" 2>&1 || { echo "Failed to start isolated $store. See $log." >&2; return 1; }

  check "v$old_version creates the store and seeds finished, pending, scheduled and running jobs; its worker is killed holding a lease" seed
  check "the v$old_version store is at revision $old_rev" revision_is ocli "$old_rev"
  # A development feed may have the release version number but already
  # contain workflow migrations. Never exercise an upgrade on that schema.
  if [[ ${results[*]} == *"FAIL "* ]]; then
    echo "Invalid starting store. Check OLD_FEED and the starting revision in $log." >&2
    return 1
  fi
  orig_id=$(store_id ocli) || { echo "Missing original store identity. See $log." >&2; return 1; }
  check "runbook step 2: drain (v$old_version CLI)" ok_json ocli store admission --mode drain
  check "drained: a new v$old_version process is refused at startup (admission closed)" rc_is 75 fx_old smoke
  check "runbook step 3: status shows the killed worker's lease (abandoned, it expires)" ok_json ocli store status
  check "runbook step 1, with every process stopped: backup" backup
  check "maintenance (v$old_version CLI)" ok_json ocli store admission --mode maintenance
  check "maintenance: a new v$old_version process is refused at startup" rc_is 75 fx_old smoke
  check "an injected failure makes the new migrate fail with the documented code" failed_migration
  check "the failed migration leaves the store at revision $old_rev" revision_is ocli "$old_rev"
  check "reopened, the store is usable by v$old_version: a new job runs (written after the backup)" reopen_and_run
  check "drain and maintenance again before the real migration" quiesce ocli
  check "runbook step 4: the new CLI migrates in place" migrate_for_real
  check "the store is at revision $new_rev with the same store ID" migrated_ok
  if [[ ${results[*]} == *"FAIL "* ]]; then
    echo "Upgrade preconditions or migration failed. Skipping reopen and workflow checks. See $log." >&2
    return 1
  fi
  check "runbook step 5: reopen (new CLI)" ok_json ncli store admission --mode open
  check "the v$old_version binary is refused at revision $new_rev" rc_is 3 fx_old probe
  check "the v$old_version CLI's migrate answers migration_unknown" old_cli_refused
  check "every job survives and finishes on the new binary (finished, pending, scheduled, the killed worker's, the after-backup one)" fx_new verify
  check "no workflow table, index, constraint or function is missing: the upgraded schema equals a fresh migration" same_as_fresh
  check "the new CLI's doctor passes on the upgraded store" ok_json ncli doctor
  check "new build: two parked runs (signal with armed stop, timer) and one inside a step, then SIGTERM" wf_start
  check "drain the workflow-enabled store before its backup" ok_json ncli store admission --mode drain
  check "back up the stopped workflow fixture independently of the rollback image" backup workflow
  check "reopen the backed-up store" ok_json ncli store admission --mode open
  note "Forward change: this branch has no store revision after $new_rev, so the supported forward change is a restart with version 2 of the workflow deployed beside version 1 (migrate run again first)."
  check "the forward step: migrate again applies nothing" forward_noop
  check "after restart the named stop holds until Resume, all three v1 runs finish and a new run starts on v2" fx_new wf-finish
  check "drain and enter maintenance before restoring the workflow fixture" quiesce ncli
  check "restore the workflow-enabled backup" restore workflow
  check "the restored workflow store keeps revision $new_rev and its identity" migrated_ok
  check "reopen the restored workflow store" ok_json ncli store admission --mode open
  check "the v2 run is absent, the v1 wait and stop are restored, and replaying the signal and resuming finish the original runs" fx_new wf-finish --restored

  # rollback: the restore runbook (replace, identity kept)
  check "restore step 1: drain and maintenance (new CLI)" quiesce ncli
  check "restore step 3: the pre-migration backup is restored over the store" restore
  check "the restored store is at revision $old_rev with the original store ID" restored_ok
  check "restore step 5: reopen with the v$old_version CLI" ok_json ocli store admission --mode open
  check "the new binary does not take the reopened restored store as ready (refused)" rc_is 3 fx_new probe
  check "the new CLI's doctor does not pass the restored store: store.migration warns \"run migrate\"" new_doctor_warns
  check "restore step 6: v$old_version finishes every pre-backup job; the job written after the backup is gone" fx_old verify --absent after-backup
  [ "$store" = redis ] && check "a Redis without the AOF-always profile: migrate refuses and doctor does not pass" redis_profile_refused
  note "Reconcile (restore step 6), written after the backup and lost by the restore: $(grep -E '^(after-backup|wf-)' "$dir/ids.txt" | tr '\n' ';')"

  if [ -n "$ctr" ]; then docker rm -f "$ctr" >/dev/null 2>&1 || true; fi
  local fails
  fails=$(printf '%s\n' "${results[@]}" | grep -c '^FAIL' || true)
  {
    echo "# WF21 on $store: upgrade rehearsal from v$old_version"
    echo
    echo "Commit $(git rev-parse --short HEAD), Runwick $old_version (revision $old_rev) to $version (revision $new_rev), $(date -u +%FT%TZ). Verdict: **$([ "$fails" = 0 ] && echo PASS || echo "FAIL, $fails checks")**."
    echo
    echo "Binaries come from packages only: the fixture eng/evidence/Wf21Fixture.cs built on Runwick $old_version and on this branch,"
    echo "the Runwick.Cli $old_version tool and this branch's single-file CLI. Steps follow docs/runbooks/upgrade.md and restore.md."
    echo
    printf -- '- %s\n' "${results[@]}"
    echo
    printf -- '%s\n\n' "${notes[@]}"
    local profile_fails
    profile_fails=$(printf '%s\n' "${results[@]}" | grep -E '^FAIL .*(refused at revision|migration_unknown|not take|does not pass)' || true)
    echo "Is an unsupported profile ever reported as ready? $([ -z "$profile_fails" ] && echo "No." || echo "Yes, see below.") Checked: the v$old_version binary"
    echo "and CLI at revision $new_rev, the new binary at revision $old_rev after the restore (refused), the new CLI's doctor there (store.migration"
    echo "warns \"run migrate\", as 19 §7 specifies, and is not a pass)$([ "$store" = redis ] && echo ", and a Redis without the AOF-always profile")."
    [ -n "$profile_fails" ] && echo "$profile_fails"
    echo
    echo "Files: log.txt (every step's output), seed.txt, wf-start.txt, ids.txt (job, run and stop command IDs by kind)$(
      [ "$store" = redis ] || echo ", schema-diff.txt (upgraded against fresh)")$([ "$store" = postgres ] && echo ", schema-fresh.txt and schema-upgraded.txt (the two catalogs)")."
  } >"$dir/summary.md"
  [ "$fails" = 0 ]
}

failed=0
for s in $stores; do rehearse "$s" || failed=1; done
exit $failed
