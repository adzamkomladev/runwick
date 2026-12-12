using Npgsql;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Postgres.Store;

/// <summary>Caller-transaction steps (24 §15.3, WF12): the user's rows and the step checkpoint commit in one local transaction.</summary>
internal sealed partial class PgWorkflowStore
{
    /// <summary>
    /// Opens a producer-lane connection under the producer gate (04 §9.1), begins a transaction, runs <paramref name="body"/> on it,
    /// writes the fenced checkpoint in it and commits. A lost fence, or a checkpoint that already exists, throws
    /// <c>workflow_ownership_lost</c> and rolls the user's rows back with it. A commit whose outcome is unknown is resolved behind the
    /// run lock after this connection is released; when even that read fails, <see cref="StoreOutcomeUnknownException"/> ends the
    /// activation, so the body never runs again before the outcome is known.
    /// </summary>
    public async Task<T> StepInTransactionAsync<T>(WorkflowContext.StepContext step, Func<NpgsqlTransaction, IStepContext, Task<T>> body)
    {
        var ct = step.CancellationToken;
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        StepCheckpoint checkpoint = null!;
        T value = default!;
        Exception? unknown = null;
        var gate = sources.Gate(PgLane.Producer);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await sources.For(PgLane.Producer).OpenConnectionAsync(ct).ConfigureAwait(false);
            await using (conn.ConfigureAwait(false))
            {
                try
                {
                    var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    await using (tx.ConfigureAwait(false))
                    {
                        await Gate(conn, tx, ct).ConfigureAwait(false);
                        value = await body(tx, step).ConfigureAwait(false);
                        if (tx.Connection is null)
                        {
                            throw new InvalidOperationException("A caller-transaction step must not commit or roll back its transaction; Runwick commits it.");
                        }

                        checkpoint = step.Checkpoint!(value, typeof(T));
                        await SaveStep(conn, tx, checkpoint, ct, exclusive: true).ConfigureAwait(false);
                        try
                        {
                            await tx.CommitAsync(ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                        {
                            unknown = ex;
                        }
                    }
                }
                finally
                {
                    // The pool keeps sessions as they are (no reset on close): session state the user's SQL left ends here.
                    await ResetAsync(conn).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }

        if (unknown is not null)
        {
            // Ambiguous commit: this try's succeeded checkpoint exists exactly when the commit (and the user's rows with it) took effect;
            // a pending row saved before the body (a compensatable step) proves nothing.
            bool committed;
            try
            {
                committed = await CommittedAsync(checkpoint, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not WorkflowException { Code: RunwickErrorCodes.WorkflowOwnershipLost }
                && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                throw new StoreOutcomeUnknownException("commit_outcome_unknown", checkpoint.AttemptId, "WorkflowStep", unknown);
            }

            if (!committed)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(unknown); // known not applied: an ordinary failed try
            }
        }

        step.Saved = true;
        return value;
    }

    static async Task ResetAsync(NpgsqlConnection conn)
    {
        if (conn.State != System.Data.ConnectionState.Open)
        {
            return;
        }

        try
        {
            // DISCARD ALL without DEALLOCATE ALL and DISCARD PLANS, which would drop Npgsql's own prepared statements: settings, the
            // session role, cursors, listens, session advisory locks, temporary tables and sequence caches the user's SQL left behind.
            using var reset = new NpgsqlCommand("""
                CLOSE ALL; SET SESSION AUTHORIZATION DEFAULT; RESET ALL; UNLISTEN *; SELECT pg_advisory_unlock_all(); DISCARD TEMP; DISCARD SEQUENCES
                """, conn);
            await reset.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            // A session that could not be cleaned is never lent again: clearing the pool discards this connector when it is returned.
            NpgsqlConnection.ClearPool(conn);
        }
    }

    /// <summary>
    /// Reads the step behind the run lock: the original transaction held that lock through its fence, so this read waits until it has
    /// ended and its outcome is final. The checkpoint proves this attempt's commit only while this attempt still owns the run: once another
    /// attempt took it, that attempt may have saved the same try number (this one rolled back), so the activation ends instead.
    /// </summary>
    internal Task<bool> CommittedAsync(StepCheckpoint c, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        if (await Rows(conn, tx, "SELECT owner_attempt = @attempt AND state = 'running' FROM runwick.wf_runs WHERE run_id = @run FOR UPDATE",
            r => !r.IsDBNull(0) && r.GetBoolean(0), ct, ("run", c.RunId), ("attempt", c.AttemptId)).ConfigureAwait(false) is not [true])
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {c.AttemptId} no longer owns workflow run {c.RunId}.");
        }

        return await Rows(conn, tx, "SELECT 1 FROM runwick.wf_steps WHERE run_id = @run AND step_id = @step AND state = 'succeeded' AND attempts = @attempts",
            r => 1, ct, ("run", c.RunId), ("step", c.StepId), ("attempts", c.Step!.Attempts)).ConfigureAwait(false) is [_];
    }, ct);
}
