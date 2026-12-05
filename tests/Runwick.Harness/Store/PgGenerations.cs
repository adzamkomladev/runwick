namespace Runwick.Harness.Store;

/// <summary>
/// PostgreSQL layout 2 keeps a job's current generation on its <c>jobs</c> row and earlier ones in
/// <c>job_generation_history</c> (04, 2026-12-05). <see cref="All"/> is a subquery with every generation in the history
/// table's column shape, for tests that read generations as rows.
/// </summary>
public static class PgGenerations
{
    public const string Current = """
        SELECT application, job_id, generation, generation_created_at AS created_at, generation_created_by AS created_by,
               generation_created_reason AS created_reason, policy_snapshot_version, max_executions, max_unstarted_abandonments,
               execution_timeout_ms, retry_policy, retry_policy_version, unstarted_retry_policy, unstarted_retry_policy_version,
               started_count, consecutive_unstarted_count
        FROM runwick.jobs
        """;

    public const string All = "(" + Current + " UNION ALL SELECT * FROM runwick.job_generation_history)";
}
