-- 0031_plan_guard (04 Changes 2026-12-04, cached plans behind a size guard): server functions reuse their plans, and the
-- two name domains check their grammar more cheaply. Rows, replies, receipts and the protocol are unchanged. Schema revision 31.
--
-- (1) runwick.rw_plan_guard(). Every driver connection plans each statement from scratch (plan_cache_mode =
--     force_custom_plan), and that also applies inside the server functions, their triggers and the foreign-key checks:
--     planning was about 40% of the backend's CPU in a drain. The driver now calls this function first in every
--     driver-owned function-call transaction. It switches that one transaction to cached generic plans (and turns off
--     sequential scans, hash and merge joins, so a cached plan is always an index plan).
--     The risk of a cached plan is that it was built while a table was nearly empty: then the planner cannot tell the
--     indexes apart (all of them start with application) and may keep a plan that reads every job of the application to
--     find one. So the guard reads the size of every table that grows with job volume and has two or more indexes, and
--     gives each one a size class: 0 below 256 kB, 1 from 256 kB, 2 from 1 MB. The classes form a signature kept on the
--     connection (runwick.plan_sig). When it changes, every cached plan of the connection is discarded, so a plan made
--     on a tiny table is rebuilt once the planner's estimates are real. Sizes only fall on vacuum truncation, so this
--     does not flap; ANALYZE already invalidates plans by itself.
--     Only plain PL/pgSQL expressions are used (each is planned once per connection and never again), and one size
--     lookup per table: substr('01112', least(size / 256 kB, 4) + 1, 1) is 0 below 256 kB, 1 below 1 MB, 2 above.
-- (2) rw_identifier and rw_job_name: the bounded regular expression {0,127} cost about 7 µs per value; a length test
--     plus an unbounded expression accepts exactly the same values (every accepted character is one byte) for about
--     0.3 µs. The constraints keep their names. NOT VALID: stored values passed the old, equal check and are not
--     scanned again; new values are checked.
SET LOCAL lock_timeout = '5s';

ALTER DOMAIN runwick.rw_identifier DROP CONSTRAINT rw_identifier_grammar;

ALTER DOMAIN runwick.rw_identifier ADD CONSTRAINT rw_identifier_grammar CHECK (octet_length(VALUE) BETWEEN 1 AND 128 AND VALUE ~ '^[A-Za-z0-9][A-Za-z0-9._-]*$') NOT VALID;

ALTER DOMAIN runwick.rw_job_name DROP CONSTRAINT rw_job_name_grammar;

ALTER DOMAIN runwick.rw_job_name ADD CONSTRAINT rw_job_name_grammar CHECK (octet_length(VALUE) BETWEEN 1 AND 200 AND VALUE ~ '^[A-Za-z0-9][A-Za-z0-9._-]*$') NOT VALID;

CREATE FUNCTION runwick.rw_plan_guard()
RETURNS void LANGUAGE plpgsql VOLATILE AS $fn$
DECLARE
    v_sig text;
BEGIN
    v_sig := pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.jobs'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.job_attempts'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.queue_events'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.dispatch_keys'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.concurrency_permits'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.job_concurrency_requirements'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.job_rate_requirements'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.rate_grants'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.schedule_occurrences'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.storage_commands_durable'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.storage_commands_ownership'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.outbox_deliveries'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.scaling_events'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.management_audit'::regclass) / 262144, 4)::int + 1, 1)
        || pg_catalog.substr('01112', LEAST(pg_catalog.pg_relation_size('runwick.schedule_audit_ranges'::regclass) / 262144, 4)::int + 1, 1);
    IF v_sig IS DISTINCT FROM pg_catalog.current_setting('runwick.plan_sig', true) THEN
        DISCARD PLANS;
        -- Session-level so it stays with the pooled connection; a rolled-back transaction restores the old value, which
        -- costs one more discard on the next call.
        PERFORM pg_catalog.set_config('runwick.plan_sig', v_sig, false);
    END IF;
    PERFORM pg_catalog.set_config('plan_cache_mode', 'force_generic_plan', true);
    PERFORM pg_catalog.set_config('enable_seqscan', 'off', true);
    PERFORM pg_catalog.set_config('enable_hashjoin', 'off', true);
    PERFORM pg_catalog.set_config('enable_mergejoin', 'off', true);
END
$fn$;
