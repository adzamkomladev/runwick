#!/usr/bin/env bash
# Run after building samples/Runwick.Dashboard.Host in Release. Uses disposable stores only.
set -euo pipefail
[[ $# == 2 && $1 =~ ^(sqlite|postgres|redis)$ ]] || exit 2
root=$(cd "$(dirname "$0")/../.." && pwd)
bin="$root/samples/Runwick.Dashboard.Host/bin/Release/net10.0"
test -f "$bin/Runwick.Dashboard.Host.dll"
node -e 'require("playwright")'
mkdir -- "$2"
out=$(cd "$2" && pwd)
exec 9>/tmp/runwick-bench.lock
flock 9
server=
host=
cleanup() {
  if [[ -n $host ]]; then kill "$host" 2>/dev/null || true; wait "$host" || true; fi
  if [[ -n $server ]]; then docker stop "$server" >/dev/null; fi
}
trap cleanup EXIT
unset RUNWICK_DASH_SQLITE RUNWICK_DASH_PG RUNWICK_DASH_REDIS RUNWICK_DASH_SCALE RUNWICK_DASH_USAGE
export RUNWICK_DASH_DEMO=1 RUNWICK_DASH_PORT=5807
case "$1" in
  sqlite) export RUNWICK_DASH_SQLITE="Data Source=$out/sample.db" ;;
  postgres)
    server=$(docker run --rm -d -e POSTGRES_PASSWORD=pg -p 127.0.0.1::5432 postgres:18)
    export RUNWICK_DASH_PG="Host=127.0.0.1;Port=$(docker port "$server" 5432/tcp | cut -d: -f2);Username=postgres;Password=pg;Database=postgres"
    ready=(pg_isready -q -h 127.0.0.1 -U postgres) ;;
  redis)
    server=$(docker run --rm -d -p 127.0.0.1::6379 redis:8.2-alpine redis-server --appendonly yes --appendfsync always \
      --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save "")
    export RUNWICK_DASH_REDIS="$(docker port "$server" 6379/tcp)"
    ready=(redis-cli -e ping) ;;
esac
if [[ -n $server ]]; then
  for _ in {1..120}; do
    if docker exec "$server" "${ready[@]}" >/dev/null 2>&1; then break; fi
    sleep .5
  done
  docker exec "$server" "${ready[@]}"
  docker inspect --format '{{.Image}}' "$server" >"$out/image"
fi
BENCH_COMMIT=$(git -C "$root" rev-parse HEAD)
export BENCH_COMMIT
dotnet "$bin/Runwick.Dashboard.Host.dll" >"$out/host.log" 2>&1 9>&- &
host=$!
for _ in {1..600}; do
  kill -0 "$host"
  if grep -q '^ready http' "$out/host.log"; then break; fi
  sleep .2
done
grep -q '^ready http' "$out/host.log"
node "$root/eng/bench-compare/dashboard-viewers.cjs" "$1" "$RUNWICK_DASH_PORT" "$bin" "$out/viewers.json" 9>&-
