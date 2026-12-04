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
--     find one. Without statistics it guesses that application = x matches 0.5% of the rows, and keeps choosing the wrong
--     index until the table has thousands of rows; with statistics from even a few hundred rows it chooses the primary
--     key and keeps it. So the guard looks at the size of every table that grows with job volume and has two or more
--     indexes, and gives each one a size class: 0 below 64 kB, 1 from 64 kB, 2 from 256 kB, 3 from 1 MB. The classes
--     form a signature kept on the connection (runwick.plan_sig). When a table reaches class 1 or 2 for this connection
--     and its statistics describe a table less than a quarter of its size (or none), the guard analyzes it first, while
--     that is cheap (a few ms). Then, whenever the signature changed, it discards every cached plan of the connection,
--     so a plan made on a tiny table is rebuilt with real estimates. Sizes only fall on vacuum truncation, so this does
--     not flap; ANALYZE already invalidates plans by itself.
--     The sizes are read at most every 50 ms per connection (runwick.plan_next); other calls only set the four
--     transaction-local settings. The function runs with the caller's rights: a role that may not analyze a table gets
--     a warning on that crossing and the table waits for autovacuum's analyze.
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
