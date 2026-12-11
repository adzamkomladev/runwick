using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Runwick.Registration;
using Runwick.Serialization;

namespace Runwick.Workflows;

/// <summary>
/// The activation job (24 §1): an ordinary job whose handler loads the run and calls the workflow handler. A timer activation
/// carries the wait it was staged for; when that wait is no longer open it finishes as a no-op.
/// </summary>
[JobName(Name)]
internal sealed record WorkflowActivation(Guid RunId, long ActivationSeq, string? WaitId = null) : IQueueJob
{
    public const string Name = "runwick.workflow.activation";
}

/// <summary>One registered workflow: its pinned identity and a typed invoker.</summary>
internal sealed record WorkflowDefinition(
    string Name,
    int Version,
    Type InputType,
    Type ResultType,
    Type HandlerType,
    Func<IServiceProvider, object, IWorkflowContext, CancellationToken, Task<object?>> Invoke)
{
    internal static void Register(RunwickBuilder builder, Type input, Type handler)
    {
        var attribute = input.GetCustomAttribute<WorkflowNameAttribute>(inherit: false);
        var contract = handler.GetInterfaces().FirstOrDefault(i => i.IsGenericType
            && i.GetGenericTypeDefinition() == typeof(IWorkflowHandler<,>) && i.GenericTypeArguments[0] == input);
        if (attribute is null || !Identifiers.IsName(attribute.Name) || attribute.Version < 1 || contract is null)
        {
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.InvalidWorkflow, input.Name,
                "A workflow input needs [WorkflowName] with a valid name and a version of 1 or more, and its handler must implement IWorkflowHandler<TInput, TResult>."));
            return;
        }

        if (builder.Workflows.Any(w => w.Name == attribute.Name && w.Version == attribute.Version))
        {
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.InvalidWorkflow, attribute.Name,
                $"Workflow {attribute.Name} version {attribute.Version} is registered twice."));
            return;
        }

        var result = contract.GenericTypeArguments[1];
        var invoke = (Func<IServiceProvider, object, IWorkflowContext, CancellationToken, Task<object?>>)typeof(WorkflowDefinition)
            .GetMethod(nameof(Invoker), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(input, result, handler).Invoke(null, null)!;
        builder.Workflows.Add(new WorkflowDefinition(attribute.Name, attribute.Version, input, result, handler, invoke));

        builder.Services.TryAddScoped(handler);
        if (builder.Workflows.Count == 1)
        {
            builder.AddJob<WorkflowActivation>();
            builder.AddHandler<WorkflowActivation, WorkflowActivationHandler>();
            builder.Services.AddSingleton(sp => new WorkflowRegistry(builder.Workflows));
            builder.Services.AddSingleton<IWorkflowClient, WorkflowClient>();
        }
    }

    static Func<IServiceProvider, object, IWorkflowContext, CancellationToken, Task<object?>> Invoker<TInput, TResult, THandler>()
        where TInput : class, IWorkflow<TResult>
        where THandler : class, IWorkflowHandler<TInput, TResult> =>
        async (scope, input, wf, ct) => await scope.GetRequiredService<THandler>().RunAsync((TInput)input, wf, ct).ConfigureAwait(false);
}

internal sealed class WorkflowRegistry(IReadOnlyList<WorkflowDefinition> workflows)
{
    public WorkflowDefinition? Find(string name, int version) => workflows.FirstOrDefault(w => w.Name == name && w.Version == version);

    /// <summary>The newest registered version for an input type: a run is pinned to it at start.</summary>
    public WorkflowDefinition? ForInput(Type input) => workflows.Where(w => w.InputType == input).MaxBy(w => w.Version);

    public bool Supports(string name, int version) => Find(name, version) is not null;
}

/// <summary>Limits of 24 §2.4 (first cut, calibrated by WF22) and the runwick.json codec for durable values.</summary>
internal static class WorkflowValues
{
    public const int MaxInputBytes = 256 * 1024;
    public const int MaxResultBytes = 256 * 1024;
    public const int MaxSignalBytes = 64 * 1024;
    public const int MaxStepsPerRun = 10_000;
    public const int MaxParallelBodies = 32;
    public const int MaxAttributes = 16;
    public const int MaxAttributeNameBytes = 64;
    public const int MaxAttributeValueBytes = 256;
    public const int StepAttemptBudget = 3;

    /// <summary>A retry delay at or above this parks the run with a timer; a shorter one retries inside the activation (24 §4).</summary>
    public static readonly TimeSpan ParkedRetryDelay = TimeSpan.FromSeconds(1);

    const string IdentityDomain = "runwick.workflow-identity.v1";
    const string StepDomain = "runwick.workflow-step.v1";

    public static byte[] Serialize(object? value, Type type, int limit, string what)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, type, RunwickJsonProfile.V1.Options);
        return bytes.Length <= limit ? bytes
            : throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"The {what} is {bytes.Length} bytes; the limit is {limit}.");
    }

    public static object? Deserialize(byte[] bytes, Type type) => JsonSerializer.Deserialize(bytes, type, RunwickJsonProfile.V1.Options);

    public static T? Deserialize<T>(byte[] bytes) => (T?)Deserialize(bytes, typeof(T));

    public static byte[] InputDigest(byte[] input) => SHA256.HashData(input);

    static CanonicalObjectBuilder Identity(string kind, string name, string? key, int occurrence) =>
        CanonicalValue.Object().Add("kind", kind).Add("name", name).Add("key", key).Add("occurrence", occurrence);

    /// <summary>Hex of the identity digest: the stable step or wait ID (24 §2.4, §5).</summary>
    public static string Id(string kind, string name, string? key, int occurrence) =>
        Convert.ToHexStringLower(Fingerprints.Digest(IdentityDomain, Identity(kind, name, key, occurrence).Build()));

    /// <summary>The replay digest: identity plus the result contract type name.</summary>
    public static byte[] StepDigest(string kind, string name, string? key, int occurrence, string resultType) =>
        Fingerprints.Digest(StepDomain, Identity(kind, name, key, occurrence).Add("resultType", resultType).Build());

    /// <summary>Due instants are kept at whole milliseconds, rounded up, like job eligibility.</summary>
    public static DateTimeOffset CeilMs(DateTimeOffset value) =>
        DateTimeOffset.UnixEpoch.AddMilliseconds(Fingerprints.CeilEpochMs(value));
}
