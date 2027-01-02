using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Runwick.Serialization;
using Runwick.Workflows;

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

    static readonly ConditionalWeakTable<Type, WorkflowCodec> Codecs = new();

    static WorkflowCodec InputCodec(Type type)
    {
        var metadata = type.GetCustomAttribute<WorkflowJsonAttribute>(inherit: false);
        var attributes = type.GetCustomAttributes<WorkflowJsonEnumAttribute>(inherit: false);
        if (metadata is null && !RunwickJsonProfile.ReflectionEnabled)
        {
            metadata = type.Assembly.GetCustomAttribute<WorkflowJsonAttribute>();
            attributes = attributes.Concat(type.Assembly.GetCustomAttributes<WorkflowJsonEnumAttribute>());
        }

        if (metadata is not null)
        {
            var enums = attributes.Select(e => e.Converter).ToArray();
            var resolver = metadata.Context.WithAddedModifier(info =>
            {
                if (info.Type.IsEnum && !enums.Any(e => e.CanConvert(info.Type)))
                {
                    throw new NotSupportedException($"Add [WorkflowJsonEnum<{info.Type.Name}>] to {type.Name} for strict string enum encoding.");
                }
            });
            return new WorkflowCodec(new RunwickJsonProfile([resolver], enums));
        }

        return RunwickJsonProfile.ReflectionEnabled ? WorkflowCodec.Default
            : throw new NotSupportedException($"Add [WorkflowJson<TContext>] to {type.Name} for standalone Native AOT start intents.");
    }

    /// <summary>An intent for <paramref name="input"/>; the workflow name comes from its <see cref="WorkflowNameAttribute"/>.</summary>
    public static WorkflowStartIntent For<TResult>(IWorkflow<TResult> input, string? businessId = null, IReadOnlyDictionary<string, string>? attributes = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = input.GetType().GetCustomAttribute<WorkflowNameAttribute>(inherit: false)?.Name
            ?? throw new ArgumentException($"{input.GetType().Name} has no [WorkflowName].", nameof(input));
        // Serialized under the workflow input limit first, so an oversized input fails before it is all in memory.
        var codec = Codecs.GetValue(input.GetType(), InputCodec);
        using var json = JsonDocument.Parse(codec.Serialize(input, input.GetType(), WorkflowValues.MaxInputBytes, "workflow input"));
        return new(name, json.RootElement.Clone(), businessId, attributes);
    }
}
