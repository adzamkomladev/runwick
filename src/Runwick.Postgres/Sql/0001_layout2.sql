-- 0001_layout2 (PostgreSQL layout 2, schema revision 33; 04 §8, 23 Changes 2026-12-05). One baseline that replaces
-- migrations 0001 to 0032: generated from a revision-32 store (pg_dump --schema-only --schema=runwick), then cleaned so
-- only live objects remain. Functions no current code calls are gone (reserve_and_begin_v2, rw_claim_plain_v1,
-- materialize_occurrences_v3, materialize_schedule_group_v1) and the name-domain checks are validated. There is no
-- upgrade from layout 1: the migrator refuses a store at revision 32 or below (a fresh schema or database is needed).
--
-- Fault hooks (07 §2.3): every line ending in "-- rw:fault" and every block between "-- rw:fault-begin" and
-- "-- rw:fault-end" exists only in the fault-hooks variant that the test harness migrates. The production variant strips
-- them before executing, so production bodies contain no hook and runwick.rw_fault does not exist.
--
-- Functions come before the tables they use, as pg_dump orders them, so bodies are not checked at creation.
SET LOCAL check_function_bodies = false;

CREATE SCHEMA runwick;

CREATE DOMAIN runwick.rw_digest AS bytea
	CONSTRAINT rw_digest_length CHECK ((octet_length(VALUE) = 32));

CREATE DOMAIN runwick.rw_identifier AS text COLLATE pg_catalog."C";

CREATE DOMAIN runwick.rw_job_name AS text COLLATE pg_catalog."C";

CREATE DOMAIN runwick.rw_key AS text COLLATE pg_catalog."C"
	CONSTRAINT rw_key_bytes CHECK (((octet_length(VALUE) >= 1) AND (octet_length(VALUE) <= 512)))
	CONSTRAINT rw_key_no_control CHECK ((VALUE !~ '[\u0001-\u001F\u007F-\u009F]'::text));

CREATE TYPE runwick.rw_outbox_group_item_v1 AS (
	p_command_id uuid,
	p_not_after timestamp with time zone,
	p_fingerprint bytea,
	p_source_store_id uuid,
	p_message_id uuid,
	p_delivery_fingerprint bytea,
	p_accept_until timestamp with time zone,
	p_profile text,
	p_invalid text,
	p_job_ids uuid[],
	p_job_names text[],
	p_payload_versions integer[],
	p_profile_ids text[],
	p_profile_versions integer[],
	p_queues text[],
	p_priorities text[],
	p_not_before_ms bigint[],
	p_active_keys text[],
	p_window_keys text[],
	p_window_ms bigint[],
	p_business bytea[],
	p_policy bytea[],
	p_payloads bytea[],
	p_headers jsonb[],
	p_max_executions integer[],
	p_max_unstarted integer[],
	p_timeouts bigint[],
	p_retry jsonb[],
	p_unstarted jsonb[]
);

CREATE TYPE runwick.rw_reply_v1 AS (
	status text,
	effect text,
	code text,
	detail text,
	conflicting_job_id uuid,
	blocked_scope_id uuid,
	resume_eligible_at timestamp with time zone,
	resume_job_id uuid,
	decided_at timestamp with time zone,
	replayed boolean,
	result jsonb,
	payload bytea,
	headers jsonb,
	created_at timestamp with time zone
);

CREATE TYPE runwick.rw_schedule_group_plan_v1 AS (
	p_command_id uuid,
	p_not_after timestamp with time zone,
	p_fingerprint bytea,
	p_schedule_id uuid,
	p_expected_definition bigint,
	p_expected_control bigint,
	p_expected_cursor bigint,
	p_expected_episode uuid,
	p_cutoff timestamp with time zone,
	p_max_plan_bytes bigint,
	p_occ_scheduled timestamp with time zone[],
	p_occ_keys text[],
	p_occ_from timestamp with time zone[],
	p_occ_through timestamp with time zone[],
	p_occ_coalesced boolean[],
	p_after_through timestamp with time zone,
	p_after_next timestamp with time zone,
	p_after_scan timestamp with time zone,
	p_after_episode uuid,
	p_after_episode_cutoff timestamp with time zone,
	p_after_episode_emitted integer,
	p_after_episode_limit integer,
	p_review_reason text,
	p_clear boolean,
	p_audit_from timestamp with time zone[],
	p_audit_through timestamp with time zone[],
	p_audit_reasons text[],
	p_invalid text,
	p_job_ids uuid[],
	p_job_names text[],
	p_payload_versions integer[],
	p_profile_ids text[],
	p_profile_versions integer[],
	p_queues text[],
	p_priorities text[],
	p_not_before_ms bigint[],
	p_active_keys text[],
	p_window_keys text[],
	p_window_ms bigint[],
	p_business bytea[],
	p_policy bytea[],
	p_payloads bytea[],
	p_headers jsonb[],
	p_max_executions integer[],
	p_max_unstarted integer[],
	p_timeouts bigint[],
	p_retry jsonb[],
	p_unstarted jsonb[]
);

CREATE FUNCTION runwick.begin_v2(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_job_id uuid, p_attempt_id uuid, p_worker_id uuid, p_token uuid, p_generation integer, p_min_defer interval, p_defer_jitter_ms integer, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_found boolean;
    v_cancel timestamptz;
    v_active_key text;
    v_max_executions integer;
    v_started integer;
    v_rated boolean;
    v_plan text;
    v_clock timestamptz;
    v_now timestamptz;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.replayed THEN
        -- A closed or deferred Begin replays its code with its receipt.
        IF v_reply.result ? 'deferredUntil' THEN
            v_reply.code := 'rate_limited';
            v_reply.detail := v_reply.result ->> 'deferredUntil';
        ELSIF v_reply.result ? 'attemptOutcome' THEN
            v_reply.code := v_reply.result ->> 'errorCode';
        END IF;

        RETURN v_reply;
    END IF;

    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- J
    SELECT j.cancel_requested_at, j.active_unique_key
    INTO v_cancel, v_active_key
    FROM runwick.jobs AS j
    WHERE j.application = p_application AND j.job_id = p_job_id
    FOR NO KEY UPDATE;
    v_found := FOUND;

    -- G behind J: a separate statement, so its snapshot is taken after the job lock.
    IF v_found THEN
        SELECT g.max_executions, g.started_count,
               EXISTS (SELECT 1 FROM runwick.job_rate_requirements AS rr WHERE rr.application = j.application AND rr.job_id = j.job_id)
        INTO v_max_executions, v_started, v_rated
        FROM runwick.jobs AS j
        JOIN runwick.job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
        WHERE j.application = p_application AND j.job_id = p_job_id;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'generation row missing' USING ERRCODE = 'RWI04';
        END IF;

        v_plan := CASE WHEN v_cancel IS NOT NULL THEN 'cancel' WHEN v_started >= v_max_executions THEN 'exhausted' ELSE 'authorize' END;
        v_rated := v_plan = 'authorize' AND v_rated;
    END IF;

    -- K (closing plans only), S, then R (rated plans only), in lock order (04 §5, 10 §4).
    IF v_found AND (v_plan <> 'authorize' OR v_rated) THEN
        IF v_plan IN ('cancel', 'exhausted') AND v_active_key IS NOT NULL THEN
            PERFORM 1
            FROM runwick.dispatch_keys AS k
            JOIN runwick.jobs AS j ON j.application = k.application AND j.job_name = k.job_name AND j.active_unique_key = k.key
            WHERE j.application = p_application AND j.job_id = p_job_id AND k.key_kind = 'active'
            FOR UPDATE OF k;
        END IF;

        PERFORM 1
        FROM runwick.concurrency_scopes AS s
        WHERE s.application = p_application
          AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                             WHERE r.application = p_application AND r.job_id = p_job_id)
        ORDER BY s.scope_id
        FOR UPDATE OF s;

        IF v_rated THEN
            PERFORM 1
            FROM runwick.rate_scopes AS s
            WHERE s.application = p_application
              AND s.rate_scope_id IN (SELECT r.rate_scope_id FROM runwick.job_rate_requirements AS r
                                      WHERE r.application = p_application AND r.job_id = p_job_id)
            ORDER BY s.rate_scope_id
            FOR UPDATE OF s;
        END IF;
    END IF;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    v_reply := runwick.rw_begin_job_v1(p_application, p_command_id, v_now, p_job_id, p_attempt_id, p_worker_id, p_token, p_generation,
        p_min_defer, p_defer_jitter_ms, p_faults);
    IF v_reply.effect <> 'Applied' THEN
        RETURN v_reply;
    END IF;

    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, v_reply.status, v_reply.result, v_now);
    IF v_reply.status = 'Applied' THEN
        PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault
    END IF;

    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.dispatch_group_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_command_ids uuid[], p_not_afters timestamp with time zone[], p_fingerprints bytea[], p_invalid_items text[], p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS SETOF runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_n integer := pg_catalog.cardinality(p_command_ids);
    v_gate runwick.rw_reply_v1;
    v_receipt runwick.rw_reply_v1;
    v_replies runwick.rw_reply_v1[];
    v_mine integer[];
    v_other integer[];
    v_fresh integer[] := '{}';
    v_survivors integer[] := '{}';
    v_unregistered integer[];
    v_i integer;
    v_clock timestamptz;
    v_now timestamptz;
    v_count integer;
BEGIN
    IF p_staged OR v_n IS NULL OR v_n NOT BETWEEN 2 AND 8
       OR pg_catalog.array_ndims(p_command_ids) <> 1 OR pg_catalog.array_lower(p_command_ids, 1) <> 1
       OR pg_catalog.cardinality(p_not_afters) <> v_n OR pg_catalog.cardinality(p_fingerprints) <> v_n
       OR pg_catalog.cardinality(p_invalid_items) <> v_n OR pg_catalog.cardinality(p_job_ids) <> v_n
       OR pg_catalog.cardinality(p_job_names) <> v_n OR pg_catalog.cardinality(p_payload_versions) <> v_n
       OR pg_catalog.cardinality(p_profile_ids) <> v_n OR pg_catalog.cardinality(p_profile_versions) <> v_n
       OR pg_catalog.cardinality(p_queues) <> v_n OR pg_catalog.cardinality(p_priorities) <> v_n
       OR pg_catalog.cardinality(p_not_before_ms) <> v_n OR pg_catalog.cardinality(p_payloads) <> v_n
       OR pg_catalog.cardinality(p_headers) <> v_n OR pg_catalog.cardinality(p_max_executions) <> v_n
       OR pg_catalog.cardinality(p_max_unstarted) <> v_n OR pg_catalog.cardinality(p_timeouts) <> v_n
       OR pg_catalog.cardinality(p_retry) <> v_n OR pg_catalog.cardinality(p_unstarted) <> v_n
       OR (SELECT pg_catalog.count(DISTINCT x) FROM unnest(p_command_ids) AS u(x)) <> v_n
       OR (SELECT pg_catalog.count(DISTINCT x) FROM unnest(p_job_ids) AS u(x)) <> v_n
       OR EXISTS (SELECT 1 FROM unnest(p_not_afters, p_fingerprints, p_headers) AS u(na, fp, h)
                  WHERE u.na IS NULL OR u.fp IS NULL OR u.h ? 'schedule')
    THEN
        RETURN NEXT runwick.rw_no_effect_v1('InvalidRequest', 'invalid_dispatch_group', NULL);
        RETURN;
    END IF;

    -- The gates once for the whole group. A refusal is the group's only row; each command then hears it alone.
    v_gate := runwick.rw_gate_v1(p_application, p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain);
    IF v_gate.status IS NOT NULL THEN
        RETURN NEXT v_gate;
        RETURN;
    END IF;

    v_replies := pg_catalog.array_fill(NULL::runwick.rw_reply_v1, ARRAY[v_n]);

    -- R1 for the whole group in command-ID order, the order every group and singleton takes receipt rows.
    WITH ins AS (
        INSERT INTO runwick.storage_commands (
            application, retention_class, command_id, operation, operation_version, protocol_epoch,
            fingerprint, fingerprint_version, not_after, receipt_codec_version, retain_until)
        SELECT p_application, p_class, a.id, 'Dispatch', 1, 1, a.fp, 1, a.na, 1,
               a.na + CASE p_class WHEN 'ownership' THEN interval '10 minutes' ELSE interval '24 hours' END
        FROM unnest(p_command_ids, p_fingerprints, p_not_afters) AS a(id, fp, na)
        ORDER BY a.id
        ON CONFLICT DO NOTHING
        RETURNING command_id)
    SELECT COALESCE(pg_catalog.array_agg(u.o::integer ORDER BY u.o), '{}') INTO v_mine
    FROM ins JOIN unnest(p_command_ids) WITH ORDINALITY AS u(id, o) ON u.id = ins.command_id;

    -- R3 for the inserted rows: the same ID under the other retention class is a different operation.
    v_other := ARRAY(SELECT u.o::integer FROM unnest(p_command_ids) WITH ORDINALITY AS u(id, o)
                     WHERE u.o = ANY (v_mine)
                       AND EXISTS (SELECT 1 FROM runwick.storage_commands AS c
                                   WHERE c.application = p_application
                                     AND c.retention_class = CASE p_class WHEN 'ownership' THEN 'durable' ELSE 'ownership' END
                                     AND c.command_id = u.id));

    -- R2 for rows that already existed (a replay, a conflict, or a holder that rolled back meanwhile), one by one in
    -- command-ID order, exactly as a single dispatch sees them.
    FOR v_i IN SELECT u.o::integer FROM unnest(p_command_ids) WITH ORDINALITY AS u(id, o)
               WHERE NOT (u.o = ANY (v_mine)) ORDER BY u.id LOOP
        v_receipt := runwick.rw_receipt_v1(p_application, p_class, p_command_ids[v_i], 'Dispatch',
            p_fingerprints[v_i], p_not_afters[v_i], p_deadline_cap);
        IF v_receipt.status IS NULL THEN
            v_mine := v_mine || v_i; -- the holder rolled back and this call inserted the placeholder
            v_fresh := v_fresh || v_i;
        ELSE
            v_replies[v_i] := v_receipt;
        END IF;
    END LOOP;

    -- The receipt clock for the rows inserted by the set statement (rw_receipt_v1 checked its own).
    v_clock := pg_catalog.clock_timestamp();
    FOR v_i IN 1 .. v_n LOOP
        CONTINUE WHEN NOT (v_i = ANY (v_mine)) OR v_i = ANY (v_fresh);
        IF v_i = ANY (v_other) THEN
            v_replies[v_i] := runwick.rw_no_effect_v1('CommandConflict', 'command_conflict', NULL);
        ELSIF v_clock >= p_not_afters[v_i] THEN
            v_replies[v_i] := runwick.rw_no_effect_v1('CommandExpired', 'command_expired', runwick.ms_floor(v_clock));
        ELSIF p_not_afters[v_i] - v_clock > p_deadline_cap THEN
            v_replies[v_i] := runwick.rw_no_effect_v1('InvalidRequest', 'deadline_too_far', runwick.ms_floor(v_clock));
        ELSE
            v_fresh := v_fresh || v_i;
        END IF;
    END LOOP;

    -- Queue registration for the fresh commands: one join for the group.
    v_unregistered := ARRAY(SELECT f.i FROM unnest(v_fresh) AS f(i)
                            WHERE NOT EXISTS (SELECT 1 FROM runwick.queue_controls AS q
                                              WHERE q.application = p_application AND q.queue = p_queues[f.i]));

    -- One decision time for the group, read after the gate and receipt waits. Each command keeps its own deadline.
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    FOREACH v_i IN ARRAY v_fresh LOOP
        IF p_invalid_items[v_i] IS NOT NULL THEN
            v_replies[v_i] := runwick.rw_no_effect_v1('InvalidRequest', 'invalid_request', NULL, p_invalid_items[v_i]);
        ELSIF v_i = ANY (v_unregistered) THEN
            v_replies[v_i] := runwick.rw_no_effect_v1('InvalidRequest', 'queue_not_registered', NULL);
        ELSIF v_clock >= p_not_afters[v_i] THEN
            v_replies[v_i] := runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
        ELSE
            v_survivors := v_survivors || v_i;
            v_replies[v_i] := runwick.rw_applied_v1('Applied', NULL, v_now, pg_catalog.jsonb_build_object(
                'jobId', p_job_ids[v_i], 'disposition', 'Created', 'match', 'None', 'policyDrift', false));
        END IF;
    END LOOP;

    IF pg_catalog.cardinality(v_survivors) > 0 THEN
        PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault

        INSERT INTO runwick.jobs (application, job_id, job_name, payload_version, serializer_profile_id,
            serializer_profile_version, queue, priority, state, eligible_at, created_at, updated_at)
        SELECT p_application, a.job_id, a.job_name, a.payload_version, a.profile_id, a.profile_version, a.queue, a.priority,
               'pending',
               runwick.ms_ceil(GREATEST(COALESCE('epoch'::timestamptz + a.not_before_ms * interval '1 millisecond', v_now), v_now)),
               v_now, v_now
        FROM unnest(p_job_ids, p_job_names, p_payload_versions, p_profile_ids, p_profile_versions, p_queues, p_priorities,
                    p_not_before_ms) WITH ORDINALITY
             AS a(job_id, job_name, payload_version, profile_id, profile_version, queue, priority, not_before_ms, o)
        WHERE a.o = ANY (v_survivors)
        ORDER BY a.job_id;

        INSERT INTO runwick.job_payloads (application, job_id, payload_utf8, payload_encoding_version,
            serializer_profile_id, serializer_profile_version, headers)
        SELECT p_application, a.job_id, a.payload, 1, a.profile_id, a.profile_version, a.headers
        FROM unnest(p_job_ids, p_payloads, p_profile_ids, p_profile_versions, p_headers) WITH ORDINALITY
             AS a(job_id, payload, profile_id, profile_version, headers, o)
        WHERE a.o = ANY (v_survivors)
        ORDER BY a.job_id;

        INSERT INTO runwick.job_generations (application, job_id, generation, created_at, created_reason,
            max_executions, max_unstarted_abandonments, execution_timeout_ms, retry_policy, unstarted_retry_policy)
        SELECT p_application, a.job_id, 1, v_now, 'initial', a.max_executions, a.max_unstarted, a.timeout, a.retry, a.unstarted
        FROM unnest(p_job_ids, p_max_executions, p_max_unstarted, p_timeouts, p_retry, p_unstarted) WITH ORDINALITY
             AS a(job_id, max_executions, max_unstarted, timeout, retry, unstarted, o)
        WHERE a.o = ANY (v_survivors)
        ORDER BY a.job_id;

        -- The event of each command carries that command's ID and ordinal 0, as a single dispatch's does.
        INSERT INTO runwick.queue_events (application, job_id, command_id, event_kind, occurred_at, details)
        SELECT p_application, a.job_id, a.command_id, 'dispatched', v_now,
               pg_catalog.jsonb_build_object('generation', 1, 'queue', a.queue, 'priority', a.priority, 'ordinal', 0)
        FROM unnest(p_job_ids, p_command_ids, p_queues, p_priorities) WITH ORDINALITY
             AS a(job_id, command_id, queue, priority, o)
        WHERE a.o = ANY (v_survivors)
        ORDER BY a.o;

        PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault

        -- A write above may have waited: no command may be reported applied after its own deadline.
        v_clock := pg_catalog.clock_timestamp();
        IF EXISTS (SELECT 1 FROM unnest(v_survivors) AS s(i) WHERE v_clock >= p_not_afters[s.i]) THEN
            RAISE EXCEPTION 'plain dispatch member expired after writes' USING ERRCODE = 'RWB01';
        END IF;

        -- R4 for the group.
        UPDATE runwick.storage_commands AS c
        SET status = 'Applied', result = (v_replies[s.i]).result, decided_at = v_now
        FROM unnest(v_survivors) AS s(i)
        WHERE c.application = p_application AND c.retention_class = p_class
          AND c.command_id = p_command_ids[s.i] AND c.result IS NULL;
        GET DIAGNOSTICS v_count = ROW_COUNT;
        IF v_count <> pg_catalog.cardinality(v_survivors) THEN
            RAISE EXCEPTION 'rw:receipt_finalization' USING ERRCODE = 'RWI03';
        END IF;
    END IF;

    -- Placeholders this call inserted for refused commands must not commit (a single dispatch rolls its own back).
    IF EXISTS (SELECT 1 FROM unnest(v_mine) AS m(i) WHERE NOT (m.i = ANY (v_survivors))) THEN
        DELETE FROM runwick.storage_commands AS c
        USING unnest(v_mine) AS m(i)
        WHERE NOT (m.i = ANY (v_survivors))
          AND c.application = p_application AND c.retention_class = p_class AND c.command_id = p_command_ids[m.i]
          AND c.result IS NULL;
    END IF;

    RETURN NEXT runwick.rw_applied_v1('Applied', NULL, v_now, NULL);
    RETURN QUERY SELECT (v_replies[a.i]).* FROM pg_catalog.generate_series(1, v_n) AS a(i) ORDER BY a.i;
END
$fn$;

CREATE FUNCTION runwick.dispatch_one_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_invalid text, p_job_id uuid, p_job_name text, p_payload_version integer, p_profile_id text, p_profile_version integer, p_queue text, p_priority text, p_not_before_ms bigint, p_payload bytea, p_headers jsonb, p_max_executions integer, p_max_unstarted integer, p_timeout bigint, p_retry jsonb, p_unstarted jsonb, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
-- Driver-owned Dispatch/1 of one plain job (no uniqueness key, scope, rate or schedule), sent without BEGIN so its COMMIT
-- travels in the same round trip (04 Changes 2026-12-05, lean single add). Replies and writes equal dispatch_v4's for that
-- job. Every refusal is decided before the first write, so a no-effect reply commits nothing; the receipt is inserted once,
-- already decided, so its deferred check does not run; a deadline passed after the writes raises RWB01 (rolled back).
DECLARE
    v_reply runwick.rw_reply_v1;
    v_clock timestamptz;
    v_now timestamptz;
    v_result jsonb;
    v_inserted boolean;
BEGIN
    v_reply := runwick.rw_gate_v1(p_application, p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- R2/R3 (04 §6.3) before anything else: a committed receipt of this ID replays or conflicts.
    PERFORM 1 FROM runwick.storage_commands AS c
    WHERE c.application = p_application AND c.retention_class = ANY (ARRAY['durable', 'ownership']) AND c.command_id = p_command_id;
    IF FOUND THEN
        RETURN runwick.rw_receipt_replay_v1(p_application, p_class, p_command_id, p_operation, p_fingerprint);
    END IF;

    v_clock := pg_catalog.clock_timestamp();
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', runwick.ms_floor(v_clock));
    END IF;

    IF p_not_after - v_clock > p_deadline_cap THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'deadline_too_far', runwick.ms_floor(v_clock));
    END IF;

    IF p_invalid IS NOT NULL THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'invalid_request', NULL, p_invalid);
    END IF;

    PERFORM 1 FROM runwick.queue_controls AS q WHERE q.application = p_application AND q.queue = p_queue;
    IF NOT FOUND THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'queue_not_registered', NULL);
    END IF;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    v_result := pg_catalog.jsonb_build_object('jobId', p_job_id, 'disposition', 'Created', 'match', 'None', 'policyDrift', false);

    -- R1 and R4 in one insert. It waits for an in-flight holder of the same ID; when that holder committed, this call replays.
    INSERT INTO runwick.storage_commands (
        application, retention_class, command_id, operation, operation_version, protocol_epoch,
        fingerprint, fingerprint_version, not_after, receipt_codec_version, retain_until, status, result, decided_at)
    VALUES (p_application, p_class, p_command_id, p_operation, 1, 1, p_fingerprint, 1, p_not_after, 1,
            p_not_after + CASE p_class WHEN 'ownership' THEN interval '10 minutes' ELSE interval '24 hours' END,
            'Applied', v_result, v_now)
    ON CONFLICT DO NOTHING
    RETURNING true INTO v_inserted;
    IF v_inserted IS NULL THEN
        RETURN runwick.rw_receipt_replay_v1(p_application, p_class, p_command_id, p_operation, p_fingerprint);
    END IF;

    INSERT INTO runwick.jobs (application, job_id, job_name, payload_version, serializer_profile_id,
        serializer_profile_version, queue, priority, state, eligible_at, created_at, updated_at)
    VALUES (p_application, p_job_id, p_job_name, p_payload_version, p_profile_id, p_profile_version, p_queue, p_priority, 'pending',
            runwick.ms_ceil(GREATEST(COALESCE('epoch'::timestamptz + p_not_before_ms * interval '1 millisecond', v_now), v_now)),
            v_now, v_now);

    INSERT INTO runwick.job_payloads (application, job_id, payload_utf8, payload_encoding_version,
        serializer_profile_id, serializer_profile_version, headers)
    VALUES (p_application, p_job_id, p_payload, 1, p_profile_id, p_profile_version, p_headers);

    INSERT INTO runwick.job_generations (application, job_id, generation, created_at, created_reason,
        max_executions, max_unstarted_abandonments, execution_timeout_ms, retry_policy, unstarted_retry_policy)
    VALUES (p_application, p_job_id, 1, v_now, 'initial', p_max_executions, p_max_unstarted, p_timeout, p_retry, p_unstarted);

    INSERT INTO runwick.queue_events (application, job_id, command_id, event_kind, occurred_at, details)
    VALUES (p_application, p_job_id, p_command_id, 'dispatched', v_now,
            pg_catalog.jsonb_build_object('generation', 1, 'queue', p_queue, 'priority', p_priority, 'ordinal', 0));

    PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault

    -- A write above may have waited: the command must not be reported applied after its deadline.
    IF pg_catalog.clock_timestamp() >= p_not_after THEN
        RAISE EXCEPTION 'dispatch expired after writes' USING ERRCODE = 'RWB01';
    END IF;

    -- The last point before the COMMIT that ends this round trip; the harness holds or fails the call here.
    PERFORM runwick.rw_fault('BeforeCommit', 0, p_faults); -- rw:fault
    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
END
$fn$;

CREATE FUNCTION runwick.dispatch_v3(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_many boolean, p_continue boolean, p_invalid text, p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_active_keys text[], p_window_keys text[], p_window_ms bigint[], p_business bytea[], p_policy bytea[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_scopes jsonb[], p_rates jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_steps integer := 0;
    v_now timestamptz;
    v_reject runwick.rw_reply_v1;
    v_core record;
    v_items jsonb;
    v_result jsonb;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    SELECT c.p_steps, c.p_now, c.o_reject, c.o_items INTO v_core
    FROM runwick.rw_dispatch_core_v3(p_application, p_command_id, p_not_after, p_continue, 'initial', p_invalid,
        p_job_ids, p_job_names, p_payload_versions, p_profile_ids, p_profile_versions, p_queues, p_priorities, p_not_before_ms,
        p_active_keys, p_window_keys, p_window_ms, p_business, p_policy, p_payloads, p_headers, p_max_executions, p_max_unstarted,
        p_timeouts, p_retry, p_unstarted, p_scopes, p_rates, p_faults, v_steps, NULL) AS c;
    v_steps := v_core.p_steps;
    v_now := v_core.p_now;
    v_reject := v_core.o_reject;
    v_items := v_core.o_items;
    IF v_reject.status IS NOT NULL THEN
        RETURN v_reject;
    END IF;

    v_result := CASE WHEN p_many THEN pg_catalog.jsonb_build_object('items', v_items) ELSE (v_items -> 0) - 'ordinal' END;
    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_now);
    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
END
$fn$;

CREATE FUNCTION runwick.dispatch_v4(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_many boolean, p_continue boolean, p_invalid text, p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_active_keys text[], p_window_keys text[], p_window_ms bigint[], p_business bytea[], p_policy bytea[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_scopes jsonb[], p_rates jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_steps integer := 0;
    v_now timestamptz;
    v_reject runwick.rw_reply_v1;
    v_core record;
    v_items jsonb;
    v_result jsonb;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    SELECT c.p_steps, c.p_now, c.o_reject, c.o_items INTO v_core
    FROM runwick.rw_dispatch_core_v4(p_application, p_command_id, p_not_after, p_continue, 'initial', p_invalid,
        p_job_ids, p_job_names, p_payload_versions, p_profile_ids, p_profile_versions, p_queues, p_priorities, p_not_before_ms,
        p_active_keys, p_window_keys, p_window_ms, p_business, p_policy, p_payloads, p_headers, p_max_executions, p_max_unstarted,
        p_timeouts, p_retry, p_unstarted, p_scopes, p_rates, p_faults, v_steps, NULL) AS c;
    v_steps := v_core.p_steps;
    v_now := v_core.p_now;
    v_reject := v_core.o_reject;
    v_items := v_core.o_items;
    IF v_reject.status IS NOT NULL THEN
        RETURN v_reject;
    END IF;

    v_result := CASE WHEN p_many THEN pg_catalog.jsonb_build_object('items', v_items) ELSE (v_items -> 0) - 'ordinal' END;
    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_now);
    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
END
$fn$;

-- Driver-owned DispatchMany/1 (04 Changes 2026-12-06, bulk add by binary COPY): the items arrive by binary COPY into the
-- session's pg_temp.rw_dispatch_rows (created when the work pool opens the connection, ON COMMIT DELETE ROWS) on this
-- call's transaction, not as array arguments. One statement folds them back into the arrays of rw_dispatch_core_v4 in
-- ordinal order, so replies, writes and events equal dispatch_v4's with p_many. The rows are read only after the frame, so
-- a gate refusal or a replay never touches them.
CREATE FUNCTION runwick.dispatch_many_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_continue boolean, p_invalid text, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_core record;
    v_result jsonb;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    SELECT c.p_steps, c.p_now, c.o_reject, c.o_items INTO v_core
    FROM (SELECT COALESCE(pg_catalog.array_agg(r.job_id ORDER BY r.ord), '{}') AS job_ids,
                 COALESCE(pg_catalog.array_agg(r.job_name ORDER BY r.ord), '{}') AS job_names,
                 COALESCE(pg_catalog.array_agg(r.payload_version ORDER BY r.ord), '{}') AS payload_versions,
                 COALESCE(pg_catalog.array_agg(r.profile_id ORDER BY r.ord), '{}') AS profile_ids,
                 COALESCE(pg_catalog.array_agg(r.profile_version ORDER BY r.ord), '{}') AS profile_versions,
                 COALESCE(pg_catalog.array_agg(r.queue ORDER BY r.ord), '{}') AS queues,
                 COALESCE(pg_catalog.array_agg(r.priority ORDER BY r.ord), '{}') AS priorities,
                 COALESCE(pg_catalog.array_agg(r.not_before_ms ORDER BY r.ord), '{}') AS not_before_ms,
                 COALESCE(pg_catalog.array_agg(r.active_key ORDER BY r.ord), '{}') AS active_keys,
                 COALESCE(pg_catalog.array_agg(r.window_key ORDER BY r.ord), '{}') AS window_keys,
                 COALESCE(pg_catalog.array_agg(r.window_ms ORDER BY r.ord), '{}') AS window_ms,
                 COALESCE(pg_catalog.array_agg(r.business ORDER BY r.ord), '{}') AS business,
                 COALESCE(pg_catalog.array_agg(r.policy ORDER BY r.ord), '{}') AS policy,
                 COALESCE(pg_catalog.array_agg(r.payload ORDER BY r.ord), '{}') AS payloads,
                 COALESCE(pg_catalog.array_agg(r.headers ORDER BY r.ord), '{}') AS headers,
                 COALESCE(pg_catalog.array_agg(r.max_executions ORDER BY r.ord), '{}') AS max_executions,
                 COALESCE(pg_catalog.array_agg(r.max_unstarted ORDER BY r.ord), '{}') AS max_unstarted,
                 COALESCE(pg_catalog.array_agg(r.timeout ORDER BY r.ord), '{}') AS timeouts,
                 COALESCE(pg_catalog.array_agg(r.retry ORDER BY r.ord), '{}') AS retry,
                 COALESCE(pg_catalog.array_agg(r.unstarted ORDER BY r.ord), '{}') AS unstarted,
                 COALESCE(pg_catalog.array_agg(r.scopes ORDER BY r.ord), '{}') AS scopes,
                 COALESCE(pg_catalog.array_agg(r.rates ORDER BY r.ord), '{}') AS rates
          FROM pg_temp.rw_dispatch_rows AS r) AS a
    CROSS JOIN LATERAL runwick.rw_dispatch_core_v4(p_application, p_command_id, p_not_after, p_continue, 'initial', p_invalid,
        a.job_ids, a.job_names, a.payload_versions, a.profile_ids, a.profile_versions, a.queues, a.priorities, a.not_before_ms,
        a.active_keys, a.window_keys, a.window_ms, a.business, a.policy, a.payloads, a.headers, a.max_executions, a.max_unstarted,
        a.timeouts, a.retry, a.unstarted, a.scopes, a.rates, p_faults, 0, NULL) AS c;
    IF (v_core.o_reject).status IS NOT NULL THEN
        RETURN v_core.o_reject;
    END IF;

    v_result := pg_catalog.jsonb_build_object('items', v_core.o_items);
    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_core.p_now);
    RETURN runwick.rw_applied_v1('Applied', NULL, v_core.p_now, v_result);
END
$fn$;

CREATE FUNCTION runwick.dispatch_v5(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_many boolean, p_continue boolean, p_invalid text, p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_active_keys text[], p_window_keys text[], p_window_ms bigint[], p_business bytea[], p_policy bytea[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_scopes jsonb[], p_rates jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
BEGIN
    v_reply := runwick.dispatch_v3(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged, p_many, p_continue, p_invalid,
        p_job_ids, p_job_names, p_payload_versions, p_profile_ids, p_profile_versions, p_queues, p_priorities, p_not_before_ms,
        p_active_keys, p_window_keys, p_window_ms, p_business, p_policy, p_payloads, p_headers, p_max_executions, p_max_unstarted,
        p_timeouts, p_retry, p_unstarted, p_scopes, p_rates, p_faults);
    IF v_reply.effect IS DISTINCT FROM 'Applied' OR v_reply.replayed THEN
        RETURN v_reply;
    END IF;

    -- A created job not yet due wakes its queue while nothing not yet due precedes it in claim order (eligible_at, job_id).
    -- PostgreSQL folds identical notifications of one transaction.
    PERFORM pg_catalog.pg_notify('runwick_wake', p_application || '/' || x.queue)
    FROM pg_catalog.jsonb_array_elements(CASE WHEN p_many THEN v_reply.result -> 'items'
                                              ELSE pg_catalog.jsonb_build_array(v_reply.result) END) AS i(item)
    JOIN runwick.jobs AS x
      ON x.application = p_application AND x.job_id = (i.item ->> 'jobId')::uuid AND x.state IN ('pending', 'retrying')
     AND x.eligible_at > v_reply.decided_at
    WHERE i.item ->> 'disposition' = 'Created'
      AND NOT EXISTS (
          SELECT 1 FROM runwick.jobs AS j
          WHERE j.application = x.application AND j.queue = x.queue AND j.priority = x.priority
            AND j.state IN ('pending', 'retrying')
            AND j.eligible_at > v_reply.decided_at
            AND (j.eligible_at, j.job_id) < (x.eligible_at, x.job_id));
    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.finish_and_claim_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_queue text, p_priority text, p_after_eligible_at timestamp with time zone, p_after_job_id uuid, p_names text[], p_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_lease interval, p_worker_id uuid, p_tokens uuid[], p_min_defer interval, p_defer_jitters_ms integer[], p_finish_command_id uuid, p_finish_not_after timestamp with time zone, p_finish_class text, p_finish_deadline_cap interval, p_finish_command_ids uuid[], p_finish_not_afters timestamp with time zone[], p_finish_fingerprints bytea[], p_finish_job_ids uuid[], p_finish_attempt_ids uuid[], p_finish_worker_ids uuid[], p_finish_tokens uuid[], p_finish_generations integer[], p_finish_outcomes text[], p_finish_elapsed_ms bigint[], p_finish_requested_delays_ms bigint[], p_finish_errors jsonb[], p_finish_entropies bigint[], p_finish_usages jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS SETOF runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_finish runwick.rw_reply_v1;
    v_row runwick.rw_reply_v1;
    v_rows runwick.rw_reply_v1[] := '{}';
BEGIN
    IF EXISTS (SELECT 1 FROM runwick.jobs AS j
               WHERE j.application = p_application AND j.job_id = ANY (p_finish_job_ids) AND j.active_unique_key IS NOT NULL)
       OR EXISTS (SELECT 1 FROM runwick.dispatch_keys AS k
                  WHERE k.application = p_application AND k.bound_job_id = ANY (p_finish_job_ids))
       OR EXISTS (SELECT 1 FROM runwick.job_concurrency_requirements AS r
                  WHERE r.application = p_application AND r.job_id = ANY (p_finish_job_ids))
       OR EXISTS (SELECT 1 FROM runwick.job_rate_requirements AS r
                  WHERE r.application = p_application AND r.job_id = ANY (p_finish_job_ids)) THEN
        RETURN NEXT runwick.rw_no_effect_v1('UnsupportedVersion', 'combined_call_declined', NULL);
        RETURN;
    END IF;

    v_finish := runwick.finish_many_v3(p_application, p_finish_command_id, 'FinishMany', p_finish_not_after, NULL, p_finish_class,
        p_finish_deadline_cap, p_store_id, p_revisions, p_epoch, p_capabilities, false, true, p_staged,
        p_finish_command_ids, p_finish_not_afters, p_finish_fingerprints, p_finish_job_ids, p_finish_attempt_ids, p_finish_worker_ids,
        p_finish_tokens, p_finish_generations, p_finish_outcomes, p_finish_elapsed_ms, p_finish_requested_delays_ms, p_finish_errors,
        p_finish_entropies, p_finish_usages, NULL);
    IF v_finish.effect IS DISTINCT FROM 'Applied' THEN
        RETURN NEXT v_finish;
        RETURN;
    END IF;

    FOR v_row IN
        SELECT * FROM runwick.reserve_and_begin_v3(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class,
            p_deadline_cap, p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged,
            p_queue, p_priority, p_after_eligible_at, p_after_job_id, p_names, p_versions, p_profile_ids, p_profile_versions,
            p_lease, p_worker_id, p_tokens, p_min_defer, p_defer_jitters_ms, p_faults)
    LOOP
        v_rows := v_rows || v_row;
    END LOOP;

    IF (v_rows[1]).effect IS DISTINCT FROM 'Applied' THEN
        IF (v_rows[1]).status = 'InvariantFault' THEN
            RETURN NEXT v_rows[1];
            RETURN;
        END IF;

        PERFORM runwick.rw_discard_receipt_v1(p_application, p_class, p_command_id);
    ELSIF NOT (v_rows[1]).replayed THEN
        -- The claim applied now: the client commits even when every finish was a replay.
        v_finish.replayed := false;
    END IF;

    RETURN NEXT v_finish;
    RETURN QUERY SELECT * FROM pg_catalog.unnest(v_rows);
END
$fn$;

CREATE FUNCTION runwick.finish_many_v2(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_command_ids uuid[], p_not_afters timestamp with time zone[], p_fingerprints bytea[], p_job_ids uuid[], p_attempt_ids uuid[], p_worker_ids uuid[], p_tokens uuid[], p_generations integer[], p_outcomes text[], p_elapsed_ms bigint[], p_requested_delays_ms bigint[], p_errors jsonb[], p_entropies bigint[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_n integer := pg_catalog.cardinality(p_command_ids);
    v_reply runwick.rw_reply_v1;
    v_item runwick.rw_reply_v1;
    v_done jsonb[];
    v_k integer;
    v_pending uuid[];
    v_closing uuid[];
    v_plain integer[] := '{}';
    v_set boolean;
    v_run integer[] := '{}';
    v_run_items jsonb;
    v_clock timestamptz;
    v_now timestamptz;
    v_applied integer := 0;
BEGIN
    IF v_n IS NULL OR v_n < 1 OR v_n > 32
       OR pg_catalog.cardinality(p_not_afters) IS DISTINCT FROM v_n OR pg_catalog.cardinality(p_fingerprints) IS DISTINCT FROM v_n
       OR pg_catalog.cardinality(p_job_ids) IS DISTINCT FROM v_n OR pg_catalog.cardinality(p_attempt_ids) IS DISTINCT FROM v_n
       OR pg_catalog.cardinality(p_worker_ids) IS DISTINCT FROM v_n OR pg_catalog.cardinality(p_tokens) IS DISTINCT FROM v_n
       OR pg_catalog.cardinality(p_generations) IS DISTINCT FROM v_n OR pg_catalog.cardinality(p_outcomes) IS DISTINCT FROM v_n
       OR pg_catalog.cardinality(p_elapsed_ms) IS DISTINCT FROM v_n OR pg_catalog.cardinality(p_requested_delays_ms) IS DISTINCT FROM v_n
       OR pg_catalog.cardinality(p_errors) IS DISTINCT FROM v_n OR pg_catalog.cardinality(p_entropies) IS DISTINCT FROM v_n
       OR (SELECT count(DISTINCT c) FROM unnest(p_command_ids) AS c) <> v_n
       OR (SELECT count(DISTINCT j) FROM unnest(p_job_ids) AS j) <> v_n THEN
        RAISE EXCEPTION 'rw:finish_many bounds' USING ERRCODE = 'RWI04';
    END IF;

    -- Gates (open/drain). The call has no receipt of its own: p_fingerprint is NULL, so the frame stops after them.
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    v_done := pg_catalog.array_fill(NULL::jsonb, ARRAY[v_n]);

    -- R1-R3 per item (rank 3), in command-ID order: a replay returns its recorded reply; a refusal (conflict, expired,
    -- deadline too far, incomplete receipt) is that item's outcome; NULL leaves the item to decide.
    FOR v_k IN SELECT o.k FROM unnest(p_command_ids) WITH ORDINALITY AS o(id, k) ORDER BY o.id LOOP
        v_item := runwick.rw_receipt_v1(p_application, p_class, p_command_ids[v_k], 'Finish', p_fingerprints[v_k],
            p_not_afters[v_k], p_deadline_cap);
        IF v_item.status IS NULL THEN
            CONTINUE;
        END IF;

        IF NOT v_item.replayed THEN
            PERFORM runwick.rw_discard_receipt_v1(p_application, p_class, p_command_ids[v_k]);
        END IF;

        v_done[v_k] := pg_catalog.jsonb_build_object('commandId', p_command_ids[v_k], 'status', v_item.status, 'effect', v_item.effect,
            'replayed', v_item.replayed, 'code', v_item.code, 'decidedAt', runwick.rw_ms_v1(v_item.decided_at), 'result', v_item.result);
    END LOOP;

    SELECT COALESCE(pg_catalog.array_agg(p_job_ids[i.k]), '{}') INTO v_pending
    FROM pg_catalog.generate_subscripts(p_job_ids, 1) AS i(k) WHERE v_done[i.k] IS NULL;

    IF pg_catalog.cardinality(v_pending) > 0 THEN
        -- J: every job still to decide, UUID order (rank 5).
        PERFORM 1 FROM runwick.jobs AS j
        WHERE j.application = p_application AND j.job_id = ANY (v_pending)
        ORDER BY j.job_id
        FOR NO KEY UPDATE;

        -- Plans from the locked rows (03 §6.4): the jobs whose close is terminal and that hold an active key.
        SELECT COALESCE(pg_catalog.array_agg(j.job_id), '{}') INTO v_closing
        FROM pg_catalog.generate_subscripts(p_job_ids, 1) AS i(k)
        JOIN runwick.jobs AS j ON j.application = p_application AND j.job_id = p_job_ids[i.k]
        JOIN runwick.job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
        CROSS JOIN LATERAL runwick.rw_finish_plan_v1(true, p_outcomes[i.k], j.cancel_requested_at, g.started_count, g.max_executions) AS p
        WHERE v_done[i.k] IS NULL AND j.active_unique_key IS NOT NULL AND p.o_state IN ('succeeded', 'failed', 'cancelled');

        -- K: their active keys (rank 6, bytewise).
        IF pg_catalog.cardinality(v_closing) > 0 THEN
            PERFORM 1
            FROM runwick.dispatch_keys AS k
            JOIN runwick.jobs AS j ON j.application = k.application AND j.job_name = k.job_name AND j.active_unique_key = k.key
            WHERE j.application = p_application AND j.job_id = ANY (v_closing) AND k.key_kind = 'active'
            ORDER BY k.job_name COLLATE "C", k.key_kind COLLATE "C", k.key COLLATE "C"
            FOR UPDATE OF k;
        END IF;

        -- S: every scope those jobs require (rank 7, UUID order).
        PERFORM 1
        FROM runwick.concurrency_scopes AS s
        WHERE s.application = p_application
          AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                             WHERE r.application = p_application AND r.job_id = ANY (v_pending))
        ORDER BY s.scope_id
        FOR UPDATE OF s;
    END IF;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault

    -- The plain items, from the locked rows at v_now: a new command not expired, outcome succeeded, owned (the ownership
    -- check passes), no cancel request (the plan is 'succeeded' either way; kept on the per-job path), no concurrency scope.
    -- A test session can turn the set path off to compare it with the per-job path.
    v_set := pg_catalog.cardinality(v_pending) > 0;
    v_set := v_set AND pg_catalog.current_setting('runwick.finish_per_job', true) IS DISTINCT FROM 'on'; -- rw:fault
    IF v_set THEN
        SELECT COALESCE(pg_catalog.array_agg(i.k), '{}') INTO v_plain
        FROM pg_catalog.generate_subscripts(p_job_ids, 1) AS i(k)
        JOIN runwick.jobs AS j ON j.application = p_application AND j.job_id = p_job_ids[i.k]
        JOIN runwick.job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
        WHERE v_done[i.k] IS NULL AND v_clock < p_not_afters[i.k] AND p_outcomes[i.k] = 'succeeded'
          AND j.cancel_requested_at IS NULL
          AND NOT EXISTS (SELECT 1 FROM runwick.job_concurrency_requirements AS r
                          WHERE r.application = p_application AND r.job_id = j.job_id)
          AND (runwick.rw_ownership_v1(true, j.state, j.current_attempt_id, j.ownership_token, j.worker_instance_id, j.generation,
                   j.lease_expires_at, p_attempt_ids[i.k], p_tokens[i.k], p_worker_ids[i.k], p_generations[i.k], v_now,
                   ARRAY['running'])).status IS NULL;
    END IF;

    -- Per item, in request order, each decided at v_now as its own Finish/1; runs of plain items in one go.
    FOR v_k IN 1 .. v_n + 1 LOOP
        IF v_k <= v_n AND v_k = ANY (v_plain) THEN
            v_run := v_run || v_k;
            CONTINUE;
        END IF;

        IF pg_catalog.cardinality(v_run) > 0 THEN
            v_run_items := runwick.rw_finish_plain_v1(p_application, p_class, v_now, p_command_ids, p_job_ids, p_attempt_ids,
                p_tokens, p_elapsed_ms, p_errors, v_run);
            FOR v_i IN 1 .. pg_catalog.cardinality(v_run) LOOP
                v_done[v_run[v_i]] := v_run_items -> (v_i - 1);
            END LOOP;
            v_applied := v_applied + pg_catalog.cardinality(v_run);
            PERFORM runwick.rw_fault('AfterMutation', o.k, p_faults) FROM unnest(v_run) AS o(k); -- rw:fault
            v_run := '{}';
        END IF;

        EXIT WHEN v_k > v_n;
        IF v_done[v_k] IS NOT NULL THEN
            CONTINUE;
        END IF;

        IF v_clock >= p_not_afters[v_k] THEN
            v_item := runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
        ELSE
            v_item := runwick.rw_finish_job_v1(p_application, p_command_ids[v_k], v_now, p_job_ids[v_k], p_attempt_ids[v_k],
                p_worker_ids[v_k], p_tokens[v_k], p_generations[v_k], p_outcomes[v_k], p_elapsed_ms[v_k], p_requested_delays_ms[v_k],
                p_errors[v_k], p_entropies[v_k], NULL);
        END IF;

        IF v_item.effect = 'Applied' THEN
            PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_ids[v_k], 'Applied', v_item.result, v_now);
            v_applied := v_applied + 1;
        ELSE
            PERFORM runwick.rw_discard_receipt_v1(p_application, p_class, p_command_ids[v_k]);
        END IF;

        v_done[v_k] := pg_catalog.jsonb_build_object('commandId', p_command_ids[v_k], 'status', v_item.status, 'effect', v_item.effect,
            'replayed', false, 'code', v_item.code, 'decidedAt', runwick.rw_ms_v1(v_item.decided_at), 'result', v_item.result);
        IF v_item.effect = 'Applied' THEN
            PERFORM runwick.rw_fault('AfterMutation', v_k, p_faults); -- rw:fault
        END IF;
    END LOOP;

    v_reply := runwick.rw_applied_v1('Applied', NULL, v_now, pg_catalog.jsonb_build_object('items', pg_catalog.to_jsonb(v_done)));
    v_reply.replayed := v_applied = 0;
    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.finish_many_v3(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_command_ids uuid[], p_not_afters timestamp with time zone[], p_fingerprints bytea[], p_job_ids uuid[], p_attempt_ids uuid[], p_worker_ids uuid[], p_tokens uuid[], p_generations integer[], p_outcomes text[], p_elapsed_ms bigint[], p_requested_delays_ms bigint[], p_errors jsonb[], p_entropies bigint[], p_usages jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
BEGIN
    v_reply := runwick.finish_many_v2(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged,
        p_command_ids, p_not_afters, p_fingerprints, p_job_ids, p_attempt_ids, p_worker_ids, p_tokens, p_generations,
        p_outcomes, p_elapsed_ms, p_requested_delays_ms, p_errors, p_entropies, p_faults);
    IF v_reply.effect = 'Applied' THEN
        UPDATE runwick.job_attempts AS a SET usage = u.usage
        FROM ROWS FROM (pg_catalog.unnest(p_attempt_ids), pg_catalog.unnest(p_usages)) WITH ORDINALITY AS u(attempt_id, usage, k)
        WHERE u.usage IS NOT NULL
          AND (v_reply.result -> 'items' -> (u.k::integer - 1) ->> 'effect') = 'Applied'
          AND a.application = p_application AND a.attempt_id = u.attempt_id AND a.usage IS NULL;
    END IF;
    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.finish_v2(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_job_id uuid, p_attempt_id uuid, p_worker_id uuid, p_token uuid, p_generation integer, p_outcome text, p_elapsed_ms bigint, p_requested_delay_ms bigint, p_error jsonb, p_entropy bigint, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_found boolean;
    v_cancel timestamptz;
    v_active_key text;
    v_max_executions integer;
    v_started integer;
    v_new_state text;
    v_clock timestamptz;
    v_now timestamptz;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- J, then G behind it (a separate statement: its snapshot follows the job lock).
    SELECT j.cancel_requested_at, j.active_unique_key
    INTO v_cancel, v_active_key
    FROM runwick.jobs AS j
    WHERE j.application = p_application AND j.job_id = p_job_id
    FOR NO KEY UPDATE;
    v_found := FOUND;

    IF v_found THEN
        SELECT g.max_executions, g.started_count INTO v_max_executions, v_started
        FROM runwick.jobs AS j
        JOIN runwick.job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
        WHERE j.application = p_application AND j.job_id = p_job_id;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'generation row missing' USING ERRCODE = 'RWI04';
        END IF;
    END IF;

    SELECT p.o_state INTO v_new_state
    FROM runwick.rw_finish_plan_v1(v_found, p_outcome, v_cancel, v_started, v_max_executions) AS p;

    -- K (a terminal close only, found through the locked row), then S (04 §5).
    IF v_found THEN
        IF v_new_state IN ('succeeded', 'failed', 'cancelled') AND v_active_key IS NOT NULL THEN
            PERFORM 1
            FROM runwick.dispatch_keys AS k
            JOIN runwick.jobs AS j ON j.application = k.application AND j.job_name = k.job_name AND j.active_unique_key = k.key
            WHERE j.application = p_application AND j.job_id = p_job_id AND k.key_kind = 'active'
            FOR UPDATE OF k;
        END IF;

        PERFORM 1
        FROM runwick.concurrency_scopes AS s
        WHERE s.application = p_application
          AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                             WHERE r.application = p_application AND r.job_id = p_job_id)
        ORDER BY s.scope_id
        FOR UPDATE OF s;
    END IF;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    v_reply := runwick.rw_finish_job_v1(p_application, p_command_id, v_now, p_job_id, p_attempt_id, p_worker_id, p_token, p_generation,
        p_outcome, p_elapsed_ms, p_requested_delay_ms, p_error, p_entropy, p_faults);
    IF v_reply.effect <> 'Applied' THEN
        RETURN v_reply;
    END IF;

    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_reply.result, v_now);
    PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault
    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.finish_v3(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_job_id uuid, p_attempt_id uuid, p_worker_id uuid, p_token uuid, p_generation integer, p_outcome text, p_elapsed_ms bigint, p_requested_delay_ms bigint, p_error jsonb, p_entropy bigint, p_usage jsonb, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
BEGIN
    v_reply := runwick.finish_v2(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged,
        p_job_id, p_attempt_id, p_worker_id, p_token, p_generation, p_outcome, p_elapsed_ms, p_requested_delay_ms, p_error, p_entropy,
        p_faults);
    IF p_usage IS NOT NULL AND v_reply.effect = 'Applied' THEN
        UPDATE runwick.job_attempts SET usage = p_usage
        WHERE application = p_application AND attempt_id = p_attempt_id AND usage IS NULL;
    END IF;
    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.materialize_occurrences_v4(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_schedule_id uuid, p_expected_definition bigint, p_expected_control bigint, p_expected_cursor bigint, p_expected_episode uuid, p_cutoff timestamp with time zone, p_max_plan_bytes bigint, p_occ_scheduled timestamp with time zone[], p_occ_keys text[], p_occ_from timestamp with time zone[], p_occ_through timestamp with time zone[], p_occ_coalesced boolean[], p_after_through timestamp with time zone, p_after_next timestamp with time zone, p_after_scan timestamp with time zone, p_after_episode uuid, p_after_episode_cutoff timestamp with time zone, p_after_episode_emitted integer, p_after_episode_limit integer, p_review_reason text, p_clear boolean, p_audit_from timestamp with time zone[], p_audit_through timestamp with time zone[], p_audit_reasons text[], p_invalid text, p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_active_keys text[], p_window_keys text[], p_window_ms bigint[], p_business bytea[], p_policy bytea[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_scopes jsonb[], p_rates jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    RETURN runwick.rw_materialize_core_v1(p_application, p_command_id, p_not_after, p_class, p_schedule_id, p_expected_definition, p_expected_control,
        p_expected_cursor, p_expected_episode, p_cutoff, p_max_plan_bytes, p_occ_scheduled, p_occ_keys, p_occ_from,
        p_occ_through, p_occ_coalesced, p_after_through, p_after_next, p_after_scan, p_after_episode,
        p_after_episode_cutoff, p_after_episode_emitted, p_after_episode_limit, p_review_reason, p_clear, p_audit_from,
        p_audit_through, p_audit_reasons, p_invalid, p_job_ids, p_job_names, p_payload_versions, p_profile_ids,
        p_profile_versions, p_queues, p_priorities, p_not_before_ms, p_active_keys, p_window_keys, p_window_ms,
        p_business, p_policy, p_payloads, p_headers, p_max_executions, p_max_unstarted, p_timeouts, p_retry, p_unstarted,
        p_scopes, p_rates, p_faults);
END
$fn$;

CREATE FUNCTION runwick.materialize_schedule_group_v2(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_plans jsonb, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_gate runwick.rw_reply_v1;
    v_reply runwick.rw_reply_v1;
    v_plan runwick.rw_schedule_group_plan_v1;
    v_plans runwick.rw_schedule_group_plan_v1[];
    v_replies jsonb := '{}'::jsonb;
    v_pending uuid[] := '{}';
BEGIN
    IF p_staged OR p_plans IS NULL OR pg_catalog.jsonb_array_length(p_plans) NOT BETWEEN 2 AND 8 THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'invalid_schedule_group', NULL);
    END IF;
    v_gate := runwick.rw_gate_v1(p_application, p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain);
    IF v_gate.status IS NOT NULL THEN
        RETURN v_gate;
    END IF;

    SELECT pg_catalog.array_agg(x ORDER BY x.p_command_id) INTO v_plans
    FROM pg_catalog.jsonb_populate_recordset(NULL::runwick.rw_schedule_group_plan_v1, p_plans) AS x;

    -- This path accepts plans without dispatch-key or shared scope locks. The client also rejects these shapes
    -- before constructing the group. Reject malformed groups before creating any receipt.
    IF EXISTS (SELECT 1 FROM unnest(v_plans) AS p
               WHERE pg_catalog.cardinality(p.p_occ_keys) IS DISTINCT FROM 1
                  OR pg_catalog.cardinality(p.p_job_ids) IS DISTINCT FROM 1
                  OR p.p_expected_episode IS NOT NULL OR p.p_after_episode IS NOT NULL OR p.p_clear IS DISTINCT FROM false
                  OR p.p_review_reason IS NOT NULL OR pg_catalog.cardinality(p.p_audit_reasons) IS DISTINCT FROM 0
                  OR p.p_occ_from[1] IS NOT NULL OR p.p_occ_through[1] IS NOT NULL OR p.p_occ_coalesced[1] IS DISTINCT FROM false
                  OR p.p_active_keys[1] IS NOT NULL OR p.p_window_keys[1] IS NOT NULL)
       OR (SELECT count(DISTINCT p.p_schedule_id) FROM unnest(v_plans) AS p) <> pg_catalog.cardinality(v_plans)
       OR (SELECT count(DISTINCT p.p_command_id) FROM unnest(v_plans) AS p) <> pg_catalog.cardinality(v_plans)
       OR (SELECT count(DISTINCT p.p_job_ids[1]) FROM unnest(v_plans) AS p) <> pg_catalog.cardinality(v_plans)
       OR (SELECT sum(pg_catalog.length(p.p_payloads[1])) FROM unnest(v_plans) AS p) > 2097152 THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'invalid_schedule_group', NULL);
    END IF;

    FOREACH v_plan IN ARRAY v_plans LOOP
        BEGIN
            v_reply := runwick.rw_receipt_v1(p_application, p_class, v_plan.p_command_id, p_operation,
                v_plan.p_fingerprint, v_plan.p_not_after, p_deadline_cap);
            IF v_reply.status IS NULL THEN
                v_pending := pg_catalog.array_append(v_pending, v_plan.p_command_id);
            ELSIF v_reply.effect <> 'Applied' THEN
                RAISE SQLSTATE 'RWS32';
            ELSE
                v_replies := v_replies || pg_catalog.jsonb_build_object(v_plan.p_command_id::text, pg_catalog.to_jsonb(v_reply));
            END IF;
        EXCEPTION WHEN SQLSTATE 'RWS32' THEN
            -- Expiry or conflict can leave an undecided receipt in the subtransaction.
            v_replies := v_replies || pg_catalog.jsonb_build_object(v_plan.p_command_id::text, pg_catalog.to_jsonb(v_reply));
        END;
    END LOOP;

    PERFORM 1 FROM runwick.schedules AS s
    JOIN unnest(v_plans) AS p ON p.p_schedule_id = s.schedule_id
    WHERE s.application = p_application AND p.p_command_id = ANY (v_pending)
    ORDER BY s.schedule_id FOR UPDATE OF s;

    -- Take receipts in command order, schedule rows in schedule order, and unique job inserts in job order.
    -- Keep receipt locks across item savepoints so overlapping groups follow the same order.
    FOR v_plan IN
        SELECT p.* FROM unnest(v_plans) AS p
        WHERE p.p_command_id = ANY (v_pending)
        ORDER BY p.p_job_ids[1]
    LOOP
        BEGIN
            v_reply := runwick.rw_materialize_core_v1(p_application, v_plan.p_command_id, v_plan.p_not_after, p_class,
                v_plan.p_schedule_id,
                v_plan.p_expected_definition,
                v_plan.p_expected_control,
                v_plan.p_expected_cursor,
                v_plan.p_expected_episode,
                v_plan.p_cutoff,
                v_plan.p_max_plan_bytes,
                v_plan.p_occ_scheduled,
                v_plan.p_occ_keys,
                v_plan.p_occ_from,
                v_plan.p_occ_through,
                v_plan.p_occ_coalesced,
                v_plan.p_after_through,
                v_plan.p_after_next,
                v_plan.p_after_scan,
                v_plan.p_after_episode,
                v_plan.p_after_episode_cutoff,
                v_plan.p_after_episode_emitted,
                v_plan.p_after_episode_limit,
                v_plan.p_review_reason,
                v_plan.p_clear,
                v_plan.p_audit_from,
                v_plan.p_audit_through,
                v_plan.p_audit_reasons,
                v_plan.p_invalid,
                v_plan.p_job_ids,
                v_plan.p_job_names,
                v_plan.p_payload_versions,
                v_plan.p_profile_ids,
                v_plan.p_profile_versions,
                v_plan.p_queues,
                v_plan.p_priorities,
                v_plan.p_not_before_ms,
                v_plan.p_active_keys,
                v_plan.p_window_keys,
                v_plan.p_window_ms,
                v_plan.p_business,
                v_plan.p_policy,
                v_plan.p_payloads,
                v_plan.p_headers,
                v_plan.p_max_executions,
                v_plan.p_max_unstarted,
                v_plan.p_timeouts,
                v_plan.p_retry,
                v_plan.p_unstarted,
                ARRAY['[]'::jsonb],
                ARRAY['[]'::jsonb], p_faults);
            IF v_reply.effect <> 'Applied' THEN
                RAISE SQLSTATE 'RWS31';
            END IF;
        EXCEPTION WHEN SQLSTATE 'RWS31' THEN
            -- Roll back the item effect while preserving its response. The receipt was seeded outside the savepoint.
            DELETE FROM runwick.storage_commands
            WHERE application = p_application AND retention_class = p_class
              AND command_id = v_plan.p_command_id AND result IS NULL;
        END;
        v_replies := v_replies || pg_catalog.jsonb_build_object(v_plan.p_command_id::text, pg_catalog.to_jsonb(v_reply));
    END LOOP;

    RETURN runwick.rw_applied_v1('Applied', NULL, runwick.ms_floor(pg_catalog.clock_timestamp()), v_replies);
END
$fn$;

CREATE FUNCTION runwick.materialize_schedule_group_v3(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_plans jsonb, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_plans runwick.rw_schedule_group_plan_v1[];
BEGIN
    -- Server fault hooks name the steps of version 2, so a call that arms one runs version 2.
    IF p_faults IS NULL AND NOT p_staged AND p_plans IS NOT NULL AND pg_catalog.jsonb_array_length(p_plans) BETWEEN 2 AND 8 THEN
        v_reply := runwick.rw_gate_v1(p_application, p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain);
        IF v_reply.status IS NOT NULL THEN
            RETURN v_reply;
        END IF;

        SELECT pg_catalog.array_agg(x ORDER BY x.p_command_id) INTO v_plans
        FROM pg_catalog.jsonb_populate_recordset(NULL::runwick.rw_schedule_group_plan_v1, p_plans) AS x;

        -- The shape version 2 accepts; anything else goes to version 2 for its refusal.
        IF NOT EXISTS (SELECT 1 FROM unnest(v_plans) AS p
                       WHERE pg_catalog.cardinality(p.p_occ_keys) IS DISTINCT FROM 1
                          OR pg_catalog.cardinality(p.p_job_ids) IS DISTINCT FROM 1
                          OR p.p_expected_episode IS NOT NULL OR p.p_after_episode IS NOT NULL OR p.p_clear IS DISTINCT FROM false
                          OR p.p_review_reason IS NOT NULL OR pg_catalog.cardinality(p.p_audit_reasons) IS DISTINCT FROM 0
                          OR p.p_occ_from[1] IS NOT NULL OR p.p_occ_through[1] IS NOT NULL OR p.p_occ_coalesced[1] IS DISTINCT FROM false
                          OR p.p_active_keys[1] IS NOT NULL OR p.p_window_keys[1] IS NOT NULL)
           AND (SELECT count(DISTINCT p.p_schedule_id) FROM unnest(v_plans) AS p) = pg_catalog.cardinality(v_plans)
           AND (SELECT count(DISTINCT p.p_command_id) FROM unnest(v_plans) AS p) = pg_catalog.cardinality(v_plans)
           AND (SELECT count(DISTINCT p.p_job_ids[1]) FROM unnest(v_plans) AS p) = pg_catalog.cardinality(v_plans)
           AND (SELECT sum(pg_catalog.length(p.p_payloads[1])) FROM unnest(v_plans) AS p) <= 2097152 THEN
            BEGIN
                v_reply := runwick.rw_schedule_group_set_v1(p_application, p_operation, p_class, p_deadline_cap, v_plans);
            EXCEPTION WHEN SQLSTATE 'RWS33' OR unique_violation THEN
                v_reply := NULL;
            END;
            IF v_reply.status IS NOT NULL THEN
                RETURN v_reply;
            END IF;
        END IF;
    END IF;

    RETURN runwick.materialize_schedule_group_v2(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class,
        p_deadline_cap, p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged, p_plans, p_faults);
END
$fn$;

CREATE FUNCTION runwick.ms_floor(ts timestamp with time zone) RETURNS timestamp with time zone
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN (date_trunc('milliseconds'::text, (ts AT TIME ZONE 'UTC'::text)) AT TIME ZONE 'UTC'::text);

CREATE FUNCTION runwick.ms_ceil(ts timestamp with time zone) RETURNS timestamp with time zone
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN CASE WHEN (runwick.ms_floor(ts) = ts) THEN ts ELSE (runwick.ms_floor(ts) + '00:00:00.001'::interval) END;

CREATE FUNCTION runwick.publish_presence_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_instance_id uuid, p_process_id integer, p_host_name text, p_build_id text, p_status text, p_capability_revision bigint, p_presence_sequence bigint, p_subscriptions jsonb, p_pool_targets jsonb, p_expiry interval, p_names text[], p_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_clock timestamptz;
    v_now timestamptz;
    v_expires timestamptz;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    INSERT INTO runwick.worker_instances AS w (
        application, instance_id, process_id, host_name, build_id, status,
        capability_revision, presence_sequence, subscriptions, pool_targets, started_at, heartbeat_at, expires_at)
    VALUES (p_application, p_instance_id, p_process_id, p_host_name, p_build_id, p_status,
            p_capability_revision, p_presence_sequence, p_subscriptions, p_pool_targets, v_now, v_now, runwick.ms_floor(v_now + p_expiry))
    ON CONFLICT (application, instance_id) DO UPDATE
    SET status = EXCLUDED.status,
        capability_revision = EXCLUDED.capability_revision,
        presence_sequence = EXCLUDED.presence_sequence,
        subscriptions = EXCLUDED.subscriptions,
        pool_targets = EXCLUDED.pool_targets,
        heartbeat_at = EXCLUDED.heartbeat_at,
        expires_at = EXCLUDED.expires_at
    WHERE w.presence_sequence < EXCLUDED.presence_sequence
    RETURNING w.expires_at INTO v_expires;
    PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault
    IF v_expires IS NULL THEN
        RETURN runwick.rw_no_effect_v1('VersionConflict', 'presence_sequence_stale', v_now);
    END IF;

    IF pg_catalog.cardinality(p_names) > 0 THEN
        INSERT INTO runwick.worker_capabilities (
            application, instance_id, capability_revision, job_name, payload_version, serializer_profile_id, serializer_profile_version)
        SELECT p_application, p_instance_id, p_capability_revision, c.name, c.version, c.profile_id, c.profile_version
        FROM unnest(p_names, p_versions, p_profile_ids, p_profile_versions) AS c(name, version, profile_id, profile_version)
        ON CONFLICT DO NOTHING;
        PERFORM runwick.rw_fault('AfterMutation', 2, p_faults); -- rw:fault
    END IF;

    -- Queue subscriptions as join rows; instance IDs are never reused, so insert-if-absent is complete.
    IF pg_catalog.cardinality(p_queues) > 0 THEN
        INSERT INTO runwick.worker_subscriptions (application, instance_id, queue)
        SELECT p_application, p_instance_id, q.queue
        FROM unnest(p_queues) AS q(queue)
        ORDER BY q.queue COLLATE "C"
        ON CONFLICT DO NOTHING;
        PERFORM runwick.rw_fault('AfterMutation', CASE WHEN pg_catalog.cardinality(p_names) > 0 THEN 3 ELSE 2 END, p_faults); -- rw:fault
    END IF;

    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, pg_catalog.jsonb_build_object('expiresAt', runwick.rw_ms_v1(v_expires)));
END
$fn$;

CREATE FUNCTION runwick.publish_presence_v2(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_instance_id uuid, p_process_id integer, p_host_name text, p_build_id text, p_status text, p_capability_revision bigint, p_presence_sequence bigint, p_subscriptions jsonb, p_pool_targets jsonb, p_expiry interval, p_names text[], p_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_detail jsonb, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
BEGIN
    v_reply := runwick.publish_presence_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged,
        p_instance_id, p_process_id, p_host_name, p_build_id, p_status, p_capability_revision,
        p_presence_sequence, p_subscriptions, p_pool_targets, p_expiry,
        p_names, p_versions, p_profile_ids, p_profile_versions, p_queues, p_faults);
    IF v_reply.effect = 'Applied' THEN
        UPDATE runwick.worker_instances SET detail = p_detail
        WHERE application = p_application AND instance_id = p_instance_id AND presence_sequence = p_presence_sequence;
    END IF;
    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.receive_outbox_group_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_items jsonb, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_gate runwick.rw_reply_v1;
    v_reply runwick.rw_reply_v1;
    v_item runwick.rw_outbox_group_item_v1;
    v_items runwick.rw_outbox_group_item_v1[];
    v_replies jsonb := '{}'::jsonb;
BEGIN
    IF p_staged OR p_items IS NULL OR pg_catalog.jsonb_array_length(p_items) NOT BETWEEN 2 AND 16 THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'invalid_outbox_group', NULL);
    END IF;
    v_gate := runwick.rw_gate_v1(p_application, p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain);
    IF v_gate.status IS NOT NULL THEN
        RETURN v_gate;
    END IF;

    -- Command-ID order keeps receipt locks in one order across overlapping groups and singleton retries.
    SELECT pg_catalog.array_agg(x ORDER BY x.p_command_id) INTO v_items
    FROM pg_catalog.jsonb_populate_recordset(NULL::runwick.rw_outbox_group_item_v1, p_items) AS x;

    -- Plain items only (one job, no keys, no scopes, no rates), distinct commands and messages. Checked before any receipt.
    IF EXISTS (SELECT 1 FROM unnest(v_items) AS p
               WHERE pg_catalog.cardinality(p.p_job_ids) IS DISTINCT FROM 1
                  OR p.p_active_keys[1] IS NOT NULL OR p.p_window_keys[1] IS NOT NULL)
       OR (SELECT count(DISTINCT p.p_command_id) FROM unnest(v_items) AS p) <> pg_catalog.cardinality(v_items)
       OR (SELECT count(DISTINCT (p.p_source_store_id, p.p_message_id)) FROM unnest(v_items) AS p) <> pg_catalog.cardinality(v_items)
       OR (SELECT sum(pg_catalog.length(p.p_payloads[1])) FROM unnest(v_items) AS p) > 2097152 THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'invalid_outbox_group', NULL);
    END IF;

    FOREACH v_item IN ARRAY v_items LOOP
        BEGIN
            v_reply := runwick.receive_outbox_v3(p_application, v_item.p_command_id, 'ReceiveOutbox', v_item.p_not_after,
                v_item.p_fingerprint, p_class, p_deadline_cap, p_store_id, p_revisions, p_epoch, p_capabilities, false,
                p_allow_drain, false,
                v_item.p_source_store_id, v_item.p_message_id, v_item.p_delivery_fingerprint, v_item.p_accept_until,
                v_item.p_profile, v_item.p_invalid,
                v_item.p_job_ids, v_item.p_job_names, v_item.p_payload_versions, v_item.p_profile_ids, v_item.p_profile_versions,
                v_item.p_queues, v_item.p_priorities, v_item.p_not_before_ms, v_item.p_active_keys, v_item.p_window_keys,
                v_item.p_window_ms, v_item.p_business, v_item.p_policy, v_item.p_payloads, v_item.p_headers,
                v_item.p_max_executions, v_item.p_max_unstarted, v_item.p_timeouts, v_item.p_retry, v_item.p_unstarted,
                ARRAY['[]'::jsonb], ARRAY['[]'::jsonb], p_faults);
            IF v_reply.effect <> 'Applied' THEN
                RAISE SQLSTATE 'RWS41';
            END IF;
        EXCEPTION WHEN SQLSTATE 'RWS41' THEN
            -- The subtransaction rolled the item back, its receipt placeholder included; the reply is kept.
            NULL;
        END;
        v_replies := v_replies || pg_catalog.jsonb_build_object(v_item.p_command_id::text, pg_catalog.to_jsonb(v_reply));
    END LOOP;

    RETURN runwick.rw_applied_v1('Applied', NULL, runwick.ms_floor(pg_catalog.clock_timestamp()), v_replies);
END
$fn$;

CREATE FUNCTION runwick.receive_outbox_v3(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_source_store_id uuid, p_message_id uuid, p_delivery_fingerprint bytea, p_accept_until timestamp with time zone, p_profile text, p_invalid text, p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_active_keys text[], p_window_keys text[], p_window_ms bigint[], p_business bytea[], p_policy bytea[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_scopes jsonb[], p_rates jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_found boolean;
    v_job uuid;
    v_disposition text;
    v_match text;
    v_drift boolean;
    v_delivered timestamptz;
    v_accept timestamptz;
    v_confirmed text;
    v_stored_fingerprint bytea;
    v_clock timestamptz;
    v_now timestamptz;
    v_steps integer := 0;
    v_reject runwick.rw_reply_v1;
    v_core record;
    v_items jsonb;
    v_n integer;
    v_result jsonb;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- The delivery identity: serializes every transport command for one identity without a placeholder row.
    PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(
        'runwick.outbox/' || p_application || '/' || p_source_store_id::text || '/' || p_message_id::text, 0));
    SELECT d.job_id, d.disposition, d.duplicate_match, d.policy_drift, d.delivered_at, d.accept_until, d.confirmed_profile,
           d.delivery_fingerprint
    INTO v_job, v_disposition, v_match, v_drift, v_delivered, v_accept, v_confirmed, v_stored_fingerprint
    FROM runwick.outbox_deliveries AS d
    WHERE d.application = p_application AND d.source_store_id = p_source_store_id AND d.message_id = p_message_id
    FOR UPDATE;
    v_found := FOUND;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    IF p_not_after - v_now > p_deadline_cap THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'deadline_too_far', v_now);
    END IF;

    -- A retained mapping answers every later transport command for the identity, even after AcceptUntil.
    IF v_found THEN
        IF v_stored_fingerprint <> p_delivery_fingerprint THEN
            RETURN runwick.rw_no_effect_v1('CommandConflict', 'delivery_conflict', v_now, NULL, v_job);
        END IF;

        v_result := pg_catalog.jsonb_build_object('jobId', v_job, 'disposition', v_disposition, 'match', v_match,
            'policyDrift', v_drift, 'firstDelivery', false, 'deliveredAt', runwick.rw_ms_v1(v_delivered),
            'acceptUntil', runwick.rw_ms_v1(v_accept), 'confirmedProfile', v_confirmed);
        PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_now);
        RETURN runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
    END IF;

    IF v_now >= p_accept_until THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'delivery_horizon_passed', v_now);
    END IF;

    SELECT c.p_steps, c.p_now, c.o_reject, c.o_items INTO v_core
    FROM runwick.rw_dispatch_core_v3(p_application, p_command_id, p_not_after, false, 'initial', p_invalid,
        p_job_ids, p_job_names, p_payload_versions, p_profile_ids, p_profile_versions, p_queues, p_priorities, p_not_before_ms,
        p_active_keys, p_window_keys, p_window_ms, p_business, p_policy, p_payloads, p_headers, p_max_executions, p_max_unstarted,
        p_timeouts, p_retry, p_unstarted, p_scopes, p_rates, p_faults, v_steps, NULL) AS c;
    v_steps := v_core.p_steps;
    v_now := v_core.p_now;
    v_reject := v_core.o_reject;
    v_items := v_core.o_items;
    IF v_reject.status IS NOT NULL THEN
        RETURN v_reject;
    END IF;

    -- The dispatch core re-read the clock after its own locks: the cutoff is checked at that decision instant.
    IF v_now >= p_accept_until THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'delivery_horizon_passed', v_now);
    END IF;

    v_job := (v_items -> 0 ->> 'jobId')::uuid;
    INSERT INTO runwick.outbox_deliveries (
        application, source_store_id, message_id, delivery_fingerprint, fingerprint_version, accept_until, retain_until,
        job_id, disposition, duplicate_match, policy_drift, confirmed_profile, first_command_id, delivered_at)
    VALUES (p_application, p_source_store_id, p_message_id, p_delivery_fingerprint, 1, p_accept_until, p_accept_until + interval '24 hours',
            v_job, v_items -> 0 ->> 'disposition', v_items -> 0 ->> 'match', (v_items -> 0 ->> 'policyDrift')::boolean,
            p_profile, p_command_id, v_now);
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> 1 THEN
        RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
    END IF;

    v_steps := v_steps + 1;
    PERFORM runwick.rw_fault('AfterMutation', v_steps, p_faults); -- rw:fault
    v_result := pg_catalog.jsonb_build_object('jobId', v_job, 'disposition', v_items -> 0 ->> 'disposition',
        'match', v_items -> 0 ->> 'match', 'policyDrift', (v_items -> 0 ->> 'policyDrift')::boolean, 'firstDelivery', true,
        'deliveredAt', runwick.rw_ms_v1(v_now), 'acceptUntil', runwick.rw_ms_v1(p_accept_until), 'confirmedProfile', p_profile);
    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_now);
    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
END
$fn$;

CREATE FUNCTION runwick.recover_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_job_id uuid, p_attempt_id uuid, p_token uuid, p_entropy bigint, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_state text;
    v_generation integer;
    v_revision bigint;
    v_attempt uuid;
    v_token uuid;
    v_lease timestamptz;
    v_cancel boolean;
    v_active_key text;
    v_job_name text;
    v_max_executions integer;
    v_max_unstarted integer;
    v_started integer;
    v_unstarted integer;
    v_retry jsonb;
    v_unstarted_retry jsonb;
    v_reserved boolean;
    v_k integer;
    v_new_state text;
    v_reason text;
    v_outcome text;
    v_policy jsonb;
    v_clock timestamptz;
    v_now timestamptz;
    v_delay bigint;
    v_eligible timestamptz;
    v_new_revision bigint;
    v_step integer := 0;
    v_n integer;
    v_result jsonb;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- J
    SELECT j.state, j.generation, j.revision, j.current_attempt_id, j.ownership_token, j.lease_expires_at,
           j.cancel_requested_at IS NOT NULL, j.active_unique_key, j.job_name
    INTO v_state, v_generation, v_revision, v_attempt, v_token, v_lease, v_cancel, v_active_key, v_job_name
    FROM runwick.jobs AS j
    WHERE j.application = p_application AND j.job_id = p_job_id
    FOR NO KEY UPDATE;
    IF NOT FOUND THEN
        RETURN runwick.rw_no_effect_v1('NotFound', 'job_not_found', NULL);
    END IF;

    IF v_attempt IS DISTINCT FROM p_attempt_id OR v_token IS DISTINCT FROM p_token OR v_state NOT IN ('reserved', 'running') THEN
        RETURN runwick.rw_no_effect_v1('StaleLease', 'stale_lease', NULL);
    END IF;

    -- G
    SELECT g.max_executions, g.max_unstarted_abandonments, g.started_count, g.consecutive_unstarted_count,
           g.retry_policy, g.unstarted_retry_policy
    INTO v_max_executions, v_max_unstarted, v_started, v_unstarted, v_retry, v_unstarted_retry
    FROM runwick.job_generations AS g
    WHERE g.application = p_application AND g.job_id = p_job_id AND g.generation = v_generation;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'generation row missing' USING ERRCODE = 'RWI04';
    END IF;

    v_reserved := v_state = 'reserved';
    v_k := v_unstarted + 1;
    IF v_reserved AND v_cancel THEN
        v_new_state := 'cancelled'; v_reason := 'cancelled_before_start';
    ELSIF v_reserved AND v_k >= v_max_unstarted THEN
        v_new_state := 'failed'; v_reason := 'reservation_abandonment_exhausted';
    ELSIF v_reserved THEN
        v_new_state := CASE WHEN v_started = 0 THEN 'pending' ELSE 'retrying' END;
    ELSIF v_cancel THEN
        v_new_state := 'cancelled'; v_reason := 'cancellation_requested';
    ELSIF v_started < v_max_executions THEN
        v_new_state := 'retrying';
    ELSE
        v_new_state := 'failed'; v_reason := 'execution_budget_exhausted';
    END IF;

    -- K (a terminal close only), then S.
    IF v_new_state IN ('succeeded', 'failed', 'cancelled') AND v_active_key IS NOT NULL THEN
        PERFORM 1 FROM runwick.dispatch_keys
        WHERE application = p_application AND job_name = v_job_name AND key_kind = 'active' AND key = v_active_key
        FOR UPDATE;
    END IF;

    PERFORM 1
    FROM runwick.concurrency_scopes AS s
    WHERE s.application = p_application
      AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                         WHERE r.application = p_application AND r.job_id = p_job_id)
    ORDER BY s.scope_id
    FOR UPDATE OF s;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    IF v_lease > v_now THEN
        RETURN runwick.rw_no_effect_v1('StaleLease', 'lease_renewed', v_now);
    END IF;

    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    IF v_reserved AND NOT v_cancel THEN
        UPDATE runwick.job_generations
        SET consecutive_unstarted_count = consecutive_unstarted_count + 1
        WHERE application = p_application AND job_id = p_job_id AND generation = v_generation;
        GET DIAGNOSTICS v_n = ROW_COUNT;
        IF v_n <> 1 THEN
            RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
        END IF;

        v_step := v_step + 1;
        PERFORM runwick.rw_fault('AfterMutation', v_step, p_faults); -- rw:fault
    END IF;

    IF v_new_state NOT IN ('succeeded', 'failed', 'cancelled') THEN
        v_policy := CASE WHEN v_reserved THEN v_unstarted_retry ELSE v_retry END;
        v_delay := runwick.rw_retry_delay_v1(CASE WHEN v_reserved THEN v_k ELSE v_started END,
            (v_policy ->> 'initialDelay')::bigint, (v_policy ->> 'maximumDelay')::bigint, p_entropy);
        v_eligible := v_now + v_delay * interval '1 millisecond';
    END IF;

    v_outcome := CASE WHEN v_reserved THEN 'abandoned_before_start' ELSE 'abandoned_running' END;
    v_new_revision := runwick.rw_close_v1(p_application, p_command_id, v_now, p_job_id, p_attempt_id, p_token, v_generation,
        v_revision, v_job_name, v_active_key, v_outcome, v_new_state, v_reason, 'attempt_recovered',
        NULL, v_delay, v_eligible, NULL, NULL);
    v_step := v_step + 1;
    PERFORM runwick.rw_fault('AfterMutation', v_step, p_faults); -- rw:fault
    v_result := pg_catalog.jsonb_build_object('jobId', p_job_id, 'generation', v_generation, 'revision', v_new_revision,
        'state', v_new_state, 'attemptId', p_attempt_id, 'attemptOutcome', v_outcome, 'disposition', v_new_state,
        'terminalReason', v_reason, 'eligibleAt', runwick.rw_ms_v1(v_eligible), 'retryDelay', v_delay);
    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_now);
    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
END
$fn$;

CREATE FUNCTION runwick.release_reservation_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_job_id uuid, p_attempt_id uuid, p_worker_id uuid, p_token uuid, p_generation integer, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_found boolean;
    v_state text;
    v_generation integer;
    v_revision bigint;
    v_attempt uuid;
    v_worker uuid;
    v_token uuid;
    v_lease timestamptz;
    v_cancel boolean;
    v_active_key text;
    v_job_name text;
    v_eligible_at timestamptz;
    v_started integer;
    v_new_state text;
    v_clock timestamptz;
    v_now timestamptz;
    v_new_revision bigint;
    v_result jsonb;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- J
    SELECT j.state, j.generation, j.revision, j.current_attempt_id, j.worker_instance_id, j.ownership_token,
           j.lease_expires_at, j.cancel_requested_at IS NOT NULL, j.active_unique_key, j.job_name, j.eligible_at
    INTO v_state, v_generation, v_revision, v_attempt, v_worker, v_token, v_lease, v_cancel, v_active_key, v_job_name, v_eligible_at
    FROM runwick.jobs AS j
    WHERE j.application = p_application AND j.job_id = p_job_id
    FOR NO KEY UPDATE;
    v_found := FOUND;

    IF v_found THEN
        -- G, then K (a cancelled release only) and S.
        SELECT g.started_count INTO v_started
        FROM runwick.job_generations AS g
        WHERE g.application = p_application AND g.job_id = p_job_id AND g.generation = v_generation;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'generation row missing' USING ERRCODE = 'RWI04';
        END IF;

        IF v_cancel AND v_active_key IS NOT NULL THEN
            PERFORM 1 FROM runwick.dispatch_keys
            WHERE application = p_application AND job_name = v_job_name AND key_kind = 'active' AND key = v_active_key
            FOR UPDATE;
        END IF;

        PERFORM 1
        FROM runwick.concurrency_scopes AS s
        WHERE s.application = p_application
          AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                             WHERE r.application = p_application AND r.job_id = p_job_id)
        ORDER BY s.scope_id
        FOR UPDATE OF s;
    END IF;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    v_reply := runwick.rw_ownership_v1(v_found, v_state, v_attempt, v_token, v_worker, v_generation, v_lease,
        p_attempt_id, p_token, p_worker_id, p_generation, v_now, ARRAY['reserved']);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    v_new_state := CASE WHEN v_cancel THEN 'cancelled' WHEN v_started = 0 THEN 'pending' ELSE 'retrying' END;
    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    v_new_revision := runwick.rw_close_v1(p_application, p_command_id, v_now, p_job_id, p_attempt_id, p_token, v_generation,
        v_revision, v_job_name, v_active_key, 'released', v_new_state, CASE WHEN v_cancel THEN 'cancelled_before_start' END,
        'attempt_released', NULL, NULL, NULL, NULL, NULL);
    PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault
    v_result := pg_catalog.jsonb_build_object('jobId', p_job_id, 'generation', v_generation, 'revision', v_new_revision,
        'state', v_new_state, 'attemptId', p_attempt_id, 'disposition', v_new_state,
        'eligibleAt', CASE WHEN v_cancel THEN NULL ELSE runwick.rw_ms_v1(v_eligible_at) END);
    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_now);
    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
END
$fn$;

CREATE FUNCTION runwick.renew_many_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_job_ids uuid[], p_attempt_ids uuid[], p_worker_ids uuid[], p_tokens uuid[], p_generations integer[], p_lease interval, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_clock timestamptz;
    v_now timestamptz;
    v_expiry timestamptz;
    v_i integer;
    v_found boolean;
    v_state text;
    v_generation integer;
    v_attempt uuid;
    v_worker uuid;
    v_token uuid;
    v_lease timestamptz;
    v_cancel timestamptz;
    v_required uuid[];
    v_held uuid[];
    v_items jsonb := '[]'::jsonb;
    v_renew integer[] := '{}';
    v_previous timestamptz[] := '{}';
    v_updated uuid[];
    v_ok boolean;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- J: every job in UUID order (rank 5); then S: every required scope of those jobs in UUID order (rank 7).
    PERFORM 1 FROM runwick.jobs
    WHERE application = p_application AND job_id = ANY (p_job_ids)
    ORDER BY job_id
    FOR NO KEY UPDATE;

    PERFORM 1
    FROM runwick.concurrency_scopes AS s
    WHERE s.application = p_application
      AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                         WHERE r.application = p_application AND r.job_id = ANY (p_job_ids))
    ORDER BY s.scope_id
    FOR UPDATE OF s;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    v_expiry := runwick.ms_floor(v_now + p_lease);

    -- Each lease is checked against its locked row exactly as Renew/1 checks it, then its permit set (03 §7.2).
    FOR v_i IN 1 .. pg_catalog.cardinality(p_job_ids) LOOP
        SELECT j.state, j.generation, j.current_attempt_id, j.worker_instance_id, j.ownership_token, j.lease_expires_at,
               j.cancel_requested_at
        INTO v_state, v_generation, v_attempt, v_worker, v_token, v_lease, v_cancel
        FROM runwick.jobs AS j
        WHERE j.application = p_application AND j.job_id = p_job_ids[v_i];
        v_found := FOUND;

        v_reply := runwick.rw_ownership_v1(v_found, v_state, v_attempt, v_token, v_worker, v_generation, v_lease,
            p_attempt_ids[v_i], p_tokens[v_i], p_worker_ids[v_i], p_generations[v_i], v_now, ARRAY['reserved', 'running']);
        IF v_reply.status IS NOT NULL THEN
            v_items := v_items || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('status', v_reply.status, 'code', v_reply.code));
            CONTINUE;
        END IF;

        SELECT COALESCE(pg_catalog.array_agg(r.scope_id ORDER BY r.scope_id), '{}') INTO v_required
        FROM runwick.job_concurrency_requirements AS r
        WHERE r.application = p_application AND r.job_id = p_job_ids[v_i];

        SELECT COALESCE(pg_catalog.array_agg(p.scope_id ORDER BY p.scope_id), '{}') INTO v_held
        FROM runwick.concurrency_permits AS p
        WHERE p.application = p_application AND p.job_id = p_job_ids[v_i] AND p.attempt_id = p_attempt_ids[v_i]
          AND p.ownership_token = p_tokens[v_i] AND p.lease_expires_at = v_lease;

        IF v_held <> v_required THEN
            v_items := v_items || pg_catalog.jsonb_build_array(
                pg_catalog.jsonb_build_object('status', 'InvariantFault', 'code', 'permit_set_mismatch'));
            CONTINUE;
        END IF;

        v_items := v_items || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('status', 'Applied',
            'leaseExpiresAt', runwick.rw_ms_v1(v_expiry), 'cancelRequested', v_cancel IS NOT NULL));
        v_renew := v_renew || v_i;
        v_previous := v_previous || v_lease;
    END LOOP;

    IF pg_catalog.cardinality(v_renew) = 0 THEN
        -- Nothing passed: the reply is the per-lease refusals, with no write.
        RETURN runwick.rw_applied_v1('Applied', NULL, v_now, pg_catalog.jsonb_build_object('items', v_items));
    END IF;

    -- One set-based update per table, each row fenced by its own lease; checked per lease below.
    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    WITH u AS (
        UPDATE runwick.jobs AS j
        SET lease_expires_at = v_expiry
        FROM unnest(v_renew) AS l(i)
        WHERE j.application = p_application AND j.job_id = p_job_ids[l.i]
          AND j.current_attempt_id = p_attempt_ids[l.i] AND j.ownership_token = p_tokens[l.i]
          AND j.worker_instance_id = p_worker_ids[l.i] AND j.generation = p_generations[l.i]
          AND j.state IN ('reserved', 'running') AND j.lease_expires_at > v_now
        RETURNING j.job_id)
    SELECT COALESCE(pg_catalog.array_agg(u.job_id ORDER BY u.job_id), '{}') INTO v_updated FROM u;

    WITH u AS (
        UPDATE runwick.concurrency_permits AS p
        SET lease_expires_at = v_expiry
        FROM unnest(v_renew, v_previous) AS l(i, previous)
        WHERE p.application = p_application AND p.job_id = p_job_ids[l.i] AND p.attempt_id = p_attempt_ids[l.i]
          AND p.ownership_token = p_tokens[l.i] AND p.lease_expires_at = l.previous
        RETURNING p.job_id, p.scope_id)
    SELECT v_updated = ARRAY(SELECT p_job_ids[l.i] FROM unnest(v_renew) AS l(i) ORDER BY 1)
       AND NOT EXISTS (
           SELECT 1 FROM unnest(v_renew) AS l(i)
           WHERE ARRAY(SELECT u.scope_id FROM u WHERE u.job_id = p_job_ids[l.i] ORDER BY 1)
              <> ARRAY(SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                       WHERE r.application = p_application AND r.job_id = p_job_ids[l.i] ORDER BY 1))
    INTO v_ok;
    PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault

    -- Every lease was checked under its locks, so a count that differs is a broken invariant: nothing commits.
    IF NOT v_ok THEN
        RETURN runwick.rw_no_effect_v1('InvariantFault', 'permit_set_mismatch', v_now);
    END IF;

    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, pg_catalog.jsonb_build_object('items', v_items));
END
$fn$;

CREATE FUNCTION runwick.renew_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_job_id uuid, p_attempt_id uuid, p_worker_id uuid, p_token uuid, p_generation integer, p_lease interval, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_found boolean;
    v_state text;
    v_generation integer;
    v_attempt uuid;
    v_worker uuid;
    v_token uuid;
    v_lease timestamptz;
    v_cancel timestamptz;
    v_scopes uuid[];
    v_renewed uuid[];
    v_clock timestamptz;
    v_now timestamptz;
    v_expiry timestamptz;
    v_n integer;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- J (04 §7.6)
    SELECT j.state, j.generation, j.current_attempt_id, j.worker_instance_id, j.ownership_token, j.lease_expires_at, j.cancel_requested_at
    INTO v_state, v_generation, v_attempt, v_worker, v_token, v_lease, v_cancel
    FROM runwick.jobs AS j
    WHERE j.application = p_application AND j.job_id = p_job_id
    FOR NO KEY UPDATE;
    v_found := FOUND;

    -- S: the job's required scopes in UUID order (no rows when there is no job).
    SELECT COALESCE(pg_catalog.array_agg(x.scope_id ORDER BY x.scope_id), '{}') INTO v_scopes
    FROM (SELECT s.scope_id
          FROM runwick.concurrency_scopes AS s
          WHERE s.application = p_application
            AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                               WHERE r.application = p_application AND r.job_id = p_job_id)
          ORDER BY s.scope_id
          FOR UPDATE OF s) AS x;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    v_reply := runwick.rw_ownership_v1(v_found, v_state, v_attempt, v_token, v_worker, v_generation, v_lease,
        p_attempt_id, p_token, p_worker_id, p_generation, v_now, ARRAY['reserved', 'running']);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    v_expiry := runwick.ms_floor(v_now + p_lease);
    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    UPDATE runwick.jobs
    SET lease_expires_at = v_expiry
    WHERE application = p_application AND job_id = p_job_id
      AND current_attempt_id = p_attempt_id AND ownership_token = p_token AND worker_instance_id = p_worker_id
      AND generation = p_generation AND state IN ('reserved', 'running') AND lease_expires_at > v_now;
    GET DIAGNOSTICS v_n = ROW_COUNT;

    WITH u AS (
        UPDATE runwick.concurrency_permits
        SET lease_expires_at = v_expiry
        WHERE application = p_application AND job_id = p_job_id AND attempt_id = p_attempt_id AND ownership_token = p_token
          AND lease_expires_at = v_lease
        RETURNING scope_id)
    SELECT COALESCE(pg_catalog.array_agg(u.scope_id ORDER BY u.scope_id), '{}') INTO v_renewed FROM u;
    PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault

    IF v_n <> 1 THEN
        RETURN runwick.rw_no_effect_v1('StaleLease', 'lease_expired', v_now);
    END IF;

    IF v_renewed <> v_scopes THEN
        RETURN runwick.rw_no_effect_v1('InvariantFault', 'permit_set_mismatch', v_now);
    END IF;

    RETURN runwick.rw_applied_v1('Applied', NULL, v_now,
        pg_catalog.jsonb_build_object('leaseExpiresAt', runwick.rw_ms_v1(v_expiry), 'cancelRequested', v_cancel IS NOT NULL));
END
$fn$;

CREATE FUNCTION runwick.reserve_and_begin_v3(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_queue text, p_priority text, p_after_eligible_at timestamp with time zone, p_after_job_id uuid, p_names text[], p_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_lease interval, p_worker_id uuid, p_tokens uuid[], p_min_defer interval, p_defer_jitters_ms integer[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS SETOF runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_job runwick.rw_reply_v1;
    v_paused boolean;
    v_max integer := pg_catalog.cardinality(p_tokens);
    v_ids uuid[];
    v_eligibles timestamptz[];
    v_closing uuid[];
    v_rated uuid[];
    v_scoped uuid[];
    v_set boolean;
    v_run_ids uuid[] := '{}';
    v_run_tokens uuid[] := '{}';
    v_run_ords integer[] := '{}';
    v_run_items jsonb;
    v_clock timestamptz;
    v_now timestamptz;
    v_i integer;
    v_items jsonb := '[]'::jsonb;
    v_begun uuid[] := '{}';
    v_first_blocked uuid;
    v_last_cursor jsonb;
    v_last_eligible timestamptz;
    v_last_job uuid;
    v_attempt uuid;
    v_generation integer;
    v_result jsonb;
BEGIN
    IF v_max IS NULL OR v_max < 1 OR v_max > 32 OR pg_catalog.cardinality(p_defer_jitters_ms) IS DISTINCT FROM v_max THEN
        RAISE EXCEPTION 'rw:reserve_and_begin bounds' USING ERRCODE = 'RWI04';
    END IF;

    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.replayed THEN
        RETURN NEXT v_reply;
        RETURN QUERY
            SELECT 'Payload'::text, 'Applied'::text, NULL::text, NULL::text, p.job_id, NULL::uuid, NULL::timestamptz, NULL::uuid,
                   NULL::timestamptz, true, NULL::jsonb, p.payload_utf8, p.headers, j.created_at
            FROM runwick.job_payloads AS p
            CROSS JOIN LATERAL (
                SELECT j.created_at FROM runwick.jobs AS j
                WHERE j.application = p_application AND j.job_id = p.job_id
                OFFSET 0
            ) AS j
            WHERE p.application = p_application
              AND p.job_id = ANY (ARRAY(
                  SELECT (i ->> 'jobId')::uuid FROM pg_catalog.jsonb_array_elements(v_reply.result -> 'items') AS i
                  WHERE i ->> 'status' = 'Applied'));
        RETURN;
    END IF;

    IF v_reply.status IS NOT NULL THEN
        RETURN NEXT v_reply;
        RETURN;
    END IF;

    -- Q (04 §7.3): a paused or unregistered queue claims nothing.
    SELECT q.paused INTO v_paused FROM runwick.queue_controls AS q
    WHERE q.application = p_application AND q.queue = p_queue
    FOR SHARE;
    IF NOT FOUND THEN
        RETURN NEXT runwick.rw_no_effect_v1('NoWork', 'queue_not_registered', NULL);
        RETURN;
    END IF;

    IF v_paused THEN
        RETURN NEXT runwick.rw_no_effect_v1('QueuePaused', 'queue_paused', NULL);
        RETURN;
    END IF;

    -- C: the candidate claim (Reserve's statement, up to v_max rows; skipped rows are other claimants').
    SELECT COALESCE(pg_catalog.array_agg(c.job_id ORDER BY c.eligible_at, c.job_id), '{}'),
           COALESCE(pg_catalog.array_agg(c.eligible_at ORDER BY c.eligible_at, c.job_id), '{}')
    INTO v_ids, v_eligibles
    FROM (SELECT j.job_id, j.eligible_at
          FROM runwick.jobs AS j
          WHERE j.application = p_application
            AND j.queue = p_queue
            AND j.priority = p_priority
            AND j.state IN ('pending', 'retrying')
            AND j.eligible_at <= pg_catalog.statement_timestamp()
            AND (p_after_job_id IS NULL OR (j.eligible_at, j.job_id) > (p_after_eligible_at, p_after_job_id))
            AND EXISTS (
                SELECT 1
                FROM unnest(p_names, p_versions, p_profile_ids, p_profile_versions) AS c(name, version, profile_id, profile_version)
                WHERE c.name = j.job_name AND c.version = j.payload_version
                  AND c.profile_id = j.serializer_profile_id
                  AND c.profile_version = j.serializer_profile_version)
          ORDER BY j.eligible_at, j.job_id
          LIMIT v_max
          FOR NO KEY UPDATE OF j SKIP LOCKED) AS c;
    IF pg_catalog.cardinality(v_ids) = 0 THEN
        RETURN NEXT runwick.rw_no_effect_v1('NoWork', 'no_work', NULL);
        RETURN;
    END IF;

    -- Begin plans, from the locked rows (a reservation changes neither the cancel request nor the budget), and the jobs
    -- that require a concurrency scope (Reserve's capacity check and fences).
    SELECT COALESCE(pg_catalog.array_agg(j.job_id) FILTER (WHERE j.cancel_requested_at IS NOT NULL OR g.started_count >= g.max_executions), '{}'),
           COALESCE(pg_catalog.array_agg(j.job_id) FILTER (WHERE j.cancel_requested_at IS NULL AND g.started_count < g.max_executions
               AND EXISTS (SELECT 1 FROM runwick.job_rate_requirements AS rr WHERE rr.application = j.application AND rr.job_id = j.job_id)), '{}'),
           COALESCE(pg_catalog.array_agg(j.job_id) FILTER (WHERE EXISTS (
               SELECT 1 FROM runwick.job_concurrency_requirements AS cr WHERE cr.application = j.application AND cr.job_id = j.job_id)), '{}')
    INTO v_closing, v_rated, v_scoped
    FROM runwick.jobs AS j
    JOIN runwick.job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
    WHERE j.application = p_application AND j.job_id = ANY (v_ids);

    -- K: active keys of the jobs whose Begin closes (rank 6, bytewise).
    IF pg_catalog.cardinality(v_closing) > 0 THEN
        PERFORM 1
        FROM runwick.dispatch_keys AS k
        JOIN runwick.jobs AS j ON j.application = k.application AND j.job_name = k.job_name AND j.active_unique_key = k.key
        WHERE j.application = p_application AND j.job_id = ANY (v_closing) AND k.key_kind = 'active'
        ORDER BY k.job_name COLLATE "C", k.key_kind COLLATE "C", k.key COLLATE "C"
        FOR UPDATE OF k;
    END IF;

    -- S: every scope any claimed job requires (rank 7, UUID order).
    PERFORM 1
    FROM runwick.concurrency_scopes AS s
    WHERE s.application = p_application
      AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                         WHERE r.application = p_application AND r.job_id = ANY (v_ids))
    ORDER BY s.scope_id
    FOR UPDATE OF s;

    -- R: every rate scope of the rated jobs (after all concurrency scopes, UUID order).
    IF pg_catalog.cardinality(v_rated) > 0 THEN
        PERFORM 1
        FROM runwick.rate_scopes AS s
        WHERE s.application = p_application
          AND s.rate_scope_id IN (SELECT r.rate_scope_id FROM runwick.job_rate_requirements AS r
                                  WHERE r.application = p_application AND r.job_id = ANY (v_rated))
        ORDER BY s.rate_scope_id
        FOR UPDATE OF s;
    END IF;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN NEXT runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
        RETURN;
    END IF;

    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault

    -- The set path needs a lease that outlives the decision (rw_begin_job_v1 refuses an expired one); the request bounds
    -- make that always so. A test session can turn the set path off to compare it with the per-job path.
    v_set := runwick.ms_floor(v_now + p_lease) > v_now;
    v_set := v_set AND pg_catalog.current_setting('runwick.claim_per_job', true) IS DISTINCT FROM 'on'; -- rw:fault

    -- In candidate order: a plain job joins the current run; any other job (and the end) first claims the run in one
    -- go, then goes through Reserve and Begin on its own, each decided at v_now against rows this transaction holds.
    FOR v_i IN 1 .. pg_catalog.cardinality(v_ids) + 1 LOOP
        IF v_i <= pg_catalog.cardinality(v_ids) AND v_set
           AND NOT (v_ids[v_i] = ANY (v_closing) OR v_ids[v_i] = ANY (v_rated) OR v_ids[v_i] = ANY (v_scoped)) THEN
            v_run_ids := v_run_ids || v_ids[v_i];
            v_run_tokens := v_run_tokens || p_tokens[v_i];
            v_run_ords := v_run_ords || v_i;
            CONTINUE;
        END IF;

        IF pg_catalog.cardinality(v_run_ids) > 0 THEN
            v_run_items := runwick.rw_claim_plain_v2(p_application, p_command_id, v_now, p_lease, p_worker_id, p_queue, p_priority,
                v_run_ids, v_run_tokens, v_run_ords);
            IF v_run_items IS NULL THEN
                -- A broken invariant rolls the whole command back.
                RETURN NEXT runwick.rw_no_effect_v1('InvariantFault', 'invalid_transition', v_now);
                RETURN;
            END IF;

            v_items := v_items || v_run_items;
            v_begun := v_begun || v_run_ids;
            PERFORM runwick.rw_fault('AfterMutation', o.k, p_faults) FROM unnest(v_run_ords) AS o(k); -- rw:fault
            v_run_ids := '{}';
            v_run_tokens := '{}';
            v_run_ords := '{}';
        END IF;

        EXIT WHEN v_i > pg_catalog.cardinality(v_ids);

        v_job := runwick.rw_reserve_job_v1(p_application, p_command_id, v_now, p_lease, p_worker_id, p_tokens[v_i], p_queue, p_priority,
            v_ids[v_i], NULL);
        IF v_job.status = 'CapacityBlocked' THEN
            v_first_blocked := COALESCE(v_first_blocked, v_job.blocked_scope_id);
            v_last_eligible := v_eligibles[v_i];
            v_last_job := v_ids[v_i];
            v_last_cursor := pg_catalog.jsonb_build_object('eligibleAt', runwick.rw_ms_v1(v_last_eligible), 'jobId', v_last_job);
            v_items := v_items || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('ordinal', v_i - 1, 'jobId', v_ids[v_i],
                'status', 'CapacityBlocked', 'code', 'capacity_blocked', 'blockedScopeId', v_job.blocked_scope_id, 'cursor', v_last_cursor));
            CONTINUE;
        END IF;

        IF v_job.effect <> 'Applied' THEN
            -- A broken invariant rolls the whole command back.
            RETURN NEXT v_job;
            RETURN;
        END IF;

        v_result := v_job.result;
        v_attempt := (v_result ->> 'attemptId')::uuid;
        v_generation := (v_result ->> 'generation')::integer;
        v_job := runwick.rw_begin_job_v1(p_application, p_command_id, v_now, v_ids[v_i], v_attempt, p_worker_id, p_tokens[v_i],
            v_generation, p_min_defer, p_defer_jitters_ms[v_i], NULL);
        IF v_job.effect <> 'Applied' THEN
            RETURN NEXT v_job;
            RETURN;
        END IF;

        IF v_job.status = 'Applied' THEN
            v_begun := v_begun || v_ids[v_i];
        END IF;

        v_items := v_items || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('ordinal', v_i - 1, 'jobId', v_ids[v_i],
            'status', v_job.status, 'code', v_job.code, 'reserve', v_result, 'begin', v_job.result));
        PERFORM runwick.rw_fault('AfterMutation', v_i, p_faults); -- rw:fault
    END LOOP;

    -- Nothing reserved: no effect, as a blocked Reserve (the first blocked scope; resume after the last candidate).
    IF v_first_blocked IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM pg_catalog.jsonb_array_elements(v_items) AS i WHERE i ->> 'status' <> 'CapacityBlocked') THEN
        RETURN NEXT runwick.rw_no_effect_v1('CapacityBlocked', 'capacity_blocked', v_now, NULL, NULL, v_first_blocked,
            v_last_eligible, v_last_job);
        RETURN;
    END IF;

    v_result := pg_catalog.jsonb_build_object('items', v_items);
    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_now);
    RETURN NEXT runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
    RETURN QUERY
        SELECT 'Payload'::text, 'Applied'::text, NULL::text, NULL::text, p.job_id, NULL::uuid, NULL::timestamptz, NULL::uuid,
               NULL::timestamptz, false, NULL::jsonb, p.payload_utf8, p.headers, j.created_at
        FROM runwick.job_payloads AS p
        CROSS JOIN LATERAL (
            SELECT j.created_at FROM runwick.jobs AS j
            WHERE j.application = p_application AND j.job_id = p.job_id
            OFFSET 0
        ) AS j
        WHERE p.application = p_application AND p.job_id = ANY (v_begun);
    RETURN;
END
$fn$;

CREATE FUNCTION runwick.reserve_v2(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean, p_queue text, p_priority text, p_after_eligible_at timestamp with time zone, p_after_job_id uuid, p_names text[], p_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_lease interval, p_worker_id uuid, p_token uuid, p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_paused boolean;
    v_job_id uuid;
    v_payload bytea;
    v_headers jsonb;
    v_created timestamptz;
    v_clock timestamptz;
    v_now timestamptz;
BEGIN
    v_reply := runwick.rw_frame_v1(p_application, p_command_id, p_operation, p_not_after, p_fingerprint, p_class, p_deadline_cap,
        p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain, p_staged);
    IF v_reply.replayed THEN
        -- The reservation's payload row is immutable; the receipt names the job.
        SELECT p.payload_utf8, p.headers, j.created_at INTO v_payload, v_headers, v_created
        FROM runwick.job_payloads AS p JOIN runwick.jobs AS j USING (application, job_id)
        WHERE p.application = p_application AND p.job_id = (v_reply.result ->> 'jobId')::uuid;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'payload row missing for a waiting job' USING ERRCODE = 'RWI04';
        END IF;

        v_reply.payload := v_payload;
        v_reply.headers := v_headers;
        v_reply.created_at := v_created;
        RETURN v_reply;
    END IF;

    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- Q (04 §7.3): a paused or unregistered queue claims nothing.
    SELECT q.paused INTO v_paused FROM runwick.queue_controls AS q
    WHERE q.application = p_application AND q.queue = p_queue
    FOR SHARE;
    IF NOT FOUND THEN
        RETURN runwick.rw_no_effect_v1('NoWork', 'queue_not_registered', NULL);
    END IF;

    IF v_paused THEN
        RETURN runwick.rw_no_effect_v1('QueuePaused', 'queue_paused', NULL);
    END IF;

    -- C: the candidate claim.
    SELECT j.job_id
    INTO v_job_id
    FROM runwick.jobs AS j
    WHERE j.application = p_application
      AND j.queue = p_queue
      AND j.priority = p_priority
      AND j.state IN ('pending', 'retrying')
      AND j.eligible_at <= pg_catalog.statement_timestamp()
      AND (p_after_job_id IS NULL OR (j.eligible_at, j.job_id) > (p_after_eligible_at, p_after_job_id))
      AND EXISTS (
          SELECT 1
          FROM unnest(p_names, p_versions, p_profile_ids, p_profile_versions) AS c(name, version, profile_id, profile_version)
          WHERE c.name = j.job_name AND c.version = j.payload_version
            AND c.profile_id = j.serializer_profile_id
            AND c.profile_version = j.serializer_profile_version)
    ORDER BY j.eligible_at, j.job_id
    LIMIT 1
    FOR NO KEY UPDATE OF j SKIP LOCKED;
    IF NOT FOUND THEN
        RETURN runwick.rw_no_effect_v1('NoWork', 'no_work', NULL);
    END IF;

    SELECT p.payload_utf8, p.headers, j.created_at INTO v_payload, v_headers, v_created
    FROM runwick.job_payloads AS p JOIN runwick.jobs AS j USING (application, job_id)
    WHERE p.application = p_application AND p.job_id = v_job_id;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'payload row missing for a waiting job' USING ERRCODE = 'RWI04';
    END IF;

    -- S: the job's scopes in UUID order, the last blocking lock.
    PERFORM 1
    FROM runwick.concurrency_scopes AS s
    WHERE s.application = p_application
      AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                         WHERE r.application = p_application AND r.job_id = v_job_id)
    ORDER BY s.scope_id
    FOR UPDATE OF s;

    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
    END IF;

    v_reply := runwick.rw_reserve_job_v1(p_application, p_command_id, v_now, p_lease, p_worker_id, p_token, p_queue, p_priority,
        v_job_id, p_faults);
    IF v_reply.effect <> 'Applied' THEN
        RETURN v_reply;
    END IF;

    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_reply.result, v_now);
    PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault
    v_reply.payload := v_payload;
    v_reply.headers := v_headers;
    v_reply.created_at := v_created;
    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.rw_applied_v1(p_status text, p_code text, p_decided_at timestamp with time zone, p_result jsonb, p_detail text DEFAULT NULL::text) RETURNS runwick.rw_reply_v1
    LANGUAGE sql IMMUTABLE
    AS $fn$
    SELECT ROW(p_status, 'Applied', p_code, p_detail, NULL::uuid, NULL::uuid, NULL::timestamptz, NULL::uuid, p_decided_at, false,
               p_result, NULL::bytea, NULL::jsonb, NULL::timestamptz)::runwick.rw_reply_v1
$fn$;

CREATE FUNCTION runwick.rw_begin_job_v1(p_application text, p_command_id uuid, p_now timestamp with time zone, p_job_id uuid, p_attempt_id uuid, p_worker_id uuid, p_token uuid, p_generation integer, p_min_defer interval, p_defer_jitter_ms integer, p_faults jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_found boolean;
    v_state text;
    v_generation integer;
    v_revision bigint;
    v_attempt uuid;
    v_worker uuid;
    v_token uuid;
    v_lease timestamptz;
    v_cancel timestamptz;
    v_active_key text;
    v_job_name text;
    v_max_executions integer;
    v_started integer;
    v_executions bigint;
    v_rated boolean;
    v_plan text;
    v_rate_ids uuid[] := '{}';
    v_limits integer[];
    v_windows bigint[];
    v_rate_revisions bigint[];
    v_last_decisions timestamptz[];
    v_not_befores timestamptz[];
    v_counts integer[];
    v_blocked uuid[];
    v_t timestamptz;
    v_hint timestamptz;
    v_oldest timestamptz;
    v_logical timestamptz;
    v_eligible timestamptz;
    v_outcome text;
    v_reason text;
    v_new_state text;
    v_code text;
    v_status text;
    v_new_revision bigint;
    v_n integer;
    v_i integer;
    v_execution_number integer;
    v_total bigint;
    v_result jsonb;
BEGIN
    -- J (locked by the caller)
    SELECT j.state, j.generation, j.revision, j.current_attempt_id, j.worker_instance_id, j.ownership_token,
           j.lease_expires_at, j.cancel_requested_at, j.active_unique_key, j.job_name
    INTO v_state, v_generation, v_revision, v_attempt, v_worker, v_token, v_lease, v_cancel, v_active_key, v_job_name
    FROM runwick.jobs AS j
    WHERE j.application = p_application AND j.job_id = p_job_id;
    v_found := FOUND;

    -- G behind J, and the plan.
    IF v_found THEN
        SELECT g.max_executions, g.started_count, j.execution_count,
               EXISTS (SELECT 1 FROM runwick.job_rate_requirements AS rr WHERE rr.application = j.application AND rr.job_id = j.job_id)
        INTO v_max_executions, v_started, v_executions, v_rated
        FROM runwick.jobs AS j
        JOIN runwick.job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
        WHERE j.application = p_application AND j.job_id = p_job_id;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'generation row missing' USING ERRCODE = 'RWI04';
        END IF;

        v_plan := CASE WHEN v_cancel IS NOT NULL THEN 'cancel' WHEN v_started >= v_max_executions THEN 'exhausted' ELSE 'authorize' END;
        v_rated := v_plan = 'authorize' AND v_rated;
    END IF;

    v_reply := runwick.rw_ownership_v1(v_found, v_state, v_attempt, v_token, v_worker, v_generation, v_lease,
        p_attempt_id, p_token, p_worker_id, p_generation, p_now, ARRAY['reserved']);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    -- Cancellation and an exhausted budget close the attempt before any charge.
    IF v_plan IN ('cancel', 'exhausted') THEN
        v_outcome := CASE v_plan WHEN 'cancel' THEN 'cancelled_before_start' ELSE 'abandoned_before_start' END;
        v_reason := CASE v_plan WHEN 'cancel' THEN 'cancelled_before_start' ELSE 'execution_budget_exhausted' END;
        v_new_state := CASE v_plan WHEN 'cancel' THEN 'cancelled' ELSE 'failed' END;
        v_status := CASE v_plan WHEN 'cancel' THEN 'InvalidState' ELSE 'BudgetExhausted' END;
        v_code := v_reason;
        PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
        v_new_revision := runwick.rw_close_v1(p_application, p_command_id, p_now, p_job_id, p_attempt_id, p_token, v_generation,
            v_revision, v_job_name, v_active_key, v_outcome, v_new_state, v_reason,
            CASE v_plan WHEN 'cancel' THEN 'attempt_cancelled_before_start' ELSE 'attempt_finished' END,
            NULL, NULL, NULL, NULL, NULL);
        PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault
        v_result := pg_catalog.jsonb_build_object('jobId', p_job_id, 'generation', v_generation, 'revision', v_new_revision,
            'state', v_new_state, 'attemptOutcome', v_outcome, 'terminalReason', v_reason, 'errorCode', v_code);
        RETURN runwick.rw_applied_v1(v_status, v_code, p_now, v_result);
    END IF;

    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault

    -- R (locked by the caller, UUID order).
    IF v_rated THEN
        SELECT COALESCE(pg_catalog.array_agg(x.rate_scope_id ORDER BY x.rate_scope_id), '{}'),
               COALESCE(pg_catalog.array_agg(x.limit_count ORDER BY x.rate_scope_id), '{}'),
               COALESCE(pg_catalog.array_agg(x.window_ms ORDER BY x.rate_scope_id), '{}'),
               COALESCE(pg_catalog.array_agg(x.policy_revision ORDER BY x.rate_scope_id), '{}'),
               COALESCE(pg_catalog.array_agg(x.last_decision_at ORDER BY x.rate_scope_id), '{}'),
               COALESCE(pg_catalog.array_agg(x.not_before ORDER BY x.rate_scope_id), '{}')
        INTO v_rate_ids, v_limits, v_windows, v_rate_revisions, v_last_decisions, v_not_befores
        FROM (SELECT s.rate_scope_id, s.limit_count, s.window_ms, s.policy_revision, s.last_decision_at, s.not_before
              FROM runwick.rate_scopes AS s
              WHERE s.application = p_application
                AND s.rate_scope_id IN (SELECT r.rate_scope_id FROM runwick.job_rate_requirements AS r
                                        WHERE r.application = p_application AND r.job_id = p_job_id)
              ORDER BY s.rate_scope_id
              FOR UPDATE OF s) AS x;
    END IF;

    -- Rate step (10 §4): all-or-none at logical time t = max(now, the scopes' last decisions).
    IF pg_catalog.cardinality(v_rate_ids) > 0 THEN
        v_t := GREATEST(p_now, (SELECT max(d) FROM unnest(v_last_decisions) AS d));
        SELECT pg_catalog.array_agg((SELECT count(*)::integer FROM runwick.rate_grants AS g
                                     WHERE g.application = p_application AND g.rate_scope_id = r.id
                                       AND g.authorized_at > v_t - r.w * interval '1 millisecond') ORDER BY r.ord)
        INTO v_counts
        FROM unnest(v_rate_ids, v_windows) WITH ORDINALITY AS r(id, w, ord);

        SELECT COALESCE(pg_catalog.array_agg(r.id ORDER BY r.ord), '{}') INTO v_blocked
        FROM unnest(v_rate_ids, v_limits, v_not_befores, v_counts) WITH ORDINALITY AS r(id, lim, nb, c, ord)
        WHERE r.c >= r.lim OR (r.nb IS NOT NULL AND v_t < r.nb);

        -- The scopes' logical time never goes backward, whichever way the decision goes.
        UPDATE runwick.rate_scopes SET last_decision_at = v_t
        WHERE application = p_application AND rate_scope_id = ANY (v_rate_ids)
          AND (last_decision_at IS NULL OR last_decision_at < v_t);

        IF pg_catalog.cardinality(v_blocked) = 0 THEN
            INSERT INTO runwick.rate_grants (application, rate_scope_id, attempt_id, job_id, authorized_at, policy_revision)
            SELECT p_application, s.id, p_attempt_id, p_job_id, v_t, s.revision
            FROM unnest(v_rate_ids, v_rate_revisions) AS s(id, revision)
            ORDER BY s.id;
            GET DIAGNOSTICS v_n = ROW_COUNT;
            IF v_n <> pg_catalog.cardinality(v_rate_ids) THEN
                RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
            END IF;
        ELSE
            PERFORM runwick.rw_fault('AfterMutation', 1, p_faults); -- rw:fault

            -- Earliest logical instant at which every blocked scope could admit (capacity-control §4); not a reservation.
            v_hint := v_t;
            FOR v_i IN 1 .. pg_catalog.cardinality(v_rate_ids) LOOP
                CONTINUE WHEN NOT (v_rate_ids[v_i] = ANY (v_blocked));
                IF v_counts[v_i] >= v_limits[v_i] THEN
                    SELECT g.authorized_at INTO v_oldest
                    FROM runwick.rate_grants AS g
                    WHERE g.application = p_application AND g.rate_scope_id = v_rate_ids[v_i]
                      AND g.authorized_at > v_t - v_windows[v_i] * interval '1 millisecond'
                    ORDER BY g.authorized_at
                    OFFSET v_counts[v_i] - v_limits[v_i] LIMIT 1;
                    IF FOUND AND v_oldest + v_windows[v_i] * interval '1 millisecond' > v_hint THEN
                        v_hint := v_oldest + v_windows[v_i] * interval '1 millisecond';
                    END IF;
                END IF;

                IF v_not_befores[v_i] IS NOT NULL AND v_not_befores[v_i] > v_hint THEN
                    v_hint := v_not_befores[v_i];
                END IF;
            END LOOP;

            -- Logical hint to storage wall time: the same offset, so a backward clock defers longer, never shorter.
            v_logical := GREATEST(v_hint, v_t + p_min_defer);
            v_eligible := p_now + (v_logical - v_t) + p_defer_jitter_ms * interval '1 millisecond';
            IF runwick.ms_floor(v_eligible) <> v_eligible THEN
                v_eligible := runwick.ms_floor(v_eligible) + interval '1 millisecond';
            END IF;

            v_new_state := CASE WHEN v_started = 0 THEN 'pending' ELSE 'retrying' END;
            v_new_revision := runwick.rw_close_v1(p_application, p_command_id, p_now, p_job_id, p_attempt_id, p_token, v_generation,
                v_revision, v_job_name, v_active_key, 'admission_deferred', v_new_state, NULL, 'attempt_admission_deferred',
                NULL, GREATEST(1, runwick.rw_ms_v1(v_eligible) - runwick.rw_ms_v1(p_now)), v_eligible, NULL,
                pg_catalog.jsonb_build_object('blockingScopes', pg_catalog.to_jsonb(v_blocked), 'rateTime', runwick.rw_ms_v1(v_t)));
            PERFORM runwick.rw_fault('AfterMutation', 2, p_faults); -- rw:fault
            v_result := pg_catalog.jsonb_build_object('jobId', p_job_id, 'generation', v_generation, 'revision', v_new_revision,
                'state', v_new_state, 'deferredUntil', runwick.rw_ms_v1(v_eligible), 'blockingScopes', pg_catalog.to_jsonb(v_blocked));
            RETURN runwick.rw_applied_v1('RateLimited', 'rate_limited', p_now, v_result, (runwick.rw_ms_v1(v_eligible))::text);
        END IF;
    END IF;

    -- The effects: the job is locked, so the execution number, total and new revision are known and checked.
    v_execution_number := v_started + 1;
    v_total := v_executions + 1;
    UPDATE runwick.job_generations
    SET started_count = started_count + 1, consecutive_unstarted_count = 0
    WHERE application = p_application AND job_id = p_job_id AND generation = p_generation AND started_count < max_executions
    RETURNING started_count INTO v_n;
    IF v_n IS DISTINCT FROM v_execution_number THEN
        RETURN runwick.rw_no_effect_v1('InvariantFault', 'invalid_transition', p_now);
    END IF;

    UPDATE runwick.jobs
    SET state = 'running', execution_count = execution_count + 1, revision = revision + 1, updated_at = p_now
    WHERE application = p_application AND job_id = p_job_id AND state = 'reserved'
      AND current_attempt_id = p_attempt_id AND ownership_token = p_token
    RETURNING execution_count, revision INTO v_executions, v_new_revision;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> 1 OR v_executions <> v_total OR v_new_revision <> v_revision + 1 THEN
        RETURN runwick.rw_no_effect_v1('InvariantFault', 'invalid_transition', p_now);
    END IF;

    UPDATE runwick.job_attempts
    SET execution_number = v_execution_number, authorized_at = p_now
    WHERE application = p_application AND attempt_id = p_attempt_id AND finished_at IS NULL AND execution_number IS NULL;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> 1 THEN
        RETURN runwick.rw_no_effect_v1('InvariantFault', 'invalid_transition', p_now);
    END IF;

    INSERT INTO runwick.queue_events (application, job_id, attempt_id, command_id, event_kind, occurred_at, details)
    VALUES (p_application, p_job_id, p_attempt_id, p_command_id, 'attempt_started', p_now,
            pg_catalog.jsonb_build_object('generation', p_generation, 'executionNumber', v_execution_number));

    RETURN runwick.rw_applied_v1('Applied', NULL, p_now, pg_catalog.jsonb_build_object('jobId', p_job_id, 'generation', p_generation,
        'revision', v_new_revision, 'state', 'running', 'attemptId', p_attempt_id, 'workerInstanceId', p_worker_id,
        'ownershipToken', p_token, 'leaseExpiresAt', runwick.rw_ms_v1(v_lease), 'executionNumber', v_execution_number,
        'totalExecutionNumber', v_total, 'authorizedAt', runwick.rw_ms_v1(p_now)));
END
$fn$;

CREATE FUNCTION runwick.rw_claim_plain_v2(p_application text, p_command_id uuid, p_now timestamp with time zone, p_lease interval, p_worker_id uuid, p_queue text, p_priority text, p_ids uuid[], p_tokens uuid[], p_ordinals integer[]) RETURNS jsonb
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_expiry timestamptz := runwick.ms_floor(p_now + p_lease);
    v_n integer := pg_catalog.cardinality(p_ids);
    v_counts bigint[];
    v_items jsonb;
BEGIN
    WITH s AS MATERIALIZED (
        SELECT x.ord, x.job_id, x.token, runwick.rw_uuid_v7(p_now) AS attempt_id, j.generation, j.revision,
               j.reservation_count + 1 AS reservation_number, g.started_count + 1 AS execution_number,
               j.execution_count + 1 AS total, j.eligible_at, j.job_name, j.payload_version, j.serializer_profile_id,
               j.serializer_profile_version, g.max_executions, g.max_unstarted_abandonments, g.execution_timeout_ms,
               g.retry_policy, g.unstarted_retry_policy
        FROM unnest(p_ids, p_tokens, p_ordinals) AS x(job_id, token, ord)
        -- The job is read by its key alone (OFFSET 0 keeps the lookup apart from the state test below): with the state test
        -- inside the join, a backlog the statistics have not seen yet makes the planner scan the whole ready index once per call.
        CROSS JOIN LATERAL (SELECT j0.* FROM runwick.jobs AS j0 WHERE j0.application = p_application AND j0.job_id = x.job_id OFFSET 0) AS j
        JOIN runwick.job_generations AS g ON g.application = j.application AND g.job_id = j.job_id AND g.generation = j.generation
        WHERE j.state IN ('pending', 'retrying') AND j.cancel_requested_at IS NULL AND g.started_count < g.max_executions),
    ins_attempts AS (
        INSERT INTO runwick.job_attempts (application, attempt_id, job_id, generation, reservation_number, execution_number,
            worker_instance_id, ownership_token, reserved_at, authorized_at)
        SELECT p_application, s.attempt_id, s.job_id, s.generation, s.reservation_number, s.execution_number, p_worker_id,
               s.token, p_now, p_now
        FROM s
        ORDER BY s.ord
        RETURNING 1),
    upd_jobs AS (
        UPDATE runwick.jobs AS j
        SET state = 'running', reservation_count = j.reservation_count + 1, execution_count = j.execution_count + 1,
            revision = j.revision + 2, current_attempt_id = s.attempt_id, worker_instance_id = p_worker_id,
            ownership_token = s.token, lease_expires_at = v_expiry, updated_at = p_now
        FROM s
        WHERE j.application = p_application AND j.job_id = s.job_id AND j.revision = s.revision
        RETURNING 1),
    upd_generations AS (
        UPDATE runwick.job_generations AS g
        SET started_count = g.started_count + 1, consecutive_unstarted_count = 0
        FROM s
        WHERE g.application = p_application AND g.job_id = s.job_id AND g.generation = s.generation
          AND g.started_count = s.execution_number - 1 AND g.started_count < g.max_executions
        RETURNING 1),
    ins_events AS (
        INSERT INTO runwick.queue_events (application, job_id, attempt_id, command_id, event_kind, occurred_at, details)
        SELECT p_application, s.job_id, s.attempt_id, p_command_id, k.kind, p_now,
               CASE k.step WHEN 1 THEN pg_catalog.jsonb_build_object('generation', s.generation, 'reservationNumber', s.reservation_number)
                           ELSE pg_catalog.jsonb_build_object('generation', s.generation, 'executionNumber', s.execution_number) END
        FROM s CROSS JOIN (VALUES (1, 'attempt_reserved'), (2, 'attempt_started')) AS k(step, kind)
        ORDER BY s.ord, k.step
        RETURNING 1)
    SELECT ARRAY[(SELECT count(*) FROM s), (SELECT count(*) FROM ins_attempts), (SELECT count(*) FROM upd_jobs),
                 (SELECT count(*) FROM upd_generations), (SELECT count(*) FROM ins_events)],
           (SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object('ordinal', s.ord - 1, 'jobId', s.job_id,
                'status', 'Applied', 'code', NULL::text,
                -- The Reserve receipt result (rw_reserve_job_v1, codec v1): no scopes, so no fences.
                'reserve', pg_catalog.jsonb_build_object(
                    'jobId', s.job_id, 'generation', s.generation, 'revision', s.revision + 1, 'state', 'reserved',
                    'attemptId', s.attempt_id, 'workerInstanceId', p_worker_id, 'ownershipToken', s.token,
                    'leaseExpiresAt', runwick.rw_ms_v1(v_expiry), 'reservationNumber', s.reservation_number,
                    'contract', pg_catalog.jsonb_build_object('name', s.job_name, 'payloadVersion', s.payload_version,
                        'serializerProfileId', s.serializer_profile_id, 'serializerProfileVersion', s.serializer_profile_version),
                    'queue', p_queue, 'priority', p_priority,
                    'cursor', pg_catalog.jsonb_build_object('eligibleAt', runwick.rw_ms_v1(s.eligible_at), 'jobId', s.job_id),
                    'policy', pg_catalog.jsonb_build_object('executionTimeout', s.execution_timeout_ms, 'fingerprintVersion', 1,
                        'maxConsecutiveUnstartedAbandonments', s.max_unstarted_abandonments, 'maxExecutions', s.max_executions,
                        'retry', s.retry_policy, 'unstartedRetry', s.unstarted_retry_policy),
                    'fences', '[]'::jsonb),
                -- The Begin receipt result (rw_begin_job_v1, authorize).
                'begin', pg_catalog.jsonb_build_object('jobId', s.job_id, 'generation', s.generation,
                    'revision', s.revision + 2, 'state', 'running', 'attemptId', s.attempt_id, 'workerInstanceId', p_worker_id,
                    'ownershipToken', s.token, 'leaseExpiresAt', runwick.rw_ms_v1(v_expiry), 'executionNumber', s.execution_number,
                    'totalExecutionNumber', s.total, 'authorizedAt', runwick.rw_ms_v1(p_now))) ORDER BY s.ord)
            FROM s)
    INTO v_counts, v_items;

    IF v_counts <> ARRAY[v_n, v_n, v_n, v_n, 2 * v_n]::bigint[] THEN
        RETURN NULL;
    END IF;

    RETURN v_items;
END
$fn$;

CREATE FUNCTION runwick.rw_close_v1(p_application text, p_command_id uuid, p_now timestamp with time zone, p_job_id uuid, p_attempt_id uuid, p_token uuid, p_generation integer, p_revision bigint, p_job_name text, p_active_key text, p_outcome text, p_new_state text, p_reason text, p_event_kind text, p_elapsed_ms bigint, p_retry_delay_ms bigint, p_next_eligible_at timestamp with time zone, p_error jsonb, p_event_details jsonb) RETURNS bigint
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_n integer;
    v_revision bigint;
BEGIN
    -- A
    UPDATE runwick.job_attempts
    SET finished_at = p_now, outcome = p_outcome, disposition = p_new_state, applied_reason = p_reason,
        execution_elapsed_ms = p_elapsed_ms, retry_delay_ms = p_retry_delay_ms, next_eligible_at = p_next_eligible_at,
        error = p_error, closed_by_command_id = p_command_id
    WHERE application = p_application AND attempt_id = p_attempt_id AND job_id = p_job_id AND finished_at IS NULL;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> 1 THEN
        RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
    END IF;

    -- P
    DELETE FROM runwick.concurrency_permits
    WHERE application = p_application AND job_id = p_job_id AND attempt_id = p_attempt_id AND ownership_token = p_token;

    -- J'
    UPDATE runwick.jobs
    SET state = p_new_state,
        eligible_at = COALESCE(p_next_eligible_at, eligible_at),
        current_attempt_id = NULL, worker_instance_id = NULL, ownership_token = NULL, lease_expires_at = NULL,
        terminal_at = CASE WHEN p_new_state IN ('succeeded', 'failed', 'cancelled') THEN p_now END,
        terminal_reason = p_reason,
        revision = revision + 1,
        updated_at = p_now
    WHERE application = p_application AND job_id = p_job_id AND current_attempt_id = p_attempt_id AND ownership_token = p_token
    RETURNING revision INTO v_revision;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> 1 OR v_revision <> p_revision + 1 THEN
        RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
    END IF;

    -- K'
    IF p_new_state IN ('succeeded', 'failed', 'cancelled') AND p_active_key IS NOT NULL THEN
        UPDATE runwick.dispatch_keys
        SET bound_job_id = NULL, updated_at = p_now
        WHERE application = p_application AND job_name = p_job_name AND key_kind = 'active' AND key = p_active_key
          AND bound_job_id = p_job_id;
    END IF;

    -- E
    INSERT INTO runwick.queue_events (application, job_id, attempt_id, command_id, event_kind, occurred_at, details)
    VALUES (p_application, p_job_id, p_attempt_id, p_command_id, p_event_kind, p_now,
            COALESCE(p_event_details, '{}'::jsonb)
            || pg_catalog.jsonb_build_object('generation', p_generation, 'outcome', p_outcome, 'disposition', p_new_state)
            || CASE WHEN p_reason IS NULL THEN '{}'::jsonb ELSE pg_catalog.jsonb_build_object('terminalReason', p_reason) END
            || CASE WHEN p_next_eligible_at IS NULL THEN '{}'::jsonb
                    ELSE pg_catalog.jsonb_build_object('eligibleAt', runwick.rw_ms_v1(p_next_eligible_at)) END);
    RETURN v_revision;
END
$fn$;

CREATE FUNCTION runwick.rw_discard_receipt_v1(p_application text, p_class text, p_command_id uuid) RETURNS void
    LANGUAGE plpgsql
    AS $fn$
BEGIN
    DELETE FROM runwick.storage_commands AS c
    WHERE c.application = p_application AND c.retention_class = p_class AND c.command_id = p_command_id
      AND c.result IS NULL AND c.xmin = pg_catalog.xid(pg_catalog.pg_current_xact_id());
END
$fn$;

CREATE FUNCTION runwick.rw_dispatch_core_v3(p_application text, p_command_id uuid, p_not_after timestamp with time zone, p_continue boolean, p_created_reason text, p_invalid text, p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_active_keys text[], p_window_keys text[], p_window_ms bigint[], p_business bytea[], p_policy bytea[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_scopes jsonb[], p_rates jsonb[], p_faults jsonb, INOUT p_steps integer, INOUT p_now timestamp with time zone, OUT o_reject runwick.rw_reply_v1, OUT o_items jsonb) RETURNS record
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_n integer := pg_catalog.cardinality(p_job_ids);
    v_i integer;
    v_j integer;
    v_clock timestamptz;
    v_now timestamptz;
    k_names text[];
    k_kinds text[];
    k_keys text[];
    k_ids text[];
    k_bound uuid[];
    k_business bytea[];
    k_policy bytea[];
    k_version integer[];
    k_expires timestamptz[];
    k_dirty boolean[];
    v_ai integer;
    v_wi integer;
    v_match text;
    v_drift boolean;
    v_job uuid;
    v_results jsonb := '[]'::jsonb;
    v_created integer[] := '{}';
    v_drift_ords integer[] := '{}';
    v_drift_jobs uuid[] := '{}';
    v_drift_matches text[] := '{}';
    v_conflict_ords integer[] := '{}';
    v_conflict_codes text[] := '{}';
    v_conflict_jobs uuid[] := '{}';
    v_detail text;
    v_wrote boolean := false;
    v_wake text[];
    v_seeds integer;
    v_locked integer;
BEGIN
    p_now := NULL;
    o_items := NULL;
    o_reject := NULL;

    -- Validation bounds (03 I-6), computed by the client from the request alone; reported before any write.
    IF p_invalid IS NOT NULL THEN
        o_reject := runwick.rw_no_effect_v1('InvalidRequest', 'invalid_request', NULL, p_invalid);
        RETURN;
    END IF;

    -- Rate scopes are refused until the application activated rate_admission (10 §6.1).
    IF EXISTS (SELECT 1 FROM unnest(p_rates) AS r WHERE pg_catalog.jsonb_array_length(r) > 0)
       AND NOT COALESCE((SELECT c.required_capabilities ? 'rate_admission' FROM runwick.application_controls AS c
                         WHERE c.application = p_application), false) THEN
        o_reject := runwick.rw_no_effect_v1('UnsupportedVersion', 'rate_admission_not_active', NULL);
        RETURN;
    END IF;

    -- 3 (computed first). Key rows, sorted once over the whole batch (bytewise UTF-8 order).
    SELECT COALESCE(pg_catalog.array_agg(x.n ORDER BY x.n COLLATE "C", x.k COLLATE "C", x.v COLLATE "C"), '{}'),
           COALESCE(pg_catalog.array_agg(x.k ORDER BY x.n COLLATE "C", x.k COLLATE "C", x.v COLLATE "C"), '{}'),
           COALESCE(pg_catalog.array_agg(x.v ORDER BY x.n COLLATE "C", x.k COLLATE "C", x.v COLLATE "C"), '{}')
    INTO k_names, k_kinds, k_keys
    FROM (SELECT DISTINCT y.n, y.k, y.v FROM (
              SELECT p_job_names[i] AS n, 'active' AS k, p_active_keys[i] AS v
              FROM pg_catalog.generate_series(1, v_n) AS i WHERE p_active_keys[i] IS NOT NULL
              UNION ALL
              SELECT p_job_names[i], 'window', p_window_keys[i]
              FROM pg_catalog.generate_series(1, v_n) AS i WHERE p_window_keys[i] IS NOT NULL) AS y) AS x;
    k_ids := ARRAY(SELECT u.n || chr(31) || u.k || chr(31) || u.v FROM unnest(k_names, k_kinds, k_keys) WITH ORDINALITY AS u(n, k, v, o)
                   ORDER BY u.o);

    -- 2. Queue registration (plain read).
    IF EXISTS (SELECT 1 FROM unnest(p_queues) AS q(queue)
               WHERE NOT EXISTS (SELECT 1 FROM runwick.queue_controls AS c WHERE c.application = p_application AND c.queue = q.queue)) THEN
        o_reject := runwick.rw_no_effect_v1('InvalidRequest', 'queue_not_registered', NULL);
        RETURN;
    END IF;

    -- 3. Seed the key rows if absent, then lock them in sorted order.
    IF pg_catalog.cardinality(k_names) > 0 THEN
        IF p_steps = 0 THEN
            PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
        END IF;

        -- Retention (17 §3.3) may delete a key row between the seed and the lock: the seed and the lock repeat for the
        -- missing rows, at most 3 times, before the decision time is read.
        v_seeds := 0;
        LOOP
            INSERT INTO runwick.dispatch_keys (application, job_name, key_kind, key, created_at, updated_at)
            SELECT p_application, k.job_name, k.key_kind, k.key,
                   runwick.ms_floor(pg_catalog.clock_timestamp()), runwick.ms_floor(pg_catalog.clock_timestamp())
            FROM unnest(k_names, k_kinds, k_keys) AS k(job_name, key_kind, key)
            ORDER BY k.job_name COLLATE "C", k.key_kind COLLATE "C", k.key COLLATE "C"
            ON CONFLICT DO NOTHING;
            IF v_seeds = 0 THEN
                p_steps := p_steps + 1;
                PERFORM runwick.rw_fault('AfterMutation', p_steps, p_faults); -- rw:fault
            END IF;

            PERFORM 1
            FROM runwick.dispatch_keys AS d
            JOIN unnest(k_names, k_kinds, k_keys) AS k(job_name, key_kind, key)
              ON d.job_name = k.job_name AND d.key_kind = k.key_kind AND d.key = k.key
            WHERE d.application = p_application
            ORDER BY d.job_name, d.key_kind, d.key
            FOR UPDATE OF d;
            GET DIAGNOSTICS v_locked = ROW_COUNT;
            EXIT WHEN v_locked = pg_catalog.cardinality(k_names);
            v_seeds := v_seeds + 1;
            IF v_seeds > 3 THEN
                RAISE EXCEPTION 'rw:key_row_missing' USING ERRCODE = 'RWI05';
            END IF;
        END LOOP;

        SELECT pg_catalog.array_agg(d.bound_job_id ORDER BY u.o), pg_catalog.array_agg(d.business_fingerprint ORDER BY u.o),
               pg_catalog.array_agg(d.policy_fingerprint ORDER BY u.o), pg_catalog.array_agg(d.fingerprint_version ORDER BY u.o),
               pg_catalog.array_agg(d.expires_at ORDER BY u.o), pg_catalog.array_agg(false ORDER BY u.o)
        INTO k_bound, k_business, k_policy, k_version, k_expires, k_dirty
        FROM unnest(k_names, k_kinds, k_keys) WITH ORDINALITY AS u(n, k, v, o)
        LEFT JOIN runwick.dispatch_keys AS d
          ON d.application = p_application AND d.job_name = u.n AND d.key_kind = u.k AND d.key = u.v;
    END IF;

    -- 4. Decide.
    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    p_now := v_now;
    IF v_clock >= p_not_after THEN
        o_reject := runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
        RETURN;
    END IF;

    -- 5. Resolve items in ordinal order against the in-memory key state. A batch without any key creates every item,
    -- so it is resolved in one statement instead of the loop.
    IF pg_catalog.cardinality(k_names) = 0 THEN
        v_created := ARRAY(SELECT pg_catalog.generate_series(1, v_n));
        v_results := COALESCE((SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object('ordinal', a.o - 1,
                'jobId', a.job_id, 'disposition', 'Created', 'match', 'None', 'policyDrift', false) ORDER BY a.o)
            FROM unnest(p_job_ids) WITH ORDINALITY AS a(job_id, o)), '[]'::jsonb);
    END IF;

    FOR v_i IN 1 .. CASE WHEN pg_catalog.cardinality(k_names) = 0 THEN 0 ELSE v_n END LOOP
        v_ai := CASE WHEN p_active_keys[v_i] IS NOT NULL
                     THEN pg_catalog.array_position(k_ids, p_job_names[v_i] || chr(31) || 'active' || chr(31) || p_active_keys[v_i]) END;
        v_wi := CASE WHEN p_window_keys[v_i] IS NOT NULL
                     THEN pg_catalog.array_position(k_ids, p_job_names[v_i] || chr(31) || 'window' || chr(31) || p_window_keys[v_i]) END;

        IF v_wi IS NOT NULL AND k_bound[v_wi] IS NOT NULL AND k_expires[v_wi] > v_now THEN
            IF k_version[v_wi] IS DISTINCT FROM 1 THEN
                o_reject := runwick.rw_no_effect_v1('UnsupportedVersion', 'fingerprint_version_unsupported', v_now);
                RETURN;
            END IF;

            IF k_business[v_wi] IS DISTINCT FROM p_business[v_i] THEN
                v_conflict_ords := v_conflict_ords || (v_i - 1);
                v_conflict_codes := v_conflict_codes || 'window_fingerprint_mismatch'::text;
                v_conflict_jobs := v_conflict_jobs || k_bound[v_wi];
                v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object(
                    'ordinal', v_i - 1, 'failureCode', 'uniqueness_conflict', 'conflictingJobId', k_bound[v_wi]));
                CONTINUE;
            END IF;

            IF v_ai IS NOT NULL AND k_bound[v_ai] IS NOT NULL AND k_bound[v_ai] <> k_bound[v_wi] THEN
                v_conflict_ords := v_conflict_ords || (v_i - 1);
                v_conflict_codes := v_conflict_codes || 'uniqueness_composition_conflict'::text;
                v_conflict_jobs := v_conflict_jobs || k_bound[v_ai];
                v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object(
                    'ordinal', v_i - 1, 'failureCode', 'uniqueness_composition_conflict', 'conflictingJobId', k_bound[v_ai]));
                CONTINUE;
            END IF;

            v_match := CASE WHEN v_ai IS NOT NULL AND k_bound[v_ai] = k_bound[v_wi] THEN 'ActiveAndWindow' ELSE 'Window' END;
            v_drift := k_policy[v_wi] IS DISTINCT FROM p_policy[v_i];
            v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('ordinal', v_i - 1,
                'jobId', k_bound[v_wi], 'disposition', 'Reused', 'match', v_match, 'policyDrift', v_drift));
            IF v_drift THEN
                v_drift_ords := v_drift_ords || (v_i - 1);
                v_drift_jobs := v_drift_jobs || k_bound[v_wi];
                v_drift_matches := v_drift_matches || v_match;
            END IF;

            CONTINUE;
        END IF;

        IF v_ai IS NOT NULL AND k_bound[v_ai] IS NOT NULL THEN
            v_job := k_bound[v_ai];
            IF v_wi IS NOT NULL THEN
                k_bound[v_wi] := v_job;
                k_business[v_wi] := p_business[v_i];
                k_policy[v_wi] := p_policy[v_i];
                k_version[v_wi] := 1;
                k_expires[v_wi] := runwick.ms_floor(v_now + p_window_ms[v_i] * interval '1 millisecond');
                k_dirty[v_wi] := true;
            END IF;

            v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('ordinal', v_i - 1,
                'jobId', v_job, 'disposition', 'Reused', 'match', 'Active', 'policyDrift', false));
            CONTINUE;
        END IF;

        v_job := p_job_ids[v_i];
        IF v_ai IS NOT NULL THEN
            k_bound[v_ai] := v_job;
            k_dirty[v_ai] := true;
        END IF;

        IF v_wi IS NOT NULL THEN
            k_bound[v_wi] := v_job;
            k_business[v_wi] := p_business[v_i];
            k_policy[v_wi] := p_policy[v_i];
            k_version[v_wi] := 1;
            k_expires[v_wi] := runwick.ms_floor(v_now + p_window_ms[v_i] * interval '1 millisecond');
            k_dirty[v_wi] := true;
        END IF;

        v_created := v_created || v_i;
        v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('ordinal', v_i - 1,
            'jobId', v_job, 'disposition', 'Created', 'match', 'None', 'policyDrift', false));
    END LOOP;

    IF pg_catalog.cardinality(v_conflict_ords) > 0 AND NOT p_continue THEN
        IF v_n > 1 THEN
            v_detail := '[' || (SELECT pg_catalog.string_agg(pg_catalog.format('{"ordinal":%s,"code":"%s","conflictingJobId":%s}',
                    c.o, CASE c.code WHEN 'window_fingerprint_mismatch' THEN 'uniqueness_conflict' ELSE c.code END,
                    COALESCE('"' || c.job::text || '"', 'null')), ',' ORDER BY c.idx)
                FROM unnest(v_conflict_ords, v_conflict_codes, v_conflict_jobs) WITH ORDINALITY AS c(o, code, job, idx)) || ']';
        END IF;

        o_reject := runwick.rw_no_effect_v1('UniquenessConflict', v_conflict_codes[1], v_now, v_detail, v_conflict_jobs[1]);
        RETURN;
    END IF;

    v_wrote := true = ANY (k_dirty) OR pg_catalog.cardinality(v_created) > 0 OR pg_catalog.cardinality(v_drift_ords) > 0;
    IF v_wrote AND p_steps = 0 THEN
        PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    END IF;

    -- 6. Key writes (rows already locked), in sorted order.
    FOR v_j IN 1 .. COALESCE(pg_catalog.cardinality(k_names), 0) LOOP
        CONTINUE WHEN NOT k_dirty[v_j];
        UPDATE runwick.dispatch_keys
        SET bound_job_id = k_bound[v_j], business_fingerprint = k_business[v_j], policy_fingerprint = k_policy[v_j],
            fingerprint_version = k_version[v_j], expires_at = k_expires[v_j], updated_at = v_now
        WHERE application = p_application AND job_name = k_names[v_j] AND key_kind = k_kinds[v_j] AND key = k_keys[v_j];
    END LOOP;

    -- 7. New jobs, payloads, generations in ascending job_id. Each statement reads the items as rows (one unnest of
    -- the parallel arrays) instead of indexing every array once per item.
    IF pg_catalog.cardinality(v_created) > 0 THEN
        INSERT INTO runwick.jobs (
            application, job_id, job_name, payload_version, serializer_profile_id, serializer_profile_version,
            queue, priority, state, eligible_at, created_at, updated_at, active_unique_key)
        SELECT p_application, a.job_id, a.job_name, a.payload_version, a.profile_id, a.profile_version,
               a.queue, a.priority, 'pending',
               runwick.ms_ceil(GREATEST(COALESCE('epoch'::timestamptz + a.not_before_ms * interval '1 millisecond', v_now), v_now)),
               v_now, v_now, a.active_key
        FROM unnest(p_job_ids, p_job_names, p_payload_versions, p_profile_ids, p_profile_versions, p_queues, p_priorities,
                    p_not_before_ms, p_active_keys) WITH ORDINALITY
             AS a(job_id, job_name, payload_version, profile_id, profile_version, queue, priority, not_before_ms, active_key, o)
        WHERE a.o = ANY (v_created)
        ORDER BY a.job_id;

        INSERT INTO runwick.job_payloads (
            application, job_id, payload_utf8, payload_encoding_version, serializer_profile_id, serializer_profile_version, headers)
        SELECT p_application, a.job_id, a.payload, 1, a.profile_id, a.profile_version,
               CASE WHEN a.headers -> 'schedule' -> 'scheduledAt' = 'null'::jsonb
                    -- A manual trigger: its occurrence is the decision time of the command that creates the job.
                    THEN pg_catalog.jsonb_set(a.headers, '{schedule}', (a.headers -> 'schedule')
                         || pg_catalog.jsonb_build_object('scheduledAt', runwick.rw_ms_v1(v_now), 'coveredFrom', runwick.rw_ms_v1(v_now),
                                                          'coveredUntil', runwick.rw_ms_v1(v_now)))
                    ELSE a.headers END
        FROM unnest(p_job_ids, p_payloads, p_profile_ids, p_profile_versions, p_headers) WITH ORDINALITY
             AS a(job_id, payload, profile_id, profile_version, headers, o)
        WHERE a.o = ANY (v_created)
        ORDER BY a.job_id;

        INSERT INTO runwick.job_generations (
            application, job_id, generation, created_at, created_reason,
            max_executions, max_unstarted_abandonments, execution_timeout_ms, retry_policy, unstarted_retry_policy)
        SELECT p_application, a.job_id, 1, v_now, p_created_reason, a.max_executions, a.max_unstarted,
               a.timeout, a.retry, a.unstarted
        FROM unnest(p_job_ids, p_max_executions, p_max_unstarted, p_timeouts, p_retry, p_unstarted) WITH ORDINALITY
             AS a(job_id, max_executions, max_unstarted, timeout, retry, unstarted, o)
        WHERE a.o = ANY (v_created)
        ORDER BY a.job_id;

        -- 8. Scope provisioning (seed-if-absent in (kind, key) order; the first item's capacity in job order wins),
        -- then requirements in ascending scope_id.
        IF EXISTS (SELECT 1 FROM unnest(v_created) AS c(i) WHERE pg_catalog.jsonb_array_length(p_scopes[c.i]) > 0) THEN
            INSERT INTO runwick.concurrency_scopes (
                application, scope_id, scope_kind, scope_key, capacity, fencing_enabled, created_at, updated_at)
            SELECT p_application, runwick.rw_uuid_v7(pg_catalog.clock_timestamp()), s.kind, s.key, s.capacity,
                   (s.kind = 'resource' AND s.capacity = 1),
                   runwick.ms_floor(pg_catalog.clock_timestamp()), runwick.ms_floor(pg_catalog.clock_timestamp())
            FROM (SELECT DISTINCT ON (e ->> 'kind', e ->> 'key') e ->> 'kind' AS kind, e ->> 'key' AS key, (e ->> 'capacity')::integer AS capacity
                  FROM unnest(v_created) AS c(i)
                  CROSS JOIN LATERAL pg_catalog.jsonb_array_elements(p_scopes[c.i]) WITH ORDINALITY AS x(e, o)
                  ORDER BY e ->> 'kind', e ->> 'key', p_job_ids[c.i], x.o) AS s
            ORDER BY s.kind COLLATE "C", s.key COLLATE "C"
            ON CONFLICT (application, scope_kind, scope_key) DO NOTHING;

            INSERT INTO runwick.job_concurrency_requirements (application, job_id, scope_id)
            SELECT DISTINCT p_application, p_job_ids[c.i], cs.scope_id
            FROM unnest(v_created) AS c(i)
            CROSS JOIN LATERAL pg_catalog.jsonb_array_elements(p_scopes[c.i]) AS x(e)
            JOIN runwick.concurrency_scopes AS cs
              ON cs.application = p_application AND cs.scope_kind = x.e ->> 'kind' AND cs.scope_key = x.e ->> 'key'
            ORDER BY cs.scope_id, p_job_ids[c.i];
        END IF;

        IF EXISTS (SELECT 1 FROM unnest(v_created) AS c(i) WHERE pg_catalog.jsonb_array_length(p_rates[c.i]) > 0) THEN
            INSERT INTO runwick.rate_scopes (
                application, rate_scope_id, scope_kind, scope_key, limit_count, window_ms, created_at, updated_at)
            SELECT p_application, runwick.rw_uuid_v7(pg_catalog.clock_timestamp()), s.kind, s.key, s.lim, s.win,
                   runwick.ms_floor(pg_catalog.clock_timestamp()), runwick.ms_floor(pg_catalog.clock_timestamp())
            FROM (SELECT DISTINCT ON (e ->> 'kind', e ->> 'key') e ->> 'kind' AS kind, e ->> 'key' AS key,
                         (e ->> 'limit')::integer AS lim, (e ->> 'windowMs')::bigint AS win
                  FROM unnest(v_created) AS c(i)
                  CROSS JOIN LATERAL pg_catalog.jsonb_array_elements(p_rates[c.i]) WITH ORDINALITY AS x(e, o)
                  ORDER BY e ->> 'kind', e ->> 'key', p_job_ids[c.i], x.o) AS s
            ORDER BY s.kind COLLATE "C", s.key COLLATE "C"
            ON CONFLICT (application, scope_kind, scope_key) DO NOTHING;

            INSERT INTO runwick.job_rate_requirements (application, job_id, rate_scope_id)
            SELECT DISTINCT p_application, p_job_ids[c.i], rs.rate_scope_id
            FROM unnest(v_created) AS c(i)
            CROSS JOIN LATERAL pg_catalog.jsonb_array_elements(p_rates[c.i]) AS x(e)
            JOIN runwick.rate_scopes AS rs
              ON rs.application = p_application AND rs.scope_kind = x.e ->> 'kind' AND rs.scope_key = x.e ->> 'key'
            ORDER BY rs.rate_scope_id, p_job_ids[c.i];
        END IF;
    END IF;

    -- 9. Events, with the wake notification (05 §7.2, PF-07): one per distinct queue with a job eligible now,
    -- delivered by PostgreSQL only if this transaction commits.
    IF pg_catalog.cardinality(v_created) > 0 OR pg_catalog.cardinality(v_drift_ords) > 0 THEN
        INSERT INTO runwick.queue_events (application, job_id, command_id, event_kind, occurred_at, details)
        SELECT p_application, e.job_id, p_command_id, e.kind, v_now, e.details
        FROM (SELECT 1 AS part, a.o AS o, a.job_id, 'dispatched' AS kind,
                     pg_catalog.jsonb_build_object('generation', 1, 'queue', a.queue, 'priority', a.priority,
                                                   'ordinal', a.o - 1) AS details
              FROM unnest(p_job_ids, p_queues, p_priorities) WITH ORDINALITY AS a(job_id, queue, priority, o)
              WHERE a.o = ANY (v_created)
              UNION ALL
              SELECT 2, d.o, d.job, 'policy_drift', pg_catalog.jsonb_build_object('ordinal', d.ord, 'match', d.m)
              FROM unnest(v_drift_ords, v_drift_jobs, v_drift_matches) WITH ORDINALITY AS d(ord, job, m, o)) AS e
        ORDER BY e.part, e.o;

        v_wake := ARRAY(SELECT q.queue FROM (
                      SELECT a.queue, min(a.o) AS first
                      FROM unnest(p_queues, p_not_before_ms) WITH ORDINALITY AS a(queue, not_before_ms, o)
                      WHERE a.o = ANY (v_created)
                        AND (a.not_before_ms IS NULL OR a.not_before_ms <= runwick.rw_ms_v1(runwick.ms_ceil(v_now)))
                      GROUP BY a.queue) AS q ORDER BY q.first);
        PERFORM pg_catalog.pg_notify('runwick_wake', p_application || '/' || w.queue) FROM unnest(v_wake) AS w(queue);
    END IF;

    IF v_wrote THEN
        p_steps := p_steps + 1;
        PERFORM runwick.rw_fault('AfterMutation', p_steps, p_faults); -- rw:fault
    END IF;

    -- 10. Final deadline guard: provisioning may have waited after the decision.
    IF pg_catalog.clock_timestamp() >= p_not_after THEN
        o_reject := runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
        RETURN;
    END IF;

    o_items := v_results;
END
$fn$;

CREATE FUNCTION runwick.rw_dispatch_core_v4(p_application text, p_command_id uuid, p_not_after timestamp with time zone, p_continue boolean, p_created_reason text, p_invalid text, p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_active_keys text[], p_window_keys text[], p_window_ms bigint[], p_business bytea[], p_policy bytea[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_scopes jsonb[], p_rates jsonb[], p_faults jsonb, INOUT p_steps integer, INOUT p_now timestamp with time zone, OUT o_reject runwick.rw_reply_v1, OUT o_items jsonb) RETURNS record
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_n integer := pg_catalog.cardinality(p_job_ids);
    v_i integer;
    v_j integer;
    v_clock timestamptz;
    v_now timestamptz;
    k_names text[];
    k_kinds text[];
    k_keys text[];
    k_ids text[];
    k_bound uuid[];
    k_business bytea[];
    k_policy bytea[];
    k_version integer[];
    k_expires timestamptz[];
    k_dirty boolean[];
    v_ai integer;
    v_wi integer;
    v_match text;
    v_drift boolean;
    v_job uuid;
    v_results jsonb := '[]'::jsonb;
    v_created integer[] := '{}';
    v_drift_ords integer[] := '{}';
    v_drift_jobs uuid[] := '{}';
    v_drift_matches text[] := '{}';
    v_conflict_ords integer[] := '{}';
    v_conflict_codes text[] := '{}';
    v_conflict_jobs uuid[] := '{}';
    v_detail text;
    v_wrote boolean := false;
    v_seeds integer;
    v_locked integer;
BEGIN
    p_now := NULL;
    o_items := NULL;
    o_reject := NULL;

    -- Validation bounds (03 I-6), computed by the client from the request alone; reported before any write.
    IF p_invalid IS NOT NULL THEN
        o_reject := runwick.rw_no_effect_v1('InvalidRequest', 'invalid_request', NULL, p_invalid);
        RETURN;
    END IF;

    -- Rate scopes are refused until the application activated rate_admission (10 §6.1).
    IF EXISTS (SELECT 1 FROM unnest(p_rates) AS r WHERE pg_catalog.jsonb_array_length(r) > 0)
       AND NOT COALESCE((SELECT c.required_capabilities ? 'rate_admission' FROM runwick.application_controls AS c
                         WHERE c.application = p_application), false) THEN
        o_reject := runwick.rw_no_effect_v1('UnsupportedVersion', 'rate_admission_not_active', NULL);
        RETURN;
    END IF;

    -- 3 (computed first). Key rows, sorted once over the whole batch (bytewise UTF-8 order).
    SELECT COALESCE(pg_catalog.array_agg(x.n ORDER BY x.n COLLATE "C", x.k COLLATE "C", x.v COLLATE "C"), '{}'),
           COALESCE(pg_catalog.array_agg(x.k ORDER BY x.n COLLATE "C", x.k COLLATE "C", x.v COLLATE "C"), '{}'),
           COALESCE(pg_catalog.array_agg(x.v ORDER BY x.n COLLATE "C", x.k COLLATE "C", x.v COLLATE "C"), '{}')
    INTO k_names, k_kinds, k_keys
    FROM (SELECT DISTINCT y.n, y.k, y.v FROM (
              SELECT p_job_names[i] AS n, 'active' AS k, p_active_keys[i] AS v
              FROM pg_catalog.generate_series(1, v_n) AS i WHERE p_active_keys[i] IS NOT NULL
              UNION ALL
              SELECT p_job_names[i], 'window', p_window_keys[i]
              FROM pg_catalog.generate_series(1, v_n) AS i WHERE p_window_keys[i] IS NOT NULL) AS y) AS x;
    k_ids := ARRAY(SELECT u.n || chr(31) || u.k || chr(31) || u.v FROM unnest(k_names, k_kinds, k_keys) WITH ORDINALITY AS u(n, k, v, o)
                   ORDER BY u.o);

    -- 2. Queue registration (plain read).
    IF EXISTS (SELECT 1 FROM unnest(p_queues) AS q(queue)
               WHERE NOT EXISTS (SELECT 1 FROM runwick.queue_controls AS c WHERE c.application = p_application AND c.queue = q.queue)) THEN
        o_reject := runwick.rw_no_effect_v1('InvalidRequest', 'queue_not_registered', NULL);
        RETURN;
    END IF;

    -- 3. Seed the key rows if absent, then lock them in sorted order.
    IF pg_catalog.cardinality(k_names) > 0 THEN
        IF p_steps = 0 THEN
            PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
        END IF;

        -- Retention (17 §3.3) may delete a key row between the seed and the lock: the seed and the lock repeat for the
        -- missing rows, at most 3 times, before the decision time is read.
        v_seeds := 0;
        LOOP
            INSERT INTO runwick.dispatch_keys (application, job_name, key_kind, key, created_at, updated_at)
            SELECT p_application, k.job_name, k.key_kind, k.key,
                   runwick.ms_floor(pg_catalog.clock_timestamp()), runwick.ms_floor(pg_catalog.clock_timestamp())
            FROM unnest(k_names, k_kinds, k_keys) AS k(job_name, key_kind, key)
            ORDER BY k.job_name COLLATE "C", k.key_kind COLLATE "C", k.key COLLATE "C"
            ON CONFLICT DO NOTHING;
            IF v_seeds = 0 THEN
                p_steps := p_steps + 1;
                PERFORM runwick.rw_fault('AfterMutation', p_steps, p_faults); -- rw:fault
            END IF;

            PERFORM 1
            FROM runwick.dispatch_keys AS d
            JOIN unnest(k_names, k_kinds, k_keys) AS k(job_name, key_kind, key)
              ON d.job_name = k.job_name AND d.key_kind = k.key_kind AND d.key = k.key
            WHERE d.application = p_application
            ORDER BY d.job_name, d.key_kind, d.key
            FOR UPDATE OF d;
            GET DIAGNOSTICS v_locked = ROW_COUNT;
            EXIT WHEN v_locked = pg_catalog.cardinality(k_names);
            v_seeds := v_seeds + 1;
            IF v_seeds > 3 THEN
                RAISE EXCEPTION 'rw:key_row_missing' USING ERRCODE = 'RWI05';
            END IF;
        END LOOP;

        SELECT pg_catalog.array_agg(d.bound_job_id ORDER BY u.o), pg_catalog.array_agg(d.business_fingerprint ORDER BY u.o),
               pg_catalog.array_agg(d.policy_fingerprint ORDER BY u.o), pg_catalog.array_agg(d.fingerprint_version ORDER BY u.o),
               pg_catalog.array_agg(d.expires_at ORDER BY u.o), pg_catalog.array_agg(false ORDER BY u.o)
        INTO k_bound, k_business, k_policy, k_version, k_expires, k_dirty
        FROM unnest(k_names, k_kinds, k_keys) WITH ORDINALITY AS u(n, k, v, o)
        LEFT JOIN runwick.dispatch_keys AS d
          ON d.application = p_application AND d.job_name = u.n AND d.key_kind = u.k AND d.key = u.v;
    END IF;

    -- 4. Decide.
    PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    p_now := v_now;
    IF v_clock >= p_not_after THEN
        o_reject := runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
        RETURN;
    END IF;

    -- 5. Resolve items in ordinal order against the in-memory key state. A batch without any key creates every item,
    -- so it is resolved in one statement instead of the loop.
    IF pg_catalog.cardinality(k_names) = 0 THEN
        v_created := ARRAY(SELECT pg_catalog.generate_series(1, v_n));
        v_results := COALESCE((SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object('ordinal', a.o - 1,
                'jobId', a.job_id, 'disposition', 'Created', 'match', 'None', 'policyDrift', false) ORDER BY a.o)
            FROM unnest(p_job_ids) WITH ORDINALITY AS a(job_id, o)), '[]'::jsonb);
    END IF;

    FOR v_i IN 1 .. CASE WHEN pg_catalog.cardinality(k_names) = 0 THEN 0 ELSE v_n END LOOP
        v_ai := CASE WHEN p_active_keys[v_i] IS NOT NULL
                     THEN pg_catalog.array_position(k_ids, p_job_names[v_i] || chr(31) || 'active' || chr(31) || p_active_keys[v_i]) END;
        v_wi := CASE WHEN p_window_keys[v_i] IS NOT NULL
                     THEN pg_catalog.array_position(k_ids, p_job_names[v_i] || chr(31) || 'window' || chr(31) || p_window_keys[v_i]) END;

        IF v_wi IS NOT NULL AND k_bound[v_wi] IS NOT NULL AND k_expires[v_wi] > v_now THEN
            IF k_version[v_wi] IS DISTINCT FROM 1 THEN
                o_reject := runwick.rw_no_effect_v1('UnsupportedVersion', 'fingerprint_version_unsupported', v_now);
                RETURN;
            END IF;

            IF k_business[v_wi] IS DISTINCT FROM p_business[v_i] THEN
                v_conflict_ords := v_conflict_ords || (v_i - 1);
                v_conflict_codes := v_conflict_codes || 'window_fingerprint_mismatch'::text;
                v_conflict_jobs := v_conflict_jobs || k_bound[v_wi];
                v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object(
                    'ordinal', v_i - 1, 'failureCode', 'uniqueness_conflict', 'conflictingJobId', k_bound[v_wi]));
                CONTINUE;
            END IF;

            IF v_ai IS NOT NULL AND k_bound[v_ai] IS NOT NULL AND k_bound[v_ai] <> k_bound[v_wi] THEN
                v_conflict_ords := v_conflict_ords || (v_i - 1);
                v_conflict_codes := v_conflict_codes || 'uniqueness_composition_conflict'::text;
                v_conflict_jobs := v_conflict_jobs || k_bound[v_ai];
                v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object(
                    'ordinal', v_i - 1, 'failureCode', 'uniqueness_composition_conflict', 'conflictingJobId', k_bound[v_ai]));
                CONTINUE;
            END IF;

            v_match := CASE WHEN v_ai IS NOT NULL AND k_bound[v_ai] = k_bound[v_wi] THEN 'ActiveAndWindow' ELSE 'Window' END;
            v_drift := k_policy[v_wi] IS DISTINCT FROM p_policy[v_i];
            v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('ordinal', v_i - 1,
                'jobId', k_bound[v_wi], 'disposition', 'Reused', 'match', v_match, 'policyDrift', v_drift));
            IF v_drift THEN
                v_drift_ords := v_drift_ords || (v_i - 1);
                v_drift_jobs := v_drift_jobs || k_bound[v_wi];
                v_drift_matches := v_drift_matches || v_match;
            END IF;

            CONTINUE;
        END IF;

        IF v_ai IS NOT NULL AND k_bound[v_ai] IS NOT NULL THEN
            v_job := k_bound[v_ai];
            IF v_wi IS NOT NULL THEN
                k_bound[v_wi] := v_job;
                k_business[v_wi] := p_business[v_i];
                k_policy[v_wi] := p_policy[v_i];
                k_version[v_wi] := 1;
                k_expires[v_wi] := runwick.ms_floor(v_now + p_window_ms[v_i] * interval '1 millisecond');
                k_dirty[v_wi] := true;
            END IF;

            v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('ordinal', v_i - 1,
                'jobId', v_job, 'disposition', 'Reused', 'match', 'Active', 'policyDrift', false));
            CONTINUE;
        END IF;

        v_job := p_job_ids[v_i];
        IF v_ai IS NOT NULL THEN
            k_bound[v_ai] := v_job;
            k_dirty[v_ai] := true;
        END IF;

        IF v_wi IS NOT NULL THEN
            k_bound[v_wi] := v_job;
            k_business[v_wi] := p_business[v_i];
            k_policy[v_wi] := p_policy[v_i];
            k_version[v_wi] := 1;
            k_expires[v_wi] := runwick.ms_floor(v_now + p_window_ms[v_i] * interval '1 millisecond');
            k_dirty[v_wi] := true;
        END IF;

        v_created := v_created || v_i;
        v_results := v_results || pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('ordinal', v_i - 1,
            'jobId', v_job, 'disposition', 'Created', 'match', 'None', 'policyDrift', false));
    END LOOP;

    IF pg_catalog.cardinality(v_conflict_ords) > 0 AND NOT p_continue THEN
        IF v_n > 1 THEN
            v_detail := '[' || (SELECT pg_catalog.string_agg(pg_catalog.format('{"ordinal":%s,"code":"%s","conflictingJobId":%s}',
                    c.o, CASE c.code WHEN 'window_fingerprint_mismatch' THEN 'uniqueness_conflict' ELSE c.code END,
                    COALESCE('"' || c.job::text || '"', 'null')), ',' ORDER BY c.idx)
                FROM unnest(v_conflict_ords, v_conflict_codes, v_conflict_jobs) WITH ORDINALITY AS c(o, code, job, idx)) || ']';
        END IF;

        o_reject := runwick.rw_no_effect_v1('UniquenessConflict', v_conflict_codes[1], v_now, v_detail, v_conflict_jobs[1]);
        RETURN;
    END IF;

    v_wrote := true = ANY (k_dirty) OR pg_catalog.cardinality(v_created) > 0 OR pg_catalog.cardinality(v_drift_ords) > 0;
    IF v_wrote AND p_steps = 0 THEN
        PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    END IF;

    -- 6. Key writes (rows already locked), in sorted order.
    FOR v_j IN 1 .. COALESCE(pg_catalog.cardinality(k_names), 0) LOOP
        CONTINUE WHEN NOT k_dirty[v_j];
        UPDATE runwick.dispatch_keys
        SET bound_job_id = k_bound[v_j], business_fingerprint = k_business[v_j], policy_fingerprint = k_policy[v_j],
            fingerprint_version = k_version[v_j], expires_at = k_expires[v_j], updated_at = v_now
        WHERE application = p_application AND job_name = k_names[v_j] AND key_kind = k_kinds[v_j] AND key = k_keys[v_j];
    END LOOP;

    -- 7. New jobs, payloads, generations in ascending job_id. Each statement reads the items as rows (one unnest of
    -- the parallel arrays) instead of indexing every array once per item.
    IF pg_catalog.cardinality(v_created) > 0 THEN
        INSERT INTO runwick.jobs (
            application, job_id, job_name, payload_version, serializer_profile_id, serializer_profile_version,
            queue, priority, state, eligible_at, created_at, updated_at, active_unique_key)
        SELECT p_application, a.job_id, a.job_name, a.payload_version, a.profile_id, a.profile_version,
               a.queue, a.priority, 'pending',
               runwick.ms_ceil(GREATEST(COALESCE('epoch'::timestamptz + a.not_before_ms * interval '1 millisecond', v_now), v_now)),
               v_now, v_now, a.active_key
        FROM unnest(p_job_ids, p_job_names, p_payload_versions, p_profile_ids, p_profile_versions, p_queues, p_priorities,
                    p_not_before_ms, p_active_keys) WITH ORDINALITY
             AS a(job_id, job_name, payload_version, profile_id, profile_version, queue, priority, not_before_ms, active_key, o)
        WHERE a.o = ANY (v_created)
        ORDER BY a.job_id;

        INSERT INTO runwick.job_payloads (
            application, job_id, payload_utf8, payload_encoding_version, serializer_profile_id, serializer_profile_version, headers)
        SELECT p_application, a.job_id, a.payload, 1, a.profile_id, a.profile_version,
               CASE WHEN a.headers -> 'schedule' -> 'scheduledAt' = 'null'::jsonb
                    -- A manual trigger: its occurrence is the decision time of the command that creates the job.
                    THEN pg_catalog.jsonb_set(a.headers, '{schedule}', (a.headers -> 'schedule')
                         || pg_catalog.jsonb_build_object('scheduledAt', runwick.rw_ms_v1(v_now), 'coveredFrom', runwick.rw_ms_v1(v_now),
                                                          'coveredUntil', runwick.rw_ms_v1(v_now)))
                    ELSE a.headers END
        FROM unnest(p_job_ids, p_payloads, p_profile_ids, p_profile_versions, p_headers) WITH ORDINALITY
             AS a(job_id, payload, profile_id, profile_version, headers, o)
        WHERE a.o = ANY (v_created)
        ORDER BY a.job_id;

        INSERT INTO runwick.job_generations (
            application, job_id, generation, created_at, created_reason,
            max_executions, max_unstarted_abandonments, execution_timeout_ms, retry_policy, unstarted_retry_policy)
        SELECT p_application, a.job_id, 1, v_now, p_created_reason, a.max_executions, a.max_unstarted,
               a.timeout, a.retry, a.unstarted
        FROM unnest(p_job_ids, p_max_executions, p_max_unstarted, p_timeouts, p_retry, p_unstarted) WITH ORDINALITY
             AS a(job_id, max_executions, max_unstarted, timeout, retry, unstarted, o)
        WHERE a.o = ANY (v_created)
        ORDER BY a.job_id;

        -- 8. Scope provisioning (seed-if-absent in (kind, key) order; the first item's capacity in job order wins),
        -- then requirements in ascending scope_id.
        IF EXISTS (SELECT 1 FROM unnest(v_created) AS c(i) WHERE pg_catalog.jsonb_array_length(p_scopes[c.i]) > 0) THEN
            INSERT INTO runwick.concurrency_scopes (
                application, scope_id, scope_kind, scope_key, capacity, fencing_enabled, created_at, updated_at)
            SELECT p_application, runwick.rw_uuid_v7(pg_catalog.clock_timestamp()), s.kind, s.key, s.capacity,
                   (s.kind = 'resource' AND s.capacity = 1),
                   runwick.ms_floor(pg_catalog.clock_timestamp()), runwick.ms_floor(pg_catalog.clock_timestamp())
            FROM (SELECT DISTINCT ON (e ->> 'kind', e ->> 'key') e ->> 'kind' AS kind, e ->> 'key' AS key, (e ->> 'capacity')::integer AS capacity
                  FROM unnest(v_created) AS c(i)
                  CROSS JOIN LATERAL pg_catalog.jsonb_array_elements(p_scopes[c.i]) WITH ORDINALITY AS x(e, o)
                  ORDER BY e ->> 'kind', e ->> 'key', p_job_ids[c.i], x.o) AS s
            ORDER BY s.kind COLLATE "C", s.key COLLATE "C"
            ON CONFLICT (application, scope_kind, scope_key) DO NOTHING;

            INSERT INTO runwick.job_concurrency_requirements (application, job_id, scope_id)
            SELECT DISTINCT p_application, p_job_ids[c.i], cs.scope_id
            FROM unnest(v_created) AS c(i)
            CROSS JOIN LATERAL pg_catalog.jsonb_array_elements(p_scopes[c.i]) AS x(e)
            JOIN runwick.concurrency_scopes AS cs
              ON cs.application = p_application AND cs.scope_kind = x.e ->> 'kind' AND cs.scope_key = x.e ->> 'key'
            ORDER BY cs.scope_id, p_job_ids[c.i];
        END IF;

        IF EXISTS (SELECT 1 FROM unnest(v_created) AS c(i) WHERE pg_catalog.jsonb_array_length(p_rates[c.i]) > 0) THEN
            INSERT INTO runwick.rate_scopes (
                application, rate_scope_id, scope_kind, scope_key, limit_count, window_ms, created_at, updated_at)
            SELECT p_application, runwick.rw_uuid_v7(pg_catalog.clock_timestamp()), s.kind, s.key, s.lim, s.win,
                   runwick.ms_floor(pg_catalog.clock_timestamp()), runwick.ms_floor(pg_catalog.clock_timestamp())
            FROM (SELECT DISTINCT ON (e ->> 'kind', e ->> 'key') e ->> 'kind' AS kind, e ->> 'key' AS key,
                         (e ->> 'limit')::integer AS lim, (e ->> 'windowMs')::bigint AS win
                  FROM unnest(v_created) AS c(i)
                  CROSS JOIN LATERAL pg_catalog.jsonb_array_elements(p_rates[c.i]) WITH ORDINALITY AS x(e, o)
                  ORDER BY e ->> 'kind', e ->> 'key', p_job_ids[c.i], x.o) AS s
            ORDER BY s.kind COLLATE "C", s.key COLLATE "C"
            ON CONFLICT (application, scope_kind, scope_key) DO NOTHING;

            INSERT INTO runwick.job_rate_requirements (application, job_id, rate_scope_id)
            SELECT DISTINCT p_application, p_job_ids[c.i], rs.rate_scope_id
            FROM unnest(v_created) AS c(i)
            CROSS JOIN LATERAL pg_catalog.jsonb_array_elements(p_rates[c.i]) AS x(e)
            JOIN runwick.rate_scopes AS rs
              ON rs.application = p_application AND rs.scope_kind = x.e ->> 'kind' AND rs.scope_key = x.e ->> 'key'
            ORDER BY rs.rate_scope_id, p_job_ids[c.i];
        END IF;
    END IF;

    -- 9. Events. The driver may wake each due queue after it confirms COMMIT.
    IF pg_catalog.cardinality(v_created) > 0 OR pg_catalog.cardinality(v_drift_ords) > 0 THEN
        INSERT INTO runwick.queue_events (application, job_id, command_id, event_kind, occurred_at, details)
        SELECT p_application, e.job_id, p_command_id, e.kind, v_now, e.details
        FROM (SELECT 1 AS part, a.o AS o, a.job_id, 'dispatched' AS kind,
                     pg_catalog.jsonb_build_object('generation', 1, 'queue', a.queue, 'priority', a.priority,
                                                   'ordinal', a.o - 1) AS details
              FROM unnest(p_job_ids, p_queues, p_priorities) WITH ORDINALITY AS a(job_id, queue, priority, o)
              WHERE a.o = ANY (v_created)
              UNION ALL
              SELECT 2, d.o, d.job, 'policy_drift', pg_catalog.jsonb_build_object('ordinal', d.ord, 'match', d.m)
              FROM unnest(v_drift_ords, v_drift_jobs, v_drift_matches) WITH ORDINALITY AS d(ord, job, m, o)) AS e
        ORDER BY e.part, e.o;
    END IF;

    IF v_wrote THEN
        p_steps := p_steps + 1;
        PERFORM runwick.rw_fault('AfterMutation', p_steps, p_faults); -- rw:fault
    END IF;

    -- 10. Final deadline guard: provisioning may have waited after the decision.
    IF pg_catalog.clock_timestamp() >= p_not_after THEN
        o_reject := runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
        RETURN;
    END IF;

    o_items := v_results;
END
$fn$;

-- rw:fault-begin
CREATE FUNCTION runwick.rw_fault(p_point text, p_step integer, p_faults jsonb) RETURNS void
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_nonce integer;
    v_seq integer;
    v_state text;
    v_lock text;
BEGIN
    IF p_faults IS NULL OR NOT (p_faults -> 'points') ? p_point THEN
        RETURN;
    END IF;

    v_nonce := (p_faults ->> 'nonce')::integer;
    v_state := pg_catalog.current_setting('runwick.fault_seq', true);
    v_seq := CASE WHEN v_state LIKE v_nonce::text || ':%' THEN pg_catalog.split_part(v_state, ':', 2)::integer + 1 ELSE 1 END;
    PERFORM pg_catalog.set_config('runwick.fault_seq', v_nonce::text || ':' || v_seq::text, true);
    PERFORM pg_catalog.pg_advisory_xact_lock_shared(v_nonce, 1000000 + v_seq * 10000
        + pg_catalog.array_position(ARRAY['AfterLocksBeforeFreshTime', 'BeforeFirstMutation', 'AfterMutation', 'BeforeCommit'], p_point) * 100 + p_step);
    v_lock := pg_catalog.current_setting('lock_timeout');
    PERFORM pg_catalog.set_config('lock_timeout', '0', true);
    PERFORM pg_catalog.pg_advisory_xact_lock_shared(v_nonce, 10000 + v_seq);
    PERFORM pg_catalog.set_config('lock_timeout', v_lock, true);
    IF NOT pg_catalog.pg_try_advisory_xact_lock_shared(v_nonce, 40000 + v_seq) THEN
        RAISE EXCEPTION 'rw:fault injected' USING ERRCODE = 'RWF01';
    END IF;

    IF pg_catalog.pg_try_advisory_xact_lock_shared(v_nonce, 30000 + v_seq) THEN
        RAISE EXCEPTION 'rw:fault abandoned' USING ERRCODE = 'RWF01';
    END IF;
END
$fn$;
-- rw:fault-end

CREATE FUNCTION runwick.rw_finalize_v1(p_application text, p_class text, p_command_id uuid, p_status text, p_result jsonb, p_decided_at timestamp with time zone) RETURNS void
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_n integer;
BEGIN
    UPDATE runwick.storage_commands
    SET status = p_status, result = p_result, decided_at = p_decided_at
    WHERE application = p_application AND retention_class = p_class AND command_id = p_command_id AND result IS NULL;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> 1 THEN
        RAISE EXCEPTION 'rw:receipt_finalization' USING ERRCODE = 'RWI03';
    END IF;
END
$fn$;

CREATE FUNCTION runwick.rw_finish_job_v1(p_application text, p_command_id uuid, p_now timestamp with time zone, p_job_id uuid, p_attempt_id uuid, p_worker_id uuid, p_token uuid, p_generation integer, p_outcome text, p_elapsed_ms bigint, p_requested_delay_ms bigint, p_error jsonb, p_entropy bigint, p_faults jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
    v_found boolean;
    v_state text;
    v_generation integer;
    v_revision bigint;
    v_attempt uuid;
    v_worker uuid;
    v_token uuid;
    v_lease timestamptz;
    v_cancel timestamptz;
    v_active_key text;
    v_job_name text;
    v_max_executions integer;
    v_started integer;
    v_retry jsonb;
    v_new_state text;
    v_reason text;
    v_delay bigint;
    v_eligible timestamptz;
    v_new_revision bigint;
    v_result jsonb;
BEGIN
    -- J (locked by the caller), then G.
    SELECT j.state, j.generation, j.revision, j.current_attempt_id, j.worker_instance_id, j.ownership_token,
           j.lease_expires_at, j.cancel_requested_at, j.active_unique_key, j.job_name
    INTO v_state, v_generation, v_revision, v_attempt, v_worker, v_token, v_lease, v_cancel, v_active_key, v_job_name
    FROM runwick.jobs AS j
    WHERE j.application = p_application AND j.job_id = p_job_id;
    v_found := FOUND;

    IF v_found THEN
        SELECT g.max_executions, g.started_count, g.retry_policy INTO v_max_executions, v_started, v_retry
        FROM runwick.job_generations AS g
        WHERE g.application = p_application AND g.job_id = p_job_id AND g.generation = v_generation;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'generation row missing' USING ERRCODE = 'RWI04';
        END IF;
    END IF;

    SELECT p.o_state, p.o_reason INTO v_new_state, v_reason
    FROM runwick.rw_finish_plan_v1(v_found, p_outcome, v_cancel, v_started, v_max_executions) AS p;

    v_reply := runwick.rw_ownership_v1(v_found, v_state, v_attempt, v_token, v_worker, v_generation, v_lease,
        p_attempt_id, p_token, p_worker_id, p_generation, p_now, ARRAY['running']);
    IF v_reply.status IS NOT NULL THEN
        RETURN v_reply;
    END IF;

    IF v_new_state = 'retrying' THEN
        v_delay := CASE WHEN p_outcome = 'retryable_failure' AND p_requested_delay_ms IS NOT NULL
                        THEN LEAST(p_requested_delay_ms, (v_retry ->> 'maximumDelay')::bigint)
                        ELSE runwick.rw_retry_delay_v1(v_started, (v_retry ->> 'initialDelay')::bigint,
                                                       (v_retry ->> 'maximumDelay')::bigint, p_entropy) END;
        v_eligible := p_now + v_delay * interval '1 millisecond';
    END IF;

    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    v_new_revision := runwick.rw_close_v1(p_application, p_command_id, p_now, p_job_id, p_attempt_id, p_token, v_generation,
        v_revision, v_job_name, v_active_key, p_outcome, v_new_state, v_reason, 'attempt_finished',
        p_elapsed_ms, v_delay, v_eligible, p_error, NULL);
    v_result := pg_catalog.jsonb_build_object('jobId', p_job_id, 'generation', v_generation, 'revision', v_new_revision,
        'state', v_new_state, 'attemptId', p_attempt_id, 'attemptOutcome', p_outcome, 'disposition', v_new_state,
        'terminalReason', v_reason, 'eligibleAt', runwick.rw_ms_v1(v_eligible), 'retryDelay', v_delay);
    RETURN runwick.rw_applied_v1('Applied', NULL, p_now, v_result);
END
$fn$;

CREATE FUNCTION runwick.rw_finish_plain_v1(p_application text, p_class text, p_now timestamp with time zone, p_command_ids uuid[], p_job_ids uuid[], p_attempt_ids uuid[], p_tokens uuid[], p_elapsed_ms bigint[], p_errors jsonb[], p_ordinals integer[]) RETURNS jsonb
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_n integer := pg_catalog.cardinality(p_ordinals);
    v_counts bigint[];
    v_items jsonb;
BEGIN
    WITH s AS MATERIALIZED (
        SELECT x.ord, x.command_id, x.job_id, x.attempt_id, x.token, x.elapsed_ms, x.error, j.generation, j.revision,
               j.job_name, j.active_unique_key,
               pg_catalog.jsonb_build_object('jobId', x.job_id, 'generation', j.generation, 'revision', j.revision + 1,
                   'state', 'succeeded', 'attemptId', x.attempt_id, 'attemptOutcome', 'succeeded', 'disposition', 'succeeded',
                   'terminalReason', 'succeeded', 'eligibleAt', NULL::bigint, 'retryDelay', NULL::bigint) AS result
        FROM (SELECT o.ord, p_command_ids[o.ord] AS command_id, p_job_ids[o.ord] AS job_id, p_attempt_ids[o.ord] AS attempt_id,
                     p_tokens[o.ord] AS token, p_elapsed_ms[o.ord] AS elapsed_ms, p_errors[o.ord] AS error
              FROM unnest(p_ordinals) AS o(ord)) AS x
        JOIN runwick.jobs AS j ON j.application = p_application AND j.job_id = x.job_id),
    upd_attempts AS (
        UPDATE runwick.job_attempts AS a
        SET finished_at = p_now, outcome = 'succeeded', disposition = 'succeeded', applied_reason = 'succeeded',
            execution_elapsed_ms = s.elapsed_ms, retry_delay_ms = NULL, next_eligible_at = NULL, error = s.error,
            closed_by_command_id = s.command_id
        FROM s
        WHERE a.application = p_application AND a.attempt_id = s.attempt_id AND a.job_id = s.job_id AND a.finished_at IS NULL
        RETURNING 1),
    del_permits AS (
        DELETE FROM runwick.concurrency_permits AS p
        USING s
        WHERE p.application = p_application AND p.job_id = s.job_id AND p.attempt_id = s.attempt_id AND p.ownership_token = s.token
        RETURNING 1),
    upd_jobs AS (
        UPDATE runwick.jobs AS j
        SET state = 'succeeded', current_attempt_id = NULL, worker_instance_id = NULL, ownership_token = NULL,
            lease_expires_at = NULL, terminal_at = p_now, terminal_reason = 'succeeded', revision = j.revision + 1,
            updated_at = p_now
        FROM s
        WHERE j.application = p_application AND j.job_id = s.job_id AND j.current_attempt_id = s.attempt_id
          AND j.ownership_token = s.token AND j.revision = s.revision
        RETURNING 1),
    upd_keys AS (
        UPDATE runwick.dispatch_keys AS k
        SET bound_job_id = NULL, updated_at = p_now
        FROM s
        WHERE s.active_unique_key IS NOT NULL AND k.application = p_application AND k.job_name = s.job_name
          AND k.key_kind = 'active' AND k.key = s.active_unique_key AND k.bound_job_id = s.job_id
        RETURNING 1),
    ins_events AS (
        INSERT INTO runwick.queue_events (application, job_id, attempt_id, command_id, event_kind, occurred_at, details)
        SELECT p_application, s.job_id, s.attempt_id, s.command_id, 'attempt_finished', p_now,
               pg_catalog.jsonb_build_object('generation', s.generation, 'outcome', 'succeeded', 'disposition', 'succeeded',
                   'terminalReason', 'succeeded')
        FROM s
        ORDER BY s.ord
        RETURNING 1),
    upd_receipts AS (
        UPDATE runwick.storage_commands AS c
        SET status = 'Applied', result = s.result, decided_at = p_now
        FROM s
        WHERE c.application = p_application AND c.retention_class = p_class AND c.command_id = s.command_id AND c.result IS NULL
        RETURNING 1)
    SELECT ARRAY[(SELECT count(*) FROM s), (SELECT count(*) FROM upd_attempts), (SELECT count(*) FROM upd_jobs),
                 (SELECT count(*) FROM ins_events), (SELECT count(*) FROM upd_receipts)],
           (SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object('commandId', s.command_id, 'status', 'Applied',
                'effect', 'Applied', 'replayed', false, 'code', NULL::text, 'decidedAt', runwick.rw_ms_v1(p_now),
                'result', s.result) ORDER BY s.ord)
            FROM s)
    INTO v_counts, v_items;

    IF v_counts <> ARRAY[v_n, v_n, v_n, v_n, v_n]::bigint[] THEN
        RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
    END IF;

    RETURN v_items;
END
$fn$;

CREATE FUNCTION runwick.rw_finish_plan_v1(p_found boolean, p_outcome text, p_cancel timestamp with time zone, p_started integer, p_max integer, OUT o_state text, OUT o_reason text) RETURNS record
    LANGUAGE sql IMMUTABLE
    AS $fn$
    SELECT CASE
        WHEN p_outcome = 'succeeded' THEN 'succeeded'
        WHEN p_outcome = 'user_cancelled' THEN 'cancelled'
        WHEN p_cancel IS NOT NULL THEN 'cancelled'
        WHEN p_outcome = 'permanent_failure' THEN 'failed'
        WHEN p_found AND p_started < p_max THEN 'retrying'
        ELSE 'failed' END,
        CASE
        WHEN p_outcome = 'succeeded' THEN 'succeeded'
        WHEN p_outcome = 'user_cancelled' THEN 'user_cancelled'
        WHEN p_cancel IS NOT NULL THEN 'cancellation_requested'
        WHEN p_outcome = 'permanent_failure' THEN 'permanent_failure'
        WHEN p_found AND p_started < p_max THEN NULL
        ELSE 'execution_budget_exhausted' END
$fn$;

CREATE FUNCTION runwick.rw_frame_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamp with time zone, p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reply runwick.rw_reply_v1;
BEGIN
    IF p_staged AND pg_catalog.current_setting('transaction_read_only') = 'on' THEN
        RETURN runwick.rw_no_effect_v1('TransactionInvalid', 'transaction_invalid', NULL);
    END IF;

    v_reply := runwick.rw_gate_v1(p_application, p_store_id, p_revisions, p_epoch, p_capabilities, p_is_creation, p_allow_drain);
    IF v_reply.status IS NOT NULL OR p_fingerprint IS NULL THEN
        RETURN v_reply;
    END IF;

    RETURN runwick.rw_receipt_v1(p_application, p_class, p_command_id, p_operation, p_fingerprint, p_not_after, p_deadline_cap);
END
$fn$;

CREATE FUNCTION runwick.rw_gate_v1(p_application text, p_store_id uuid, p_revisions bigint[], p_epoch integer, p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_store uuid;
    v_revision bigint;
    v_epoch integer;
    v_mode text;
    v_hooks boolean;
    v_app_epoch integer;
    v_caps jsonb;
    v_admission text;
BEGIN
    -- G1 (04 §6.2)
    SELECT m.store_id, m.schema_revision, m.protocol_epoch, m.migration_mode, m.fault_hooks
    INTO v_store, v_revision, v_epoch, v_mode, v_hooks
    FROM runwick.store_metadata AS m WHERE m.singleton_id = 1 FOR SHARE;
    IF NOT FOUND THEN
        RETURN runwick.rw_no_effect_v1('UnsupportedVersion', 'schema_incompatible', NULL);
    END IF;

    IF p_store_id IS NOT NULL AND p_store_id <> v_store THEN
        RETURN runwick.rw_no_effect_v1('UnsupportedVersion', 'store_identity_mismatch', NULL);
    END IF;

    IF v_mode <> 'normal' OR v_revision = 0 THEN
        RETURN runwick.rw_no_effect_v1('AdmissionClosed', 'store_maintenance', NULL);
    END IF;

    IF NOT (v_revision = ANY (p_revisions)) OR v_epoch <> p_epoch THEN
        RETURN runwick.rw_no_effect_v1('UnsupportedVersion', 'schema_incompatible', NULL);
    END IF;

    -- A fault-hooks store is a test store: only the harness may run against it (04 §8.1, PF-05).
    IF v_hooks AND NOT (p_capabilities ? 'rw:harness') THEN
        RETURN runwick.rw_no_effect_v1('UnsupportedVersion', 'schema_incompatible', NULL, 'fault_hooks');
    END IF;

    -- G2 (04 §6.2)
    SELECT a.required_protocol_epoch, a.required_capabilities, a.admission_mode
    INTO v_app_epoch, v_caps, v_admission
    FROM runwick.application_controls AS a WHERE a.application = p_application FOR SHARE;
    IF NOT FOUND THEN
        RETURN runwick.rw_no_effect_v1('AdmissionClosed', 'application_not_registered', NULL);
    END IF;

    IF p_is_creation AND (v_app_epoch > 1 OR EXISTS (
        SELECT 1 FROM pg_catalog.jsonb_each(v_caps) AS c(name, need)
        WHERE NOT (p_capabilities ? c.name)
           OR pg_catalog.jsonb_typeof(c.need) <> 'number'
           OR c.need::numeric <> pg_catalog.trunc(c.need::numeric)
           OR c.need::numeric > 2147483647 OR c.need::numeric < -2147483648
           OR c.need::numeric > (p_capabilities ->> c.name)::numeric)) THEN
        RETURN runwick.rw_no_effect_v1('UnsupportedVersion', 'capability_unsupported', NULL);
    END IF;

    IF v_admission = 'open' OR (v_admission = 'drain' AND p_allow_drain) THEN
        RETURN NULL;
    END IF;

    RETURN runwick.rw_no_effect_v1('AdmissionClosed',
        CASE WHEN v_admission = 'drain' THEN 'application_draining' ELSE 'application_maintenance' END, NULL);
END
$fn$;

CREATE FUNCTION runwick.rw_job_profile_fixed() RETURNS trigger
    LANGUAGE plpgsql
    AS $fn$
BEGIN
    IF EXISTS (
        SELECT 1 FROM runwick.job_payloads AS p
        WHERE p.application = NEW.application AND p.job_id = NEW.job_id
          AND (p.serializer_profile_id IS DISTINCT FROM NEW.serializer_profile_id
               OR p.serializer_profile_version IS DISTINCT FROM NEW.serializer_profile_version)) THEN
        RAISE EXCEPTION 'serializer profile of a job with a payload cannot change'
            USING ERRCODE = 'foreign_key_violation', TABLE = 'job_payloads', CONSTRAINT = 'job_payloads_job_profile_fk';
    END IF;
    RETURN NULL;
END
$fn$;

CREATE FUNCTION runwick.rw_materialize_core_v1(p_application text, p_command_id uuid, p_not_after timestamp with time zone, p_class text, p_schedule_id uuid, p_expected_definition bigint, p_expected_control bigint, p_expected_cursor bigint, p_expected_episode uuid, p_cutoff timestamp with time zone, p_max_plan_bytes bigint, p_occ_scheduled timestamp with time zone[], p_occ_keys text[], p_occ_from timestamp with time zone[], p_occ_through timestamp with time zone[], p_occ_coalesced boolean[], p_after_through timestamp with time zone, p_after_next timestamp with time zone, p_after_scan timestamp with time zone, p_after_episode uuid, p_after_episode_cutoff timestamp with time zone, p_after_episode_emitted integer, p_after_episode_limit integer, p_review_reason text, p_clear boolean, p_audit_from timestamp with time zone[], p_audit_through timestamp with time zone[], p_audit_reasons text[], p_invalid text, p_job_ids uuid[], p_job_names text[], p_payload_versions integer[], p_profile_ids text[], p_profile_versions integer[], p_queues text[], p_priorities text[], p_not_before_ms bigint[], p_active_keys text[], p_window_keys text[], p_window_ms bigint[], p_business bytea[], p_policy bytea[], p_payloads bytea[], p_headers jsonb[], p_max_executions integer[], p_max_unstarted integer[], p_timeouts bigint[], p_retry jsonb[], p_unstarted jsonb[], p_scopes jsonb[], p_rates jsonb[], p_faults jsonb DEFAULT NULL::jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_reject runwick.rw_reply_v1;
    v_core record;
    v_count integer := COALESCE(pg_catalog.cardinality(p_occ_keys), 0);
    v_found boolean;
    v_key text;
    v_definition bigint;
    v_control bigint;
    v_cursor bigint;
    v_enabled boolean;
    v_paused boolean;
    v_review boolean;
    v_through timestamptz;
    v_episode uuid;
    v_payload_length bigint;
    v_steps integer := 0;
    v_clock timestamptz;
    v_now timestamptz;
    v_items jsonb := '[]'::jsonb;
    v_n integer;
    v_occurrences jsonb;
    v_result jsonb;
BEGIN
    IF NOT COALESCE((SELECT c.required_capabilities ? 'scheduler' FROM runwick.application_controls AS c
                     WHERE c.application = p_application), false) THEN
        -- No decision time: the client reports these refusals at its own clock, as the statement path did.
        RETURN runwick.rw_no_effect_v1('UnsupportedVersion', 'scheduler_not_active', NULL);
    END IF;

    -- The schedule row (rank: after the receipt, before queue controls; 13 §8) with its current definition.
    SELECT s.schedule_key, s.definition_revision, s.control_revision, s.cursor_revision, s.enabled, s.paused, s.needs_review,
           s.evaluated_through, s.episode_id, pg_catalog.length(d.payload_template)
    INTO v_key, v_definition, v_control, v_cursor, v_enabled, v_paused, v_review, v_through, v_episode, v_payload_length
    FROM runwick.schedules AS s
    JOIN runwick.schedule_definitions AS d
      ON d.application = s.application AND d.schedule_id = s.schedule_id AND d.revision = s.definition_revision
    WHERE s.application = p_application AND s.schedule_id = p_schedule_id
    FOR UPDATE OF s;
    v_found := FOUND;

    -- Plan checks precede the dispatch core, so a stale plan is always reported as stale (13 §4.2).
    v_reject := CASE
        WHEN NOT v_found THEN runwick.rw_no_effect_v1('NotFound', 'schedule_not_found', NULL)
        WHEN NOT v_enabled THEN runwick.rw_no_effect_v1('InvalidState', 'schedule_disabled', NULL)
        WHEN v_paused THEN runwick.rw_no_effect_v1('InvalidState', 'schedule_paused', NULL)
        WHEN v_review THEN runwick.rw_no_effect_v1('InvalidState', 'schedule_needs_review', NULL)
        WHEN v_definition <> p_expected_definition OR v_control <> p_expected_control OR v_cursor <> p_expected_cursor
             OR v_episode IS DISTINCT FROM p_expected_episode
            THEN runwick.rw_no_effect_v1('VersionConflict', 'revision_conflict', NULL,
                     pg_catalog.format('actual=%s/%s/%s', v_definition, v_control, v_cursor))
        WHEN v_count::bigint * v_payload_length > p_max_plan_bytes THEN runwick.rw_no_effect_v1('InvalidRequest', 'plan_too_large', NULL)
        WHEN v_through IS NOT NULL AND EXISTS (SELECT 1 FROM unnest(p_occ_scheduled) AS o(at) WHERE o.at <= v_through)
            THEN runwick.rw_no_effect_v1('InvariantFault', 'occurrence_below_high_water', NULL)
        WHEN v_through IS NOT NULL AND (p_after_through IS NULL OR p_after_through < v_through)
            THEN runwick.rw_no_effect_v1('InvariantFault', 'cursor_rewind', NULL)
    END;
    IF v_reject.status IS NOT NULL THEN
        RETURN v_reject;
    END IF;

    IF v_count > 0 AND COALESCE(pg_catalog.cardinality(p_job_ids), 0) <> v_count THEN
        RAISE EXCEPTION 'dispatch items missing for the plan' USING ERRCODE = 'RWI04';
    END IF;

    IF v_count = 0 THEN
        PERFORM runwick.rw_fault('AfterLocksBeforeFreshTime', 0, p_faults); -- rw:fault
        v_clock := pg_catalog.clock_timestamp();
        v_now := runwick.ms_floor(v_clock);
        IF v_clock >= p_not_after THEN
            RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', v_now);
        END IF;
    ELSE
        SELECT c.p_steps, c.p_now, c.o_reject, c.o_items INTO v_core
        FROM runwick.rw_dispatch_core_v3(p_application, p_command_id, p_not_after, false, 'scheduled', p_invalid,
            p_job_ids, p_job_names, p_payload_versions, p_profile_ids, p_profile_versions, p_queues, p_priorities, p_not_before_ms,
            p_active_keys, p_window_keys, p_window_ms, p_business, p_policy, p_payloads, p_headers, p_max_executions, p_max_unstarted,
            p_timeouts, p_retry, p_unstarted, p_scopes, p_rates, p_faults, v_steps, NULL) AS c;
        v_steps := v_core.p_steps;
        v_now := v_core.p_now;
        v_reject := v_core.o_reject;
        v_items := v_core.o_items;
        IF v_reject.status IS NOT NULL THEN
            RETURN v_reject;
        END IF;
    END IF;

    -- The clock went backward after planning: reject and replan (13 §4.2).
    IF v_now < p_cutoff THEN
        RETURN runwick.rw_no_effect_v1('InvalidState', 'cutoff_in_future', v_now);
    END IF;

    IF v_steps = 0 THEN
        PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault
    END IF;

    IF v_count > 0 THEN
        INSERT INTO runwick.schedule_occurrences (
            application, schedule_id, occurrence_kind, occurrence_key, scheduled_at, definition_revision, job_id, disposition,
            coalesced, covered_from, covered_through, materialized_at, command_id)
        SELECT p_application, p_schedule_id, 'scheduled', o.key, o.at, v_definition, (v_items -> (o.i - 1)::integer ->> 'jobId')::uuid,
               CASE WHEN v_items -> (o.i - 1)::integer ->> 'disposition' = 'Created' THEN 'created' ELSE 'linked_existing' END,
               o.coalesced, o.covered_from, o.covered_through, v_now, p_command_id
        FROM unnest(p_occ_keys, p_occ_scheduled, p_occ_coalesced, p_occ_from, p_occ_through) WITH ORDINALITY
             AS o(key, at, coalesced, covered_from, covered_through, i)
        ORDER BY o.key
        ON CONFLICT DO NOTHING;
        GET DIAGNOSTICS v_n = ROW_COUNT;
        IF v_n <> v_count THEN
            RETURN runwick.rw_no_effect_v1('InvariantFault', 'occurrence_exists', v_now);
        END IF;
    END IF;

    UPDATE runwick.schedules
    SET evaluated_through = p_after_through, next_due_at = p_after_next, scan_after_at = p_after_scan,
        episode_id = p_after_episode, episode_cutoff = p_after_episode_cutoff, episode_emitted = p_after_episode_emitted,
        episode_limit = p_after_episode_limit, needs_review = p_review_reason IS NOT NULL, review_reason = p_review_reason,
        resume_policy = CASE WHEN p_clear THEN NULL ELSE resume_policy END,
        resume_cutoff = CASE WHEN p_clear THEN NULL ELSE resume_cutoff END,
        cursor_revision = cursor_revision + 1, updated_at = v_now
    WHERE application = p_application AND schedule_id = p_schedule_id;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> 1 THEN
        RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
    END IF;

    IF COALESCE(pg_catalog.cardinality(p_audit_reasons), 0) > 0 THEN
        INSERT INTO runwick.schedule_audit_ranges (
            application, schedule_id, definition_revision, command_id, from_exclusive, through_inclusive, reason, created_at)
        SELECT p_application, p_schedule_id, v_definition, p_command_id, r.f, r.t, r.reason, v_now
        FROM unnest(p_audit_from, p_audit_through, p_audit_reasons) AS r(f, t, reason);
        GET DIAGNOSTICS v_n = ROW_COUNT;
        IF v_n <> pg_catalog.cardinality(p_audit_reasons) THEN
            RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
        END IF;
    END IF;

    INSERT INTO runwick.queue_events (application, job_id, attempt_id, command_id, event_kind, occurred_at, actor_id, details)
    VALUES (p_application, NULL, NULL, p_command_id, 'schedule_materialized', v_now, 'svc:scheduler',
            pg_catalog.jsonb_build_object('cursorRevision', v_cursor + 1, 'cutoff', runwick.rw_ms_v1(p_cutoff), 'jobs', v_count,
                'skippedRanges', COALESCE(pg_catalog.cardinality(p_audit_reasons), 0), 'episodeId', p_after_episode,
                'needsReview', p_review_reason, 'scheduleId', p_schedule_id, 'scheduleKey', v_key));
    IF p_review_reason IS NOT NULL THEN
        INSERT INTO runwick.queue_events (application, job_id, attempt_id, command_id, event_kind, occurred_at, actor_id, details)
        VALUES (p_application, NULL, NULL, p_command_id, 'schedule_needs_review', v_now, 'svc:scheduler',
                pg_catalog.jsonb_build_object('reason', p_review_reason, 'scheduleId', p_schedule_id, 'scheduleKey', v_key));
    END IF;

    v_steps := v_steps + 1;
    PERFORM runwick.rw_fault('AfterMutation', v_steps, p_faults); -- rw:fault

    v_occurrences := COALESCE((SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object('kind', 'scheduled', 'key', o.key,
            'jobId', v_items -> (o.i - 1)::integer ->> 'jobId',
            'disposition', CASE WHEN v_items -> (o.i - 1)::integer ->> 'disposition' = 'Created' THEN 'created' ELSE 'linked_existing' END)
            ORDER BY o.i)
        FROM unnest(p_occ_keys) WITH ORDINALITY AS o(key, i)), '[]'::jsonb);
    v_result := pg_catalog.jsonb_build_object('scheduleId', p_schedule_id, 'cursorRevision', v_cursor + 1, 'occurrences', v_occurrences);
    PERFORM runwick.rw_finalize_v1(p_application, p_class, p_command_id, 'Applied', v_result, v_now);
    RETURN runwick.rw_applied_v1('Applied', NULL, v_now, v_result);
END
$fn$;

CREATE FUNCTION runwick.rw_ms_v1(p_t timestamp with time zone) RETURNS bigint
    LANGUAGE sql IMMUTABLE
    AS $fn$
    SELECT (pg_catalog.date_part('epoch', p_t)::numeric * 1000)::bigint
$fn$;

CREATE FUNCTION runwick.rw_no_effect_v1(p_status text, p_code text, p_decided_at timestamp with time zone, p_detail text DEFAULT NULL::text, p_conflicting_job_id uuid DEFAULT NULL::uuid, p_blocked_scope_id uuid DEFAULT NULL::uuid, p_resume_eligible_at timestamp with time zone DEFAULT NULL::timestamp with time zone, p_resume_job_id uuid DEFAULT NULL::uuid) RETURNS runwick.rw_reply_v1
    LANGUAGE sql IMMUTABLE
    AS $fn$
    SELECT ROW(p_status, 'ObservedNoEffect', p_code, p_detail, p_conflicting_job_id, p_blocked_scope_id, p_resume_eligible_at,
               p_resume_job_id, p_decided_at, false, NULL::jsonb, NULL::bytea, NULL::jsonb, NULL::timestamptz)::runwick.rw_reply_v1
$fn$;

CREATE FUNCTION runwick.rw_ownership_v1(p_found boolean, p_state text, p_attempt_id uuid, p_token uuid, p_worker_id uuid, p_generation integer, p_lease_expires_at timestamp with time zone, p_lease_attempt_id uuid, p_lease_token uuid, p_lease_worker_id uuid, p_lease_generation integer, p_now timestamp with time zone, p_states text[]) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql IMMUTABLE
    AS $fn$
BEGIN
    IF NOT p_found THEN
        RETURN runwick.rw_no_effect_v1('NotFound', 'job_not_found', p_now);
    END IF;

    IF p_attempt_id IS DISTINCT FROM p_lease_attempt_id THEN
        RETURN CASE WHEN p_state IN ('succeeded', 'failed', 'cancelled')
                    THEN runwick.rw_no_effect_v1('InvalidState', 'job_terminal', p_now)
                    ELSE runwick.rw_no_effect_v1('StaleLease', 'stale_lease', p_now) END;
    END IF;

    IF p_token IS DISTINCT FROM p_lease_token OR p_worker_id IS DISTINCT FROM p_lease_worker_id OR p_generation <> p_lease_generation THEN
        RETURN runwick.rw_no_effect_v1('StaleLease', 'ownership_mismatch', p_now);
    END IF;

    IF NOT coalesce(p_lease_expires_at > p_now, false) THEN
        RETURN runwick.rw_no_effect_v1('StaleLease', 'lease_expired', p_now);
    END IF;

    IF NOT (p_state = ANY (p_states)) THEN
        RETURN runwick.rw_no_effect_v1('InvalidState', 'invalid_state', p_now);
    END IF;

    RETURN NULL;
END
$fn$;

CREATE FUNCTION runwick.rw_payload_profile_check() RETURNS trigger
    LANGUAGE plpgsql
    AS $fn$
BEGIN
    IF EXISTS (
        SELECT 1 FROM rw_new_payloads AS p
        LEFT JOIN runwick.jobs AS j ON j.application = p.application AND j.job_id = p.job_id
        WHERE j.job_id IS NULL
           OR j.serializer_profile_id IS DISTINCT FROM p.serializer_profile_id
           OR j.serializer_profile_version IS DISTINCT FROM p.serializer_profile_version) THEN
        RAISE EXCEPTION 'payload serializer profile does not match its job'
            USING ERRCODE = 'foreign_key_violation', TABLE = 'job_payloads', CONSTRAINT = 'job_payloads_job_profile_fk';
    END IF;
    RETURN NULL;
END
$fn$;

CREATE FUNCTION runwick.rw_plan_guard() RETURNS void
    LANGUAGE plpgsql
    AS $fn$
BEGIN
    IF pg_catalog.date_part('epoch', pg_catalog.clock_timestamp())
            >= COALESCE(NULLIF(pg_catalog.current_setting('runwick.plan_next', true), '')::float8, 0) THEN
        DECLARE
            -- Tables that grow with job volume and have two or more indexes (PLAN-04 keeps this list complete).
            c_tables CONSTANT text[] := ARRAY['jobs', 'job_attempts', 'queue_events', 'dispatch_keys', 'concurrency_permits',
                'job_concurrency_requirements', 'job_rate_requirements', 'rate_grants', 'schedule_occurrences',
                'storage_commands_durable', 'storage_commands_ownership', 'outbox_deliveries', 'scaling_events',
                'management_audit', 'schedule_audit_ranges'];
            v_old text := COALESCE(pg_catalog.current_setting('runwick.plan_sig', true), '');
            v_sig text := '';
            v_rel regclass;
            v_size bigint;
            v_class text;
            v_pages integer;
        BEGIN
            FOR i IN 1 .. pg_catalog.cardinality(c_tables) LOOP
                v_rel := ('runwick.' || c_tables[i])::regclass;
                v_size := pg_catalog.pg_relation_size(v_rel);
                -- 64 kB steps: 0 → '0', 1-3 → '1', 4-15 → '2', 16 and more → '3'.
                v_class := pg_catalog.substr('01112222222222223', LEAST(v_size / 65536, 16)::int + 1, 1);
                IF v_class IN ('1', '2') AND v_class > COALESCE(NULLIF(pg_catalog.substr(v_old, i, 1), ''), '0') THEN
                    SELECT c.relpages INTO v_pages FROM pg_catalog.pg_class AS c WHERE c.oid = v_rel;
                    IF v_pages::bigint * 4 <= v_size / 8192 THEN
                        EXECUTE 'ANALYZE (SKIP_LOCKED) runwick.' || pg_catalog.quote_ident(c_tables[i]);
                    END IF;
                END IF;
                v_sig := v_sig || v_class;
            END LOOP;
            IF v_sig <> v_old THEN
                DISCARD PLANS;
                -- Session-level so it stays with the pooled connection; a rolled-back transaction restores the old value,
                -- which costs one more discard on the next check.
                PERFORM pg_catalog.set_config('runwick.plan_sig', v_sig, false);
            END IF;
            PERFORM pg_catalog.set_config('runwick.plan_next',
                (pg_catalog.date_part('epoch', pg_catalog.clock_timestamp()) + 0.05)::text, false);
        END;
    END IF;
    PERFORM pg_catalog.set_config('plan_cache_mode', 'force_generic_plan', true);
    PERFORM pg_catalog.set_config('enable_seqscan', 'off', true);
    PERFORM pg_catalog.set_config('enable_hashjoin', 'off', true);
    PERFORM pg_catalog.set_config('enable_mergejoin', 'off', true);
END
$fn$;

CREATE FUNCTION runwick.rw_receipt_replay_v1(p_application text, p_class text, p_command_id uuid, p_operation text, p_fingerprint bytea) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
-- R2 of 04 §6.3 for an ID that has a receipt: the recorded reply, or a conflict (other operation, fingerprint or class).
DECLARE
    v_operation text;
    v_version integer;
    v_fingerprint bytea;
    v_status text;
    v_result jsonb;
    v_decided timestamptz;
    v_reply runwick.rw_reply_v1;
BEGIN
    SELECT c.operation, c.operation_version, c.fingerprint, c.status, c.result, c.decided_at
    INTO v_operation, v_version, v_fingerprint, v_status, v_result, v_decided
    FROM runwick.storage_commands AS c
    WHERE c.application = p_application AND c.retention_class = p_class AND c.command_id = p_command_id
    FOR UPDATE;
    IF NOT FOUND OR v_operation <> p_operation OR v_version <> 1 OR v_fingerprint <> p_fingerprint THEN
        RETURN runwick.rw_no_effect_v1('CommandConflict', 'command_conflict', NULL);
    END IF;

    IF v_result IS NULL OR v_status IS NULL OR v_decided IS NULL THEN
        RETURN runwick.rw_no_effect_v1('InvariantFault', 'receipt_incomplete', NULL);
    END IF;

    v_reply := runwick.rw_applied_v1(v_status, NULL, v_decided, v_result);
    v_reply.replayed := true;
    RETURN v_reply;
END
$fn$;

CREATE FUNCTION runwick.rw_receipt_v1(p_application text, p_class text, p_command_id uuid, p_operation text, p_fingerprint bytea, p_not_after timestamp with time zone, p_deadline_cap interval) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_inserted boolean;
    v_operation text;
    v_version integer;
    v_fingerprint bytea;
    v_status text;
    v_result jsonb;
    v_decided timestamptz;
    v_clock timestamptz;
    v_reply runwick.rw_reply_v1;
BEGIN
    -- R1 (04 §6.3)
    INSERT INTO runwick.storage_commands (
        application, retention_class, command_id, operation, operation_version, protocol_epoch,
        fingerprint, fingerprint_version, not_after, receipt_codec_version, retain_until)
    VALUES (p_application, p_class, p_command_id, p_operation, 1, 1, p_fingerprint, 1, p_not_after, 1,
            p_not_after + CASE p_class WHEN 'ownership' THEN interval '10 minutes' ELSE interval '24 hours' END)
    ON CONFLICT DO NOTHING
    RETURNING true INTO v_inserted;

    IF v_inserted THEN
        -- R3: the same ID under the other retention class is a different operation.
        IF EXISTS (SELECT 1 FROM runwick.storage_commands AS c
                   WHERE c.application = p_application
                     AND c.retention_class = CASE p_class WHEN 'ownership' THEN 'durable' ELSE 'ownership' END
                     AND c.command_id = p_command_id) THEN
            RETURN runwick.rw_no_effect_v1('CommandConflict', 'command_conflict', NULL);
        END IF;
    ELSE
        -- R2: a new statement, so it sees the holder's committed row.
        SELECT c.operation, c.operation_version, c.fingerprint, c.status, c.result, c.decided_at
        INTO v_operation, v_version, v_fingerprint, v_status, v_result, v_decided
        FROM runwick.storage_commands AS c
        WHERE c.application = p_application AND c.retention_class = p_class AND c.command_id = p_command_id
        FOR UPDATE;
        IF NOT FOUND OR v_operation <> p_operation OR v_version <> 1 OR v_fingerprint <> p_fingerprint THEN
            RETURN runwick.rw_no_effect_v1('CommandConflict', 'command_conflict', NULL);
        END IF;

        IF v_result IS NULL OR v_status IS NULL OR v_decided IS NULL THEN
            RETURN runwick.rw_no_effect_v1('InvariantFault', 'receipt_incomplete', NULL);
        END IF;

        v_reply := runwick.rw_applied_v1(v_status, NULL, v_decided, v_result);
        v_reply.replayed := true;
        RETURN v_reply;
    END IF;

    v_clock := pg_catalog.clock_timestamp();
    IF v_clock >= p_not_after THEN
        RETURN runwick.rw_no_effect_v1('CommandExpired', 'command_expired', runwick.ms_floor(v_clock));
    END IF;

    IF p_not_after - v_clock > p_deadline_cap THEN
        RETURN runwick.rw_no_effect_v1('InvalidRequest', 'deadline_too_far', runwick.ms_floor(v_clock));
    END IF;

    RETURN NULL;
END
$fn$;

CREATE FUNCTION runwick.rw_reserve_job_v1(p_application text, p_command_id uuid, p_now timestamp with time zone, p_lease interval, p_worker_id uuid, p_token uuid, p_queue text, p_priority text, p_job_id uuid, p_faults jsonb) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_state text;
    v_eligible timestamptz;
    v_generation integer;
    v_revision bigint;
    v_reservations bigint;
    v_name text;
    v_payload_version integer;
    v_profile_id text;
    v_profile_version integer;
    v_max_executions integer;
    v_max_unstarted integer;
    v_timeout bigint;
    v_retry jsonb;
    v_unstarted jsonb;
    v_scope_ids uuid[];
    v_capacities integer[];
    v_fencing boolean[];
    v_counters bigint[];
    v_fence_ids uuid[];
    v_fence_values bigint[];
    v_blocked uuid;
    v_expiry timestamptz;
    v_attempt uuid;
    v_new_revision bigint;
    v_n integer;
BEGIN
    -- The claimed row (locked by the caller): the values step C returned.
    SELECT j.state, j.eligible_at, j.generation, j.revision, j.reservation_count,
           j.job_name, j.payload_version, j.serializer_profile_id, j.serializer_profile_version
    INTO v_state, v_eligible, v_generation, v_revision, v_reservations, v_name, v_payload_version, v_profile_id, v_profile_version
    FROM runwick.jobs AS j
    WHERE j.application = p_application AND j.job_id = p_job_id;
    IF NOT FOUND OR v_state NOT IN ('pending', 'retrying') THEN
        RETURN runwick.rw_no_effect_v1('InvariantFault', 'invalid_transition', p_now);
    END IF;

    -- G: the generation's policy (dependent of the locked job).
    SELECT g.max_executions, g.max_unstarted_abandonments, g.execution_timeout_ms, g.retry_policy, g.unstarted_retry_policy
    INTO v_max_executions, v_max_unstarted, v_timeout, v_retry, v_unstarted
    FROM runwick.job_generations AS g
    WHERE g.application = p_application AND g.job_id = p_job_id AND g.generation = v_generation;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'generation row missing' USING ERRCODE = 'RWI04';
    END IF;

    -- S (already locked by the caller, UUID order): capacity, fencing and the current counters.
    SELECT COALESCE(pg_catalog.array_agg(x.scope_id ORDER BY x.scope_id), '{}'),
           COALESCE(pg_catalog.array_agg(x.capacity ORDER BY x.scope_id), '{}'),
           COALESCE(pg_catalog.array_agg(x.fencing_enabled ORDER BY x.scope_id), '{}'),
           COALESCE(pg_catalog.array_agg(x.fencing_counter ORDER BY x.scope_id), '{}')
    INTO v_scope_ids, v_capacities, v_fencing, v_counters
    FROM (SELECT s.scope_id, s.capacity, s.fencing_enabled, s.fencing_counter
          FROM runwick.concurrency_scopes AS s
          WHERE s.application = p_application
            AND s.scope_id IN (SELECT r.scope_id FROM runwick.job_concurrency_requirements AS r
                               WHERE r.application = p_application AND r.job_id = p_job_id)
          ORDER BY s.scope_id
          FOR UPDATE OF s) AS x;

    -- P: live permits per scope at the decision time; the first full scope (UUID order) blocks.
    IF pg_catalog.cardinality(v_scope_ids) > 0 THEN
        SELECT r.scope_id INTO v_blocked
        FROM unnest(v_scope_ids, v_capacities) WITH ORDINALITY AS r(scope_id, capacity, ord)
        WHERE (SELECT count(*) FROM runwick.concurrency_permits AS p
               WHERE p.application = p_application AND p.scope_id = r.scope_id AND p.lease_expires_at > p_now) >= r.capacity
        ORDER BY r.ord
        LIMIT 1;
        IF v_blocked IS NOT NULL THEN
            RETURN runwick.rw_no_effect_v1('CapacityBlocked', 'capacity_blocked', p_now, NULL, NULL, v_blocked, v_eligible, p_job_id);
        END IF;
    END IF;

    v_expiry := runwick.ms_floor(p_now + p_lease);
    v_attempt := runwick.rw_uuid_v7(p_now);
    PERFORM runwick.rw_fault('BeforeFirstMutation', 0, p_faults); -- rw:fault

    -- Fences: the returned counters are the permits' fencing values (count checked).
    IF true = ANY (v_fencing) THEN
        WITH u AS (
            UPDATE runwick.concurrency_scopes
            SET fencing_counter = fencing_counter + 1
            WHERE application = p_application AND fencing_enabled
              AND scope_id = ANY (ARRAY(SELECT f.id FROM unnest(v_scope_ids, v_fencing) AS f(id, on_) WHERE f.on_))
            RETURNING scope_id, fencing_counter)
        SELECT COALESCE(pg_catalog.array_agg(u.scope_id ORDER BY u.scope_id), '{}'),
               COALESCE(pg_catalog.array_agg(u.fencing_counter ORDER BY u.scope_id), '{}')
        INTO v_fence_ids, v_fence_values FROM u;
        IF v_fence_ids <> ARRAY(SELECT f.id FROM unnest(v_scope_ids, v_fencing) AS f(id, on_) WHERE f.on_ ORDER BY f.id)
           OR v_fence_values <> ARRAY(SELECT f.c + 1 FROM unnest(v_scope_ids, v_fencing, v_counters) AS f(id, on_, c) WHERE f.on_ ORDER BY f.id) THEN
            RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
        END IF;
    ELSE
        v_fence_ids := '{}';
        v_fence_values := '{}';
    END IF;

    INSERT INTO runwick.job_attempts (
        application, attempt_id, job_id, generation, reservation_number, worker_instance_id, ownership_token, reserved_at)
    VALUES (p_application, v_attempt, p_job_id, v_generation, v_reservations + 1, p_worker_id, p_token, p_now);

    UPDATE runwick.jobs
    SET state = 'reserved', reservation_count = reservation_count + 1, revision = revision + 1,
        current_attempt_id = v_attempt, worker_instance_id = p_worker_id, ownership_token = p_token,
        lease_expires_at = v_expiry, updated_at = p_now
    WHERE application = p_application AND job_id = p_job_id AND state IN ('pending', 'retrying')
    RETURNING revision INTO v_new_revision;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> 1 OR v_new_revision <> v_revision + 1 THEN
        RETURN runwick.rw_no_effect_v1('InvariantFault', 'invalid_transition', p_now);
    END IF;

    IF pg_catalog.cardinality(v_scope_ids) > 0 THEN
        INSERT INTO runwick.concurrency_permits (
            application, scope_id, attempt_id, job_id, ownership_token, lease_expires_at, fencing_value)
        SELECT p_application, s.scope_id, v_attempt, p_job_id, p_token, v_expiry,
               v_fence_values[pg_catalog.array_position(v_fence_ids, s.scope_id)]
        FROM unnest(v_scope_ids) AS s(scope_id)
        ORDER BY s.scope_id;
    END IF;

    INSERT INTO runwick.queue_events (application, job_id, attempt_id, command_id, event_kind, occurred_at, details)
    VALUES (p_application, p_job_id, v_attempt, p_command_id, 'attempt_reserved', p_now,
            pg_catalog.jsonb_build_object('generation', v_generation, 'reservationNumber', v_reservations + 1));

    -- The Reserve receipt result (codec v1, ReceiptCodec.Reserve).
    RETURN runwick.rw_applied_v1('Applied', NULL, p_now, pg_catalog.jsonb_build_object(
        'jobId', p_job_id, 'generation', v_generation, 'revision', v_new_revision, 'state', 'reserved',
        'attemptId', v_attempt, 'workerInstanceId', p_worker_id, 'ownershipToken', p_token,
        'leaseExpiresAt', runwick.rw_ms_v1(v_expiry), 'reservationNumber', v_reservations + 1,
        'contract', pg_catalog.jsonb_build_object('name', v_name, 'payloadVersion', v_payload_version,
            'serializerProfileId', v_profile_id, 'serializerProfileVersion', v_profile_version),
        'queue', p_queue, 'priority', p_priority,
        'cursor', pg_catalog.jsonb_build_object('eligibleAt', runwick.rw_ms_v1(v_eligible), 'jobId', p_job_id),
        'policy', pg_catalog.jsonb_build_object('executionTimeout', v_timeout, 'fingerprintVersion', 1,
            'maxConsecutiveUnstartedAbandonments', v_max_unstarted, 'maxExecutions', v_max_executions,
            'retry', v_retry, 'unstartedRetry', v_unstarted),
        'fences', COALESCE((SELECT pg_catalog.jsonb_agg(pg_catalog.jsonb_build_object('scopeId', f.id, 'value', f.v) ORDER BY f.ord)
                            FROM unnest(v_fence_ids, v_fence_values) WITH ORDINALITY AS f(id, v, ord)), '[]'::jsonb)));
END
$fn$;

CREATE FUNCTION runwick.rw_retry_delay_v1(p_n integer, p_initial_ms bigint, p_max_ms bigint, p_entropy bigint) RETURNS bigint
    LANGUAGE plpgsql IMMUTABLE
    AS $fn$
DECLARE
    v_b numeric;
    v_low numeric;
    v_u numeric;
BEGIN
    IF p_n < 1 THEN
        RAISE EXCEPTION 'rw:retry_n' USING ERRCODE = 'RWI04';
    END IF;

    IF p_n - 1 >= 62 OR p_initial_ms > (9223372036854775807::bigint >> (p_n - 1)) THEN
        v_b := p_max_ms;
    ELSE
        v_b := LEAST(p_max_ms, p_initial_ms << (p_n - 1));
    END IF;

    v_low := pg_catalog.div(v_b + 1, 2);
    v_u := CASE WHEN p_entropy < 0 THEN p_entropy::numeric + 18446744073709551616 ELSE p_entropy::numeric END;
    RETURN (v_low + pg_catalog.mod(v_u, v_b - v_low + 1))::bigint;
END
$fn$;

CREATE FUNCTION runwick.rw_schedule_group_set_v1(p_application text, p_operation text, p_class text, p_deadline_cap interval, p_plans runwick.rw_schedule_group_plan_v1[]) RETURNS runwick.rw_reply_v1
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_count integer := pg_catalog.cardinality(p_plans);
    v_clock timestamptz := pg_catalog.clock_timestamp();
    v_now timestamptz;
    v_rejects jsonb;
    v_commands uuid[] := ARRAY(SELECT p.p_command_id FROM unnest(p_plans) AS p);
    v_schedules uuid[] := ARRAY(SELECT p.p_schedule_id FROM unnest(p_plans) AS p);
    v_accepted uuid[];
    v_accepted_schedules uuid[];
    v_replies jsonb;
    v_n integer;
BEGIN
    -- Cases that version 2 decides, found before anything is written.
    IF NOT COALESCE((SELECT c.required_capabilities ? 'scheduler' FROM runwick.application_controls AS c
                     WHERE c.application = p_application), false)
       OR EXISTS (SELECT 1 FROM unnest(p_plans) AS p
                  WHERE p.p_not_after <= v_clock OR p.p_not_after - v_clock > p_deadline_cap OR p.p_invalid IS NOT NULL
                     OR NOT EXISTS (SELECT 1 FROM runwick.queue_controls AS q
                                    WHERE q.application = p_application AND q.queue = p.p_queues[1]))
       OR EXISTS (SELECT 1 FROM runwick.storage_commands AS c
                  WHERE c.application = p_application AND c.retention_class IN ('ownership', 'durable')
                    AND c.command_id = ANY (v_commands)) THEN
        RETURN NULL;
    END IF;

    -- R1 for every plan (04 §6.3). A receipt that appeared since the check is a concurrent send of the same command.
    INSERT INTO runwick.storage_commands (
        application, retention_class, command_id, operation, operation_version, protocol_epoch,
        fingerprint, fingerprint_version, not_after, receipt_codec_version, retain_until)
    SELECT p_application, p_class, p.p_command_id, p_operation, 1, 1, p.p_fingerprint, 1, p.p_not_after, 1,
           p.p_not_after + CASE p_class WHEN 'ownership' THEN interval '10 minutes' ELSE interval '24 hours' END
    FROM unnest(p_plans) AS p
    ORDER BY p.p_command_id
    ON CONFLICT DO NOTHING;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> v_count THEN
        RAISE SQLSTATE 'RWS33';
    END IF;

    PERFORM 1 FROM runwick.schedules AS s
    WHERE s.application = p_application AND s.schedule_id = ANY (v_schedules)
    ORDER BY s.schedule_id FOR UPDATE OF s;

    -- The plan checks of rw_materialize_core_v1, in its order, against the locked rows (13 §4.2).
    SELECT pg_catalog.jsonb_object_agg(x.command_id::text, pg_catalog.to_jsonb(x.reply))
    INTO v_rejects
    FROM (SELECT p.p_command_id AS command_id, CASE
              WHEN s.schedule_id IS NULL THEN runwick.rw_no_effect_v1('NotFound', 'schedule_not_found', NULL)
              WHEN NOT s.enabled THEN runwick.rw_no_effect_v1('InvalidState', 'schedule_disabled', NULL)
              WHEN s.paused THEN runwick.rw_no_effect_v1('InvalidState', 'schedule_paused', NULL)
              WHEN s.needs_review THEN runwick.rw_no_effect_v1('InvalidState', 'schedule_needs_review', NULL)
              WHEN s.definition_revision <> p.p_expected_definition OR s.control_revision <> p.p_expected_control
                   OR s.cursor_revision <> p.p_expected_cursor OR s.episode_id IS DISTINCT FROM p.p_expected_episode
                  THEN runwick.rw_no_effect_v1('VersionConflict', 'revision_conflict', NULL,
                           pg_catalog.format('actual=%s/%s/%s', s.definition_revision, s.control_revision, s.cursor_revision))
              WHEN s.payload_length > p.p_max_plan_bytes THEN runwick.rw_no_effect_v1('InvalidRequest', 'plan_too_large', NULL)
              WHEN s.evaluated_through IS NOT NULL AND p.p_occ_scheduled[1] <= s.evaluated_through
                  THEN runwick.rw_no_effect_v1('InvariantFault', 'occurrence_below_high_water', NULL)
              WHEN s.evaluated_through IS NOT NULL AND (p.p_after_through IS NULL OR p.p_after_through < s.evaluated_through)
                  THEN runwick.rw_no_effect_v1('InvariantFault', 'cursor_rewind', NULL)
          END AS reply
          FROM unnest(p_plans) AS p
          LEFT JOIN (SELECT s.schedule_id, s.enabled, s.paused, s.needs_review, s.definition_revision, s.control_revision,
                            s.cursor_revision, s.episode_id, s.evaluated_through, pg_catalog.length(d.payload_template) AS payload_length
                     FROM runwick.schedules AS s
                     JOIN runwick.schedule_definitions AS d
                       ON d.application = s.application AND d.schedule_id = s.schedule_id AND d.revision = s.definition_revision
                     WHERE s.application = p_application AND s.schedule_id = ANY (v_schedules)) AS s
            ON s.schedule_id = p.p_schedule_id) AS x
    WHERE (x.reply).status IS NOT NULL;
    v_rejects := COALESCE(v_rejects, '{}'::jsonb);

    -- A refused plan keeps no receipt and no effect, as in version 2.
    IF v_rejects <> '{}'::jsonb THEN
        DELETE FROM runwick.storage_commands
        WHERE application = p_application AND retention_class = p_class AND result IS NULL
          AND command_id = ANY (ARRAY(SELECT k::uuid FROM pg_catalog.jsonb_object_keys(v_rejects) AS k));
    END IF;

    v_accepted := ARRAY(SELECT p.p_command_id FROM unnest(p_plans) AS p WHERE NOT v_rejects ? p.p_command_id::text);
    v_accepted_schedules := ARRAY(SELECT p.p_schedule_id FROM unnest(p_plans) AS p WHERE p.p_command_id = ANY (v_accepted));
    v_clock := pg_catalog.clock_timestamp();
    v_now := runwick.ms_floor(v_clock);
    IF EXISTS (SELECT 1 FROM unnest(p_plans) AS p
               WHERE p.p_command_id = ANY (v_accepted) AND (v_clock >= p.p_not_after OR v_now < p.p_cutoff)) THEN
        RAISE SQLSTATE 'RWS33';
    END IF;

    IF pg_catalog.cardinality(v_accepted) > 0 THEN
        -- The dispatch effect of rw_dispatch_core_v3 for one keyless item per plan, all plans in job order.
        INSERT INTO runwick.jobs (
            application, job_id, job_name, payload_version, serializer_profile_id, serializer_profile_version,
            queue, priority, state, eligible_at, created_at, updated_at, active_unique_key)
        SELECT p_application, p.p_job_ids[1], p.p_job_names[1], p.p_payload_versions[1], p.p_profile_ids[1], p.p_profile_versions[1],
               p.p_queues[1], p.p_priorities[1], 'pending',
               runwick.ms_ceil(GREATEST(COALESCE('epoch'::timestamptz + p.p_not_before_ms[1] * interval '1 millisecond', v_now), v_now)),
               v_now, v_now, NULL
        FROM unnest(p_plans) AS p
        WHERE p.p_command_id = ANY (v_accepted)
        ORDER BY p.p_job_ids[1];

        INSERT INTO runwick.job_payloads (
            application, job_id, payload_utf8, payload_encoding_version, serializer_profile_id, serializer_profile_version, headers)
        SELECT p_application, p.p_job_ids[1], p.p_payloads[1], 1, p.p_profile_ids[1], p.p_profile_versions[1],
               CASE WHEN p.p_headers[1] -> 'schedule' -> 'scheduledAt' = 'null'::jsonb
                    THEN pg_catalog.jsonb_set(p.p_headers[1], '{schedule}', (p.p_headers[1] -> 'schedule')
                         || pg_catalog.jsonb_build_object('scheduledAt', runwick.rw_ms_v1(v_now), 'coveredFrom', runwick.rw_ms_v1(v_now),
                                                          'coveredUntil', runwick.rw_ms_v1(v_now)))
                    ELSE p.p_headers[1] END
        FROM unnest(p_plans) AS p
        WHERE p.p_command_id = ANY (v_accepted)
        ORDER BY p.p_job_ids[1];

        INSERT INTO runwick.job_generations (
            application, job_id, generation, created_at, created_reason,
            max_executions, max_unstarted_abandonments, execution_timeout_ms, retry_policy, unstarted_retry_policy)
        SELECT p_application, p.p_job_ids[1], 1, v_now, 'scheduled', p.p_max_executions[1], p.p_max_unstarted[1],
               p.p_timeouts[1], p.p_retry[1], p.p_unstarted[1]
        FROM unnest(p_plans) AS p
        WHERE p.p_command_id = ANY (v_accepted)
        ORDER BY p.p_job_ids[1];

        INSERT INTO runwick.schedule_occurrences (
            application, schedule_id, occurrence_kind, occurrence_key, scheduled_at, definition_revision, job_id, disposition,
            coalesced, covered_from, covered_through, materialized_at, command_id)
        SELECT p_application, p.p_schedule_id, 'scheduled', p.p_occ_keys[1], p.p_occ_scheduled[1], p.p_expected_definition,
               p.p_job_ids[1], 'created', p.p_occ_coalesced[1], p.p_occ_from[1], p.p_occ_through[1], v_now, p.p_command_id
        FROM unnest(p_plans) AS p
        WHERE p.p_command_id = ANY (v_accepted)
        ORDER BY p.p_job_ids[1]
        ON CONFLICT DO NOTHING;
        GET DIAGNOSTICS v_n = ROW_COUNT;
        IF v_n <> pg_catalog.cardinality(v_accepted) THEN
            RAISE SQLSTATE 'RWS33';
        END IF;

        UPDATE runwick.schedules AS s
        SET evaluated_through = p.p_after_through, next_due_at = p.p_after_next, scan_after_at = p.p_after_scan,
            episode_id = p.p_after_episode, episode_cutoff = p.p_after_episode_cutoff, episode_emitted = p.p_after_episode_emitted,
            episode_limit = p.p_after_episode_limit, needs_review = false, review_reason = NULL,
            cursor_revision = s.cursor_revision + 1, updated_at = v_now
        FROM unnest(p_plans) AS p
        WHERE s.application = p_application AND s.schedule_id = ANY (v_accepted_schedules)
          AND s.schedule_id = p.p_schedule_id AND p.p_command_id = ANY (v_accepted);
        GET DIAGNOSTICS v_n = ROW_COUNT;
        IF v_n <> pg_catalog.cardinality(v_accepted) THEN
            RAISE EXCEPTION 'rw:invalid_transition' USING ERRCODE = 'RWI01';
        END IF;

        -- Per plan in job order: the dispatched event, then the materialized event, as version 2 writes them.
        INSERT INTO runwick.queue_events (application, job_id, attempt_id, command_id, event_kind, occurred_at, actor_id, details)
        SELECT p_application, e.job_id, NULL, e.command_id, e.kind, v_now, e.actor, e.details
        FROM (SELECT p.p_job_ids[1] AS o, 1 AS part, p.p_job_ids[1] AS job_id, p.p_command_id AS command_id, 'dispatched' AS kind,
                     NULL::text AS actor,
                     pg_catalog.jsonb_build_object('generation', 1, 'queue', p.p_queues[1], 'priority', p.p_priorities[1], 'ordinal', 0)
                         AS details
              FROM unnest(p_plans) AS p WHERE p.p_command_id = ANY (v_accepted)
              UNION ALL
              SELECT p.p_job_ids[1], 2, NULL, p.p_command_id, 'schedule_materialized', 'svc:scheduler',
                     pg_catalog.jsonb_build_object('cursorRevision', p.p_expected_cursor + 1, 'cutoff', runwick.rw_ms_v1(p.p_cutoff),
                         'jobs', 1, 'skippedRanges', 0, 'episodeId', p.p_after_episode, 'needsReview', NULL::text,
                         'scheduleId', p.p_schedule_id, 'scheduleKey', s.schedule_key)
              FROM unnest(p_plans) AS p
              JOIN runwick.schedules AS s
                ON s.application = p_application AND s.schedule_id = ANY (v_accepted_schedules) AND s.schedule_id = p.p_schedule_id
              WHERE p.p_command_id = ANY (v_accepted)) AS e
        ORDER BY e.o, e.part;

        -- The wake (05 §7.2): one per distinct queue with a job eligible now, delivered only if this transaction commits.
        PERFORM pg_catalog.pg_notify('runwick_wake', p_application || '/' || q.queue)
        FROM (SELECT p.p_queues[1] AS queue, min(p.p_job_ids[1]::text) AS first
              FROM unnest(p_plans) AS p
              WHERE p.p_command_id = ANY (v_accepted)
                AND (p.p_not_before_ms[1] IS NULL OR p.p_not_before_ms[1] <= runwick.rw_ms_v1(runwick.ms_ceil(v_now)))
              GROUP BY p.p_queues[1]) AS q
        ORDER BY q.first;
    END IF;

    -- R4 for every applied plan, with the reply version 2 would store.
    SELECT pg_catalog.jsonb_object_agg(p.p_command_id::text, pg_catalog.jsonb_build_object('scheduleId', p.p_schedule_id,
               'cursorRevision', p.p_expected_cursor + 1,
               'occurrences', pg_catalog.jsonb_build_array(pg_catalog.jsonb_build_object('kind', 'scheduled', 'key', p.p_occ_keys[1],
                   'jobId', p.p_job_ids[1]::text, 'disposition', 'created'))))
    INTO v_replies
    FROM unnest(p_plans) AS p
    WHERE p.p_command_id = ANY (v_accepted);
    v_replies := COALESCE(v_replies, '{}'::jsonb);

    UPDATE runwick.storage_commands AS c
    SET status = 'Applied', result = r.value, decided_at = v_now
    FROM pg_catalog.jsonb_each(v_replies) AS r
    WHERE c.application = p_application AND c.retention_class = p_class AND c.command_id = ANY (v_accepted)
      AND c.command_id = r.key::uuid AND c.result IS NULL;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    IF v_n <> pg_catalog.cardinality(v_accepted) THEN
        RAISE EXCEPTION 'rw:receipt_finalization' USING ERRCODE = 'RWI03';
    END IF;

    -- Final deadline guard, as in the dispatch core: a lock wait after the decision can pass a deadline.
    IF EXISTS (SELECT 1 FROM unnest(p_plans) AS p WHERE p.p_command_id = ANY (v_accepted) AND pg_catalog.clock_timestamp() >= p.p_not_after) THEN
        RAISE SQLSTATE 'RWS33';
    END IF;

    SELECT v_rejects || COALESCE(pg_catalog.jsonb_object_agg(r.key, pg_catalog.to_jsonb(runwick.rw_applied_v1('Applied', NULL, v_now, r.value))),
                                 '{}'::jsonb)
    INTO v_replies
    FROM pg_catalog.jsonb_each(v_replies) AS r;
    RETURN runwick.rw_applied_v1('Applied', NULL, runwick.ms_floor(pg_catalog.clock_timestamp()), v_replies);
END
$fn$;

CREATE FUNCTION runwick.rw_uuid_v7(p_ts timestamp with time zone) RETURNS uuid
    LANGUAGE plpgsql
    AS $fn$
DECLARE
    v_bytes bytea;
BEGIN
    v_bytes := pg_catalog.decode(pg_catalog.lpad(pg_catalog.to_hex(runwick.rw_ms_v1(runwick.ms_floor(p_ts))), 12, '0'), 'hex')
        || pg_catalog.substr(pg_catalog.uuid_send(pg_catalog.gen_random_uuid()), 7, 10);
    v_bytes := pg_catalog.set_byte(v_bytes, 6, (pg_catalog.get_byte(v_bytes, 6) & 15) | 112);
    v_bytes := pg_catalog.set_byte(v_bytes, 8, (pg_catalog.get_byte(v_bytes, 8) & 63) | 128);
    RETURN pg_catalog.encode(v_bytes, 'hex')::uuid;
END
$fn$;

CREATE FUNCTION runwick.storage_commands_assert_decided() RETURNS trigger
    LANGUAGE plpgsql
    AS $fn$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM runwick.storage_commands AS c
        WHERE c.application = NEW.application
          AND c.retention_class = NEW.retention_class
          AND c.command_id = NEW.command_id
          AND (c.status IS NULL OR c.result IS NULL OR c.decided_at IS NULL)) THEN
        RAISE EXCEPTION 'runwick receipt % committed without a decision', NEW.command_id
            USING ERRCODE = 'RWR01';
    END IF;
    RETURN NULL;
END;
$fn$;

CREATE TABLE runwick.application_controls (
    application runwick.rw_identifier NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    required_protocol_epoch integer DEFAULT 1 NOT NULL,
    required_capabilities jsonb DEFAULT '{}'::jsonb NOT NULL,
    admission_mode text DEFAULT 'open'::text NOT NULL COLLATE pg_catalog."C",
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    actor_subject text,
    CONSTRAINT application_controls_actor_ck CHECK (((actor_subject IS NULL) OR ((octet_length(actor_subject) >= 1) AND (octet_length(actor_subject) <= 256)))),
    CONSTRAINT application_controls_capabilities_ck CHECK ((jsonb_typeof(required_capabilities) = 'object'::text)),
    CONSTRAINT application_controls_epoch_ck CHECK ((required_protocol_epoch >= 1)),
    CONSTRAINT application_controls_mode_ck CHECK ((admission_mode = ANY (ARRAY['open'::text, 'drain'::text, 'maintenance'::text]))),
    CONSTRAINT application_controls_revision_ck CHECK ((revision >= 1))
);

CREATE TABLE runwick.cleanup_progress (
    application runwick.rw_identifier NOT NULL,
    record_class text NOT NULL COLLATE pg_catalog."C",
    cursor_at timestamp with time zone,
    cursor_key text,
    pass_started_at timestamp with time zone,
    pass_rows bigint DEFAULT 0 NOT NULL,
    caught_up_at timestamp with time zone,
    last_batch_at timestamp with time zone,
    last_rows integer DEFAULT 0 NOT NULL,
    total_rows bigint DEFAULT 0 NOT NULL,
    summary_day date,
    day_rows bigint DEFAULT 0 NOT NULL,
    day_batches integer DEFAULT 0 NOT NULL,
    day_failures integer DEFAULT 0 NOT NULL,
    last_error_code text COLLATE pg_catalog."C",
    last_error_at timestamp with time zone,
    CONSTRAINT cleanup_progress_class_ck CHECK ((record_class = ANY (ARRAY['job_detail_completed'::text, 'job_detail_failed'::text, 'job_history'::text, 'job_events'::text, 'management_audit'::text, 'schedule_audit'::text, 'scaling_events'::text, 'schedule_occurrences'::text, 'worker_presence'::text, 'receipts_ownership'::text, 'receipts_durable'::text, 'dispatch_keys'::text, 'rate_grants'::text, 'outbox_deliveries'::text]))),
    CONSTRAINT cleanup_progress_error_ck CHECK (((last_error_code IS NULL) OR (octet_length(last_error_code) <= 64)))
);

CREATE TABLE runwick.concurrency_permits (
    application runwick.rw_identifier NOT NULL,
    scope_id uuid NOT NULL,
    attempt_id uuid NOT NULL,
    job_id uuid NOT NULL,
    ownership_token uuid NOT NULL,
    lease_expires_at timestamp with time zone NOT NULL,
    fencing_value bigint,
    CONSTRAINT concurrency_permits_fence_ck CHECK (((fencing_value IS NULL) OR (fencing_value >= 1))),
    CONSTRAINT concurrency_permits_lease_ms_ck CHECK ((lease_expires_at = runwick.ms_floor(lease_expires_at)))
);

CREATE TABLE runwick.concurrency_scopes (
    application runwick.rw_identifier NOT NULL,
    scope_id uuid NOT NULL,
    scope_kind text NOT NULL COLLATE pg_catalog."C",
    scope_key runwick.rw_key NOT NULL,
    capacity integer NOT NULL,
    policy_revision bigint DEFAULT 1 NOT NULL,
    fencing_enabled boolean NOT NULL,
    fencing_counter bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    CONSTRAINT concurrency_scopes_capacity_ck CHECK ((capacity >= 0)),
    CONSTRAINT concurrency_scopes_fencing_ck CHECK (((fencing_counter >= 0) AND (fencing_enabled OR (fencing_counter = 0)))),
    CONSTRAINT concurrency_scopes_fencing_kind_ck CHECK (((NOT fencing_enabled) OR (scope_kind = 'resource'::text))),
    CONSTRAINT concurrency_scopes_kind_v2_ck CHECK ((scope_kind = ANY (ARRAY['queue'::text, 'job-type'::text, 'resource'::text, 'schedule'::text]))),
    CONSTRAINT concurrency_scopes_revision_ck CHECK ((policy_revision >= 1))
);

CREATE TABLE runwick.dispatch_keys (
    application runwick.rw_identifier NOT NULL,
    job_name runwick.rw_job_name NOT NULL,
    key_kind text NOT NULL COLLATE pg_catalog."C",
    key runwick.rw_key NOT NULL,
    bound_job_id uuid,
    business_fingerprint runwick.rw_digest,
    policy_fingerprint runwick.rw_digest,
    fingerprint_version integer,
    expires_at timestamp with time zone,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    CONSTRAINT dispatch_keys_binding_ck CHECK (
CASE key_kind
    WHEN 'active'::text THEN ((business_fingerprint IS NULL) AND (policy_fingerprint IS NULL) AND (fingerprint_version IS NULL) AND (expires_at IS NULL))
    ELSE (((bound_job_id IS NULL) AND (business_fingerprint IS NULL) AND (policy_fingerprint IS NULL) AND (fingerprint_version IS NULL) AND (expires_at IS NULL)) OR ((bound_job_id IS NOT NULL) AND (business_fingerprint IS NOT NULL) AND (policy_fingerprint IS NOT NULL) AND (fingerprint_version IS NOT NULL) AND (expires_at IS NOT NULL)))
END),
    CONSTRAINT dispatch_keys_expires_ms_ck CHECK (((expires_at IS NULL) OR (expires_at = runwick.ms_floor(expires_at)))),
    CONSTRAINT dispatch_keys_fingerprint_version_ck CHECK (((fingerprint_version IS NULL) OR (fingerprint_version >= 1))),
    CONSTRAINT dispatch_keys_kind_ck CHECK ((key_kind = ANY (ARRAY['active'::text, 'window'::text])))
);

CREATE TABLE runwick.job_attempts (
    application runwick.rw_identifier NOT NULL,
    attempt_id uuid NOT NULL,
    job_id uuid NOT NULL,
    generation integer NOT NULL,
    reservation_number bigint NOT NULL,
    execution_number integer,
    worker_instance_id uuid NOT NULL,
    ownership_token uuid NOT NULL,
    reserved_at timestamp with time zone NOT NULL,
    authorized_at timestamp with time zone,
    finished_at timestamp with time zone,
    execution_elapsed_ms bigint,
    outcome text COLLATE pg_catalog."C",
    disposition text COLLATE pg_catalog."C",
    applied_reason text COLLATE pg_catalog."C",
    retry_delay_ms bigint,
    next_eligible_at timestamp with time zone,
    error jsonb,
    closed_by_command_id uuid,
    usage jsonb,
    CONSTRAINT job_attempts_authorized_ck CHECK (((execution_number IS NULL) = (authorized_at IS NULL))),
    CONSTRAINT job_attempts_closed_ck CHECK ((((finished_at IS NULL) = (outcome IS NULL)) AND ((finished_at IS NULL) = (disposition IS NULL)) AND ((finished_at IS NULL) = (closed_by_command_id IS NULL)))),
    CONSTRAINT job_attempts_disposition_ck CHECK (((disposition IS NULL) OR (disposition = ANY (ARRAY['pending'::text, 'retrying'::text, 'succeeded'::text, 'failed'::text, 'cancelled'::text])))),
    CONSTRAINT job_attempts_elapsed_ck CHECK (((execution_elapsed_ms IS NULL) OR ((execution_elapsed_ms >= 0) AND (execution_number IS NOT NULL)))),
    CONSTRAINT job_attempts_error_ck CHECK (((error IS NULL) OR ((jsonb_typeof(error) = 'object'::text) AND (octet_length((error)::text) <= 20480)))),
    CONSTRAINT job_attempts_executed_outcome_ck CHECK (((outcome IS NULL) OR ((outcome = ANY (ARRAY['succeeded'::text, 'retryable_failure'::text, 'permanent_failure'::text, 'user_cancelled'::text, 'interrupted'::text, 'timed_out'::text, 'abandoned_running'::text])) = (execution_number IS NOT NULL)))),
    CONSTRAINT job_attempts_execution_number_ck CHECK (((execution_number IS NULL) OR (execution_number >= 1))),
    CONSTRAINT job_attempts_outcome_ck CHECK (((outcome IS NULL) OR (outcome = ANY (ARRAY['succeeded'::text, 'retryable_failure'::text, 'permanent_failure'::text, 'user_cancelled'::text, 'interrupted'::text, 'timed_out'::text, 'abandoned_before_start'::text, 'abandoned_running'::text, 'released'::text, 'cancelled_before_start'::text, 'admission_deferred'::text])))),
    CONSTRAINT job_attempts_reason_ck CHECK (((applied_reason IS NOT NULL) = (disposition = ANY (ARRAY['succeeded'::text, 'failed'::text, 'cancelled'::text])))),
    CONSTRAINT job_attempts_reservation_number_ck CHECK ((reservation_number >= 1)),
    CONSTRAINT job_attempts_retry_ck CHECK ((((retry_delay_ms IS NULL) = (next_eligible_at IS NULL)) AND ((retry_delay_ms IS NULL) OR ((retry_delay_ms >= 1) AND (disposition = ANY (ARRAY['pending'::text, 'retrying'::text]))))))
);

CREATE TABLE runwick.job_concurrency_requirements (
    application runwick.rw_identifier NOT NULL,
    job_id uuid NOT NULL,
    scope_id uuid NOT NULL
);

CREATE TABLE runwick.job_generations (
    application runwick.rw_identifier NOT NULL,
    job_id uuid NOT NULL,
    generation integer NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by text,
    created_reason text NOT NULL COLLATE pg_catalog."C",
    policy_snapshot_version integer DEFAULT 1 NOT NULL,
    max_executions integer NOT NULL,
    max_unstarted_abandonments integer NOT NULL,
    execution_timeout_ms bigint,
    retry_policy jsonb NOT NULL,
    retry_policy_version integer DEFAULT 1 NOT NULL,
    unstarted_retry_policy jsonb NOT NULL,
    unstarted_retry_policy_version integer DEFAULT 1 NOT NULL,
    started_count integer DEFAULT 0 NOT NULL,
    consecutive_unstarted_count integer DEFAULT 0 NOT NULL,
    CONSTRAINT job_generations_created_by_ck CHECK (((created_by IS NULL) OR ((octet_length(created_by) >= 1) AND (octet_length(created_by) <= 256)))),
    CONSTRAINT job_generations_generation_ck CHECK ((generation >= 1)),
    CONSTRAINT job_generations_max_executions_ck CHECK (((max_executions >= 1) AND (max_executions <= 100))),
    CONSTRAINT job_generations_max_unstarted_ck CHECK (((max_unstarted_abandonments >= 1) AND (max_unstarted_abandonments <= 100))),
    CONSTRAINT job_generations_reason_ck CHECK ((created_reason = ANY (ARRAY['initial'::text, 'scheduled'::text, 'manual_retry'::text, 'rerun_succeeded'::text]))),
    CONSTRAINT job_generations_retry_ck CHECK (((jsonb_typeof(retry_policy) = 'object'::text) AND (retry_policy ?& ARRAY['backoff'::text, 'evaluatorVersion'::text, 'initialDelay'::text, 'jitterKind'::text, 'maximumDelay'::text]))),
    CONSTRAINT job_generations_retry_version_ck CHECK (((retry_policy_version >= 1) AND (unstarted_retry_policy_version >= 1))),
    CONSTRAINT job_generations_snapshot_version_ck CHECK ((policy_snapshot_version >= 1)),
    CONSTRAINT job_generations_started_ck CHECK (((started_count >= 0) AND (started_count <= max_executions))),
    CONSTRAINT job_generations_timeout_ck CHECK (((execution_timeout_ms IS NULL) OR ((execution_timeout_ms >= 1) AND (execution_timeout_ms <= '2592000000'::bigint)))),
    CONSTRAINT job_generations_unstarted_ck CHECK (((consecutive_unstarted_count >= 0) AND (consecutive_unstarted_count <= max_unstarted_abandonments))),
    CONSTRAINT job_generations_unstarted_retry_ck CHECK (((jsonb_typeof(unstarted_retry_policy) = 'object'::text) AND (unstarted_retry_policy ?& ARRAY['backoff'::text, 'evaluatorVersion'::text, 'initialDelay'::text, 'jitterKind'::text, 'maximumDelay'::text])))
);

CREATE TABLE runwick.job_payloads (
    application runwick.rw_identifier NOT NULL,
    job_id uuid NOT NULL,
    payload_utf8 bytea NOT NULL,
    payload_encoding_version integer DEFAULT 1 NOT NULL,
    serializer_profile_id runwick.rw_identifier NOT NULL,
    serializer_profile_version integer NOT NULL,
    headers jsonb DEFAULT '{"business": {}, "diagnostic": {}}'::jsonb NOT NULL,
    CONSTRAINT job_payloads_encoding_ck CHECK ((payload_encoding_version = 1)),
    CONSTRAINT job_payloads_headers_ck CHECK (((jsonb_typeof(headers) = 'object'::text) AND (jsonb_typeof((headers -> 'business'::text)) = 'object'::text) AND (jsonb_typeof((headers -> 'diagnostic'::text)) = 'object'::text))),
    CONSTRAINT job_payloads_size_ck CHECK (((octet_length(payload_utf8) >= 2) AND (octet_length(payload_utf8) <= 1048576)))
);

CREATE TABLE runwick.job_rate_requirements (
    application runwick.rw_identifier NOT NULL,
    job_id uuid NOT NULL,
    rate_scope_id uuid NOT NULL
);

CREATE TABLE runwick.jobs (
    application runwick.rw_identifier NOT NULL,
    job_id uuid NOT NULL,
    job_name runwick.rw_job_name NOT NULL,
    payload_version integer NOT NULL,
    serializer_profile_id runwick.rw_identifier NOT NULL,
    serializer_profile_version integer NOT NULL,
    queue runwick.rw_identifier NOT NULL,
    priority text NOT NULL COLLATE pg_catalog."C",
    state text NOT NULL COLLATE pg_catalog."C",
    eligible_at timestamp with time zone NOT NULL,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    generation integer DEFAULT 1 NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    reservation_count bigint DEFAULT 0 NOT NULL,
    execution_count bigint DEFAULT 0 NOT NULL,
    current_attempt_id uuid,
    worker_instance_id uuid,
    ownership_token uuid,
    lease_expires_at timestamp with time zone,
    cancel_requested_at timestamp with time zone,
    cancel_reason text,
    cancel_requested_by text,
    terminal_at timestamp with time zone,
    terminal_reason text COLLATE pg_catalog."C",
    active_unique_key runwick.rw_key,
    payload_retained boolean DEFAULT true NOT NULL,
    detail_expired_at timestamp with time zone,
    CONSTRAINT jobs_cancel_by_ck CHECK (((cancel_requested_by IS NULL) OR ((octet_length(cancel_requested_by) >= 1) AND (octet_length(cancel_requested_by) <= 256)))),
    CONSTRAINT jobs_cancel_ck CHECK (((cancel_requested_at IS NOT NULL) OR ((cancel_reason IS NULL) AND (cancel_requested_by IS NULL)))),
    CONSTRAINT jobs_cancel_reason_ck CHECK (((cancel_reason IS NULL) OR (octet_length(cancel_reason) <= 512))),
    CONSTRAINT jobs_detail_expired_ck CHECK (((detail_expired_at IS NULL) OR (state = ANY (ARRAY['succeeded'::text, 'failed'::text, 'cancelled'::text])))),
    CONSTRAINT jobs_eligible_ms_ck CHECK ((eligible_at = runwick.ms_floor(eligible_at))),
    CONSTRAINT jobs_execution_count_ck CHECK (((execution_count >= 0) AND (execution_count <= reservation_count))),
    CONSTRAINT jobs_generation_ck CHECK ((generation >= 1)),
    CONSTRAINT jobs_lease_ms_ck CHECK (((lease_expires_at IS NULL) OR (lease_expires_at = runwick.ms_floor(lease_expires_at)))),
    CONSTRAINT jobs_ownership_ck CHECK (
CASE
    WHEN (state = ANY (ARRAY['reserved'::text, 'running'::text])) THEN ((current_attempt_id IS NOT NULL) AND (worker_instance_id IS NOT NULL) AND (ownership_token IS NOT NULL) AND (lease_expires_at IS NOT NULL))
    ELSE ((current_attempt_id IS NULL) AND (worker_instance_id IS NULL) AND (ownership_token IS NULL) AND (lease_expires_at IS NULL))
END),
    CONSTRAINT jobs_payload_retained_ck CHECK ((payload_retained OR (state = ANY (ARRAY['succeeded'::text, 'failed'::text, 'cancelled'::text])))),
    CONSTRAINT jobs_payload_version_ck CHECK ((payload_version >= 1)),
    CONSTRAINT jobs_priority_ck CHECK ((priority = ANY (ARRAY['low'::text, 'medium'::text, 'high'::text]))),
    CONSTRAINT jobs_profile_version_ck CHECK ((serializer_profile_version >= 1)),
    CONSTRAINT jobs_reservation_count_ck CHECK ((reservation_count >= 0)),
    CONSTRAINT jobs_revision_ck CHECK ((revision >= 1)),
    CONSTRAINT jobs_state_ck CHECK ((state = ANY (ARRAY['pending'::text, 'reserved'::text, 'running'::text, 'retrying'::text, 'succeeded'::text, 'failed'::text, 'cancelled'::text]))),
    CONSTRAINT jobs_terminal_ck CHECK (
CASE
    WHEN (state = ANY (ARRAY['succeeded'::text, 'failed'::text, 'cancelled'::text])) THEN ((terminal_at IS NOT NULL) AND (terminal_reason IS NOT NULL))
    ELSE ((terminal_at IS NULL) AND (terminal_reason IS NULL))
END),
    CONSTRAINT jobs_terminal_reason_ck CHECK (((terminal_reason IS NULL) OR ((state = 'succeeded'::text) AND (terminal_reason = 'succeeded'::text)) OR ((state = 'failed'::text) AND (terminal_reason = ANY (ARRAY['permanent_failure'::text, 'execution_budget_exhausted'::text, 'reservation_abandonment_exhausted'::text]))) OR ((state = 'cancelled'::text) AND (terminal_reason = ANY (ARRAY['user_cancelled'::text, 'cancellation_requested'::text, 'cancelled_before_start'::text, 'cancelled_while_waiting'::text])))))
);

CREATE TABLE runwick.management_audit (
    application runwick.rw_identifier NOT NULL,
    audit_id bigint NOT NULL,
    command_id uuid NOT NULL,
    operation text NOT NULL COLLATE pg_catalog."C",
    target_kind text NOT NULL COLLATE pg_catalog."C",
    target_id text NOT NULL,
    actor_subject text NOT NULL,
    actor_display text,
    actor_scheme text NOT NULL COLLATE pg_catalog."C",
    reason text,
    expected_revision bigint,
    resulting_revision bigint,
    details jsonb DEFAULT '{}'::jsonb NOT NULL,
    occurred_at timestamp with time zone NOT NULL,
    CONSTRAINT management_audit_details_ck CHECK (((jsonb_typeof(details) = 'object'::text) AND (octet_length((details)::text) <= 4096))),
    CONSTRAINT management_audit_display_ck CHECK (((actor_display IS NULL) OR (octet_length(actor_display) <= 256))),
    CONSTRAINT management_audit_operation_v7_ck CHECK ((operation = ANY (ARRAY['Cancel'::text, 'ManualRetry'::text, 'RerunSucceeded'::text, 'SetQueueState'::text, 'EditScopePolicy'::text, 'EditRatePolicy'::text, 'ActivateCapabilities'::text, 'SetScheduleState'::text, 'UpdateSchedule'::text, 'TriggerSchedule'::text, 'ResolveCatchUp'::text, 'RevalidateSchedule'::text, 'RecordScheduleEvaluationFailure'::text, 'SetPoolOverride'::text, 'RevealPayload'::text, 'RevealError'::text, 'EditRetentionPolicy'::text, 'RetentionSummary'::text, 'Dispatch'::text]))),
    CONSTRAINT management_audit_reason_ck CHECK (((reason IS NULL) OR (octet_length(reason) <= 512))),
    CONSTRAINT management_audit_scheme_ck CHECK ((actor_scheme ~ '^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$'::text)),
    CONSTRAINT management_audit_subject_ck CHECK (((octet_length(actor_subject) >= 1) AND (octet_length(actor_subject) <= 256))),
    CONSTRAINT management_audit_target_ck CHECK (((octet_length(target_id) >= 1) AND (octet_length(target_id) <= 1024))),
    CONSTRAINT management_audit_target_kind_v5_ck CHECK ((target_kind = ANY (ARRAY['job'::text, 'queue'::text, 'scope'::text, 'rate_scope'::text, 'application'::text, 'schedule'::text, 'pool'::text, 'attempt'::text])))
);

ALTER TABLE runwick.management_audit ALTER COLUMN audit_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME runwick.management_audit_audit_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE runwick.outbox_deliveries (
    application runwick.rw_identifier NOT NULL,
    source_store_id uuid NOT NULL,
    message_id uuid NOT NULL,
    delivery_fingerprint bytea NOT NULL,
    fingerprint_version integer DEFAULT 1 NOT NULL,
    accept_until timestamp with time zone NOT NULL,
    retain_until timestamp with time zone NOT NULL,
    job_id uuid NOT NULL,
    disposition text NOT NULL COLLATE pg_catalog."C",
    duplicate_match text NOT NULL COLLATE pg_catalog."C",
    policy_drift boolean NOT NULL,
    confirmed_profile text NOT NULL COLLATE pg_catalog."C",
    first_command_id uuid NOT NULL,
    delivered_at timestamp with time zone NOT NULL,
    CONSTRAINT outbox_deliveries_disposition_ck CHECK ((disposition = ANY (ARRAY['Created'::text, 'Reused'::text]))),
    CONSTRAINT outbox_deliveries_fingerprint_ck CHECK (((octet_length(delivery_fingerprint) = 32) AND (fingerprint_version = 1))),
    CONSTRAINT outbox_deliveries_match_ck CHECK ((duplicate_match = ANY (ARRAY['None'::text, 'Active'::text, 'Window'::text, 'ActiveAndWindow'::text]))),
    CONSTRAINT outbox_deliveries_profile_ck CHECK (((octet_length(confirmed_profile) >= 1) AND (octet_length(confirmed_profile) <= 64))),
    CONSTRAINT outbox_deliveries_window_ck CHECK (((delivered_at < accept_until) AND (retain_until >= (accept_until + '24:00:00'::interval))))
);

CREATE TABLE runwick.pool_controls (
    application runwick.rw_identifier NOT NULL,
    instance_id uuid NOT NULL,
    pool_name text NOT NULL COLLATE pg_catalog."C",
    target integer,
    revision bigint DEFAULT 1 NOT NULL,
    expires_at timestamp with time zone,
    reason text,
    updated_at timestamp with time zone NOT NULL,
    updated_by text,
    CONSTRAINT pool_controls_expiry_ck CHECK (((target IS NOT NULL) OR (expires_at IS NULL))),
    CONSTRAINT pool_controls_pool_ck CHECK (((octet_length(pool_name) >= 1) AND (octet_length(pool_name) <= 64))),
    CONSTRAINT pool_controls_reason_ck CHECK (((reason IS NULL) OR (octet_length(reason) <= 512))),
    CONSTRAINT pool_controls_revision_ck CHECK ((revision >= 1)),
    CONSTRAINT pool_controls_target_ck CHECK (((target IS NULL) OR ((target >= 0) AND (target <= 10000)))),
    CONSTRAINT pool_controls_updated_by_ck CHECK (((updated_by IS NULL) OR ((octet_length(updated_by) >= 1) AND (octet_length(updated_by) <= 256))))
);

CREATE TABLE runwick.queue_controls (
    application runwick.rw_identifier NOT NULL,
    queue runwick.rw_identifier NOT NULL,
    paused boolean DEFAULT false NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by text,
    CONSTRAINT queue_controls_revision_ck CHECK ((revision >= 1)),
    CONSTRAINT queue_controls_updated_by_ck CHECK (((updated_by IS NULL) OR ((octet_length(updated_by) >= 1) AND (octet_length(updated_by) <= 256))))
);

CREATE TABLE runwick.queue_events (
    application runwick.rw_identifier NOT NULL,
    event_id bigint NOT NULL,
    job_id uuid,
    attempt_id uuid,
    command_id uuid,
    event_kind text NOT NULL COLLATE pg_catalog."C",
    occurred_at timestamp with time zone NOT NULL,
    actor_id text,
    details jsonb DEFAULT '{}'::jsonb NOT NULL,
    schema_version smallint DEFAULT 1 NOT NULL,
    tx_id xid8 DEFAULT pg_current_xact_id() NOT NULL,
    CONSTRAINT queue_events_actor_ck CHECK (((actor_id IS NULL) OR ((octet_length(actor_id) >= 1) AND (octet_length(actor_id) <= 256)))),
    CONSTRAINT queue_events_details_ck CHECK (((jsonb_typeof(details) = 'object'::text) AND (octet_length((details)::text) <= 4096))),
    CONSTRAINT queue_events_kind_v5_ck CHECK ((event_kind = ANY (ARRAY['dispatched'::text, 'policy_drift'::text, 'attempt_reserved'::text, 'attempt_started'::text, 'attempt_cancelled_before_start'::text, 'attempt_finished'::text, 'attempt_recovered'::text, 'attempt_released'::text, 'job_cancelled'::text, 'job_cancel_requested'::text, 'job_retried'::text, 'job_rerun'::text, 'queue_paused'::text, 'queue_resumed'::text, 'scope_policy_edited'::text, 'attempt_admission_deferred'::text, 'rate_policy_edited'::text, 'capabilities_activated'::text, 'schedule_registered'::text, 'schedule_updated'::text, 'schedule_materialized'::text, 'schedule_paused'::text, 'schedule_resumed'::text, 'schedule_triggered'::text, 'schedule_needs_review'::text, 'schedule_revalidated'::text, 'catch_up_resolved'::text, 'pool_override_set'::text]))),
    CONSTRAINT queue_events_schema_version_ck CHECK ((schema_version = 1))
);

ALTER TABLE runwick.queue_events ALTER COLUMN event_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME runwick.queue_events_event_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE runwick.rate_grants (
    application runwick.rw_identifier NOT NULL,
    rate_scope_id uuid NOT NULL,
    attempt_id uuid NOT NULL,
    job_id uuid NOT NULL,
    authorized_at timestamp with time zone NOT NULL,
    policy_revision bigint NOT NULL,
    CONSTRAINT rate_grants_revision_ck CHECK ((policy_revision >= 1))
);

CREATE TABLE runwick.rate_scopes (
    application runwick.rw_identifier NOT NULL,
    rate_scope_id uuid NOT NULL,
    scope_kind text NOT NULL COLLATE pg_catalog."C",
    scope_key runwick.rw_key NOT NULL,
    limit_count integer NOT NULL,
    window_ms bigint NOT NULL,
    policy_revision bigint DEFAULT 1 NOT NULL,
    last_decision_at timestamp with time zone,
    not_before timestamp with time zone,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by text,
    CONSTRAINT rate_scopes_kind_ck CHECK ((scope_kind = ANY (ARRAY['queue'::text, 'job-type'::text, 'resource'::text]))),
    CONSTRAINT rate_scopes_limit_ck CHECK (((limit_count >= 1) AND (limit_count <= 100000))),
    CONSTRAINT rate_scopes_revision_ck CHECK ((policy_revision >= 1)),
    CONSTRAINT rate_scopes_updated_by_ck CHECK (((updated_by IS NULL) OR ((octet_length(updated_by) >= 1) AND (octet_length(updated_by) <= 256)))),
    CONSTRAINT rate_scopes_window_ck CHECK (((window_ms >= 1000) AND (window_ms <= 86400000)))
);

CREATE TABLE runwick.retention_policies (
    application runwick.rw_identifier NOT NULL,
    revision bigint NOT NULL,
    completed_detail_hours integer,
    failed_detail_hours integer,
    job_history_hours integer,
    audit_hours integer,
    scaling_events_hours integer,
    occurrence_hours integer,
    presence_hours integer NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by text,
    CONSTRAINT retention_policies_order_ck CHECK (((job_history_hours IS NULL) OR ((completed_detail_hours IS NOT NULL) AND (failed_detail_hours IS NOT NULL) AND (job_history_hours >= GREATEST(completed_detail_hours, failed_detail_hours))))),
    CONSTRAINT retention_policies_range_ck CHECK ((((COALESCE(completed_detail_hours, 1) >= 1) AND (COALESCE(completed_detail_hours, 1) <= 87600)) AND ((COALESCE(failed_detail_hours, 1) >= 1) AND (COALESCE(failed_detail_hours, 1) <= 87600)) AND ((COALESCE(job_history_hours, 1) >= 1) AND (COALESCE(job_history_hours, 1) <= 87600)) AND ((COALESCE(audit_hours, 168) >= 168) AND (COALESCE(audit_hours, 168) <= 87600)) AND ((COALESCE(scaling_events_hours, 1) >= 1) AND (COALESCE(scaling_events_hours, 1) <= 87600)) AND ((COALESCE(occurrence_hours, 1) >= 1) AND (COALESCE(occurrence_hours, 1) <= 87600)) AND ((presence_hours >= 1) AND (presence_hours <= 87600)))),
    CONSTRAINT retention_policies_revision_ck CHECK ((revision >= 1)),
    CONSTRAINT retention_policies_updated_by_ck CHECK (((updated_by IS NULL) OR ((octet_length(updated_by) >= 1) AND (octet_length(updated_by) <= 256))))
);

CREATE TABLE runwick.scaling_events (
    application runwick.rw_identifier NOT NULL,
    event_id uuid NOT NULL,
    instance_id uuid NOT NULL,
    pool_name text NOT NULL COLLATE pg_catalog."C",
    old_target integer NOT NULL,
    new_target integer NOT NULL,
    desired integer,
    candidate integer,
    reason text NOT NULL COLLATE pg_catalog."C",
    snapshot_at timestamp with time zone,
    membership_digest bigint,
    created_at timestamp with time zone NOT NULL,
    CONSTRAINT scaling_events_pool_ck CHECK (((octet_length(pool_name) >= 1) AND (octet_length(pool_name) <= 64))),
    CONSTRAINT scaling_events_reason_ck CHECK (((octet_length(reason) >= 1) AND (octet_length(reason) <= 64))),
    CONSTRAINT scaling_events_targets_ck CHECK (((old_target >= 0) AND (new_target >= 0) AND (old_target <> new_target)))
);

CREATE TABLE runwick.schedule_audit_ranges (
    application runwick.rw_identifier NOT NULL,
    audit_id bigint NOT NULL,
    schedule_id uuid NOT NULL,
    definition_revision bigint NOT NULL,
    command_id uuid NOT NULL,
    from_exclusive timestamp with time zone,
    through_inclusive timestamp with time zone NOT NULL,
    reason text NOT NULL COLLATE pg_catalog."C",
    created_at timestamp with time zone NOT NULL,
    CONSTRAINT schedule_audit_ranges_order_ck CHECK (((from_exclusive IS NULL) OR (from_exclusive < through_inclusive))),
    CONSTRAINT schedule_audit_ranges_reason_ck CHECK ((reason = ANY (ARRAY['misfire_skip'::text, 'run_once_covered'::text, 'skipped_paused'::text, 'skipped_by_edit'::text, 'catch_up_skipped'::text])))
);

ALTER TABLE runwick.schedule_audit_ranges ALTER COLUMN audit_id ADD GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME runwick.schedule_audit_ranges_audit_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE runwick.schedule_definitions (
    application runwick.rw_identifier NOT NULL,
    schedule_id uuid NOT NULL,
    revision bigint NOT NULL,
    kind text NOT NULL COLLATE pg_catalog."C",
    due_at timestamp with time zone,
    cron_text text,
    cron_dialect text COLLATE pg_catalog."C",
    zone_id text COLLATE pg_catalog."C",
    evaluator_profile text COLLATE pg_catalog."C",
    tzdb_version text COLLATE pg_catalog."C",
    tzdb_sha256 bytea,
    gap_policy text NOT NULL COLLATE pg_catalog."C",
    fold_policy text NOT NULL COLLATE pg_catalog."C",
    misfire_policy text NOT NULL COLLATE pg_catalog."C",
    misfire_grace_ms bigint NOT NULL,
    max_batch integer NOT NULL,
    max_episode_jobs integer NOT NULL,
    max_catchup_age_ms bigint NOT NULL,
    overlap_policy text NOT NULL COLLATE pg_catalog."C",
    allow_reuse boolean NOT NULL,
    job_name runwick.rw_job_name NOT NULL,
    payload_version integer NOT NULL,
    serializer_profile_id text NOT NULL COLLATE pg_catalog."C",
    serializer_profile_version integer NOT NULL,
    payload_template bytea NOT NULL,
    template jsonb NOT NULL,
    definition_fingerprint runwick.rw_digest NOT NULL,
    cutoff_at timestamp with time zone NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by text,
    CONSTRAINT schedule_definitions_age_ck CHECK (((max_catchup_age_ms >= 60000) AND (max_catchup_age_ms <= '2678400000'::bigint))),
    CONSTRAINT schedule_definitions_batch_ck CHECK (((max_batch >= 1) AND (max_batch <= 32))),
    CONSTRAINT schedule_definitions_created_by_ck CHECK (((created_by IS NULL) OR ((octet_length(created_by) >= 1) AND (octet_length(created_by) <= 256)))),
    CONSTRAINT schedule_definitions_episode_ck CHECK (((max_episode_jobs >= 1) AND (max_episode_jobs <= 10000))),
    CONSTRAINT schedule_definitions_fold_ck CHECK ((fold_policy = ANY (ARRAY['earlier'::text, 'later'::text, 'both'::text]))),
    CONSTRAINT schedule_definitions_gap_ck CHECK ((gap_policy = ANY (ARRAY['skip'::text, 'shift'::text]))),
    CONSTRAINT schedule_definitions_grace_ck CHECK (((misfire_grace_ms >= 0) AND (misfire_grace_ms <= 86400000))),
    CONSTRAINT schedule_definitions_kind_ck CHECK ((((kind = 'cron'::text) AND (due_at IS NULL) AND (cron_text IS NOT NULL) AND (cron_dialect IS NOT NULL) AND (evaluator_profile IS NOT NULL) AND (tzdb_version IS NOT NULL) AND (octet_length(tzdb_sha256) = 32)) OR ((kind = 'one_time'::text) AND (due_at IS NOT NULL) AND (cron_text IS NULL) AND (tzdb_sha256 IS NULL)))),
    CONSTRAINT schedule_definitions_misfire_ck CHECK ((misfire_policy = ANY (ARRAY['skip'::text, 'run_once'::text, 'catch_up'::text]))),
    CONSTRAINT schedule_definitions_overlap_ck CHECK ((overlap_policy = ANY (ARRAY['allow'::text, 'serialize'::text]))),
    CONSTRAINT schedule_definitions_template_ck CHECK ((jsonb_typeof(template) = 'object'::text)),
    CONSTRAINT schedule_definitions_text_ck CHECK (((cron_text IS NULL) OR ((octet_length(cron_text) >= 1) AND (octet_length(cron_text) <= 256)))),
    CONSTRAINT schedule_definitions_versions_ck CHECK (((payload_version >= 1) AND (serializer_profile_version >= 1))),
    CONSTRAINT schedule_definitions_zone_ck CHECK (((zone_id IS NULL) OR ((octet_length(zone_id) >= 1) AND (octet_length(zone_id) <= 64))))
);

CREATE TABLE runwick.schedule_occurrences (
    application runwick.rw_identifier NOT NULL,
    schedule_id uuid NOT NULL,
    occurrence_kind text NOT NULL COLLATE pg_catalog."C",
    occurrence_key text NOT NULL COLLATE pg_catalog."C",
    scheduled_at timestamp with time zone,
    definition_revision bigint NOT NULL,
    job_id uuid,
    disposition text NOT NULL COLLATE pg_catalog."C",
    coalesced boolean DEFAULT false NOT NULL,
    covered_from timestamp with time zone,
    covered_through timestamp with time zone,
    materialized_at timestamp with time zone NOT NULL,
    command_id uuid NOT NULL,
    CONSTRAINT schedule_occurrences_coverage_ck CHECK ((((covered_from IS NULL) AND (covered_through IS NULL)) OR ((covered_from IS NOT NULL) AND (covered_through IS NOT NULL) AND (covered_from <= covered_through)))),
    CONSTRAINT schedule_occurrences_disposition_ck CHECK ((((disposition = ANY (ARRAY['created'::text, 'linked_existing'::text])) AND (job_id IS NOT NULL)) OR ((disposition = 'skipped'::text) AND (job_id IS NULL)))),
    CONSTRAINT schedule_occurrences_key_ck CHECK (((octet_length(occurrence_key) >= 1) AND (octet_length(occurrence_key) <= 64))),
    CONSTRAINT schedule_occurrences_kind_ck CHECK ((((occurrence_kind = 'scheduled'::text) AND (scheduled_at IS NOT NULL)) OR (occurrence_kind = 'manual'::text)))
);

CREATE TABLE runwick.schedules (
    application runwick.rw_identifier NOT NULL,
    schedule_id uuid NOT NULL,
    schedule_key runwick.rw_key NOT NULL,
    definition_revision bigint DEFAULT 1 NOT NULL,
    control_revision bigint DEFAULT 1 NOT NULL,
    cursor_revision bigint DEFAULT 1 NOT NULL,
    enabled boolean DEFAULT true NOT NULL,
    paused boolean DEFAULT false NOT NULL,
    needs_review boolean DEFAULT false NOT NULL,
    review_reason text COLLATE pg_catalog."C",
    next_due_at timestamp with time zone,
    scan_after_at timestamp with time zone NOT NULL,
    evaluated_through timestamp with time zone,
    episode_id uuid,
    episode_cutoff timestamp with time zone,
    episode_emitted integer DEFAULT 0 NOT NULL,
    episode_limit integer,
    resume_policy text COLLATE pg_catalog."C",
    resume_cutoff timestamp with time zone,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by text,
    CONSTRAINT schedules_episode_ck CHECK ((((episode_id IS NULL) AND (episode_cutoff IS NULL) AND (episode_emitted = 0) AND (episode_limit IS NULL)) OR ((episode_id IS NOT NULL) AND (episode_cutoff IS NOT NULL) AND (episode_emitted >= 0) AND ((episode_limit >= 1) AND (episode_limit <= 10000)) AND (episode_emitted <= episode_limit)))),
    CONSTRAINT schedules_resume_ck CHECK ((((resume_policy IS NULL) AND (resume_cutoff IS NULL)) OR ((resume_policy = ANY (ARRAY['skip_paused'::text, 'run_once'::text, 'catch_up'::text, 'skipped_by_edit'::text])) AND (resume_cutoff IS NOT NULL)))),
    CONSTRAINT schedules_review_ck CHECK (((review_reason IS NULL) OR ((octet_length(review_reason) >= 1) AND (octet_length(review_reason) <= 64)))),
    CONSTRAINT schedules_revisions_ck CHECK (((definition_revision >= 1) AND (control_revision >= 1) AND (cursor_revision >= 1))),
    CONSTRAINT schedules_updated_by_ck CHECK (((updated_by IS NULL) OR ((octet_length(updated_by) >= 1) AND (octet_length(updated_by) <= 256))))
);

CREATE TABLE runwick.schema_migrations (
    migration_id text NOT NULL COLLATE pg_catalog."C",
    phase text NOT NULL COLLATE pg_catalog."C",
    checksum runwick.rw_digest NOT NULL,
    target_schema_revision bigint NOT NULL,
    state text NOT NULL COLLATE pg_catalog."C",
    runner_build text NOT NULL,
    started_at timestamp with time zone NOT NULL,
    completed_at timestamp with time zone,
    checkpoint jsonb,
    diagnostic_code text COLLATE pg_catalog."C",
    CONSTRAINT schema_migrations_checkpoint_ck CHECK (((checkpoint IS NULL) OR (jsonb_typeof(checkpoint) = 'object'::text))),
    CONSTRAINT schema_migrations_completed_ck CHECK (((state = 'started'::text) = (completed_at IS NULL))),
    CONSTRAINT schema_migrations_diagnostic_ck CHECK (((diagnostic_code IS NULL) OR (state = 'failed'::text))),
    CONSTRAINT schema_migrations_id_ck CHECK ((migration_id ~ '^[0-9]{4}_[a-z0-9_]{1,100}$'::text)),
    CONSTRAINT schema_migrations_phase_ck CHECK ((phase = ANY (ARRAY['preflight'::text, 'expand'::text, 'backfill'::text, 'validate'::text, 'activate'::text, 'contract'::text]))),
    CONSTRAINT schema_migrations_runner_ck CHECK (((octet_length(runner_build) >= 1) AND (octet_length(runner_build) <= 256))),
    CONSTRAINT schema_migrations_state_ck CHECK ((state = ANY (ARRAY['started'::text, 'applied'::text, 'failed'::text]))),
    CONSTRAINT schema_migrations_target_ck CHECK ((target_schema_revision >= 1))
);

CREATE TABLE runwick.storage_commands (
    application runwick.rw_identifier NOT NULL,
    retention_class text NOT NULL COLLATE pg_catalog."C",
    command_id uuid NOT NULL,
    operation text NOT NULL COLLATE pg_catalog."C",
    operation_version integer NOT NULL,
    protocol_epoch integer NOT NULL,
    fingerprint runwick.rw_digest NOT NULL,
    fingerprint_version integer NOT NULL,
    not_after timestamp with time zone NOT NULL,
    receipt_codec_version integer NOT NULL,
    retain_until timestamp with time zone NOT NULL,
    status text COLLATE pg_catalog."C",
    result jsonb,
    decided_at timestamp with time zone,
    CONSTRAINT storage_commands_class_ck CHECK ((retention_class = ANY (ARRAY['ownership'::text, 'durable'::text]))),
    CONSTRAINT storage_commands_decision_ck CHECK ((((status IS NULL) = (result IS NULL)) AND ((result IS NULL) = (decided_at IS NULL)))),
    CONSTRAINT storage_commands_no_renew_ck CHECK ((operation <> 'Renew'::text)),
    CONSTRAINT storage_commands_not_after_ms_ck CHECK ((not_after = runwick.ms_floor(not_after))),
    CONSTRAINT storage_commands_operation_ck CHECK ((operation ~ '^[A-Z][A-Za-z]{1,63}$'::text)),
    CONSTRAINT storage_commands_operation_class_v2_ck CHECK (((operation = ANY (ARRAY['Reserve'::text, 'Begin'::text, 'Recover'::text, 'ReleaseReservation'::text, 'ReserveAndBegin'::text])) = (retention_class = 'ownership'::text))),
    CONSTRAINT storage_commands_result_ck CHECK (((result IS NULL) OR (jsonb_typeof(result) = 'object'::text))),
    CONSTRAINT storage_commands_retain_ck CHECK ((retain_until >= (not_after +
CASE retention_class
    WHEN 'ownership'::text THEN '00:10:00'::interval
    ELSE '24:00:00'::interval
END))),
    CONSTRAINT storage_commands_versions_ck CHECK (((operation_version >= 1) AND (protocol_epoch >= 1) AND (fingerprint_version >= 1) AND (receipt_codec_version >= 1)))
)
PARTITION BY LIST (retention_class);

CREATE TABLE runwick.storage_commands_durable (
    application runwick.rw_identifier NOT NULL,
    retention_class text NOT NULL COLLATE pg_catalog."C",
    command_id uuid NOT NULL,
    operation text NOT NULL COLLATE pg_catalog."C",
    operation_version integer NOT NULL,
    protocol_epoch integer NOT NULL,
    fingerprint runwick.rw_digest NOT NULL,
    fingerprint_version integer NOT NULL,
    not_after timestamp with time zone NOT NULL,
    receipt_codec_version integer NOT NULL,
    retain_until timestamp with time zone NOT NULL,
    status text COLLATE pg_catalog."C",
    result jsonb,
    decided_at timestamp with time zone,
    CONSTRAINT storage_commands_class_ck CHECK ((retention_class = ANY (ARRAY['ownership'::text, 'durable'::text]))),
    CONSTRAINT storage_commands_decision_ck CHECK ((((status IS NULL) = (result IS NULL)) AND ((result IS NULL) = (decided_at IS NULL)))),
    CONSTRAINT storage_commands_no_renew_ck CHECK ((operation <> 'Renew'::text)),
    CONSTRAINT storage_commands_not_after_ms_ck CHECK ((not_after = runwick.ms_floor(not_after))),
    CONSTRAINT storage_commands_operation_ck CHECK ((operation ~ '^[A-Z][A-Za-z]{1,63}$'::text)),
    CONSTRAINT storage_commands_operation_class_v2_ck CHECK (((operation = ANY (ARRAY['Reserve'::text, 'Begin'::text, 'Recover'::text, 'ReleaseReservation'::text, 'ReserveAndBegin'::text])) = (retention_class = 'ownership'::text))),
    CONSTRAINT storage_commands_result_ck CHECK (((result IS NULL) OR (jsonb_typeof(result) = 'object'::text))),
    CONSTRAINT storage_commands_retain_ck CHECK ((retain_until >= (not_after +
CASE retention_class
    WHEN 'ownership'::text THEN '00:10:00'::interval
    ELSE '24:00:00'::interval
END))),
    CONSTRAINT storage_commands_versions_ck CHECK (((operation_version >= 1) AND (protocol_epoch >= 1) AND (fingerprint_version >= 1) AND (receipt_codec_version >= 1)))
)
WITH (fillfactor='70');

CREATE TABLE runwick.storage_commands_ownership (
    application runwick.rw_identifier NOT NULL,
    retention_class text NOT NULL COLLATE pg_catalog."C",
    command_id uuid NOT NULL,
    operation text NOT NULL COLLATE pg_catalog."C",
    operation_version integer NOT NULL,
    protocol_epoch integer NOT NULL,
    fingerprint runwick.rw_digest NOT NULL,
    fingerprint_version integer NOT NULL,
    not_after timestamp with time zone NOT NULL,
    receipt_codec_version integer NOT NULL,
    retain_until timestamp with time zone NOT NULL,
    status text COLLATE pg_catalog."C",
    result jsonb,
    decided_at timestamp with time zone,
    CONSTRAINT storage_commands_class_ck CHECK ((retention_class = ANY (ARRAY['ownership'::text, 'durable'::text]))),
    CONSTRAINT storage_commands_decision_ck CHECK ((((status IS NULL) = (result IS NULL)) AND ((result IS NULL) = (decided_at IS NULL)))),
    CONSTRAINT storage_commands_no_renew_ck CHECK ((operation <> 'Renew'::text)),
    CONSTRAINT storage_commands_not_after_ms_ck CHECK ((not_after = runwick.ms_floor(not_after))),
    CONSTRAINT storage_commands_operation_ck CHECK ((operation ~ '^[A-Z][A-Za-z]{1,63}$'::text)),
    CONSTRAINT storage_commands_operation_class_v2_ck CHECK (((operation = ANY (ARRAY['Reserve'::text, 'Begin'::text, 'Recover'::text, 'ReleaseReservation'::text, 'ReserveAndBegin'::text])) = (retention_class = 'ownership'::text))),
    CONSTRAINT storage_commands_result_ck CHECK (((result IS NULL) OR (jsonb_typeof(result) = 'object'::text))),
    CONSTRAINT storage_commands_retain_ck CHECK ((retain_until >= (not_after +
CASE retention_class
    WHEN 'ownership'::text THEN '00:10:00'::interval
    ELSE '24:00:00'::interval
END))),
    CONSTRAINT storage_commands_versions_ck CHECK (((operation_version >= 1) AND (protocol_epoch >= 1) AND (fingerprint_version >= 1) AND (receipt_codec_version >= 1)))
)
WITH (fillfactor='70');

CREATE TABLE runwick.store_metadata (
    singleton_id smallint NOT NULL,
    store_id uuid NOT NULL,
    schema_revision bigint NOT NULL,
    protocol_epoch integer NOT NULL,
    migration_mode text NOT NULL COLLATE pg_catalog."C",
    compatibility_manifest_version integer NOT NULL,
    compatibility_manifest jsonb NOT NULL,
    manifest_digest runwick.rw_digest NOT NULL,
    revision bigint NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    fault_hooks boolean DEFAULT false NOT NULL,
    CONSTRAINT store_metadata_manifest_ck CHECK ((jsonb_typeof(compatibility_manifest) = 'object'::text)),
    CONSTRAINT store_metadata_manifest_version_ck CHECK ((compatibility_manifest_version >= 1)),
    CONSTRAINT store_metadata_migration_mode_ck CHECK ((migration_mode = ANY (ARRAY['normal'::text, 'expand'::text, 'maintenance'::text]))),
    CONSTRAINT store_metadata_protocol_epoch_ck CHECK ((protocol_epoch >= 1)),
    CONSTRAINT store_metadata_revision_ck CHECK ((revision >= 1)),
    CONSTRAINT store_metadata_schema_revision_ck CHECK ((schema_revision >= 0)),
    CONSTRAINT store_metadata_singleton_ck CHECK ((singleton_id = 1)),
    CONSTRAINT store_metadata_unvalidated_ck CHECK (((schema_revision >= 1) OR (migration_mode = 'maintenance'::text)))
);

CREATE TABLE runwick.worker_capabilities (
    application runwick.rw_identifier NOT NULL,
    instance_id uuid NOT NULL,
    capability_revision bigint NOT NULL,
    job_name runwick.rw_job_name NOT NULL,
    payload_version integer NOT NULL,
    serializer_profile_id runwick.rw_identifier NOT NULL,
    serializer_profile_version integer NOT NULL,
    CONSTRAINT worker_capabilities_revision_ck CHECK ((capability_revision >= 1)),
    CONSTRAINT worker_capabilities_versions_ck CHECK (((payload_version >= 1) AND (serializer_profile_version >= 1)))
);

CREATE TABLE runwick.worker_instances (
    application runwick.rw_identifier NOT NULL,
    instance_id uuid NOT NULL,
    process_id integer NOT NULL,
    host_name text NOT NULL,
    build_id text NOT NULL,
    status text NOT NULL COLLATE pg_catalog."C",
    capability_revision bigint NOT NULL,
    presence_sequence bigint NOT NULL,
    subscriptions jsonb DEFAULT '[]'::jsonb NOT NULL,
    pool_targets jsonb DEFAULT '{}'::jsonb NOT NULL,
    started_at timestamp with time zone NOT NULL,
    heartbeat_at timestamp with time zone NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    detail jsonb,
    CONSTRAINT worker_instances_build_ck CHECK (((octet_length(build_id) >= 1) AND (octet_length(build_id) <= 256))),
    CONSTRAINT worker_instances_detail_ck CHECK (((detail IS NULL) OR ((jsonb_typeof(detail) = 'object'::text) AND (octet_length((detail)::text) <= 32768)))),
    CONSTRAINT worker_instances_expiry_ck CHECK (((expires_at > heartbeat_at) AND (heartbeat_at >= started_at))),
    CONSTRAINT worker_instances_host_ck CHECK (((octet_length(host_name) >= 1) AND (octet_length(host_name) <= 256))),
    CONSTRAINT worker_instances_pool_targets_ck CHECK ((jsonb_typeof(pool_targets) = 'object'::text)),
    CONSTRAINT worker_instances_process_ck CHECK ((process_id >= 0)),
    CONSTRAINT worker_instances_revision_ck CHECK ((capability_revision >= 1)),
    CONSTRAINT worker_instances_sequence_ck CHECK ((presence_sequence >= 1)),
    CONSTRAINT worker_instances_status_ck CHECK ((status = ANY (ARRAY['starting'::text, 'ready'::text, 'draining'::text, 'degraded'::text, 'stopping'::text]))),
    CONSTRAINT worker_instances_subscriptions_ck CHECK (((jsonb_typeof(subscriptions) = 'array'::text) AND (jsonb_array_length(subscriptions) <= 128)))
);

CREATE TABLE runwick.worker_subscriptions (
    application runwick.rw_identifier NOT NULL,
    instance_id uuid NOT NULL,
    queue runwick.rw_identifier NOT NULL
);

ALTER TABLE ONLY runwick.storage_commands ATTACH PARTITION runwick.storage_commands_durable FOR VALUES IN ('durable');

ALTER TABLE ONLY runwick.storage_commands ATTACH PARTITION runwick.storage_commands_ownership FOR VALUES IN ('ownership');

ALTER TABLE ONLY runwick.application_controls
    ADD CONSTRAINT application_controls_pk PRIMARY KEY (application);

ALTER TABLE ONLY runwick.cleanup_progress
    ADD CONSTRAINT cleanup_progress_pk PRIMARY KEY (application, record_class);

ALTER TABLE ONLY runwick.concurrency_permits
    ADD CONSTRAINT concurrency_permits_pk PRIMARY KEY (application, scope_id, attempt_id);

ALTER TABLE ONLY runwick.concurrency_scopes
    ADD CONSTRAINT concurrency_scopes_natural_uq UNIQUE (application, scope_kind, scope_key);

ALTER TABLE ONLY runwick.concurrency_scopes
    ADD CONSTRAINT concurrency_scopes_pk PRIMARY KEY (application, scope_id);

ALTER TABLE ONLY runwick.dispatch_keys
    ADD CONSTRAINT dispatch_keys_pk PRIMARY KEY (application, job_name, key_kind, key);

ALTER TABLE ONLY runwick.job_attempts
    ADD CONSTRAINT job_attempts_execution_uq UNIQUE (application, job_id, generation, execution_number);

ALTER TABLE ONLY runwick.job_attempts
    ADD CONSTRAINT job_attempts_job_attempt_uq UNIQUE (application, job_id, attempt_id);

ALTER TABLE ONLY runwick.job_attempts
    ADD CONSTRAINT job_attempts_pk PRIMARY KEY (application, attempt_id);

ALTER TABLE ONLY runwick.job_attempts
    ADD CONSTRAINT job_attempts_reservation_uq UNIQUE (application, job_id, reservation_number);

ALTER TABLE ONLY runwick.job_concurrency_requirements
    ADD CONSTRAINT job_concurrency_requirements_pk PRIMARY KEY (application, job_id, scope_id);

ALTER TABLE ONLY runwick.job_generations
    ADD CONSTRAINT job_generations_pk PRIMARY KEY (application, job_id, generation);

ALTER TABLE ONLY runwick.job_payloads
    ADD CONSTRAINT job_payloads_pk PRIMARY KEY (application, job_id);

ALTER TABLE ONLY runwick.job_rate_requirements
    ADD CONSTRAINT job_rate_requirements_pk PRIMARY KEY (application, job_id, rate_scope_id);

ALTER TABLE ONLY runwick.jobs
    ADD CONSTRAINT jobs_pk PRIMARY KEY (application, job_id);

ALTER TABLE ONLY runwick.management_audit
    ADD CONSTRAINT management_audit_command_uq UNIQUE (application, command_id, target_kind, target_id);

ALTER TABLE ONLY runwick.management_audit
    ADD CONSTRAINT management_audit_pk PRIMARY KEY (application, audit_id);

ALTER TABLE ONLY runwick.outbox_deliveries
    ADD CONSTRAINT outbox_deliveries_pk PRIMARY KEY (application, source_store_id, message_id);

ALTER TABLE ONLY runwick.pool_controls
    ADD CONSTRAINT pool_controls_pk PRIMARY KEY (application, instance_id, pool_name);

ALTER TABLE ONLY runwick.queue_controls
    ADD CONSTRAINT queue_controls_pk PRIMARY KEY (application, queue);

ALTER TABLE ONLY runwick.queue_events
    ADD CONSTRAINT queue_events_pk PRIMARY KEY (application, event_id);

ALTER TABLE ONLY runwick.rate_grants
    ADD CONSTRAINT rate_grants_pk PRIMARY KEY (application, rate_scope_id, attempt_id);

ALTER TABLE ONLY runwick.rate_scopes
    ADD CONSTRAINT rate_scopes_natural_uq UNIQUE (application, scope_kind, scope_key);

ALTER TABLE ONLY runwick.rate_scopes
    ADD CONSTRAINT rate_scopes_pk PRIMARY KEY (application, rate_scope_id);

ALTER TABLE ONLY runwick.retention_policies
    ADD CONSTRAINT retention_policies_pk PRIMARY KEY (application);

ALTER DOMAIN runwick.rw_identifier
    ADD CONSTRAINT rw_identifier_grammar CHECK ((((octet_length(VALUE) >= 1) AND (octet_length(VALUE) <= 128)) AND (VALUE ~ '^[A-Za-z0-9][A-Za-z0-9._-]*$'::text)));

ALTER DOMAIN runwick.rw_job_name
    ADD CONSTRAINT rw_job_name_grammar CHECK ((((octet_length(VALUE) >= 1) AND (octet_length(VALUE) <= 200)) AND (VALUE ~ '^[A-Za-z0-9][A-Za-z0-9._-]*$'::text)));

ALTER TABLE ONLY runwick.scaling_events
    ADD CONSTRAINT scaling_events_pk PRIMARY KEY (application, event_id);

ALTER TABLE ONLY runwick.schedule_audit_ranges
    ADD CONSTRAINT schedule_audit_ranges_pk PRIMARY KEY (application, audit_id);

ALTER TABLE ONLY runwick.schedule_definitions
    ADD CONSTRAINT schedule_definitions_pk PRIMARY KEY (application, schedule_id, revision);

ALTER TABLE ONLY runwick.schedule_occurrences
    ADD CONSTRAINT schedule_occurrences_pk PRIMARY KEY (application, schedule_id, occurrence_kind, occurrence_key);

ALTER TABLE ONLY runwick.schedules
    ADD CONSTRAINT schedules_key_uq UNIQUE (application, schedule_key);

ALTER TABLE ONLY runwick.schedules
    ADD CONSTRAINT schedules_pk PRIMARY KEY (application, schedule_id);

ALTER TABLE ONLY runwick.schema_migrations
    ADD CONSTRAINT schema_migrations_pk PRIMARY KEY (migration_id, phase);

ALTER TABLE ONLY runwick.storage_commands
    ADD CONSTRAINT storage_commands_pk PRIMARY KEY (application, retention_class, command_id);

ALTER TABLE ONLY runwick.storage_commands_durable
    ADD CONSTRAINT storage_commands_durable_pkey PRIMARY KEY (application, retention_class, command_id);

ALTER TABLE ONLY runwick.storage_commands_ownership
    ADD CONSTRAINT storage_commands_ownership_pkey PRIMARY KEY (application, retention_class, command_id);

ALTER TABLE ONLY runwick.store_metadata
    ADD CONSTRAINT store_metadata_pk PRIMARY KEY (singleton_id);

ALTER TABLE ONLY runwick.store_metadata
    ADD CONSTRAINT store_metadata_store_id_uq UNIQUE (store_id);

ALTER TABLE ONLY runwick.worker_capabilities
    ADD CONSTRAINT worker_capabilities_pk PRIMARY KEY (application, instance_id, capability_revision, job_name, payload_version, serializer_profile_id, serializer_profile_version);

ALTER TABLE ONLY runwick.worker_instances
    ADD CONSTRAINT worker_instances_pk PRIMARY KEY (application, instance_id);

ALTER TABLE ONLY runwick.worker_subscriptions
    ADD CONSTRAINT worker_subscriptions_pk PRIMARY KEY (application, instance_id, queue);

CREATE INDEX command_retention ON ONLY runwick.storage_commands USING btree (application, retain_until, command_id);

CREATE INDEX dispatch_keys_bound_job ON runwick.dispatch_keys USING btree (application, bound_job_id) WHERE (bound_job_id IS NOT NULL);

CREATE INDEX dispatch_keys_unbound ON runwick.dispatch_keys USING btree (application, updated_at) WHERE (bound_job_id IS NULL);

CREATE INDEX dispatch_keys_window_expiry ON runwick.dispatch_keys USING btree (application, expires_at) WHERE ((key_kind = 'window'::text) AND (bound_job_id IS NOT NULL));

CREATE INDEX events_cursor ON runwick.queue_events USING btree (application, tx_id, event_id);

CREATE INDEX events_job_history ON runwick.queue_events USING btree (application, job_id, event_id) WHERE (job_id IS NOT NULL);

CREATE INDEX events_retention ON runwick.queue_events USING btree (application, occurred_at, event_id);

CREATE INDEX job_attempts_errors ON runwick.job_attempts USING btree (application, finished_at) WHERE (error IS NOT NULL);

CREATE UNIQUE INDEX job_attempts_one_open ON runwick.job_attempts USING btree (application, job_id) WHERE (finished_at IS NULL);

CREATE INDEX job_concurrency_requirements_scope ON runwick.job_concurrency_requirements USING btree (application, scope_id, job_id);

CREATE INDEX job_rate_requirements_scope ON runwick.job_rate_requirements USING btree (application, rate_scope_id);

CREATE INDEX jobs_created_list ON runwick.jobs USING btree (application, created_at DESC, job_id DESC);

CREATE INDEX jobs_detail_retention ON runwick.jobs USING btree (application, state, terminal_at, job_id) WHERE ((detail_expired_at IS NULL) AND (state = ANY (ARRAY['succeeded'::text, 'failed'::text, 'cancelled'::text])));

CREATE INDEX jobs_expired_lease ON runwick.jobs USING btree (application, lease_expires_at, job_id) WHERE (state = ANY (ARRAY['reserved'::text, 'running'::text]));

CREATE INDEX jobs_name_list ON runwick.jobs USING btree (application, queue, job_name);

CREATE INDEX jobs_queue_list ON runwick.jobs USING btree (application, queue, created_at, job_id);

CREATE INDEX jobs_ready ON runwick.jobs USING btree (application, queue, priority, eligible_at, job_id) WHERE (state = ANY (ARRAY['pending'::text, 'retrying'::text]));

CREATE INDEX jobs_state_list ON runwick.jobs USING btree (application, state, created_at DESC, job_id DESC);

CREATE INDEX jobs_terminal_retention ON runwick.jobs USING btree (application, terminal_at, job_id) WHERE ((detail_expired_at IS NOT NULL) AND (state = ANY (ARRAY['succeeded'::text, 'failed'::text, 'cancelled'::text])));

CREATE INDEX management_audit_target ON runwick.management_audit USING btree (application, target_kind, target_id, audit_id);

CREATE INDEX outbox_deliveries_cleanup ON runwick.outbox_deliveries USING btree (retain_until);

CREATE INDEX permits_attempt ON runwick.concurrency_permits USING btree (application, attempt_id, scope_id);

CREATE INDEX permits_job_attempt ON runwick.concurrency_permits USING btree (application, job_id, attempt_id);

CREATE INDEX permits_job_scope ON runwick.concurrency_permits USING btree (application, job_id, scope_id);

CREATE INDEX permits_live_count ON runwick.concurrency_permits USING btree (application, scope_id, lease_expires_at);

CREATE INDEX rate_grants_window ON runwick.rate_grants USING btree (application, rate_scope_id, authorized_at);

CREATE INDEX scaling_events_instance ON runwick.scaling_events USING btree (application, instance_id, created_at);

CREATE INDEX scaling_events_retention ON runwick.scaling_events USING btree (application, created_at, event_id);

CREATE INDEX schedule_audit_ranges_schedule ON runwick.schedule_audit_ranges USING btree (application, schedule_id, through_inclusive);

CREATE INDEX schedule_occurrences_history ON runwick.schedule_occurrences USING btree (application, schedule_id, scheduled_at, occurrence_kind, occurrence_key);

CREATE INDEX schedule_occurrences_retention ON runwick.schedule_occurrences USING btree (application, materialized_at, schedule_id, occurrence_kind, occurrence_key);

CREATE INDEX schedules_due ON runwick.schedules USING btree (application, scan_after_at, schedule_id) WHERE (enabled AND (NOT paused) AND (NOT needs_review) AND (next_due_at IS NOT NULL));

CREATE INDEX storage_commands_durable_application_retain_until_command_i_idx ON runwick.storage_commands_durable USING btree (application, retain_until, command_id);

CREATE INDEX storage_commands_ownership_application_retain_until_command_idx ON runwick.storage_commands_ownership USING btree (application, retain_until, command_id);

CREATE INDEX worker_capabilities_tuple ON runwick.worker_capabilities USING btree (application, job_name, payload_version, serializer_profile_id, serializer_profile_version, instance_id);

CREATE INDEX worker_instances_expiry ON runwick.worker_instances USING btree (application, expires_at, instance_id);

CREATE INDEX worker_subscriptions_queue ON runwick.worker_subscriptions USING btree (application, queue, instance_id);

ALTER INDEX runwick.command_retention ATTACH PARTITION runwick.storage_commands_durable_application_retain_until_command_i_idx;

ALTER INDEX runwick.storage_commands_pk ATTACH PARTITION runwick.storage_commands_durable_pkey;

ALTER INDEX runwick.command_retention ATTACH PARTITION runwick.storage_commands_ownership_application_retain_until_command_idx;

ALTER INDEX runwick.storage_commands_pk ATTACH PARTITION runwick.storage_commands_ownership_pkey;

CREATE TRIGGER job_payloads_profile_insert AFTER INSERT ON runwick.job_payloads REFERENCING NEW TABLE AS rw_new_payloads FOR EACH STATEMENT EXECUTE FUNCTION runwick.rw_payload_profile_check();

CREATE TRIGGER job_payloads_profile_update AFTER UPDATE ON runwick.job_payloads REFERENCING NEW TABLE AS rw_new_payloads FOR EACH STATEMENT EXECUTE FUNCTION runwick.rw_payload_profile_check();

CREATE CONSTRAINT TRIGGER jobs_profile_fixed AFTER UPDATE OF serializer_profile_id, serializer_profile_version ON runwick.jobs NOT DEFERRABLE INITIALLY IMMEDIATE FOR EACH ROW WHEN ((((old.serializer_profile_id)::text IS DISTINCT FROM (new.serializer_profile_id)::text) OR (old.serializer_profile_version IS DISTINCT FROM new.serializer_profile_version))) EXECUTE FUNCTION runwick.rw_job_profile_fixed();

-- A receipt inserted already decided (dispatch_one_v1) queues no commit-time check; a placeholder still does.
CREATE CONSTRAINT TRIGGER storage_commands_durable_decided AFTER INSERT ON runwick.storage_commands_durable DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN ((new.result IS NULL)) EXECUTE FUNCTION runwick.storage_commands_assert_decided();

CREATE CONSTRAINT TRIGGER storage_commands_ownership_decided AFTER INSERT ON runwick.storage_commands_ownership DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN ((new.result IS NULL)) EXECUTE FUNCTION runwick.storage_commands_assert_decided();

ALTER TABLE ONLY runwick.concurrency_permits
    ADD CONSTRAINT concurrency_permits_attempt_fk FOREIGN KEY (application, job_id, attempt_id) REFERENCES runwick.job_attempts(application, job_id, attempt_id);

ALTER TABLE ONLY runwick.concurrency_permits
    ADD CONSTRAINT concurrency_permits_requirement_fk FOREIGN KEY (application, job_id, scope_id) REFERENCES runwick.job_concurrency_requirements(application, job_id, scope_id);

ALTER TABLE ONLY runwick.concurrency_permits
    ADD CONSTRAINT concurrency_permits_scope_fk FOREIGN KEY (application, scope_id) REFERENCES runwick.concurrency_scopes(application, scope_id);

ALTER TABLE ONLY runwick.job_attempts
    ADD CONSTRAINT job_attempts_generation_fk FOREIGN KEY (application, job_id, generation) REFERENCES runwick.job_generations(application, job_id, generation) ON DELETE CASCADE;

ALTER TABLE ONLY runwick.job_concurrency_requirements
    ADD CONSTRAINT job_concurrency_requirements_job_fk FOREIGN KEY (application, job_id) REFERENCES runwick.jobs(application, job_id) ON DELETE CASCADE;

ALTER TABLE ONLY runwick.job_concurrency_requirements
    ADD CONSTRAINT job_concurrency_requirements_scope_fk FOREIGN KEY (application, scope_id) REFERENCES runwick.concurrency_scopes(application, scope_id);

ALTER TABLE ONLY runwick.job_generations
    ADD CONSTRAINT job_generations_job_fk FOREIGN KEY (application, job_id) REFERENCES runwick.jobs(application, job_id) ON DELETE CASCADE;

ALTER TABLE ONLY runwick.job_payloads
    ADD CONSTRAINT job_payloads_job_fk FOREIGN KEY (application, job_id) REFERENCES runwick.jobs(application, job_id) ON DELETE CASCADE;

ALTER TABLE ONLY runwick.job_rate_requirements
    ADD CONSTRAINT job_rate_requirements_job_fk FOREIGN KEY (application, job_id) REFERENCES runwick.jobs(application, job_id) ON DELETE CASCADE;

ALTER TABLE ONLY runwick.job_rate_requirements
    ADD CONSTRAINT job_rate_requirements_scope_fk FOREIGN KEY (application, rate_scope_id) REFERENCES runwick.rate_scopes(application, rate_scope_id);

ALTER TABLE ONLY runwick.jobs
    ADD CONSTRAINT jobs_current_attempt_fk FOREIGN KEY (application, job_id, current_attempt_id) REFERENCES runwick.job_attempts(application, job_id, attempt_id) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY runwick.jobs
    ADD CONSTRAINT jobs_current_generation_fk FOREIGN KEY (application, job_id, generation) REFERENCES runwick.job_generations(application, job_id, generation) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY runwick.rate_grants
    ADD CONSTRAINT rate_grants_scope_fk FOREIGN KEY (application, rate_scope_id) REFERENCES runwick.rate_scopes(application, rate_scope_id);

ALTER TABLE ONLY runwick.schedule_audit_ranges
    ADD CONSTRAINT schedule_audit_ranges_schedule_fk FOREIGN KEY (application, schedule_id) REFERENCES runwick.schedules(application, schedule_id);

ALTER TABLE ONLY runwick.schedule_definitions
    ADD CONSTRAINT schedule_definitions_schedule_fk FOREIGN KEY (application, schedule_id) REFERENCES runwick.schedules(application, schedule_id);

ALTER TABLE ONLY runwick.schedule_occurrences
    ADD CONSTRAINT schedule_occurrences_schedule_fk FOREIGN KEY (application, schedule_id) REFERENCES runwick.schedules(application, schedule_id);

ALTER TABLE ONLY runwick.worker_capabilities
    ADD CONSTRAINT worker_capabilities_instance_fk FOREIGN KEY (application, instance_id) REFERENCES runwick.worker_instances(application, instance_id) ON DELETE CASCADE;

ALTER TABLE ONLY runwick.worker_subscriptions
    ADD CONSTRAINT worker_subscriptions_instance_fk FOREIGN KEY (application, instance_id) REFERENCES runwick.worker_instances(application, instance_id) ON DELETE CASCADE;

-- Bootstrap row. The validate phase sets the revision, manifest and mode.
INSERT INTO runwick.store_metadata (
    singleton_id, store_id, schema_revision, protocol_epoch, migration_mode,
    compatibility_manifest_version, compatibility_manifest, manifest_digest, revision, updated_at)
VALUES (1, gen_random_uuid(), 0, 1, 'maintenance',
        1, '{}'::jsonb, sha256(convert_to('{}', 'UTF8')), 1, runwick.ms_floor(clock_timestamp()));

-- rw:fault-begin
UPDATE runwick.store_metadata SET fault_hooks = true WHERE singleton_id = 1;
-- rw:fault-end
