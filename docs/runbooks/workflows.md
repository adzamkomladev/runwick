# Runbook: workflow alerts

Normative rules: [spec 24 §19](../spec/24-workflows.md) (what is measured) and [spec 18 §9](../spec/18-telemetry.md) (the shipped alerts). The alert rules are in `ops/prometheus/runwick-alerts.yml`; the matching panels are the **Workflows** row of `ops/grafana/runwick-overview.json`.

All four workflow alerts read application-wide numbers, so they need one process with `CollectApplicationMetrics = true` (normally the management host). If `RunwickCollectorStale` is firing, fix that first: without a fresh snapshot the workflow gauges report nothing, and these alerts cannot fire.

None of them fires for a quiet queue or for a run that is sleeping on purpose. A run that waits a week for a timer or an event is `waiting`; no alert reads that state.

Thresholds are starting points. Tune them to your workload.

## A start or signal was refused

Check the result code before retrying. These cases need different responses:

- `local_capacity_exceeded` means the producer did not submit the command.
  Management writes report `busy` when they cannot get a local slot.
  Starts, signals and cancellation share local slots with ordinary dispatch.
  Reduce concurrent submissions and check store call times before increasing
  `MaxConcurrentCalls`. Retry with backoff and the same business or message ID.
- `inbox_full` means the run already has 256 unconsumed messages. Check its
  open waits and the event name and correlation ID. A signal matching a live
  wait can still wake the run. Retry the refused message with the same ID
  after consumption frees a slot.
- `duplicate` means the message ID was already accepted. Do not generate
  another ID to force the same delivery.

An unknown commit outcome is different: reconcile the original run, message
or command ID before repeating any external effect.

## A restart preview reports `correlated_request_before_cut`

The proposed restart keeps earlier steps but discards a wait for a specific
reply. The history cannot tell which earlier step sent the request. Check
the external request and its response before choosing another step.

- If the reply is still outstanding, finish the existing wait on the original
  run using its correlation ID.
- If the reply was consumed, preview an in-place rerun **after** the response
  and verify it is absent from the fresh-input list. A fork drops every wait.
- If the request itself must be issued again, reconcile its original effect
  first. The new request needs a fresh correlation ID so late replies cannot
  satisfy it.

<a id="overdue"></a>
## RunwickWorkflowOverdue

**What it means.** Some waits on this queue are more than a minute past their due time, and the run is still `waiting`. Something should have woken them (a timer, a deadline) and did not.

**Check.**

1. Are workers running for this queue? The scheduler and recovery loops fire timers; a host with no worker role fires nothing.
2. Log event **1802 WorkflowWakeStalled** names the queue and the number of overdue waits. Event **1806 WorkflowRecovered** shows the recovery pass repairing runs.
3. List the runs: `runwick workflows list --queue <queue> --state waiting`, then open one with `runwick workflows get <id>` and look at its open waits' due times.

**Fix.** Start or scale workers for the queue. To wake one run now: `runwick workflows wake <id>`.

<a id="attention"></a>
## RunwickWorkflowAttentionGrowing

**What it means.** More runs on this queue need an operator than an hour ago. A run goes to `needs_attention` on a replay mismatch (code changed under a running workflow), an unsupported version, or a failure the workflow asks a person to handle.

**Check.**

1. Group by cause: `runwick workflows stats --queue <queue> --state needs_attention` shows the attention codes.
2. Log event **1801 WorkflowReplayMismatch** names each run and workflow; a burst right after a deploy means the deploy changed a workflow's step order. `runwick_workflow_replay_mismatches_total` on the dashboard shows the same.

**Fix.** For a mismatch, deploy a new workflow version instead of editing the old one, then `rerun` or `fork` the affected runs. For other codes, follow the run's error and use `retry`, `supply-result` or `cancel`.

<a id="cleanup"></a>
## RunwickWorkflowCleanupFailing

**What it means.** A run finished, but its cleanup (the workflow's `finally` work) failed. The run's outcome stands; the cleanup's side effects may be incomplete.

**Check.** Log event **1804 WorkflowCleanupFailed** names the run and workflow. `runwick workflows get <id>` shows the cleanup error.

**Fix.** Repair the side effect by hand or with a job. Cleanup is not retried automatically.

<a id="no-worker"></a>
## RunwickWorkflowNoCapableWorker

**What it means.** A run on this queue has been `ready` for ten minutes and no worker claimed it. Usually no running worker registers this workflow (or this version of it), or the queue is paused.

**Check.**

1. Is the queue paused? `runwick queues list` (the paused column).
2. Do the workers register the workflow and version? Recovery decisions with reason `version_unsupported` (dashboard panel *Replay mismatches and unsupported versions*) mean a worker saw the run and could not run its version.
3. Is the activation backlog simply large? Compare `runwick_queue_due` for the queue.

**Fix.** Deploy a worker that registers the workflow version, resume the queue, or add capacity.
