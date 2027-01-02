CREATE SCHEMA runwick;
CREATE DOMAIN runwick.rw_digest AS bytea
	CONSTRAINT rw_digest_length CHECK ((octet_length(VALUE) = 32));

CREATE DOMAIN runwick.rw_identifier AS text COLLATE pg_catalog."C";

CREATE DOMAIN runwick.rw_job_name AS text COLLATE pg_catalog."C";

CREATE DOMAIN runwick.rw_key AS text COLLATE pg_catalog."C"
	CONSTRAINT rw_key_bytes CHECK (((octet_length(VALUE) >= 1) AND (octet_length(VALUE) <= 512)))
	CONSTRAINT rw_key_no_control CHECK ((VALUE !~ '[\u0001-\u001F\u007F-\u009F]'::text));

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
    woke_waits text COLLATE pg_catalog."C",
    detail_purge_at timestamp with time zone,
    attr_attempt uuid,
    attr_seq bigint,
    CONSTRAINT wf_runs_pk PRIMARY KEY (run_id),
    CONSTRAINT wf_runs_state_ck CHECK ((state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'completed'::text, 'failed'::text, 'needs_attention'::text, 'cancelled'::text, 'timed_out'::text, 'continued'::text]))),
    CONSTRAINT wf_runs_abandon_ck CHECK (((abandon_reason IS NULL) OR (abandon_reason = ANY (ARRAY['cancelled'::text, 'timed_out'::text])))),
    CONSTRAINT wf_runs_cleanup_ck CHECK (((cleanup_state IS NULL) OR (cleanup_state = ANY (ARRAY['completed'::text, 'failed'::text])))),
    CONSTRAINT wf_runs_version_ck CHECK ((version >= 1)),
    CONSTRAINT wf_runs_source_ck CHECK (((source_kind IS NULL) OR (source_kind = ANY (ARRAY['fork'::text, 'edit'::text])))),
    CONSTRAINT wf_runs_compensation_ck CHECK (((compensation_state IS NULL) OR (compensation_state = ANY (ARRAY['requested'::text, 'completed'::text, 'failed'::text]))))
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
CREATE INDEX wf_runs_active_ix ON runwick.wf_runs (application, queue, state, updated_at) WHERE state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'needs_attention'::text]);
CREATE INDEX wf_runs_list_ix ON runwick.wf_runs (application, created_at, run_id);
CREATE INDEX wf_runs_expiry_ix ON runwick.wf_runs (application, completed_at, run_id) WHERE detail_expired_at IS NULL AND completed_at IS NOT NULL;
CREATE INDEX wf_runs_purge_ix ON runwick.wf_runs (application, detail_purge_at, run_id) WHERE detail_purge_at IS NOT NULL;
CREATE INDEX wf_runs_sweep_ix ON runwick.wf_runs (application, run_id) WHERE state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'needs_attention'::text]);
CREATE INDEX wf_runs_deadline_ix ON runwick.wf_runs (application, deadline_at) WHERE abandon_reason IS NULL AND deadline_at IS NOT NULL AND state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'needs_attention'::text]);
CREATE INDEX wf_runs_business_ix ON runwick.wf_runs (application, name, business_id);
CREATE INDEX wf_steps_page_ix ON runwick.wf_steps (run_id, ordinal, step_id);
