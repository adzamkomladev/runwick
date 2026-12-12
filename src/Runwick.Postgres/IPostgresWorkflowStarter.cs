using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Runwick.Postgres.Store;
using Runwick.Registration;
using Runwick.Workflows;

namespace Runwick.Postgres;

/// <summary>
/// Starts workflows inside a caller-owned PostgreSQL transaction (24 §14), like <see cref="IPostgresJobDispatcher"/> for jobs: the run,
/// its business binding and first activation commit or roll back with the caller's own writes. A refusal (an identical start returns the
/// existing run; a different input under the same business ID throws <c>workflow_start_conflict</c>) leaves the transaction as it was.
/// </summary>
public interface IPostgresWorkflowStarter
{
    Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, NpgsqlTransaction transaction, WorkflowStartOptions? options = null,
        CancellationToken cancellationToken = default);
}

internal sealed class PostgresWorkflowStarter(IServiceProvider services, PgWorkflowStore store, Hosting.RunwickRuntime runtime) : IPostgresWorkflowStarter
{
    public async Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, NpgsqlTransaction transaction, WorkflowStartOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(transaction);
        var registry = services.GetService<WorkflowRegistry>()
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotRegistered, "No workflow is registered on this host.");
        await runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        var run = registry.NewRun(input, services.GetRequiredService<JobRegistry>(), options?.BusinessId, options?.Timeout, options?.Attributes).Run;
        return await store.StartInTransactionAsync(run, transaction, cancellationToken).ConfigureAwait(false);
    }
}
