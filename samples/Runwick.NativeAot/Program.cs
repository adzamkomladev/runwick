using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Runwick;
using Runwick.Postgres.Migrations;
using Runwick.Samples.Contracts;

if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
{
    throw new InvalidOperationException("Run the published native executable.");
}

var directory = Directory.CreateTempSubdirectory();
try
{
    var connection = $"Data Source={directory.FullName}/jobs.db;Pooling=False";
    Action<RunwickBuilder> configure;
    var postgresSource = args is [_, "postgres"];
    switch (postgresSource ? args[..1] : args)
    {
        case ["postgres"]:
            connection = Environment.GetEnvironmentVariable("RUNWICK_AOT_POSTGRES") ?? throw new InvalidOperationException("Set RUNWICK_AOT_POSTGRES.");
            await RunwickPostgresMigrations.MigrateAsync(connection);
            configure = r => r.UsePostgres(connection);
            break;
        case ["redis"]:
            connection = Environment.GetEnvironmentVariable("RUNWICK_AOT_REDIS") ?? throw new InvalidOperationException("Set RUNWICK_AOT_REDIS.");
            await RunwickRedisMigrations.MigrateAsync(connection);
            configure = r => r.UseRedis(connection);
            break;
        case ["sqlite"]:
        case []:
            await RunwickSqliteMigrations.MigrateAsync(connection);
            configure = r => r.UseSqlite(connection);
            break;
        default:
            throw new ArgumentException("Expected postgres, redis or no arguments.");
    }

    var job = new Greeting(Guid.NewGuid(), "Bonjour", Language.French);
    var intent = WorkflowStartIntent.For(new SendGreeting(job), job.Id.ToString("D"));
    if (intent.Input.GetProperty("greeting").GetProperty("language").GetString() != "French")
    {
        throw new InvalidOperationException("The standalone intent changed the enum encoding.");
    }

    var builder = Host.CreateApplicationBuilder();
    var received = Channel.CreateUnbounded<Greeting>();
    builder.Services.AddSingleton(received);
    builder.Services.AddSingleton<StepCounter>();
    builder.Services.AddRunwick(r =>
    {
        configure(r.Application("native-example"));
        r.AddJobsFromAssemblyContaining<SendWelcomeEmail>();
        r.ConfigureJob<SendWelcomeEmail>()
            .Upgrade<SendWelcomeEmailV1, SendWelcomeEmail>(1, 2, v1 => new SendWelcomeEmail(v1.UserId, "en"));
        r.AddHandlersFromAssemblyContaining<GreetingHandler>();
        r.AddWorkflow<SendGreeting, GreetingWorkflow>();
        r.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1)));
    });

    var source = await NativeOutbox.InstallAsync(builder.Services, directory, postgresSource);
    using var host = builder.Build();
    await host.StartAsync();
    try
    {
        var registry = host.Services.GetRequiredService<IRunwickJobRegistry>();
        if (registry.Get<SendWelcomeEmail>().HandlerType is not null || registry.Get<HarnessWork>().HandlerType is not null
            || registry.Jobs.Any(j => j.PayloadType == typeof(BuildReport)))
        {
            throw new InvalidOperationException("The generated contract scan returned the wrong jobs.");
        }

        await host.Services.GetRequiredService<IJobDispatcher>().DispatchAsync(job);
        if (await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)) != job)
        {
            throw new InvalidOperationException("The job changed in transit.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var workflows = host.Services.GetRequiredService<IWorkflowClient>();
        async Task WaitUntilParkedAsync(WorkflowRunId id)
        {
            while ((await workflows.GetAsync(id, ct))?.State != "waiting")
            {
                await Task.Delay(25, ct);
            }
        }

        var staged = job with { Id = Guid.NewGuid() };
        await source.StageAsync(host.Services, staged, intent, ct);
        if (await received.Reader.ReadAsync(ct) != staged)
        {
            throw new InvalidOperationException("The outbox job changed in transit.");
        }

        var steps = host.Services.GetRequiredService<StepCounter>();
        var run = await steps.Prepared.Task.WaitAsync(ct);
        await WaitUntilParkedAsync(run);
        if ((await workflows.GetAsync(run, ct))?.BusinessId != intent.BusinessId)
        {
            throw new InvalidOperationException("The start intent lost its business ID.");
        }

        await workflows.SignalAsync(run, "approve", new Approval(42), "approval-1", ct: ct);
        var outcome = await workflows.WaitForResultAsync<Delivery>(run, ct);
        if (outcome.Status != WorkflowOutcomeStatus.Completed || outcome.Value != new Delivery(job.Id, 42)
            || steps.Count != 1)
        {
            throw new InvalidOperationException($"Workflow replay failed. {outcome.Error}");
        }

        var cancelled = (await workflows.StartAsync(new SendGreeting(job with { Id = Guid.NewGuid() }), ct: ct)).RunId;
        await WaitUntilParkedAsync(cancelled);
        await workflows.CancelAsync(cancelled, ct);
        var stopped = await workflows.WaitForResultAsync<Delivery>(cancelled, ct);
        if (stopped.Status != WorkflowOutcomeStatus.Cancelled || (await workflows.GetAsync(cancelled, ct))?.CleanupState != "completed")
        {
            throw new InvalidOperationException($"Workflow cleanup failed. {stopped.Error}");
        }
    }
    finally
    {
        await host.StopAsync();
    }
}
finally
{
    directory.Delete(recursive: true);
}

[JobName("sample.greeting")]
internal sealed record Greeting(Guid Id, string Message, Language Language) : IQueueJob;

internal enum Language { English, French }

internal sealed class GreetingHandler(Channel<Greeting> received) : IJobHandler<Greeting>
{
    public Task HandleAsync(Greeting job, CancellationToken cancellationToken)
    {
        received.Writer.TryWrite(job);
        return Task.CompletedTask;
    }
}

[WorkflowName("sample.send")]
internal sealed record SendGreeting(Greeting Greeting) : IWorkflow<Delivery>;

internal sealed record Approval(int Number);

internal sealed record PreparedGreeting(Guid Id);

internal readonly record struct Delivery(Guid Id, int ApprovalNumber);

internal sealed class StepCounter
{
    public int Count { get; private set; }

    public TaskCompletionSource<WorkflowRunId> Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<PreparedGreeting> PrepareAsync(Guid id, WorkflowRunId run)
    {
        Count++;
        Prepared.TrySetResult(run);
        return Task.FromResult(new PreparedGreeting(id));
    }
}

internal sealed class GreetingWorkflow(StepCounter steps) : IWorkflowHandler<SendGreeting, Delivery>, IWorkflowCleanup<SendGreeting>
{
    public Task OnAbandonedAsync(SendGreeting input, IWorkflowContext wf, AbandonReason reason, CancellationToken cancellationToken) =>
        wf.StepAsync("release", () => Task.CompletedTask);

    public async Task<Delivery> RunAsync(SendGreeting input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var prepared = await wf.StepAsync("prepare", () => steps.PrepareAsync(input.Greeting.Id, wf.RunId));
        var approval = await wf.WaitForEventAsync<Approval>("approve");
        return new Delivery(prepared.Id, approval.Value!.Number);
    }
}
