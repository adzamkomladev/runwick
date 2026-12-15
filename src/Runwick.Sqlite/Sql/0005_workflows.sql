-- 0005_workflows (schema revision 5; 24 §15). Durable workflow tables only, the twins of PostgreSQL 0002_workflows: no job data
-- is rewritten, so a revision-4 store upgrades in place. No foreign keys to the job tables; each workflow command checks its links.
-- UUIDs are 16-byte big-endian BLOBs, instants epoch milliseconds, lists and copied rows JSON text (20 §3).

CREATE TABLE runwick_wf_runs (
    run_id             BLOB    NOT NULL CHECK (length(run_id) = 16),
    application        TEXT    NOT NULL,
    name               TEXT    NOT NULL,
    version            INTEGER NOT NULL CHECK (version >= 1),
    queue              TEXT    NOT NULL,
    business_id        TEXT    NOT NULL,
    state              TEXT    NOT NULL CHECK (state IN ('ready', 'running', 'waiting', 'completed', 'failed', 'needs_attention', 'cancelled', 'timed_out', 'continued')),
    revision           INTEGER NOT NULL,
    activation_seq     INTEGER NOT NULL,
    owner_attempt      BLOB,
    owner_job          BLOB,
    activation_job     BLOB,
    input              BLOB    NOT NULL,
    result             BLOB,
    error_code         TEXT,
    error_message      TEXT,
    created_at         INTEGER NOT NULL,
    updated_at         INTEGER NOT NULL,
    completed_at       INTEGER,
    deadline_at        INTEGER,
    abandon_reason     TEXT    CHECK (abandon_reason IS NULL OR abandon_reason IN ('cancelled', 'timed_out')),
    cleanup_state      TEXT    CHECK (cleanup_state IS NULL OR cleanup_state IN ('completed', 'failed')),
    cleanup_error      TEXT,
    parent_run_id      BLOB,
    parent_wait_id     TEXT,
    predecessor_run_id BLOB,
    successor_run_id   BLOB,
    chain_depth        INTEGER NOT NULL,
    generation         INTEGER NOT NULL,
    paused_at          INTEGER,
    source_run_id      BLOB,
    source_kind        TEXT    CHECK (source_kind IS NULL OR source_kind IN ('fork', 'edit')),
    source_step_id     TEXT,
    compensation_state TEXT    CHECK (compensation_state IS NULL OR compensation_state IN ('requested', 'completed', 'failed')),
    compensation_steps TEXT    CHECK (compensation_steps IS NULL OR json_type(compensation_steps) = 'array'),
    compensation_error TEXT,
    prior_state        TEXT,
    detail_expired_at  INTEGER,
    trace_parent       TEXT,
    woke_waits         TEXT,
    detail_purge_at    INTEGER,
    attr_attempt       BLOB,    -- the attempt and capture number of the attribute snapshot last written by a step checkpoint (24 §15.2)
    attr_seq           INTEGER,
    CONSTRAINT wf_runs_pk PRIMARY KEY (run_id)
) STRICT, WITHOUT ROWID;

CREATE TABLE runwick_wf_bindings (
    application  TEXT    NOT NULL,
    name         TEXT    NOT NULL,
    business_id  TEXT    NOT NULL,
    run_id       BLOB    NOT NULL,
    input_digest BLOB    NOT NULL CHECK (length(input_digest) = 32),
    created_at   INTEGER NOT NULL,
    CONSTRAINT wf_bindings_pk PRIMARY KEY (application, name, business_id)
) STRICT, WITHOUT ROWID;

-- Start receipts (24 §14.1): a management start's command ID, bound to the request it named. Kept like the bindings.
CREATE TABLE runwick_wf_start_commands (
    application  TEXT    NOT NULL,
    command_id   BLOB    NOT NULL,
    name         TEXT    NOT NULL,
    business_id  TEXT    NOT NULL,
    input_digest BLOB    NOT NULL CHECK (length(input_digest) = 32),
    created_at   INTEGER NOT NULL,
    CONSTRAINT wf_start_commands_pk PRIMARY KEY (application, command_id)
) STRICT, WITHOUT ROWID;

