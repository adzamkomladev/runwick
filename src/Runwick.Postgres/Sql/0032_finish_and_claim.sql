-- 0032_finish_and_claim (04 Changes 2026-12-04, 05 §12.7): a worker's finishes and its next claim in one transaction, so a
-- job costs one commit instead of two. Schema revision 32.
--
-- finish_and_claim_v1 is a thin wrapper: it runs finish_many_v3 and then reserve_and_begin_v3 unchanged, each with its own
-- command IDs and receipts, so resending any of the commands alone replays what this call recorded for it.
--
-- Lock order (04 §5.4): the finish half takes gates, its receipts and the finished jobs (ranks 1-5); the claim then takes its
-- receipt (rank 3) and queue control (rank 4) after those job rows. That cannot cycle only while the finish half takes no
-- rank 6 or 7 lock, so the call is declined, before any write, when a job being finished has a uniqueness key bound to it,
-- a concurrency requirement or a rate requirement. These facts are fixed when the job is created (or only ever cleared
-- later), so the check needs no lock.
--
-- Reply rows: the decline or a finish half that did not apply, alone (the client rolls back); otherwise the finish half's
-- reply, then the claim's reply and payload rows. A claim that applied nothing (no work, paused, blocked, expired, a gate)
-- leaves no receipt and the finishes commit; a claim that broke an invariant is returned alone so everything rolls back.
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '60s';

CREATE FUNCTION runwick.finish_and_claim_v1(p_application text, p_command_id uuid, p_operation text, p_not_after timestamptz,
    p_fingerprint bytea, p_class text, p_deadline_cap interval, p_store_id uuid, p_revisions bigint[], p_epoch integer,
    p_capabilities jsonb, p_is_creation boolean, p_allow_drain boolean, p_staged boolean,
    p_queue text, p_priority text, p_after_eligible_at timestamptz, p_after_job_id uuid,
    p_names text[], p_versions integer[], p_profile_ids text[], p_profile_versions integer[],
    p_lease interval, p_worker_id uuid, p_tokens uuid[], p_min_defer interval, p_defer_jitters_ms integer[],
    p_finish_command_id uuid, p_finish_not_after timestamptz, p_finish_class text, p_finish_deadline_cap interval,
    p_finish_command_ids uuid[], p_finish_not_afters timestamptz[], p_finish_fingerprints bytea[],
    p_finish_job_ids uuid[], p_finish_attempt_ids uuid[], p_finish_worker_ids uuid[], p_finish_tokens uuid[],
    p_finish_generations integer[], p_finish_outcomes text[], p_finish_elapsed_ms bigint[], p_finish_requested_delays_ms bigint[],
    p_finish_errors jsonb[], p_finish_entropies bigint[], p_finish_usages jsonb[],
    p_faults jsonb DEFAULT NULL)
RETURNS SETOF runwick.rw_reply_v1 LANGUAGE plpgsql VOLATILE AS $fn$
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
