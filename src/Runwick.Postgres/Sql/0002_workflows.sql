-- 0002_workflows (schema revision 34; 24 §5). Durable workflow tables only: no job data is rewritten, so a revision-33
-- store upgrades in place. No foreign keys (v0.3.0 rule); each workflow command checks its own links.

CREATE TABLE runwick.wf_runs (
    run_id uuid NOT NULL,
    application runwick.rw_identifier NOT NULL,
    name runwick.rw_identifier NOT NULL,
    version integer NOT NULL,
    queue runwick.rw_identifier NOT NULL,
    business_id runwick.rw_key NOT NULL,
    state text NOT NULL COLLATE pg_catalog."C",
    revision bigint NOT NULL,
    activation_seq bigint NOT NULL,
    owner_attempt uuid,
    owner_job uuid,
    activation_job uuid,
    input bytea NOT NULL,
    result bytea,
    error_code text COLLATE pg_catalog."C",
    error_message text,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    completed_at timestamp with time zone,
    deadline_at timestamp with time zone,
    abandon_reason text COLLATE pg_catalog."C",
    cleanup_state text COLLATE pg_catalog."C",
    cleanup_error text,
    parent_run_id uuid,
    parent_wait_id text COLLATE pg_catalog."C",
    predecessor_run_id uuid,
    successor_run_id uuid,
    chain_depth integer NOT NULL,
    generation integer NOT NULL,
    paused_at timestamp with time zone,
    source_run_id uuid,
    source_kind text COLLATE pg_catalog."C",
    source_step_id text COLLATE pg_catalog."C",
    compensation_state text COLLATE pg_catalog."C",
    compensation_steps text[],
    compensation_error text,
    prior_state text COLLATE pg_catalog."C",
    detail_expired_at timestamp with time zone,
    trace_parent text,
    CONSTRAINT wf_runs_pk PRIMARY KEY (run_id),
    CONSTRAINT wf_runs_state_ck CHECK ((state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'completed'::text, 'failed'::text, 'needs_attention'::text, 'cancelled'::text, 'timed_out'::text, 'continued'::text]))),
    CONSTRAINT wf_runs_abandon_ck CHECK (((abandon_reason IS NULL) OR (abandon_reason = ANY (ARRAY['cancelled'::text, 'timed_out'::text])))),
    CONSTRAINT wf_runs_cleanup_ck CHECK (((cleanup_state IS NULL) OR (cleanup_state = ANY (ARRAY['completed'::text, 'failed'::text])))),
    CONSTRAINT wf_runs_version_ck CHECK ((version >= 1)),
    CONSTRAINT wf_runs_source_ck CHECK (((source_kind IS NULL) OR (source_kind = ANY (ARRAY['fork'::text, 'edit'::text])))),
    CONSTRAINT wf_runs_compensation_ck CHECK (((compensation_state IS NULL) OR (compensation_state = ANY (ARRAY['requested'::text, 'completed'::text, 'failed'::text]))))
);

CREATE TABLE runwick.wf_bindings (
    application runwick.rw_identifier NOT NULL,
    name runwick.rw_identifier NOT NULL,
    business_id runwick.rw_key NOT NULL,
    run_id uuid NOT NULL,
    input_digest runwick.rw_digest NOT NULL,
    created_at timestamp with time zone NOT NULL,
    CONSTRAINT wf_bindings_pk PRIMARY KEY (application, name, business_id)
);

CREATE TABLE runwick.wf_steps (
    run_id uuid NOT NULL,
    step_id text NOT NULL COLLATE pg_catalog."C",
    ordinal integer NOT NULL,
    kind text NOT NULL COLLATE pg_catalog."C",
    name text NOT NULL,
    key text,
    occurrence integer NOT NULL,
    digest runwick.rw_digest NOT NULL,
    state text NOT NULL COLLATE pg_catalog."C",
    result bytea,
    error_code text COLLATE pg_catalog."C",
    error_message text,
    attempts integer NOT NULL,
    generation integer NOT NULL,
    created_at timestamp with time zone NOT NULL,
    completed_at timestamp with time zone NOT NULL,
    result_type text,
    depends_on text,
    inherited_from uuid,
    CONSTRAINT wf_steps_pk PRIMARY KEY (run_id, step_id),
    CONSTRAINT wf_steps_state_ck CHECK ((state = ANY (ARRAY['succeeded'::text, 'failed'::text, 'pending'::text])))
);

