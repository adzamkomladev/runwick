# Validate the frozen worker ledger independently of the final safety flag.
def positive: type == "number" and isfinite and . > 0;
def count: positive and floor == .;
def utc: sub("\\.[0-9]+"; "") | sub("\\+00:00$"; "Z") | fromdateiso8601;
# Only the separately slurped epoch ledger may contain multiple records.
# Otherwise jq -e would let a later passing result mask an earlier failure.
if (reduce inputs as $extra (true; false)) then . else error("expected one soak result") end |
($seconds == 86400) as $full |
(if $full then 1000 else 12 end) as $k |
(if $full then 900 else 30 end) as $period |
($ledger | length) as $n |
($full or $seconds == 60)
and .store == $store and .scenario == "soak" and .exitCode == 0 and .safety.pass == true
and .requestedSeconds == $seconds and .slots == 4 and .checkpoints == $k
and (.args | contains("--seconds \($seconds) --epoch-s \($period) --slots 4 --body-ms 10 --checkpoints \($k) --pairs-per-s 1 --out "))
and (.elapsedSeconds | positive) and .elapsedSeconds >= $seconds and .safety.liveActivations == 0
# Elapsed time alone cannot prove all 96 restart drills ran: accumulated
# cleanup overruns can consume a whole period. Quick runs are smoke checks.
and .epochs == $ledger and (if $full then $n == 96 else $n >= 1 end)
and ($ledger | map(.canary) | unique | length) == $n
and all(range($n); . as $i |
  (if $i == 0 then 0 else $ledger[$i-1].elapsedSeconds end) as $prior |
  $ledger[$i] |
  .epoch == $i + 1 and (.canary | type == "string" and test("^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$"))
  and (.startedUtc | utc) > (if $i == 0 then 0 else ($ledger[$i-1].startedUtc | utc) end)
  # A fresh worker pair starts each period. The last period may be
  # shorter, and setup/cleanup can overrun the target by the 10 min budget.
  and (.elapsedSeconds | positive) and .elapsedSeconds > $prior and $prior < $seconds
  and .elapsedSeconds >= ([$prior + $period, $seconds] | min)
  and .elapsedSeconds <= ([$prior + $period, $seconds] | min) + 600
  and (((.startedUtc | utc) - ($ledger[0].startedUtc | utc) - $prior) | fabs) <= 5
  and .staleRefused == true and .attempts == $k + 3
  and .prefixBodies == $k and .disconnectedCheckpointSpans == 0 and .replayedPrefixBodies == 0
  and (.pairs | count) and .pairs <= $period and .ordinaryBodies == .pairs and .workflowBodies == 2 * .pairs and .reexecuted == 0
  and (.workerRssMiB | positive) and (.cleanupRows == 0 or (.cleanupRows | count))
  and (has("pendingJob") or has("pendingWorkflow") | not)
  and (.cleanupSkippedLocked == 0 or (.cleanupSkippedLocked | count))
  and .cleanupSkippedLocked <= 5 * .cleanupBatches
  and .cleanupBatches == ((.pairs / 20 | floor) + 1) and .checkpointSpans == .workflowBodies + 1)
and .completedPairs == ([$ledger[].pairs] | add)
and .safety.storeCompleted == .completedPairs + $n and .counters.started == .safety.storeCompleted
and .counters["signals:accepted"] == $n and .counters["signals:duplicate"] == $n
and .counters["interventions:applied"] == 2 * $n and .counters["interventions:refused"] == $n
and $ledger[-1].elapsedSeconds >= $seconds and $ledger[-1].elapsedSeconds <= .elapsedSeconds
and .fullProfile == $full and ($full == false or (.firstDetailExpired == true and .firstRemainingRecords == 0))
