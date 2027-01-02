using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Runwick.Registration;
using Runwick.Serialization;

namespace Runwick.Workflows;

/// <summary>
/// The activation job (24 §1): an ordinary job whose handler loads the run and calls the workflow handler. A timer activation
/// carries the wait it was staged for; when that wait is no longer open it finishes as a no-op. A deadline activation only
/// latches <c>timed_out</c> and wakes the run (24 §8). <see cref="Capability"/> becomes the job's payload version, so a
/// worker reserves only activations of workflow versions it registered (24 §10).
/// </summary>
[JobName(Name)]
internal sealed record WorkflowActivation(Guid RunId, long ActivationSeq, string? WaitId = null, bool Deadline = false) : IQueueJob
{
    public const string Name = "runwick.workflow.activation";

    [JsonIgnore]
    public int Capability { get; init; } = 1;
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
    /// <summary>The handler's <see cref="IWorkflowCleanup{TInput}"/>, when it has one.</summary>
    public Func<IServiceProvider, object, IWorkflowContext, AbandonReason, CancellationToken, Task>? Cleanup { get; init; }

    /// <summary>The default whole-run deadline from <see cref="WorkflowTimeoutAttribute"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The handler's <see cref="IWorkflowCompensation{TInput}"/>, when it has one (24 §13.6).</summary>
    public Func<IServiceProvider, object, CompensationTarget, IWorkflowContext, CancellationToken, Task>? Compensate { get; init; }

    /// <summary>Step names the handler can undo (<see cref="CompensatesAttribute"/>).</summary>
    public IReadOnlyCollection<string> Undoable { get; init; } = [];

