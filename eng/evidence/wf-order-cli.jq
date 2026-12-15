# One clean consumer order before any WF43 branch or repair. Use jq -se.
def original:
  .runId == $run and .name == "order.fulfil" and .version == 1
  and .generation == 1 and .state == "completed" and .queue == "default";

def population:
  .runs == 1 and .states == {"completed":1} and .live == 0
  and .completionRate == 1 and .attentionCodes == {}
  and .sampled == 1 and .coverage == 1 and .durations == 1
  and .durationP95Ms == null;

length == 1 and (.[0] |
  .command == ("workflows " + (if $check == "viewer" then "list" else $check end))
  and (if $check == "viewer" then
    .ok == false and .error.code == "forbidden" and .result == null
    and .revisions == {} and .nextActions == [] and (tostring | contains($run) | not)
  else
    .ok == true and (.result |
      if $check == "list" then
        (.items | length) == 1 and (.items[0] | original)
      elif $check == "get" then
        (.run | original) and .attributes.tenant == "acme"
      elif $check == "stats" then
        .total == 1 and [.cells[] | [.name,.version,.queue,.state,.runs]] ==
          [["order.fulfil",1,"default","completed",1]]
      elif $check == "compare" then
        .name == "order.fulfil" and (.a | population) and (.b | population)
        and .completionRateDelta == 0
        and ([.steps[] | [.kind,.name,.aRuns,.bRuns,.change]] | sort) ==
          [["step","charge",1,1,"same"],["step","ship",1,1,"same"]]
      elif $check == "analyze" then
        .runId == $run and .generation == 1 and .provisional == false
        and (.criticalPath | type == "array" and length > 0)
      else false end)
  end))
