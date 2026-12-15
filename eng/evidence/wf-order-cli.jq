# One clean consumer order before any WF43 branch or repair. Use jq -se.
def original($state; $paused):
  .runId == $run and .name == "order.fulfil" and .version == 1
  and .generation == 1 and .state == $state and .paused == $paused
  and .queue == "default" and .detailExpired == false;

def checkpoints:
  .next == null and (.items | type == "array")
  and all(.items[]; .kind == "step" and .state == "succeeded" and .generation == 1
      and .hasResult == true and .inherited == false and (.stepId | test("^[0-9a-f]{64}$")))
  and ([.items[].stepId] | unique | length) == (.items | length)
  and ([.items[] | select(.name == "charge")] as $charges |
    ($charges | length) == 1 and ($charges[0] | .keyed == false and .attempts == 1 and .dependsOn == [])
    and (if $check == "recovered" then (.items | length) == 1
         else (.items | length) == 3 and
           ([.items[] | select(.name == "ship") | [.keyed,.attempts,.dependsOn]] | sort)
           == [[true,1,[$charges[0].stepId]],[true,2,[$charges[0].stepId]]]
         end));

def population:
  .runs == 1 and .states == {"completed":1} and .live == 0
  and .completionRate == 1 and .attentionCodes == {}
  and .sampled == 1 and .coverage == 1 and .durations == 1
  and .durationP95Ms == null;

length == 1 and (.[0] |
  .command == ("workflows " + ({"viewer":"list","held":"get","recovered":"steps"}[$check] // $check))
  and (if $check == "viewer" then
    .ok == false and .error.code == "forbidden" and .result == null
    and .revisions == {} and .nextActions == [] and (tostring | contains($run) | not)
  else
    .ok == true and (.result |
      if $check == "list" then
        (.items | length) == 1 and (.items[0] | original("completed"; false))
      elif $check == "get" then
        (.run | original("completed"; false)) and .attributes.tenant == "acme"
      elif $check == "held" then
        (.run | original("ready"; true)) and .attributes.tenant == "acme"
        and .steps == 1 and .failedSteps == 0 and .openWaits == []
        and .hasResult == false and .hasError == false
      elif $check == "recovered" or $check == "steps" then
        checkpoints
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
