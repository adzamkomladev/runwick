-- A reclaimed job must not expose the previous attempt's last observation.
ALTER TABLE runwick_wf_runs ADD COLUMN stop_before text;
ALTER TABLE runwick_jobs ADD COLUMN workflow_step_attempt BLOB;
ALTER TABLE runwick_jobs ADD COLUMN workflow_steps TEXT;
