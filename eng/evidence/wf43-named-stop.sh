# Sourced by the packed consumer test. The first release is already waiting
# for stock. Stop an independent one at its ticket and replace their worker.
ticket_pause() {
  local name=$1 user=$2 expected=$3 status
  if [ "$user" = admin ]; then sleep 2; fi
  status=$(inns curl -sS -H "Authorization: Bearer token-for-$user" -H 'Content-Type: application/json' \
    --data-binary "@$dir/ticket-pause.json" -o "$dir/ticket-$name.json" -w '%{http_code}' \
    "$api/v1/workflows/$run/pause") || return 1
  echo "ticket pause $name $user $status"
  [ "$status" = "$expected" ]
}

arm_named_stop() {
  local run=$1 command
  command=$(cat /proc/sys/kernel/random/uuid) || return 1
  cli admin workflows get "$run" | jq -e --arg command "$command" '
    select(.ok and .result.run.state == "waiting" and .result.run.paused == false) |
    {commandId:$command, expectedRevision:.result.run.revision, expectedGeneration:.result.run.generation,
      reason:"packed drill", stopBefore:"ticket"}' >"$dir/ticket-pause.json" || return 1
  ticket_pause refused reader 403 && jq -e '.code == "forbidden"' "$dir/ticket-refused.json" || return 1
  ticket_pause armed admin 202 && jq -e --arg id "$command" --arg run "$run" '
    .runId == $run and .commandId == $id and .succeeded and .effect == "stop_requested" and .replayed == false
  ' "$dir/ticket-armed.json" || return 1
  dash_json "/runwick/workflows/$run" '.component == "WorkflowRun" and (.props.run |
    .stopBefore == "ticket" and .run.paused == false and .run.state == "waiting" and .stopTargetStarted == false)'
}

recover_named_stop() {
  local run=$1 detail
  ticket_pause replay admin 202 && jq -se 'length == 2 and .[1] == (.[0] + {replayed:true})' \
    "$dir/ticket-armed.json" "$dir/ticket-replay.json" || return 1
  cli admin workflows get "$run" | jq -e --slurpfile armed "$dir/ticket-armed.json" '
    select(.ok and .result.run.revision == $armed[0].revision and .result.stopBefore == "ticket"
      and .result.run.paused == false and .result.run.state == "waiting") | .result' >"$dir/ticket-recovered.json" || return 1
  cli admin workflows signal --run "$run" --event manual --message-id route --payload - --command-id "$(cat /proc/sys/kernel/random/uuid)" \
    <<<7 | jq -e '.ok and .result.disposition == "accepted"' || return 1
  for _ in {1..30}; do
    detail=$(cli admin workflows get "$run") || return 1
    if jq -e '.ok and .result.run.paused' <<<"$detail" >/dev/null; then break; fi
    sleep 1
  done
  jq -e 'select(.ok and .result.run.paused and .result.run.state == "ready" and .result.stopBefore == "ticket"
    and .result.stopTargetStarted == false) | .result' <<<"$detail" >"$dir/ticket-held.json" || return 1
  dash_json "/runwick/workflows/$run" '.component == "WorkflowRun" and .props.run.run.paused
    and .props.run.stopBefore == "ticket" and .props.steps.items == []' WorkflowRun run,steps || return 1
  # Only the original stock run has invoked CheckRelease so far. The two
  # peers share host.txt and the first run cannot advance without stock.
  [ "$(grep -Fxc 'Ticket started' "$dir/host.txt")" = 1 ] || return 1
  cli_control resume && wait_for_kind all || return 1
  cli admin workflows history "$run" | jq -e --slurpfile armed "$dir/ticket-armed.json" '
    select(.ok) | .result.items | sort_by(.resultingRevision) |
    select(map([.operation,.actorSubject,.effect]) == [["WorkflowPause","admin","stop_requested"],["WorkflowResume","admin","resumed"]]
      and .[0].commandId == $armed[0].commandId and .[0].resultingRevision == $armed[0].revision)
    ' >"$dir/ticket-history.json" || return 1
  cli admin audit list --target-kind workflow --target-id "$run" | jq -e --slurpfile history "$dir/ticket-history.json" '
    select(.ok) | [.result.items[] | select(.operation == "WorkflowPause" or .operation == "WorkflowResume")] |
    sort_by(.operation) | select(map([.operation,.commandId,.actorSubject,.details.effect])
      == ($history[0] | map([.operation,.commandId,.actorSubject,.effect])))' >"$dir/ticket-audit.json" || return 1
  finish_release || return 1
  cli admin workflows steps "$run" | jq -e 'select(.ok) | .result.items |
    select(map([.name,.attempts,.state]) == [["ticket",1,"succeeded"]])' >"$dir/ticket-steps.json" || return 1
  [ "$(grep -Fxc 'Ticket started' "$dir/host.txt")" = 2 ] || return 1
  echo "Named stop survived replacement, ticket ran once after Resume: $run"
}
