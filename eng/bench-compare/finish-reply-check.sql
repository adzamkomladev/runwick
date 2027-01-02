-- The driver holds the real harness locks to allow AfterMutation 1 and
-- fail AfterMutation 2. A missing hook or abandoned hook must fail the probe.
DO $$
BEGIN
    BEGIN
        PERFORM probe(1, '{"nonce":71,"points":["AfterMutation"]}');
        RAISE EXCEPTION 'expected fault after second item';
    EXCEPTION WHEN SQLSTATE 'RWF01' THEN
        IF SQLERRM <> 'rw:fault injected' THEN RAISE; END IF;
    END;
    IF EXISTS (SELECT FROM runwick.jobs WHERE state <> 'running' OR revision <> 3)
        OR EXISTS (SELECT FROM runwick.job_attempts WHERE finished_at IS NOT NULL OR usage IS NOT NULL)
        OR EXISTS (SELECT FROM runwick.queue_events) OR EXISTS (SELECT FROM runwick.storage_commands)
    THEN RAISE EXCEPTION 'fault leaked writes'; END IF;
END
$$;

-- Check an actual commit and replay with the same commands and deadlines.
SELECT runwick.ms_floor(clock_timestamp() + interval '30 seconds') AS deadline \gset
CREATE TEMP TABLE original AS SELECT probe(1, NULL, :'deadline') AS reply;
CREATE TEMP TABLE resent AS SELECT probe(1, NULL, :'deadline') AS reply;
DO $$
DECLARE
    a runwick.rw_reply_v1;
    b runwick.rw_reply_v1;
    inputs batches%ROWTYPE;
    item jsonb;
    n integer;
BEGIN
    SELECT (reply).* INTO STRICT a FROM original;
    SELECT (reply).* INTO STRICT b FROM resent;
    SELECT * INTO STRICT inputs FROM batches WHERE batch = 1;
    n := cardinality(inputs.jobs);
    IF a.replayed IS DISTINCT FROM false OR b.replayed IS DISTINCT FROM true
        OR a.status IS DISTINCT FROM 'Applied' OR b.status IS DISTINCT FROM 'Applied'
        OR jsonb_array_length(a.result->'items') IS DISTINCT FROM n
        OR jsonb_array_length(b.result->'items') IS DISTINCT FROM n
        OR (SELECT count(*) FROM runwick.storage_commands) <> n
        OR (SELECT count(*) FROM runwick.job_attempts WHERE usage IS NOT NULL AND outcome = 'succeeded') <> n
        OR (SELECT count(*) FROM runwick.jobs WHERE state = 'succeeded' AND revision = 4) <> n
        OR (SELECT array_agg(command_id ORDER BY event_id) FROM runwick.queue_events) IS DISTINCT FROM inputs.commands
    THEN RAISE EXCEPTION 'bad batch, writes or replay'; END IF;
    FOR k IN 1..n LOOP
        item := a.result->'items'->(k-1);
        IF item->>'commandId' IS DISTINCT FROM inputs.commands[k]::text
            OR item->'result'->>'jobId' IS DISTINCT FROM inputs.jobs[k]::text
            OR item->'result'->>'attemptId' IS DISTINCT FROM inputs.attempts[k]::text
            OR item->'result'->>'state' IS DISTINCT FROM 'succeeded'
            OR item->>'effect' IS DISTINCT FROM 'Applied' OR item->>'status' IS DISTINCT FROM 'Applied'
            OR item->'replayed' IS DISTINCT FROM 'false'::jsonb
            OR b.result->'items'->(k-1) IS DISTINCT FROM item || '{"replayed":true}'::jsonb
        THEN RAISE EXCEPTION 'bad ordered item or replay at %', k; END IF;
    END LOOP;
END
$$;
