using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Registration;
using Runwick.Sqlite.Store;
using Runwick.Workflows;

namespace Runwick.Sqlite;

/// <summary>
/// Starts workflows inside a caller-owned SQLite transaction on the store's own file (24 §14, §15), like <see cref="ISqliteJobDispatcher"/>
/// for jobs: the run, its business binding and first activation commit or roll back with the caller's own rows. A refusal (an identical
/// start returns the existing run; a different input under the same business ID throws <c>workflow_start_conflict</c>) leaves the
/// transaction as it was. Begin the transaction with <c>BeginTransaction(deferred: false)</c> and keep it short. The first Runwick call of
/// a host does the store handshake, which writes; make it (or start the host) before a caller transaction holds the write lock.
/// </summary>
public interface ISqliteWorkflowStarter
{
    /// <exception cref="TransactionValidationException">The transaction cannot host staging or belongs to another store.</exception>
    Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, SqliteTransaction transaction, WorkflowStartOptions? options = null,
        CancellationToken cancellationToken = default);
}

internal sealed class SqliteWorkflowStarter(IServiceProvider services, SqliteWorkflowStore store, SqRunner runner, Hosting.RunwickRuntime runtime)
    : ISqliteWorkflowStarter
{
    public async Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, SqliteTransaction transaction, WorkflowStartOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(transaction);
        var registry = services.GetService<WorkflowRegistry>()
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotRegistered, "No workflow is registered on this host.");
        await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        runner.ValidateTransaction(transaction);
        var run = registry.NewRun(input, services.GetRequiredService<JobRegistry>(), options?.BusinessId, options?.Timeout, options?.Attributes).Run;
        return store.StartInTransaction(run, transaction, cancellationToken);
    }
}
