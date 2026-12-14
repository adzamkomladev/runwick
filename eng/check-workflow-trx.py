"""Require the selected workflow proofs in a VSTest result: TRX, project, store."""
import sys
import xml.etree.ElementTree as ET

path, project, store = sys.argv[1:]
results = ET.parse(path).findall(".//{*}UnitTestResult")
passed = [r.attrib["testName"] for r in results if r.get("outcome") == "Passed"]
if not passed:
    sys.exit(f"{store}/{project}: no workflow cases passed")
if project == store:
    for profile in ("default", "ahead", "buffered", "rated"):
        if not any("First_proof_charge_survives_a_killed_worker" in name and f'profile: "{profile}"' in name for name in passed):
            sys.exit(f"{store}: missing first proof ({profile})")
if project == "Contract":
    for policy in ("Skip", "RunOnce", "CatchUp"):
        if not any("Workflow_starts_follow_misfire_policy" in name and f"kind: {store}, policy: {policy}" in name for name in passed):
            sys.exit(f"{store}: missing workflow schedule policy {policy}")
if project == "Outbox":
    # The source-only tests always use a PostgreSQL destination. They cannot
    # stand in for the selected destination or its lost-acknowledgment proof.
    for source in ("Postgres", "Sqlite"):
        if not any("A_start_staged_twice_with_a_lost_delivery_reply" in name
                   and f"kind: {source}, store: {store}" in name for name in passed):
            sys.exit(f"{store}: missing workflow outbox delivery from {source}")
if project in ("AspNetCore", "Cli", "Dashboard"):
    if not any("Workflow_branches_replay_one_command_and_audit_once" in name
               and f"kind: {store}" in name for name in passed):
        sys.exit(f"{store}/{project}: missing workflow branch replay")
print(f"{store}/{project}: {len(passed)} passed of {len(results)} workflow cases")
