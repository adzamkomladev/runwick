"""Require the selected workflow proofs in a VSTest result: TRX, project, store."""
import argparse
import sys
import xml.etree.ElementTree as ET

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("path")
parser.add_argument("project")
parser.add_argument("store")
parser.add_argument("--first-proof-only", action="store_true", help="Scheduled SQLite host portability lane")
args = parser.parse_args()
path, project, store = args.path, args.project, args.store
if args.first_proof_only and (project, store) != ("Sqlite", "Sqlite"):
    parser.error("--first-proof-only requires the SQLite provider project")
results = ET.parse(path).findall(".//{*}UnitTestResult")
passed = [r.attrib["testName"] for r in results if r.get("outcome") == "Passed"]
if not passed:
    sys.exit(f"{store}/{project}: no workflow cases passed")
if project == store:
    for profile in ("default", "ahead", "buffered", "rated"):
        if not any("First_proof_charge_survives_a_killed_worker" in name and f'profile: "{profile}"' in name for name in passed):
            sys.exit(f"{store}: missing first proof ({profile})")
    if not args.first_proof_only:
        required = ["Every_operator_control_whose_reply_was_lost", "Compensation_runs_one_checkpointed_undo_per_registered_step",
                    "Comparison_aligns_only_steps_of_runs_matching_the_state_filter",
                    "Starting_a_run_before_the_comparison_sample_cannot_raise_coverage_above_one",
                    "Comparison_aligns_older_completions_outside_the_duration_sample"]
        if store == "Sqlite":
            required.extend(["Read_deadlines_interrupt_only_the_snapshot_that_registered_them",
                             "Read_deadline_between_statements_still_stops_the_next_query",
                             "Read_deadline_during_mapping_does_not_return_a_late_result"])
            for case in (
                "SqliteWorkflowStoreDataTests.Whole_run_projections_order_steps_by_ordinal_then_id_even_when_storage_order_differs",
                "SqliteWorkflowContractTests.A_run_holds_exactly_its_step_limit_and_the_next_step_call_is_refused_before_any_effect",
            ):
                name = f"Runwick.Sqlite.Tests.{case}"
                outcomes = [r.get("outcome") for r in results if r.get("testName") == name]
                if outcomes != ["Passed"]:
                    sys.exit(f"Sqlite: expected one pass for {case}, got {outcomes}")
        for case in required:
            if not any(case in name for name in passed):
                sys.exit(f"{store}: missing {case}")
        if store == "Redis":
            for transition in ("Start", "SaveStep", "Park", "Finish", "Control"):
                if not any("Each_workflow_transition_interrupted_after_each_write" in name
                           and f'transition: "wf.{transition}"' in name for name in passed):
                    sys.exit(f"Redis: missing interrupted transition ({transition})")
            if not any("Interrupted_continuation_moves_the_binding_and_unconsumed_message_once" in name for name in passed):
                sys.exit("Redis: missing interrupted continuation")
            for action in ("Fork", "EditAndRerun", "Resume", "Cancel", "Wake", "RetryStep", "SupplyResult", "Rerun", "Compensate"):
                case = ("Interrupted_branch_publishes_one_binding" if action in ("Fork", "EditAndRerun")
                        else "Interrupted_control_replays_one_decision")
                if not any(case in name and f'action: "Workflow{action}"' in name for name in passed):
                    sys.exit(f"Redis: missing interrupted operator action ({action})")
            for between in ("True", "False"):
                if not any("A_name_filtered_run_does_not_disappear" in name and f"betweenPages: {between}" in name for name in passed):
                    sys.exit(f"Redis: missing state-cell move (betweenPages: {between})")
            for early in ("True", "False"):
                if not any("Interrupted_signal_recovers_the_original_value" in name and f"early: {early}" in name for name in passed):
                    sys.exit(f"Redis: missing interrupted signal (early: {early})")
if project == "Contract":
    for race in ("A_signal_racing_a_park", "A_signal_racing_a_timeout",
                 "An_any_or_all_group_racing_its_members_and_its_park", "A_cancel_racing_a_step_save",
                 "A_pause_racing_a_timer", "Two_operators_on_one_revision", "A_start_command_replay"):
        expected = f"WorkflowRaceSweepContractTests.{race}(kind: {store})"
        if not any(name.endswith(expected) for name in passed):
            sys.exit(f"{store}: missing workflow race {race}")
    for policy in ("Skip", "RunOnce", "CatchUp"):
        if not any("Workflow_starts_follow_misfire_policy" in name and f"kind: {store}, policy: {policy}" in name for name in passed):
            sys.exit(f"{store}: missing workflow schedule policy {policy}")
if project == "Outbox":
    # The source-only tests always use a PostgreSQL destination. They cannot
    # stand in for the selected destination or its lost-acknowledgment proof.
    for source in ("Postgres", "Sqlite"):
        for case in ("A_start_staged_twice_with_a_lost_delivery_reply", "Outbox_retries_during_workflow_pruning"):
            if not any(case in name and f"kind: {source}, store: {store}" in name for name in passed):
                sys.exit(f"{store}: missing {case} from {source}")
if project in ("AspNetCore", "Cli", "Dashboard"):
    for case in ("Workflow_branches_replay_one_command_and_audit_once", "Workflow_repair_replays_and_audits_each_action",
                 "Workflow_group_progress_over_", "Workflow_period_comparison_over_", "Workflow_version_comparison_over_",
                 "Workflow_baseline_analysis_over_"):
        if not any(case in name and f"kind: {store}" in name for name in passed):
            sys.exit(f"{store}/{project}: missing {case}")
print(f"{store}/{project}: {len(passed)} passed of {len(results)} workflow cases")