CREATE TABLE runwick_wf_steps (
    run_id        BLOB    NOT NULL,
    step_id       TEXT    NOT NULL,
    ordinal       INTEGER NOT NULL,
    kind          TEXT    NOT NULL,
    name          TEXT    NOT NULL,
    key           TEXT,
    occurrence    INTEGER NOT NULL,
    digest        BLOB    NOT NULL CHECK (length(digest) = 32),
    state         TEXT    NOT NULL CHECK (state IN ('succeeded', 'failed', 'pending')),
    result        BLOB,
    error_code    TEXT,
    error_message TEXT,
    attempts      INTEGER NOT NULL,
    generation    INTEGER NOT NULL,
    created_at    INTEGER NOT NULL,
    completed_at  INTEGER NOT NULL,
    result_type   TEXT,
    depends_on    TEXT,
    inherited_from BLOB,
    -- Store checkpoint rows in page order. A retry still targets the same
    -- logical step even if its proposed ordinal differs.
    CONSTRAINT wf_steps_pk PRIMARY KEY (run_id, ordinal, step_id),
    CONSTRAINT wf_steps_identity UNIQUE (run_id, step_id)
) STRICT, WITHOUT ROWID;

CREATE TABLE runwick_wf_step_attempts (
    run_id     BLOB    NOT NULL,
    step_id    TEXT    NOT NULL,
    attempt    INTEGER NOT NULL,
    started_at INTEGER NOT NULL,
    ended_at   INTEGER NOT NULL,
    outcome    TEXT    NOT NULL CHECK (outcome IN ('succeeded', 'failed', 'retry', 'exception')),
    error_code TEXT,
    usage      TEXT,
    CONSTRAINT wf_step_attempts_pk PRIMARY KEY (run_id, started_at, step_id, attempt),
    CONSTRAINT wf_step_attempts_identity UNIQUE (run_id, step_id, attempt)
) STRICT, WITHOUT ROWID;

CREATE TABLE runwick_wf_waits (
    run_id         BLOB    NOT NULL,
    wait_id        TEXT    NOT NULL,
    kind           TEXT    NOT NULL CHECK (kind IN ('event', 'read', 'sleep', 'retry', 'any', 'all', 'member', 'job', 'workflow')),
    event_name     TEXT,
    due_at         INTEGER,
    state          TEXT    NOT NULL CHECK (state IN ('open', 'resolved', 'timed_out', 'retired')),
    message_id     TEXT,
    correlation_id TEXT,
    group_id       TEXT,
    child_id       BLOB,
    result         BLOB,
    error_code     TEXT,
    error_message  TEXT,
    created_at     INTEGER NOT NULL,
    resolved_at    INTEGER,
    event_type     TEXT,
    depends_on     TEXT,
    digest         BLOB,
    replay_scope   TEXT,
    timer_job      BLOB,
    CONSTRAINT wf_waits_pk PRIMARY KEY (run_id, wait_id)
) STRICT, WITHOUT ROWID;

CREATE TABLE runwick_wf_inbox (
    run_id           BLOB    NOT NULL,
    seq              INTEGER NOT NULL,
    message_id       TEXT    NOT NULL,
    event_name       TEXT    NOT NULL,
    correlation_id   TEXT,
    payload          BLOB    NOT NULL,
    accepted_at      INTEGER NOT NULL,
    consumed_by_wait TEXT,
    CONSTRAINT wf_inbox_pk PRIMARY KEY (run_id, seq),
    CONSTRAINT wf_inbox_message_uq UNIQUE (run_id, message_id)
) STRICT, WITHOUT ROWID;

CREATE TABLE runwick_wf_attributes (
    run_id BLOB NOT NULL,
    name   TEXT NOT NULL,
    value  TEXT NOT NULL,
    CONSTRAINT wf_attributes_pk PRIMARY KEY (run_id, name)
) STRICT, WITHOUT ROWID;

-- Attribute filters (decision 13): a filter reads by name and value, never scans runs.
CREATE INDEX runwick_wf_attributes_value ON runwick_wf_attributes (name, value, run_id);

-- Superseded history (24 §13): a step or wait row replaced by an operator retry, supplied result or rerun, kept whole as JSON.
CREATE TABLE runwick_wf_superseded (
    run_id        BLOB    NOT NULL,
    command_id    BLOB    NOT NULL,
    record_kind   TEXT    NOT NULL CHECK (record_kind IN ('step', 'wait')),
    record_id     TEXT    NOT NULL,
    generation    INTEGER NOT NULL,
    data          TEXT    NOT NULL CHECK (json_type(data) = 'object'),
    superseded_at INTEGER NOT NULL,
    CONSTRAINT wf_superseded_pk PRIMARY KEY (run_id, command_id, record_kind, record_id)
) STRICT, WITHOUT ROWID;