CREATE TABLE runwick.wf_step_attempts (
    run_id uuid NOT NULL,
    step_id text NOT NULL COLLATE pg_catalog."C",
    attempt integer NOT NULL,
    started_at timestamp with time zone NOT NULL,
    ended_at timestamp with time zone NOT NULL,
    outcome text NOT NULL COLLATE pg_catalog."C",
    error_code text,
    usage text,
    CONSTRAINT wf_step_attempts_pk PRIMARY KEY (run_id, step_id, attempt),
    CONSTRAINT wf_step_attempts_outcome_ck CHECK ((outcome = ANY (ARRAY['succeeded'::text, 'failed'::text, 'retry'::text, 'exception'::text])))
);

CREATE TABLE runwick.wf_waits (
    run_id uuid NOT NULL,
    wait_id text NOT NULL COLLATE pg_catalog."C",
    kind text NOT NULL COLLATE pg_catalog."C",
    event_name text,
    due_at timestamp with time zone,
    state text NOT NULL COLLATE pg_catalog."C",
    message_id text,
    correlation_id text,
    group_id text COLLATE pg_catalog."C",
    child_id uuid,
    result bytea,
    error_code text COLLATE pg_catalog."C",
    error_message text,
    created_at timestamp with time zone NOT NULL,
    resolved_at timestamp with time zone,
    event_type text,
    depends_on text,
    digest bytea,
    timer_job uuid,
    CONSTRAINT wf_waits_pk PRIMARY KEY (run_id, wait_id),
    CONSTRAINT wf_waits_kind_ck CHECK ((kind = ANY (ARRAY['event'::text, 'read'::text, 'sleep'::text, 'retry'::text, 'any'::text, 'all'::text, 'member'::text, 'job'::text, 'workflow'::text]))),
    CONSTRAINT wf_waits_state_ck CHECK ((state = ANY (ARRAY['open'::text, 'resolved'::text, 'timed_out'::text, 'retired'::text])))
);

CREATE TABLE runwick.wf_inbox (
    run_id uuid NOT NULL,
    seq bigint NOT NULL,
    message_id runwick.rw_key NOT NULL,
    event_name text NOT NULL,
    correlation_id text,
    payload bytea NOT NULL,
    accepted_at timestamp with time zone NOT NULL,
    consumed_by_wait text COLLATE pg_catalog."C",
    CONSTRAINT wf_inbox_pk PRIMARY KEY (run_id, seq),
    CONSTRAINT wf_inbox_message_uq UNIQUE (run_id, message_id)
);

CREATE TABLE runwick.wf_attributes (
    run_id uuid NOT NULL,
    name text NOT NULL COLLATE pg_catalog."C",
    value text NOT NULL COLLATE pg_catalog."C",
    CONSTRAINT wf_attributes_pk PRIMARY KEY (run_id, name)
);

-- Attribute filters (decision 13): a filter reads by name and value, never scans runs. Workflow statements do not run on the
-- store's forced generic plans (rw_plan_guard), so the planner sees fresh statistics; PLAN-04 lists the table as such.
CREATE INDEX wf_attributes_value_ix ON runwick.wf_attributes (name, value, run_id);

-- Superseded history (24 §13): a step or wait row replaced by an operator retry, supplied result or rerun, kept whole.
CREATE TABLE runwick.wf_superseded (
    run_id uuid NOT NULL,
    command_id uuid NOT NULL,
    record_kind text NOT NULL COLLATE pg_catalog."C",
    record_id text NOT NULL COLLATE pg_catalog."C",
    generation integer NOT NULL,
    data jsonb NOT NULL,
    superseded_at timestamp with time zone NOT NULL,
    CONSTRAINT wf_superseded_pk PRIMARY KEY (run_id, command_id, record_kind, record_id),
    CONSTRAINT wf_superseded_kind_ck CHECK ((record_kind = ANY (ARRAY['step'::text, 'wait'::text])))
);

-- Operator command history (24 §13): one row per applied command on a run, written with its effect and receipt.
CREATE TABLE runwick.wf_history (
    run_id uuid NOT NULL,
    command_id uuid NOT NULL,
    operation text NOT NULL COLLATE pg_catalog."C",
    actor_subject text NOT NULL,
    actor_display text,
    actor_scheme text NOT NULL,
    reason text,
    expected_revision bigint NOT NULL,
    resulting_revision bigint NOT NULL,
    generation integer NOT NULL,
    details jsonb NOT NULL,
    occurred_at timestamp with time zone NOT NULL,
    CONSTRAINT wf_history_pk PRIMARY KEY (run_id, command_id)
);