    internal static void Register<TInput,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces | DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        RunwickBuilder builder)
        where TInput : class
        where THandler : class
    {
        var input = typeof(TInput);
        var handler = typeof(THandler);
        var attribute = input.GetCustomAttribute<WorkflowNameAttribute>(inherit: false);
        var contracts = handler.GetInterfaces().Where(i => i.IsGenericType
            && i.GetGenericTypeDefinition() == typeof(IWorkflowHandler<,>) && i.GenericTypeArguments[0] == input).ToList();
        var contract = contracts.FirstOrDefault();
        if (contracts.Count > 1 && attribute is not null)
        {
            // Which RunAsync a run calls, and the result type it is read with, would depend on interface order (WF01 ambiguous types).
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.InvalidWorkflow, attribute.Name,
                $"{handler.Name} handles {input.Name} with more than one result type; implement IWorkflowHandler<{input.Name}, TResult> once."));
            return;
        }

        if (contract is null)
        {
            InvalidContract(builder, input);
            return;
        }

        // Preserve the adapter on the open interface, then select that same method on the
        // exact closed contract. A variant cast could pick a base input's implementation.
        var adapter = typeof(IWorkflowHandler<,>).GetMethod(nameof(IWorkflowHandler<,>.InvokeAsync),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var invoke = ((MethodInfo)contract.GetMemberWithSameMetadataDefinitionAs(adapter))
            .CreateDelegate<Func<object, object, IWorkflowContext, CancellationToken, Task<object?>>>();
        RegisterCore<TInput, THandler>(builder, contract.GenericTypeArguments[1],
            (scope, value, wf, ct) => invoke(scope.GetRequiredService<THandler>(), value, wf, ct));
    }

    static void InvalidContract(RunwickBuilder builder, Type input) =>
        builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.InvalidWorkflow, input.Name,
            "A workflow input needs [WorkflowName] with a valid name and a version of 1 or more, and its handler must implement IWorkflowHandler<TInput, TResult>."));

    internal static void RegisterTyped<TInput, TResult, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        RunwickBuilder builder)
        where TInput : class, IWorkflow<TResult>
        where THandler : class, IWorkflowHandler<TInput, TResult> =>
        RegisterCore<TInput, THandler>(builder, typeof(TResult), static async (scope, value, wf, ct) =>
            await scope.GetRequiredService<THandler>().RunAsync((TInput)value, wf, ct).ConfigureAwait(false));

    static void RegisterCore<TInput, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        RunwickBuilder builder, Type result, Func<IServiceProvider, object, IWorkflowContext, CancellationToken, Task<object?>> invoke)
        where TInput : class
        where THandler : class
    {
        var input = typeof(TInput);
        var handler = typeof(THandler);
        var attribute = input.GetCustomAttribute<WorkflowNameAttribute>(inherit: false);
        if (attribute is null || !Identifiers.IsName(attribute.Name) || attribute.Version < 1)
        {
            InvalidContract(builder, input);
            return;
        }

        if (builder.Workflows.Any(w => w.Name == attribute.Name && w.Version == attribute.Version))
        {
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.InvalidWorkflow, attribute.Name,
                $"Workflow {attribute.Name} version {attribute.Version} is registered twice."));
            return;
        }

        var capability = WorkflowValues.Capability(attribute.Name, attribute.Version);
        if (builder.Workflows.FirstOrDefault(w => WorkflowValues.Capability(w.Name, w.Version) == capability) is { } clash)
        {
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.InvalidWorkflow, attribute.Name,
                $"Workflow {attribute.Name} version {attribute.Version} has the same capability number as {clash.Name} version {clash.Version}; rename one."));
            return;
        }

        var timeout = input.GetCustomAttribute<WorkflowTimeoutAttribute>(inherit: false)?.Timeout;
        if (timeout <= TimeSpan.Zero)
        {
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.InvalidWorkflow, attribute.Name, "[WorkflowTimeout] must be positive."));
            return;
        }

        var undoable = handler.GetCustomAttributes<CompensatesAttribute>(inherit: false).Select(a => a.StepName).ToHashSet(StringComparer.Ordinal);
        var compensates = typeof(IWorkflowCompensation<TInput>).IsAssignableFrom(handler);
        if (compensates != undoable.Count > 0)
        {
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.InvalidWorkflow, attribute.Name,
                "A handler with [Compensates] must implement IWorkflowCompensation<TInput>, and one that implements it must name its steps with [Compensates]."));
            return;
        }

        builder.Workflows.Add(new WorkflowDefinition(attribute.Name, attribute.Version, input, result, handler, invoke)
        {
            Cleanup = typeof(IWorkflowCleanup<TInput>).IsAssignableFrom(handler)
                ? static (scope, value, wf, reason, ct) =>
                    ((IWorkflowCleanup<TInput>)scope.GetRequiredService<THandler>()).OnAbandonedAsync((TInput)value, wf, reason, ct)
                : null,
            Compensate = compensates
                ? static (scope, value, target, wf, ct) =>
                    ((IWorkflowCompensation<TInput>)scope.GetRequiredService<THandler>()).CompensateAsync((TInput)value, target, wf, ct)
                : null,
            Timeout = timeout,
            Undoable = undoable,
        });

        builder.Services.TryAddScoped<THandler>();
        if (builder.Workflows.Count == 1)
        {
            builder.AddJsonTypeInfoResolver(WorkflowJobJson.Default);
            builder.AddJob<WorkflowActivation>();
            builder.AddHandler<WorkflowActivation, WorkflowActivationHandler>();
            builder.AddJob<WorkflowStartIntent>();
            builder.AddHandler<WorkflowStartIntent, WorkflowStartIntentHandler>();
            builder.Services.AddSingleton(sp => new WorkflowRegistry(builder.Workflows, sp.GetRequiredService<JobRegistry>().Profile));
            builder.Services.AddSingleton<IWorkflowClient, WorkflowClient>();
            builder.Services.AddSingleton<IWorkflowControl, WorkflowControl>();
        }
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(WorkflowActivation))]
[JsonSerializable(typeof(WorkflowStartIntent))]
[JsonSerializable(typeof(bool))]
internal sealed partial class WorkflowJobJson : JsonSerializerContext;

internal sealed class WorkflowCodec(RunwickJsonProfile profile)
{
    internal static readonly WorkflowCodec Default = new(RunwickJsonProfile.V1);

    internal JsonSerializerOptions Options => profile.Options;

    readonly Lazy<Dictionary<string, Type?>> _payloadTypes = new(() => PayloadTypes(profile.Options));

