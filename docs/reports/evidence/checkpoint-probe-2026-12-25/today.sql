\set n random(1, 20000)
\set s random(1, 9000000000000)
\startpipeline
BEGIN;
SELECT store_id, schema_revision, protocol_epoch, migration_mode, fault_hooks FROM runwick.store_metadata WHERE singleton_id = 1 FOR SHARE;
SELECT revision, required_protocol_epoch, required_capabilities::text, admission_mode FROM runwick.application_controls WHERE application = 'app' FOR SHARE;
\endpipeline
SELECT application, owner_job, CASE WHEN attr_attempt = runwick.u(:n) THEN attr_seq END FROM runwick.wf_runs WHERE run_id = runwick.u(:n) AND owner_attempt = runwick.u(:n) AND state = 'running' FOR UPDATE;
UPDATE runwick.wf_runs SET revision = revision + 1, updated_at = now(), attr_attempt = runwick.u(:n), attr_seq = 1 WHERE run_id = runwick.u(:n) AND EXISTS (SELECT 1 FROM runwick.jobs j WHERE j.application = 'app' AND j.job_id = runwick.u(:n) AND j.state = 'running' AND j.current_attempt_id = runwick.u(:n) AND j.lease_expires_at > clock_timestamp()) RETURNING application, name, version, queue, state, activation_seq, owner_job, revision, clock_timestamp();
INSERT INTO runwick.wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, attempts, generation, created_at, completed_at, result_type) VALUES (runwick.u(:n), md5((:s)::text), 0, 'step', 'charge', NULL, 0, sha256(md5((:s)::text)::bytea), 'succeeded', convert_to(repeat('x', 128), 'UTF8'), 1, 1, now(), now(), 'System.String') ON CONFLICT (run_id, step_id) DO UPDATE SET state = EXCLUDED.state, result = EXCLUDED.result, completed_at = now() WHERE runwick.wf_steps.state = 'pending';
INSERT INTO runwick.wf_step_attempts VALUES (runwick.u(:n), md5((:s)::text), 1, now(), now(), 'succeeded') ON CONFLICT DO NOTHING;
COMMIT;
