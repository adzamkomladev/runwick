-- A checkpoint changes updated_at but leaves the active run in the same state.
-- Keep it eligible for a heap-only update and reserve space on newly filled pages.
ALTER TABLE runwick.wf_runs SET (fillfactor = 70);
DROP INDEX runwick.wf_runs_active_ix;
CREATE INDEX wf_runs_active_ix ON runwick.wf_runs (application, queue, state)
    WHERE state = ANY (ARRAY['ready'::text, 'running'::text, 'waiting'::text, 'needs_attention'::text]);