    /// <summary>Resolves a recorded step result or event type under this host's serializer profile.</summary>
    internal Type? ResolveType(string? name)
    {
        if (name is null)
        {
            return null;
        }

        return RunwickJsonProfile.ReflectionEnabled
            ? Type.GetType(name, throwOnError: false) ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, throwOnError: false))
                .FirstOrDefault(t => t is not null)
            : _payloadTypes.Value.GetValueOrDefault(name);
    }

    // Generated contexts declare their roots with [JsonSerializable(typeof(T))]. Read that metadata once,
    // without activating attributes or looking up arbitrary stored names in a trimmed host.
    static Dictionary<string, Type?> PayloadTypes(JsonSerializerOptions options)
    {
        var types = new Dictionary<string, Type?>(StringComparer.Ordinal);
        foreach (var context in options.TypeInfoResolverChain.OfType<JsonSerializerContext>())
        {
            foreach (var attribute in context.GetType().CustomAttributes)
            {
                if (attribute.AttributeType == typeof(JsonSerializableAttribute)
                    && attribute.ConstructorArguments[0].Value is Type { FullName: { } name } type)
                {
                    // Stored names omit the assembly. A collision must not bind to a different contract.
                    types[name] = types.TryGetValue(name, out var previous) && previous != type ? null : type;
                }
            }
        }

        return types;
    }

    /// <summary>Serializes into a buffer bounded by <paramref name="limit"/>, so an oversized value fails before it is all in memory.</summary>
    public byte[] Serialize(object? value, Type type, int limit, string what)
    {
        using var buffer = new BoundedBufferWriter(limit);
        var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = Options.Encoder });
        try
        {
            JsonSerializer.Serialize(writer, value, Options.GetTypeInfo(type));
            writer.Flush();
        }
        catch (BoundedBufferWriter.LimitExceededException)
        {
            writer.Reset(); // drops the pending bytes, so disposing does not flush them past the limit again
            throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"The {what} is over the limit of {limit} bytes.");
        }
        finally
        {
            writer.Dispose();
        }

        return buffer.ToArray();
    }

    public object? Deserialize(byte[] bytes, Type type) => JsonSerializer.Deserialize(bytes, Options.GetTypeInfo(type));

    public T? Deserialize<T>(byte[] bytes) => (T?)Deserialize(bytes, typeof(T));
}

internal sealed class WorkflowRegistry(IReadOnlyList<WorkflowDefinition> workflows, RunwickJsonProfile? profile = null)
{
    internal WorkflowCodec Codec { get; } = new(profile ?? RunwickJsonProfile.V1);

    public IReadOnlyList<WorkflowDefinition> All => workflows;

    public WorkflowDefinition? Find(string name, int version) => workflows.FirstOrDefault(w => w.Name == name && w.Version == version);

    /// <summary>The newest registered version for an input type: a run is pinned to it at start.</summary>
    public WorkflowDefinition? ForInput(Type input) => workflows.Where(w => w.InputType == input).MaxBy(w => w.Version);

    public bool Supports(string name, int version) => Find(name, version) is not null;

    /// <summary>The newest registered version of a workflow name (a start intent pins to it).</summary>
    public WorkflowDefinition? Newest(string name) => workflows.Where(w => w.Name == name).MaxBy(w => w.Version);

    /// <summary>
    /// An older version's input given for the newest version: its JSON must bind to the newest input type (runwick.json v1), or the call
    /// is refused, so a successor or child never runs an old version by accident and never gets an input its handler cannot read.
    /// </summary>
    object Upgrade(object input, WorkflowDefinition definition)
    {
        try
        {
            return Codec.Deserialize(Codec.Serialize(input, input.GetType(), WorkflowValues.MaxInputBytes, "workflow input"), definition.InputType)
                ?? throw new JsonException("null input");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ArgumentException(
                $"Workflow {definition.Name} version {definition.Version} takes {definition.InputType.Name}; the given {input.GetType().Name} does not bind to it.",
                nameof(input), ex);
        }
    }

    /// <summary>
    /// A new run for <paramref name="input"/> pinned to the newest registered version of its input type (a start), or with
    /// <paramref name="newestOfName"/> of its workflow name, even when an older version's input type is given (a child or continuation,
    /// 24 §9, §10). <paramref name="result"/>, when given, is the result type the caller will read: a newest version that returns
    /// another type is refused, so a parent or the original client never reads a result under the wrong contract.
    /// </summary>
    public (WorkflowDefinition Definition, NewRun Run) NewRun(object input, JobRegistry jobs, string? businessId, TimeSpan? timeout,
        IReadOnlyDictionary<string, string>? attributes = null, WorkflowDefinition? pinned = null, bool newestOfName = false, Type? result = null)
    {
        var definition = pinned ?? (ForInput(input.GetType()) is { } own ? newestOfName ? Newest(own.Name) : own : null)
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotRegistered, $"No workflow is registered for {input.GetType().Name}.");
        if (result is not null && definition.ResultType != result)
        {
            throw new ArgumentException(
                $"Workflow {definition.Name} version {definition.Version} returns {definition.ResultType.Name}, not the {result.Name} the caller reads.",
                nameof(input));
        }

        if (input.GetType() != definition.InputType)
        {
            input = pinned is null ? Upgrade(input, definition)
                : throw new ArgumentException($"Workflow {definition.Name} version {definition.Version} takes {definition.InputType.Name}.", nameof(input));
        }

        WorkflowValues.CheckAttributes(attributes);
        var runId = Guid.CreateVersion7();
        businessId ??= runId.ToString("D");
        if (!Identifiers.IsKey(businessId))
        {
            throw new ArgumentException("A business ID is 1–512 UTF-8 bytes without control characters.", nameof(businessId));
        }

