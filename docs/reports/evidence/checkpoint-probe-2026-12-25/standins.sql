CREATE TABLE runwick.store_metadata (singleton_id int PRIMARY KEY, store_id uuid, schema_revision int, protocol_epoch int, migration_mode text, fault_hooks boolean);
INSERT INTO runwick.store_metadata VALUES (1, gen_random_uuid(), 34, 1, 'open', false);
CREATE TABLE runwick.application_controls (application text PRIMARY KEY, revision bigint, required_protocol_epoch int, required_capabilities jsonb, admission_mode text);
INSERT INTO runwick.application_controls VALUES ('app', 1, 1, '{}', 'open');
CREATE TABLE runwick.jobs (application text, job_id uuid, state text, current_attempt_id uuid, lease_expires_at timestamptz, PRIMARY KEY (application, job_id));
CREATE FUNCTION runwick.u(n bigint) RETURNS uuid LANGUAGE sql IMMUTABLE AS $$ SELECT md5(n::text)::uuid $$;
CREATE FUNCTION runwick.seed() RETURNS void LANGUAGE sql AS $$
  TRUNCATE runwick.wf_runs, runwick.wf_steps, runwick.wf_step_attempts, runwick.jobs;
  INSERT INTO runwick.jobs SELECT 'app', runwick.u(n), 'running', runwick.u(n), now() + interval '1 day' FROM generate_series(1, 20000) n;
  INSERT INTO runwick.wf_runs (run_id, application, name, version, queue, business_id, state, revision, activation_seq, owner_attempt, owner_job, input, created_at, updated_at, chain_depth, generation)
  SELECT runwick.u(n), 'app', 'demo.order', 1, 'default', 'b-' || n, 'running', 2, 1, runwick.u(n), runwick.u(n),
    (SELECT decode(string_agg(md5(n::text || i::text), ''), 'hex') FROM generate_series(1, 32) i), now(), now(), 0, 1 FROM generate_series(1, 20000) n;
$$;
-- One checkpoint, the same reads, lock and writes as the client sends today, as one call.
CREATE FUNCTION runwick.ckpt(p_run uuid, p_step text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE v_app text; v_job uuid; v_n int;
BEGIN
  PERFORM 1 FROM runwick.store_metadata WHERE singleton_id = 1 FOR SHARE;
  PERFORM 1 FROM runwick.application_controls WHERE application = 'app' FOR SHARE;
  SELECT application, owner_job INTO STRICT v_app, v_job FROM runwick.wf_runs WHERE run_id = p_run AND owner_attempt = p_run AND state = 'running' FOR UPDATE;
  UPDATE runwick.wf_runs SET revision = revision + 1, updated_at = now(), attr_attempt = p_run, attr_seq = 1 WHERE run_id = p_run
    AND EXISTS (SELECT 1 FROM runwick.jobs j WHERE j.application = v_app AND j.job_id = v_job AND j.state = 'running' AND j.current_attempt_id = p_run AND j.lease_expires_at > clock_timestamp());
  GET DIAGNOSTICS v_n = ROW_COUNT; IF v_n <> 1 THEN RAISE EXCEPTION 'lost'; END IF;
  INSERT INTO runwick.wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, attempts, generation, created_at, completed_at, result_type)
  VALUES (p_run, p_step, 0, 'step', 'charge', NULL, 0, sha256(p_step::bytea), 'succeeded', convert_to(repeat('x', 128), 'UTF8'), 1, 1, now(), now(), 'System.String')
  ON CONFLICT (run_id, step_id) DO UPDATE SET state = EXCLUDED.state, result = EXCLUDED.result, completed_at = now() WHERE runwick.wf_steps.state = 'pending';
  INSERT INTO runwick.wf_step_attempts VALUES (p_run, p_step, 1, now(), now(), 'succeeded') ON CONFLICT DO NOTHING;
END $$;
-- Many runs in one transaction, locked in key order; each keeps its own ownership check.
CREATE FUNCTION runwick.ckpt_many(p_lo int, p_n int, p_step text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE r uuid;
BEGIN
  FOR r IN SELECT x FROM (SELECT runwick.u(1 + (p_lo + i * 1237) % 20000) x FROM generate_series(0, p_n - 1) i) s ORDER BY x LOOP PERFORM runwick.ckpt(r, p_step || r); END LOOP;
END $$;
