-- Private fixture for finish-reply.py. Seed just the running rows used by
-- FinishMany, including both deferred foreign keys. No enqueue/claim in timings.
BEGIN;
UPDATE runwick.store_metadata SET schema_revision = 36, migration_mode = 'normal';
INSERT INTO runwick.application_controls(application, created_at, updated_at) VALUES ('bench', now(), now());

CREATE TEMP TABLE seed ON COMMIT DROP AS
SELECT (i - 1) / :size + 1 AS batch, md5('job' || i)::uuid AS job,
       md5('attempt' || i)::uuid AS attempt, md5('token' || i)::uuid AS token,
       md5('command' || i)::uuid AS cmd, md5('worker')::uuid AS worker,
       runwick.ms_floor(now()) AS started
FROM generate_series(1, :size * :calls) i;

INSERT INTO runwick.jobs(application, job_id, job_name, payload_version, serializer_profile_id,
    serializer_profile_version, queue, priority, state, eligible_at, created_at, updated_at, revision,
    reservation_count, execution_count, current_attempt_id, worker_instance_id, ownership_token, lease_expires_at)
SELECT 'bench', job, 'ping', 1, 'json', 1, 'default', 'medium', 'running', started, started, started, 3,
       1, 1, attempt, worker, token, started + interval '1 hour' FROM seed;

INSERT INTO runwick.job_generations(application, job_id, generation, created_at, created_reason, max_executions,
    max_unstarted_abandonments, retry_policy, unstarted_retry_policy, started_count)
SELECT 'bench', job, 1, started, 'initial', 3, 3, policy, policy, 1
FROM seed, (SELECT '{"backoff":"fixed","evaluatorVersion":1,"initialDelay":1000,"jitterKind":"none","maximumDelay":1000}'::jsonb AS policy) p;

INSERT INTO runwick.job_attempts(application, attempt_id, job_id, generation, reservation_number, execution_number,
    worker_instance_id, ownership_token, reserved_at, authorized_at)
SELECT 'bench', attempt, job, 1, 1, 1, worker, token, started, started FROM seed;

-- Deliberately reverse receipt admission order. Inputs are built before timing.
CREATE TABLE batches AS
SELECT batch, array_agg(cmd ORDER BY cmd DESC) AS commands, array_agg(job ORDER BY cmd DESC) AS jobs,
       array_agg(attempt ORDER BY cmd DESC) AS attempts, array_agg(token ORDER BY cmd DESC) AS tokens,
       array_agg(worker ORDER BY cmd DESC) AS workers, array_agg(sha256(uuid_send(cmd)) ORDER BY cmd DESC) AS fingerprints
FROM seed GROUP BY batch;
ALTER TABLE batches ADD PRIMARY KEY(batch);
COMMIT;
ANALYZE batches;
ANALYZE runwick.jobs;
ANALYZE runwick.job_generations;
ANALYZE runwick.job_attempts;

-- Match PgStore.FinishMany and FinishManyTests.FinishInRolledBackTransactionAsync,
-- with the current v3 usage write, durable receipts and one transaction per call.
CREATE FUNCTION probe(i integer, faults jsonb DEFAULT NULL, deadline timestamptz DEFAULT runwick.ms_floor(clock_timestamp() + interval '30 seconds'))
RETURNS runwick.rw_reply_v1 LANGUAGE plpgsql AS $$
DECLARE
    b batches%ROWTYPE;
    dims integer[];
BEGIN
    SELECT * INTO STRICT b FROM batches WHERE batch = i;
    dims := ARRAY[cardinality(b.jobs)];
    RETURN runwick.finish_many_v3('bench', gen_random_uuid(), 'FinishMany', deadline,
        NULL, 'durable', interval '60 seconds', NULL, ARRAY[36::bigint], 1, '{"rw:harness":1}', false, false, false,
        b.commands, array_fill(deadline, dims), b.fingerprints, b.jobs, b.attempts, b.workers, b.tokens,
        array_fill(1, dims), array_fill('succeeded'::text, dims), array_fill(5::bigint, dims),
        array_fill(NULL::bigint, dims), array_fill(NULL::jsonb, dims), array_fill(7::bigint, dims),
        array_fill('{"v":1,"scope":"process","cpuUs":100,"allocBytes":512,"wsStart":1024,"wsEnd":1024,"wsPeak":1024,"overlap":0}'::jsonb, dims),
        faults);
END
$$;
