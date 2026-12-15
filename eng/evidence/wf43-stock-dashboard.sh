# Reuse the run-addressed HTTP cases, but let the dashboard supply the
# message ID from its command header. Keep cookies and CSRF tokens out
# of the retained request bodies.
stock_dashboard_refusals() {
  local command version attempt who expected code cookies page csrf file status
  command=$(cat /proc/sys/kernel/random/uuid) || return 1
  version=$(page_field version) || return 1
  while read -r attempt who expected code; do
    cookies="$work/stock-$who.cookies"
    page="$work/stock-$who.html"
    file="$dir/stock-dashboard-$attempt"
    inns curl -fsS -c "$cookies" -o /dev/null "$base/login/$who" || return 1
    inns curl -fsS -b "$cookies" -c "$cookies" -o "$page" "$base/runwick/workflows" || return 1
    csrf=$(dashboard_csrf "$page")
    [ -n "$csrf" ] || return 1
    jq -ce 'del(.messageId)' "$dir/stock-run-$attempt.request.json" >"$file.request.json" || return 1
    if [ "$who" = admin ]; then sleep 2; fi
    status=$(inns curl -sS -b "$cookies" -H "X-Runwick-Csrf: $csrf" -H "X-Runwick-Command-Id: $command" \
      -H 'X-Inertia: true' -H "X-Inertia-Version: $version" -H 'Content-Type: application/json' \
      --data-binary "@$file.request.json" -o "$file.response.json" -w '%{http_code}' \
      "$base/runwick/workflows/$run/signal") || return 1
    echo "$attempt $who $status $command" >>"$dir/stock-dashboard-status.txt" || return 1
    [ "$status" = "$expected" ] && jq -se --arg code "$code" --arg cmd "$command" --arg who "$who" '
      length == 1 and (.[0] | (tostring | test("packed-note-71f4|invalid-stock-71f4") | not)
        and (if $who == "admin" then .component == "WorkflowRun" and .props.outcome.commandId == $cmd
             and .props.outcome.code == $code else .code == $code and (has("props") | not) end))
    ' "$file.response.json" || return 1
    inns curl -fsS -H 'Authorization: Bearer token-for-admin' "$api/v1/workflows/$run" >"$file.after.json" || return 1
    jq -se 'def snapshot: [.run.runId, .run.state, .run.revision, (.openWaits | sort_by(.waitId))];
      length == 2 and (.[0] | snapshot) == (.[1] | snapshot)' \
      "$dir/stock-before.json" "$file.after.json" || return 1
  done <<'CASES'
reader reader 403 forbidden
hidden elsewhere 404 workflow_not_found
stale admin 200 stale_wait
invalid admin 200 workflow_signal_type_mismatch
CASES
}
