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
    input bytea NOT NULL,
    result bytea,
    error_code text COLLATE pg_catalog."C",
    error_message text,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    completed_at timestamp with time zone,
    CONSTRAINT wf_runs_pk PRIMARY KEY (run_id),
    CONSTRAINT wf_runs_state_ck CHECK ((state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'completed'::text, 'failed'::text, 'needs_attention'::text]))),
    CONSTRAINT wf_runs_version_ck CHECK ((version >= 1))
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
    created_at timestamp with time zone NOT NULL,
    completed_at timestamp with time zone NOT NULL,
    CONSTRAINT wf_steps_pk PRIMARY KEY (run_id, step_id),
    CONSTRAINT wf_steps_state_ck CHECK ((state = ANY (ARRAY['succeeded'::text, 'failed'::text])))
);

CREATE TABLE runwick.wf_step_attempts (
    run_id uuid NOT NULL,
    step_id text NOT NULL COLLATE pg_catalog."C",
    attempt integer NOT NULL,
    started_at timestamp with time zone NOT NULL,
    ended_at timestamp with time zone NOT NULL,
    outcome text NOT NULL COLLATE pg_catalog."C",
    error_code text,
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
    created_at timestamp with time zone NOT NULL,
    resolved_at timestamp with time zone,
    CONSTRAINT wf_waits_pk PRIMARY KEY (run_id, wait_id),
    CONSTRAINT wf_waits_kind_ck CHECK ((kind = ANY (ARRAY['event'::text, 'sleep'::text, 'retry'::text]))),
    CONSTRAINT wf_waits_state_ck CHECK ((state = ANY (ARRAY['open'::text, 'resolved'::text, 'timed_out'::text])))
);

CREATE TABLE runwick.wf_inbox (
    run_id uuid NOT NULL,
    seq bigint NOT NULL,
    message_id runwick.rw_key NOT NULL,
    event_name text NOT NULL,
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

CREATE INDEX wf_runs_state ON runwick.wf_runs USING btree (application, state, created_at);

CREATE INDEX wf_inbox_unconsumed ON runwick.wf_inbox USING btree (run_id, event_name, seq) WHERE (consumed_by_wait IS NULL);

CREATE INDEX wf_attributes_value ON runwick.wf_attributes USING btree (name, value);
