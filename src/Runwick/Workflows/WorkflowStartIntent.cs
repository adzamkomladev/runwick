using System.Reflection;
using System.Text.Json;
using Runwick.Serialization;

namespace Runwick;

/// <summary>
/// A versioned request to start a workflow, carried by an ordinary job (24 §14). Stage it through the outbox (PostgreSQL or SQLite
/// source) or use it as a schedule's job: the destination's worker starts the run, and the business ID deduplicates there. Leave
/// <see cref="BusinessId"/> null for a schedule so each occurrence starts its own run (the job ID is used). Registered with the first
/// <c>AddWorkflow</c>; a producer host stages it like any job of its registry.
/// </summary>
[JobName(Name)]
public sealed record WorkflowStartIntent(string Workflow, JsonElement Input, string? BusinessId = null,
    IReadOnlyDictionary<string, string>? Attributes = null) : IQueueJob
{
    public const string Name = "runwick.workflow.start";

    /// <summary>An intent for <paramref name="input"/>; the workflow name comes from its <see cref="WorkflowNameAttribute"/>.</summary>
    public static WorkflowStartIntent For<TResult>(IWorkflow<TResult> input, string? businessId = null, IReadOnlyDictionary<string, string>? attributes = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = input.GetType().GetCustomAttribute<WorkflowNameAttribute>(inherit: false)?.Name
            ?? throw new ArgumentException($"{input.GetType().Name} has no [WorkflowName].", nameof(input));
        // Serialized under the workflow input limit first, so an oversized input fails before it is all in memory.
        using var json = JsonDocument.Parse(Workflows.WorkflowValues.Serialize(input, input.GetType(), Workflows.WorkflowValues.MaxInputBytes, "workflow input"));
        return new(name, json.RootElement.Clone(), businessId, attributes);
    }
}
