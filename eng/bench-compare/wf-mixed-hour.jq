# Independent check of the four-offer/s, two-step WF22 mixed development hour.
# jq -e --arg store sqlite -f eng/bench-compare/wf-mixed-hour.jq result.json
# This is not a sustained rate comparison or a reference-host qualification.
def integer: type == "number" and isfinite and floor == .;
def zeros($keys): . as $obj | all($keys[]; $obj[.] == 0);
def close_to($expected): type == "number" and isfinite and (. - $expected | fabs) < 1e-8;
def latency($n):
    .count == $n and ([.p50, .p95, .p99, .max] |
        all(.[]; type == "number" and isfinite and . >= 0) and . == sort);
# jq -e uses the last output. Consume the full stream so a later result
# cannot mask an earlier failure, even if the first value has the wrong type.
if (reduce inputs as $extra (true; false)) then . else error("expected one mixed-hour result") end |
.reconcile as $r | .safety as $s | .elapsedSeconds as $elapsed |
$r.measuredCompletedInWindow as $done | $r.completedInWindow as $window |
($store == "sqlite" or $store == "postgres" or $store == "redis")
and .store == $store and .scenario == "c" and .arm == "mixed"
and .rate == 4 and .steps == 2 and .slots == 4 and .producerCalls == 8
and .seconds == 3600 and .warmupSeconds == 30 and .bodyMs == 10
and .exitCode == 0 and .drained == true and $s.pass == true
and ($r | zeros(["earlyCalls", "refused", "unknown", "skippedInFlightCap", "remaining"]))
and $r.refusedByCode == {} and $r.unknownByType == {}
and ($r | (has("refusalSamples") | not) or .refusalSamples == [])
and $r.offered == 14400 and $r.accepted == 14400 and $r.completed == 14400
and $r.measuredOffers == 14280 and ($done | integer) and ($window | integer)
and ($r.offerToAcceptMs | latency(14400))
and ($r.measuredOfferToAcceptMs | latency(14280))
and ($r.offerToCompletionMs | latency(14280))
and $done * 100 >= 99 * 14280 and $done <= 14280
and $window >= $done and $window <= $done + 120
and ($r.measuredCompletedInWindowPct | type == "number" and
     (. - 100 * $done / 14280 | fabs) <= 0.00051)
and (.elapsedSeconds | type == "number" and isfinite and . >= 3599.75)
and (.completionsPerSec | close_to(14400 / ([3600, $elapsed] | max)))
and (.windowCompletionsPerSec | close_to($window / 3600))
and (.scheduledOutstandingPerSecond | . as $series | type == "array" and length == 3600
     and .[-1] == 14400 - $window
     and all(to_entries[]; (.value | integer) and .value >= 0 and
             .value <= 4 + (if .key == 0 then 0 else $series[.key-1] end)))
and $s.expectedCompleted == 7200 and $s.observedCompleted == 7200
and $s.storeCompleted == 7200 and $s.runStates == {"completed":7200}
and $s.ordinaryJobsAccepted == 7200 and $s.ordinaryJobsFinished == 7200
and $s.ordinaryBodiesReturned == 7200 and $s.ordinaryReturnSamples == []
and $s.sampledRuns == 20
and ((.counters | has("authorityLost") | not) or .counters.authorityLost == 0)
and ($s.activationJobsLive | zeros(["pending", "scheduled", "reserved", "running"]))
and ($s | zeros(["authorityLost", "ordinaryReturnMismatches", "invalidJobExecutions",
     "acceptedJobIdsMissing", "unexpectedOrRepeatedJobIds", "acceptedWorkflowIdsMissing",
     "unexpectedOrRepeatedWorkflowIds", "stuckEligibleRuns", "orphanActivations",
     "lostCommittedEffects", "sampledRunsShort", "acceptedNeverCompleted",
     "doubleResolutions", "stepBodiesReexecuted", "completionSeenTwice"]))
and $s.committedSteps == 14400 and .counters["step.attempts:succeeded"] == 14400
and .counters["step.resolutions:succeeded"] == 14400