        timeout ??= definition.Timeout;
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "A workflow timeout must be positive.");
        }

        var bytes = Codec.Serialize(input, definition.InputType, WorkflowValues.MaxInputBytes, "workflow input");
        var queue = jobs.ByType(typeof(WorkflowActivation))!.Queue;
        return (definition, new NewRun(runId, jobs.Application, definition.Name, definition.Version, queue,
            businessId, bytes, WorkflowValues.StartDigest(bytes, definition.Version, queue, timeout), timeout) { Attributes = attributes, TraceParent = WorkflowTelemetry.CurrentTraceParent() });
    }
}

/// <summary>Limits of 24 §2.4 (first cut, calibrated by WF22) and the runwick.json codec for durable values.</summary>
internal static class WorkflowValues
{
    /// <summary>Recorded dependencies as stored (24 §19.8): operation IDs (hex, so no commas) joined by commas; null when not recorded.</summary>
    public static string? JoinDepends(IReadOnlyList<string>? ids) => ids is null ? null : string.Join(',', ids);

    public static IReadOnlyList<string>? SplitDepends(string? text) =>
        text is null ? null : text.Length == 0 ? [] : text.Split(',');

    /// <summary>
    /// The management audit details of a workflow command (24 §17.3): the effect, generation, step, wait and new run; never a
    /// value, an input or a reason (the reason has its own audit column).
    /// </summary>
    public static System.Text.Json.Nodes.JsonObject AuditDetails(System.Text.Json.Nodes.JsonObject history, int generation)
    {
        var d = new System.Text.Json.Nodes.JsonObject { ["generation"] = generation };
        foreach (var key in (string[])["effect", "step", "newRunId", "wait"])
        {
            if (history[key] is System.Text.Json.Nodes.JsonValue v)
            {
                d[key] = v.DeepClone();
            }
        }

        return d;
    }

    public const int MaxInputBytes = 256 * 1024;
    public const int MaxResultBytes = 256 * 1024;
    public const int MaxSignalBytes = 64 * 1024;

    public const int MaxPendingSignals = 256;
    public const int MaxStepsPerRun = 10_000;
    public const int MaxParallelBodies = 32;
    public const int MaxAttributes = 16;
    public const int MaxAttributeNameBytes = 64;
    public const int MaxAttributeValueBytes = 256;
    public const int StepAttemptBudget = 3;
    public const int MaxGroupMembers = 16;
    public const int MaxChainLength = 10_000;

    /// <summary>Recorded dependencies kept per operation (24 §19.8): the most recently delivered ones, so a wide join stays bounded.</summary>
    public const int MaxDependencies = 16;

    /// <summary>A retry delay at or above this parks the run with a timer; a shorter one retries inside the activation (24 §4).</summary>
    public static readonly TimeSpan ParkedRetryDelay = TimeSpan.FromSeconds(1);

    const string IdentityDomain = "runwick.workflow-identity.v1";
    const string StepDomain = "runwick.workflow-step.v1";

