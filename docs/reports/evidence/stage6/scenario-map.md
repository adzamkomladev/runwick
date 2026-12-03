# Plan scenarios and where each is checked (Stage 6, step 5)

| Scenario | Checked by | Gap |
|---|---|---|
| Producer retry after a lost reply | `A_lost_reply_is_resolved_by_the_receipt_with_every_outcome`, `Replay_after_a_lost_reply_carries_each_jobs_own_payload`, `Lost_reply_in_process_is_outcome_unknown_and_retry_replays` (contract and store suites); the recoverable matrix drops 5% of replies and resends with the same operation ID on all three stores (no operation made two jobs) | none |
| Interruption mid-transaction or mid-script | Redis failure injection at each of 20 write points of a dispatch and a lean claim (`RedisContractIndexTests`), kill-9 in every interrupted state (Redis suite), drain-cutoff interrupts (Postgres and Core suites); the steady-kills and recoverable runs SIGKILL real workers on every store | none |
| Stale finish after reassignment | `Late_commands_from_an_expired_owner_are_stale`, `Waiting_jobs_of_a_dead_worker_are_recovered_and_never_start_once_fenced` (contract suite); steady-kills: every rerun traced to a kill | none |
| Delayed wake | `A_delayed_wake_held_up_by_a_busy_background_lane_is_sent_once_the_lane_frees`, `With_every_wake_dropped_polling_finds_work_controls_and_recovery`, `A_failed_post_commit_wake_leaves_the_dispatch_and_receipt_durable` | none |
| Mixed outcomes | `Mixed_outcomes_in_one_batch_follow_the_finish_precedence_table`, `Mixed_outcomes_lost_replies_and_lost_marks_in_one_claim_leave_one_job_and_one_receipt_per_message` | none |
| Retention and management traffic during drain | Contract cleanup tests (`Cleanup_failure_after_timely_success_is_recorded_as_success`, retention contract tests); Redis F4 runs with dashboard viewers and cleanup beside a drain (no measurable cost); SQLite Q6 side load | no kill run combines retention with the worker kills on every store (left as is; stated in the report) |
| Lease margin | `A_pre_start_renew_without_invocation_margin_settles_as_interrupted_at_the_drain_cutoff`, `A_waited_job_is_admitted_on_the_margin_decision_of_its_pre_start_renew`; the recoverable runs show held jobs return about one lease (60 s) after a kill | none |
| Late replay | `A_replay_after_a_lost_direct_reply_matches_the_committed_claim`, `A_replay_after_a_lost_bulk_reply_gives_the_same_items`, `Receipts_written_at_revision_29_replay_after_the_upgrade_to_30` | none |
| Convergence | steady-kills and recoverable reconcile accepted jobs against store state and ledger after every run (all accepted succeed, no unfinished job without a receipt, every rerun explained by a kill); the transactional run reconciles application rows, outbox messages and jobs | none |

No new tests were needed for this table.
