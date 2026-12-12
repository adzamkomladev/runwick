using Npgsql;
using Runwick.Workflows;

namespace Runwick.Postgres.Store;

/// <summary>Caller-transaction steps (24 §15.3, WF12): the user's rows and the step checkpoint commit in one local transaction.</summary>
internal sealed partial class PgWorkflowStore
{
    /// <summary>
    /// Opens a producer-lane connection, begins a transaction, runs <paramref name="body"/> on it, writes the fenced checkpoint in it and
    /// commits. A lost fence throws <c>workflow_ownership_lost</c> and rolls everything back; a commit whose outcome is unknown is
    /// resolved by reading the step row before the step returns.
    /// </summary>
    public async Task<T> StepInTransactionAsync<T>(WorkflowContext.StepContext step, Func<NpgsqlTransaction, IStepContext, Task<T>> body)
    {
        var ct = step.CancellationToken;
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var conn = await sources.For(PgLane.Producer).OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                var value = await body(tx, step).ConfigureAwait(false);
                if (tx.Connection is null)
                {
                    throw new InvalidOperationException("A caller-transaction step must not commit or roll back its transaction; Runwick commits it.");
                }

                var checkpoint = step.Checkpoint!(value, typeof(T));
                await SaveStep(conn, tx, checkpoint, ct).ConfigureAwait(false);
                try
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                    // Ambiguous commit: the step row exists exactly when the commit (and the user's rows with it) took effect.
                    if (!await CommittedAsync(checkpoint, ct).ConfigureAwait(false))
                    {
                        throw;
                    }
                }

                step.Saved = true;
                return value;
            }
        }
    }

    Task<bool> CommittedAsync(StepCheckpoint c, CancellationToken ct) => InTransaction(async (conn, tx) =>
        await Rows(conn, tx, "SELECT 1 FROM runwick.wf_steps WHERE run_id = @run AND step_id = @step", r => 1, ct, ("run", c.RunId), ("step", c.StepId))
            .ConfigureAwait(false) is [_], ct);
}