    /// <summary>Checks a set of attributes against the limits (decision 13): count, name and value bytes. Never truncates.</summary>
    public static void CheckAttributes(IReadOnlyDictionary<string, string>? attributes)
    {
        if (attributes is null)
        {
            return;
        }

        if (attributes.Count > MaxAttributes)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"A run may have at most {MaxAttributes} attributes.");
        }

        foreach (var (name, value) in attributes)
        {
            CheckAttribute(name, value);
        }
    }

    public static void CheckAttribute(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        if (System.Text.Encoding.UTF8.GetByteCount(name) > MaxAttributeNameBytes || System.Text.Encoding.UTF8.GetByteCount(value) > MaxAttributeValueBytes)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded,
                $"Attribute names are at most {MaxAttributeNameBytes} bytes and values at most {MaxAttributeValueBytes} bytes.");
        }
    }

    public static byte[] Serialize(object? value, Type type, int limit, string what) =>
        WorkflowCodec.Default.Serialize(value, type, limit, what);

    public static T? Deserialize<T>(byte[] bytes) => WorkflowCodec.Default.Deserialize<T>(bytes);

    /// <summary>
    /// The digest of a serialized workflow or child input over its canonical JSON (runwick.json v1, 02 §4): property order and
    /// formatting do not change it, so equal values always compare equal (WF27).
    /// </summary>
    public static byte[] InputDigest(byte[] input)
    {
        try
        {
            return Fingerprints.Digest("runwick.workflow-input.v1", JsonPayloadScanner.Scan(input));
        }
        catch (Exception ex) when (ex is PayloadValidationException or CanonicalEncodingException)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"The input is outside the runwick.json v1 bounds: {ex.Message}");
        }
    }

    /// <summary>
    /// What an identical start must repeat (plan "Start identity"): the canonical input, the pinned version, the queue and the start
    /// policy (the effective timeout). A start under the same business ID that changes any of them is <c>workflow_start_conflict</c>.
    /// </summary>
    public static byte[] StartDigest(byte[] input, int version, string queue, TimeSpan? timeout) =>
        Fingerprints.Digest("runwick.workflow-start.v1", CanonicalValue.Object().Add("input", Convert.ToHexStringLower(InputDigest(input)))
            .Add("version", version).Add("queue", queue).Add("timeout", timeout?.Ticks ?? -1).Build());

    /// <summary>
    /// A wait's semantic digest (24 §2.4, WF27), compared on replay: one equal slice per category of its declared intent (the first
    /// 32 / n bytes of the digest of kind, category and value), so a mismatch names only the category that changed.
    /// </summary>
    public static byte[] WaitDigest(string kind, params (string Category, CanonicalValue Value)[] parts)
    {
        var size = 32 / parts.Length;
        var digest = new byte[size * parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            Fingerprints.Digest("runwick.workflow-wait.v1", CanonicalValue.Object().Add("kind", kind).Add("category", parts[i].Category)
                .Add("value", parts[i].Value).Build()).AsSpan(0, size).CopyTo(digest.AsSpan(i * size));
        }

        return digest;
    }

    /// <summary>The categories whose slices of two wait digests differ (<see cref="WaitDigest"/>), joined; the whole intent when they do not split alike.</summary>
    public static string ChangedCategories(byte[] saved, byte[] current, params string[] categories)
    {
        var size = 32 / categories.Length;
        if (saved.Length != current.Length || saved.Length != size * categories.Length)
        {
            return "declared intent";
        }

        return string.Join(" and ", categories.Where((_, i) => !saved.AsSpan(i * size, size).SequenceEqual(current.AsSpan(i * size, size))));
    }

    static CanonicalObjectBuilder Identity(string kind, string name, string? key, int occurrence) =>
        CanonicalValue.Object().Add("kind", kind).Add("name", name).Add("key", key).Add("occurrence", occurrence);

    /// <summary>Hex of the identity digest: the stable step or wait ID (24 §2.4, §5).</summary>
    public static string Id(string kind, string name, string? key, int occurrence) =>
        Convert.ToHexStringLower(Fingerprints.Digest(IdentityDomain, Identity(kind, name, key, occurrence).Build()));

    /// <summary>Keep the inline digest stable. Reusable calls also bind the input contract and canonical value.</summary>
    public static byte[] StepDigest(string kind, string name, string? key, int occurrence, string resultType,
        (string Type, string Digest)? input = null)
    {
        var intent = Identity(kind, name, key, occurrence).Add("resultType", resultType);
        if (input is { } declared)
        {
            intent.Add("inputType", declared.Type).Add("input", declared.Digest);
        }

        return Fingerprints.Digest(StepDomain, intent.Build());
    }

    /// <summary>
    /// The activation job's payload version for a workflow version (24 §10): a stable 31-bit number from the name and version, so
    /// the worker's existing capability filter reserves only activations it can run. A collision is refused at registration;
    /// one with a version this worker did not register is still caught by the claim (<c>workflow_version_unsupported</c>).
    /// </summary>
    public static int Capability(string name, int version) =>
        1 + (int)(BitConverter.ToUInt32(Fingerprints.Digest("runwick.workflow-capability.v1",
            CanonicalValue.Object().Add("name", name).Add("version", version).Build()), 0) % (int.MaxValue - 1));

    /// <summary>
    /// The stable external idempotency key of a step (24 §13.5): application, run, step and execution generation. Retries keep it; a
    /// rerun (new generation) changes it.
    /// </summary>
    public static string IdempotencyKey(string application, Guid runId, string stepId, int generation) =>
        Convert.ToHexStringLower(Fingerprints.Digest("runwick.workflow-effect.v1", CanonicalValue.Object().Add("application", application)
            .Add("run", runId.ToString("D")).Add("step", stepId).Add("generation", generation).Build()));

    /// <summary>Due instants are kept at whole milliseconds, rounded up, like job eligibility.</summary>
    public static DateTimeOffset CeilMs(DateTimeOffset value) =>
        DateTimeOffset.UnixEpoch.AddMilliseconds(Fingerprints.CeilEpochMs(value));
}
