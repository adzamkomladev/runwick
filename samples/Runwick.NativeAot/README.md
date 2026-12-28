# Native AOT jobs, workflows and outboxes

On Linux x64 with the repository's .NET SDK, Clang and zlib development headers, run this from the repository root.

```bash
bash eng/smoke-nativeaot.sh
```

The script publishes a native executable to `artifacts/nativeaot/app` and runs it against a temporary SQLite file. Keep the bundled SQLite shared library beside the executable. To also exercise PostgreSQL or Redis, set `RUNWICK_AOT_POSTGRES` or `RUNWICK_AOT_REDIS` to a connection string for a **disposable test store** before running the script. The sample migrates each configured store and leaves its job records there. CI uses PostgreSQL 18 and Redis 8.2.

The executable checks that dynamic code is disabled, sends a job with a unique ID and waits up to 30 seconds for the handler to receive the same payload. See [Program.cs](Program.cs) for the complete registration.

## Using this in your host

1. Set `<PublishAot>true</PublishAot>` in your .NET 10 application. Reference Runwick and your chosen store.
2. Build your C# contracts and handlers with the Runwick.Contracts package. It generates JSON metadata for jobs, workflows and historical payloads used in `Upgrade` calls. Enum values use strict string encoding.
3. Register jobs and handlers explicitly with `AddJob<TJob>()` and `AddHandler<TJob, THandler>()`, or scan their assemblies. Publish with `dotnet publish -c Release -r linux-x64` and test the published executable.

## Assembly scanning

The sample scans a separate contracts library and the worker assembly.

```csharp
r.AddJobsFromAssemblyContaining<SendWelcomeEmail>();
r.AddHandlersFromAssemblyContaining<GreetingHandler>();
```

The C# generator ships with the Runwick.Contracts NuGet package and runs when each assembly is compiled. Rebuild every assembly you scan with this package version. For project references in this repository, import [ProjectReference.props](../../eng/Runwick.Generators/ProjectReference.props) in each scanned project as the sample does.

The job scan includes concrete classes and records with `[JobName]`. The handler scan includes inherited handler interfaces and registers each handled job. Abstract and open generic classes are skipped. The generated code needs access to the types from within their assembly. Use explicit registrations for private nested or file-local types, types emitted by other generators, and libraries built without the generator.

## Workflows

Register the input and handler together. Runwick reads the result type from the matching handler interface. You can also specify it explicitly with `AddWorkflow<SendGreeting, Delivery, GreetingWorkflow>()`.

```csharp
r.AddWorkflow<SendGreeting, GreetingWorkflow>();
```

The build finds `SendGreeting` and `Delivery` from the workflow contracts, `PreparedGreeting` from the step lambda and `Approval` from the event calls. Runwick supplies metadata for its activation and start-intent jobs. The registry checks workflow input and result metadata at startup. Step and event types are resolved when used.

## Standalone start intents

`WorkflowStartIntent.For` reads the generated metadata from the input's assembly. The sample creates an intent before building the host and checks that the nested language enum is written as `"French"`.

```csharp
[WorkflowName("sample.send")]
internal sealed record SendGreeting(Greeting Greeting) : IWorkflow<Delivery>;
```

```csharp
var intent = WorkflowStartIntent.For(new SendGreeting(job), job.Id.ToString("D"));
await dispatcher.DispatchAsync(intent);
```

The sample checks the business ID after dispatch, signals approval and verifies that the saved step body ran once. It starts another run with `IWorkflowClient.StartAsync`, cancels it and checks that cleanup completed.

## Transactional outbox

[NativeOutbox.cs](NativeOutbox.cs) installs the source schema, registers the relay and stages a job and a workflow start intent in the same transaction. The smoke test rolls back a stage, reuses its message ID, checks duplicate detection, commits both messages and waits for both delivery marks. The worker verifies the decoded job and completes the workflow.

By default the source and destination are separate temporary SQLite files. With `RUNWICK_AOT_POSTGRES` set, the script tests both SQLite and PostgreSQL sources against each configured destination. With both connection strings set, this covers six combinations.

## Supplying metadata explicitly

Runwick generates metadata by default for C# libraries, Native AOT apps and apps with JSON reflection disabled. You can override this with `<RunwickGenerateJson>true</RunwickGenerateJson>` or `false` in the project file. The build writes `Runwick.PayloadJson.g.cs` to the intermediate output directory for the SDK's System.Text.Json generator.

For types the build cannot see, such as a step result hidden behind a generic helper, register a metadata-mode context with `r.AddJsonTypeInfoResolver(JobJson.Default)` and add `r.AddJsonEnum<TEnum>()` for each enum. Explicit resolvers take precedence. For standalone start intents, put `[WorkflowJson<JobJson>]` and `[WorkflowJsonEnum<TEnum>]` on the workflow input. The context needs a public parameterless constructor.

When an operator supplies a step result or signal through the management API, Runwick looks up its recorded type name. Automatically generated contexts include this lookup. If you manage metadata manually, implement `IRunwickJsonTypes` on your registered context and list the step and signal types in `PayloadTypes`.

```csharp
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PreparedGreeting))]
[JsonSerializable(typeof(Approval))]
internal partial class OperatorJson : JsonSerializerContext, IRunwickJsonTypes
{
    IReadOnlyList<Type> IRunwickJsonTypes.PayloadTypes { get; } =
        [typeof(PreparedGreeting), typeof(Approval)];
}
```

The native tests target .NET 10 on Linux x64. Test your own published application with its actual dependencies and configuration.