-- Operator command history (24 §13): one row per applied command on a run, written with its effect and receipt.
CREATE TABLE runwick_wf_history (
    run_id             BLOB    NOT NULL,
    command_id         BLOB    NOT NULL,
    operation          TEXT    NOT NULL,
    actor_subject      TEXT    NOT NULL,
    actor_display      TEXT,
    actor_scheme       TEXT    NOT NULL,
    reason             TEXT,
    expected_revision  INTEGER NOT NULL,
    resulting_revision INTEGER NOT NULL,
    generation         INTEGER NOT NULL,
    details            TEXT    NOT NULL CHECK (json_type(details) = 'object'),
    occurred_at        INTEGER NOT NULL,
    CONSTRAINT wf_history_pk PRIMARY KEY (run_id, command_id)
) STRICT, WITHOUT ROWID;

-- Unfinished child jobs (24 §9): one row per child job a parked run waits for, deleted when the recovery pass delivers its outcome.
CREATE TABLE runwick_wf_child_jobs (
    application TEXT    NOT NULL,
    job_id      BLOB    NOT NULL,
    run_id      BLOB    NOT NULL,
    wait_id     TEXT    NOT NULL,
    created_at  INTEGER NOT NULL,
    CONSTRAINT wf_child_jobs_pk PRIMARY KEY (application, job_id)
) STRICT, WITHOUT ROWID;

-- Management reads (24 §17): lists page newest first within an application; retention finds finished runs whose detail is still kept.
CREATE INDEX runwick_wf_runs_list ON runwick_wf_runs (application, created_at, run_id);
-- Keep the grouping expression in order and its source columns in the index.
-- Otherwise SQLite still visits the run (including large inputs) for each row.
CREATE INDEX runwick_wf_runs_stats ON runwick_wf_runs
    (application, name, version, queue, coalesce(prior_state, state), error_code, created_at, prior_state, state);

-- Claimed activations (24 §19.4): eligible and claimed store times, so queue delay is stored rather than inferred.
CREATE TABLE runwick_wf_activations (
    run_id      BLOB    NOT NULL,
    seq         INTEGER NOT NULL,
    eligible_at INTEGER NOT NULL,
    claimed_at  INTEGER NOT NULL,
    reason      TEXT    NOT NULL CHECK (reason IN ('start', 'wake', 'timer')),
    wait_id     TEXT,
    CONSTRAINT wf_activations_pk PRIMARY KEY (run_id, seq)
) STRICT, WITHOUT ROWID;

-- Workflow gauges (24 §19.2): active runs and open due waits only, never finished history.
CREATE INDEX runwick_wf_runs_active ON runwick_wf_runs (application, queue, state, updated_at) WHERE state IN ('ready', 'running', 'waiting', 'needs_attention');
CREATE INDEX runwick_wf_waits_due ON runwick_wf_waits (due_at, run_id, wait_id) WHERE state = 'open' AND due_at IS NOT NULL AND kind <> 'member';
CREATE INDEX runwick_wf_runs_expiry ON runwick_wf_runs (application, completed_at, run_id) WHERE detail_expired_at IS NULL AND completed_at IS NOT NULL;
CREATE INDEX runwick_wf_runs_purge ON runwick_wf_runs (application, detail_purge_at, run_id) WHERE detail_purge_at IS NOT NULL;

-- Recovery (24 §11): the sweep pages active runs by run ID and due deadlines come from their own index, so a pass never walks
-- finished history; a chain's members are found by business ID (message deduplication across continuations, 24 §9).
CREATE INDEX runwick_wf_runs_sweep ON runwick_wf_runs (application, run_id) WHERE state IN ('ready', 'running', 'waiting', 'needs_attention');
CREATE INDEX runwick_wf_runs_deadline ON runwick_wf_runs (application, deadline_at)
    WHERE abandon_reason IS NULL AND deadline_at IS NOT NULL AND state IN ('ready', 'running', 'waiting', 'needs_attention');