-- Unfinished child jobs (24 §9): one row per child job a parked run waits for, deleted when the recovery pass delivers the
-- job's outcome. Small by design (in-flight children only), read through its primary key and the jobs primary key.
CREATE TABLE runwick.wf_child_jobs (
    application runwick.rw_identifier NOT NULL,
    job_id uuid NOT NULL,
    run_id uuid NOT NULL,
    wait_id text NOT NULL COLLATE pg_catalog."C",
    created_at timestamp with time zone NOT NULL,
    CONSTRAINT wf_child_jobs_pk PRIMARY KEY (application, job_id)
);

-- Claimed activations (24 §19.4): when the run became eligible and when an activation claimed it, so queue delay is stored, not
-- inferred. One row per activation sequence, written by the claim; expired with the run's detail.
CREATE TABLE runwick.wf_activations (
    run_id uuid NOT NULL,
    seq bigint NOT NULL,
    eligible_at timestamp with time zone NOT NULL,
    claimed_at timestamp with time zone NOT NULL,
    reason text NOT NULL COLLATE pg_catalog."C",
    wait_id text COLLATE pg_catalog."C",
    CONSTRAINT wf_activations_pk PRIMARY KEY (run_id, seq),
    CONSTRAINT wf_activations_reason_ck CHECK ((reason = ANY (ARRAY['start'::text, 'wake'::text, 'timer'::text])))
);

-- Workflow gauges (24 §19.2): active runs only (a terminal run leaves the index) and open waits with a due time, so the
-- collector's one read per period never scans finished history.
CREATE INDEX wf_runs_active_ix ON runwick.wf_runs (application, queue, state, updated_at) WHERE state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'needs_attention'::text]);
CREATE INDEX wf_waits_due_ix ON runwick.wf_waits (due_at, run_id, wait_id) WHERE state = 'open' AND due_at IS NOT NULL AND kind <> 'member';

-- Management reads (24 §17): lists page newest first within an application; retention finds finished runs whose detail is still kept.
CREATE INDEX wf_runs_list_ix ON runwick.wf_runs (application, created_at, run_id);
CREATE INDEX wf_runs_expiry_ix ON runwick.wf_runs (application, completed_at, run_id) WHERE detail_expired_at IS NULL AND completed_at IS NOT NULL;

-- Recovery (24 §11): the sweep pages active runs only and due deadlines come from their own index, so the pass never walks
-- finished history; a chain's members are found by business ID (message deduplication across continuations, 24 §9).
CREATE INDEX wf_runs_sweep_ix ON runwick.wf_runs (application, run_id) WHERE state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'needs_attention'::text]);
CREATE INDEX wf_runs_deadline_ix ON runwick.wf_runs (application, deadline_at) WHERE abandon_reason IS NULL AND deadline_at IS NOT NULL AND state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'needs_attention'::text]);
CREATE INDEX wf_runs_business_ix ON runwick.wf_runs (application, name, business_id);

-- Workflow commands and disclosures are management audit rows (24 §17.3): new operations and the target kind 'workflow'.
ALTER TABLE runwick.management_audit DROP CONSTRAINT management_audit_operation_v7_ck;
ALTER TABLE runwick.management_audit ADD CONSTRAINT management_audit_operation_v8_ck CHECK ((operation = ANY (ARRAY['Cancel'::text, 'ManualRetry'::text, 'RerunSucceeded'::text, 'SetQueueState'::text, 'EditScopePolicy'::text, 'EditRatePolicy'::text, 'ActivateCapabilities'::text, 'SetScheduleState'::text, 'UpdateSchedule'::text, 'TriggerSchedule'::text, 'ResolveCatchUp'::text, 'RevalidateSchedule'::text, 'RecordScheduleEvaluationFailure'::text, 'SetPoolOverride'::text, 'RevealPayload'::text, 'RevealError'::text, 'EditRetentionPolicy'::text, 'RetentionSummary'::text, 'Dispatch'::text, 'WorkflowPause'::text, 'WorkflowResume'::text, 'WorkflowCancel'::text, 'WorkflowRetryStep'::text, 'WorkflowSupplyResult'::text, 'WorkflowRerun'::text, 'WorkflowFork'::text, 'WorkflowEditAndRerun'::text, 'WorkflowCompensate'::text, 'WorkflowWake'::text])));
ALTER TABLE runwick.management_audit DROP CONSTRAINT management_audit_target_kind_v5_ck;
ALTER TABLE runwick.management_audit ADD CONSTRAINT management_audit_target_kind_v6_ck CHECK ((target_kind = ANY (ARRAY['job'::text, 'queue'::text, 'scope'::text, 'rate_scope'::text, 'application'::text, 'schedule'::text, 'pool'::text, 'attempt'::text, 'workflow'::text])));
