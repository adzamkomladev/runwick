# Read the private, single-order fixture before any other workflow starts.
# Future activation jobs (approval timeout and run deadline) are not eligible work.
order_snapshot() {
  local prefix now sql
  case "$store" in
    sqlite) prefix=runwick_; now="CAST((julianday('now')-2440587.5)*86400000 AS INTEGER)" ;;
    postgres) prefix=runwick.; now='CURRENT_TIMESTAMP' ;;
    redis)
      # Only on the disposable WF43 server, with a handful of jobs. Inspect
      # job hashes and both ownership indexes atomically, before teardown.
      local script
      script=$(cat <<'LUA'
local p = 'rw:{636f6e73756d6572}:' -- consumer
local t = redis.call('TIME')
local now = t[1]*1000 + math.floor(t[2]/1000)
local permits = redis.call('HLEN',p..'permits')
for _,k in ipairs(redis.call('KEYS',p..'permits:*')) do
  permits = permits + redis.call('ZCARD',k)
end
local leases = redis.call('ZCARD',p..'leases')
local active,pings,receipts,activations,future = 0,0,0,0,0
for _,k in ipairs(redis.call('KEYS',p..'job:*')) do
  local v = redis.call('HMGET',k,'name','state','eligible','lease')
  if v[4] and v[4] ~= '' then leases = leases + 1 end
  if v[2] == 'succeeded' then
    if v[1] == 'consumer.ping' then pings = pings + 1 end
    if v[1] == 'order.receipt' then receipts = receipts + 1 end
    if v[1] == 'runwick.workflow.activation' then activations = activations + 1 end
  elseif v[2] ~= 'failed' and v[2] ~= 'cancelled' then
    if v[1] == 'runwick.workflow.activation' and v[2] == 'pending' and tonumber(v[3]) > now then
      future = future + 1
    else active = active + 1 end
  end
end
return table.concat({permits,leases,redis.call('HLEN',p..'wf:kids'),active,pings,receipts,activations,future},'|')
LUA
      )
      docker exec "$holder" redis-cli --raw -e EVAL_RO "$script" 0
      return ;;
    *) return 1 ;;
  esac
  sql="WITH jobs AS (
    SELECT *, job_name='runwick.workflow.activation' AND state='pending' AND eligible_at > $now AS future
    FROM ${prefix}jobs WHERE application='consumer')
    SELECT (SELECT count(*) FROM ${prefix}concurrency_permits WHERE application='consumer'),
      count(lease_expires_at), (SELECT count(*) FROM ${prefix}wf_child_jobs WHERE application='consumer'),
      count(*) FILTER (WHERE state NOT IN ('succeeded','failed','cancelled') AND NOT future),
      count(*) FILTER (WHERE job_name='consumer.ping' AND state='succeeded'),
      count(*) FILTER (WHERE job_name='order.receipt' AND state='succeeded'),
      count(*) FILTER (WHERE job_name='runwick.workflow.activation' AND state='succeeded'),
      count(*) FILTER (WHERE future) FROM jobs"
  if [ "$store" = postgres ]; then
    docker exec "$holder" psql -XAt -U postgres -v ON_ERROR_STOP=1 -c "$sql"
  else
    python3 -c 'import sqlite3,sys
db=sqlite3.connect("file:"+sys.argv[1]+"?mode=ro", uri=True)
print(*db.execute(sys.argv[2]).fetchone(), sep="|")' "$work/sqlite.db" "$sql"
  fi
}

order_settled() {
  # The ping handler increments its counter before its job settlement.
  # Initial activation, then approval, cool-off and receipt wakes. The
  # original approval timer and whole-run deadline remain scheduled.
  local stage=$1 receipts=$2 row i activations=1 future=2
  if [ "$stage" = completed ]; then activations=4; fi
  if [ "$timer_race" = on ] && [ "$stage" != parked ]; then
    activations=$((activations + 1))
    future=1
  fi
  for i in {1..40}; do
    row=$(order_snapshot) || return 1
    echo "$stage permits|leases|childLinks|active|pings|receipts|activations|future: $row"
    if [ "$row" = "0|0|0|0|3|$receipts|$activations|$future" ]; then
      return 0
    fi
    sleep 0.25
  done
  return 1
}
