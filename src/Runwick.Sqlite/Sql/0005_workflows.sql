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

CREATE TABLE runwick_wf_steps (
    run_id        BLOB    NOT NULL,
    step_id       TEXT    NOT NULL,
    ordinal       INTEGER NOT NULL,
    kind          TEXT    NOT NULL,
    name          TEXT    NOT NULL,
    key           TEXT,
    occurrence    INTEGER NOT NULL,
    digest        BLOB    NOT NULL CHECK (length(digest) = 32),
    state         TEXT    NOT NULL CHECK (state IN ('succeeded', 'failed')),
    result        BLOB,
    error_code    TEXT,
    error_message TEXT,
    attempts      INTEGER NOT NULL,
    generation    INTEGER NOT NULL,
    created_at    INTEGER NOT NULL,
    completed_at  INTEGER NOT NULL,
    CONSTRAINT wf_steps_pk PRIMARY KEY (run_id, step_id)
) STRICT, WITHOUT ROWID;

CREATE TABLE runwick_wf_step_attempts (
    run_id     BLOB    NOT NULL,
    step_id    TEXT    NOT NULL,
    attempt    INTEGER NOT NULL,
    started_at INTEGER NOT NULL,
    ended_at   INTEGER NOT NULL,
    outcome    TEXT    NOT NULL CHECK (outcome IN ('succeeded', 'failed', 'retry', 'exception')),
    error_code TEXT,
    CONSTRAINT wf_step_attempts_pk PRIMARY KEY (run_id, step_id, attempt)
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