CREATE INDEX runwick_wf_runs_business ON runwick_wf_runs (application, name, business_id);
-- Replay reads a consumed message by the wait that consumed it (24 §2.2): one index probe per wait, never a scan of the run's inbox.
CREATE INDEX runwick_wf_inbox_consumed ON runwick_wf_inbox (run_id, consumed_by_wait) WHERE consumed_by_wait IS NOT NULL;
CREATE INDEX runwick_wf_inbox_pending ON runwick_wf_inbox (run_id, seq) WHERE consumed_by_wait IS NULL;

-- Management pages (24 §17.2, PLAN-04): steps use their primary key, history uses this index.
CREATE INDEX runwick_wf_history_page ON runwick_wf_history (run_id, resulting_revision, command_id);

-- Workflow commands and disclosures are management audit rows (24 §17.3). SQLite cannot alter a CHECK, so the table is rebuilt with
-- the new operations and the target kind 'workflow'; rows, audit IDs and the AUTOINCREMENT sequence carry over.
CREATE TABLE runwick_management_audit_next (
    audit_id           INTEGER PRIMARY KEY AUTOINCREMENT,
    application        TEXT    NOT NULL,
    command_id         BLOB    NOT NULL CHECK (length(command_id) = 16),
    operation          TEXT    NOT NULL CHECK (operation IN ('Cancel', 'ManualRetry', 'RerunSucceeded', 'SetQueueState', 'EditScopePolicy',
        'EditRatePolicy', 'ActivateCapabilities', 'SetScheduleState', 'UpdateSchedule', 'TriggerSchedule', 'ResolveCatchUp', 'RevalidateSchedule',
        'RecordScheduleEvaluationFailure', 'SetPoolOverride', 'RevealPayload', 'RevealError', 'EditRetentionPolicy', 'RetentionSummary',
        'Dispatch', 'WorkflowPause', 'WorkflowResume', 'WorkflowCancel', 'WorkflowRetryStep', 'WorkflowSupplyResult', 'WorkflowRerun',
        'WorkflowFork', 'WorkflowEditAndRerun', 'WorkflowCompensate', 'WorkflowWake')),
    target_kind        TEXT    NOT NULL CHECK (target_kind IN ('job', 'queue', 'scope', 'rate_scope', 'application', 'schedule', 'pool', 'attempt', 'workflow')),
    target_id          TEXT    NOT NULL CHECK (length(CAST(target_id AS BLOB)) BETWEEN 1 AND 1024),
    actor_subject      TEXT    NOT NULL CHECK (length(CAST(actor_subject AS BLOB)) BETWEEN 1 AND 256),
    actor_display      TEXT    CHECK (actor_display IS NULL OR length(CAST(actor_display AS BLOB)) <= 256),
    actor_scheme       TEXT    NOT NULL CHECK (actor_scheme GLOB '[A-Za-z0-9]*' AND actor_scheme NOT GLOB '*[^A-Za-z0-9._:-]*' AND length(actor_scheme) <= 64),
    reason             TEXT    CHECK (reason IS NULL OR length(CAST(reason AS BLOB)) <= 512),
    expected_revision  INTEGER,
    resulting_revision INTEGER,
    details            TEXT    NOT NULL DEFAULT '{}' CHECK (json_type(details) = 'object' AND length(CAST(details AS BLOB)) <= 4096),
    occurred_at        INTEGER NOT NULL,
    CONSTRAINT management_audit_command_uq UNIQUE (application, command_id, target_kind, target_id)
) STRICT;

INSERT INTO runwick_management_audit_next SELECT * FROM runwick_management_audit;
-- The AUTOINCREMENT high-water mark carries over even when the newest (or every) row was deleted: audit IDs are never reused.
UPDATE sqlite_sequence SET seq = max(seq, coalesce((SELECT seq FROM sqlite_sequence WHERE name = 'runwick_management_audit'), 0))
WHERE name = 'runwick_management_audit_next';
INSERT INTO sqlite_sequence (name, seq)
SELECT 'runwick_management_audit_next', seq FROM sqlite_sequence
WHERE name = 'runwick_management_audit' AND NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'runwick_management_audit_next');
DROP TABLE runwick_management_audit;
ALTER TABLE runwick_management_audit_next RENAME TO runwick_management_audit;
CREATE INDEX runwick_management_audit_target ON runwick_management_audit (application, target_kind, target_id, audit_id);
CREATE INDEX runwick_management_audit_list ON runwick_management_audit (application, audit_id);
