using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Runwick;
using Runwick.Dispatching;
using Runwick.Hosting;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Worker;

namespace Microsoft.Extensions.DependencyInjection;

public static class RunwickServiceCollectionExtensions
{
    /// <summary>Registers Runwick. Configuration is validated once, at host start or first dispatcher resolution.</summary>
    public static IServiceCollection AddRunwick(this IServiceCollection services, Action<RunwickBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(d => d.ServiceType == typeof(RunwickMarker)))
        {
            throw new RunwickConfigurationException([new ConfigurationError(RunwickErrorCodes.RunwickAlreadyAdded, "AddRunwick",
                "AddRunwick was called twice on one service collection.")]);
        }

        services.AddSingleton<RunwickMarker>();
        var builder = new RunwickBuilder(services);
        configure(builder);
        if (builder.Workers.Count > 1)
        {
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.DuplicateWorker, "worker", "AddWorker may be called once."));
        }

        foreach (var provider in builder.StoreProviders.Take(1))
        {
            provider.Register(services);
        }

        if (builder.Workflows.Count > 0 && builder.StoreProviders.Count > 0 && !services.Any(d => d.ServiceType == typeof(global::Runwick.Workflows.IWorkflowStore)))
        {
            builder.EarlyErrors.Add(new ConfigurationError(RunwickErrorCodes.WorkflowsUnsupported, "workflows",
                $"Workflows are not supported by this store yet ({builder.StoreProviders[0].Name}); use PostgreSQL."));
        }

        foreach (var (_, handler) in builder.Handlers)
        {
            services.TryAddScoped(handler);
        }

        foreach (var middleware in builder.GlobalMiddleware.Concat(builder.MiddlewareAliases.Values.SelectMany(t => t)).Distinct())
        {
            services.TryAddScoped(middleware);
        }

        var isWorker = builder.Workers.Count > 0;
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(builder);
        services.AddSingleton(sp =>
        {
            var compiler = new RegistryCompiler(builder, isWorker);
            return compiler.Compile() ?? throw new RunwickConfigurationException(compiler.Errors);
        });
        services.AddSingleton<IRunwickJobRegistry>(sp => sp.GetRequiredService<JobRegistry>());
        services.AddSingleton(sp =>
        {
            var options = new ProducerOptions();
            foreach (var action in builder.ProducerConfiguration)
            {
                action(options);
            }

            if (options.MaxConcurrentCalls < 1)
            {
                throw new InvalidOperationException("ProducerOptions.MaxConcurrentCalls must be at least 1 (06 V-16).");
            }

            return options;
        });
        services.AddSingleton(sp => new RunwickRuntime(
            sp.GetRequiredService<JobRegistry>(),
            sp.GetRequiredService<IRunwickStore>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<RunwickRuntime>>() ?? NullLogger<RunwickRuntime>.Instance));
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<ProducerOptions>();
            return new LocalAdmission(o.MaxConcurrentCalls, o.MaxWaitingOperations, o.AdmissionWait, sp.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton(sp => new DispatchPreparer(
            sp.GetRequiredService<JobRegistry>(), sp.GetRequiredService<ProducerOptions>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<JobDispatcher>();
        services.AddSingleton<IJobDispatcher>(sp => sp.GetRequiredService<JobDispatcher>());
        services.AddSingleton<IPreparedJobDispatcher>(sp => sp.GetRequiredService<JobDispatcher>());

        // Preview control services (08 §10): resolvable in every role; they need a store with controls.
        services.AddSingleton(sp => new global::Runwick.Management.ControlService(
            sp.GetRequiredService<RunwickRuntime>(), sp.GetService<IJobControlStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<global::Runwick.Management.IJobControl>(sp => sp.GetRequiredService<global::Runwick.Management.ControlService>());
        services.AddSingleton<global::Runwick.Management.IQueueControl>(sp => sp.GetRequiredService<global::Runwick.Management.ControlService>());
        services.AddSingleton<global::Runwick.Management.ICapacityControl>(sp => sp.GetRequiredService<global::Runwick.Management.ControlService>());
        services.AddSingleton(sp => new global::Runwick.Management.ScheduleControlService(
            sp.GetRequiredService<RunwickRuntime>(), sp.GetService<IScheduleStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<global::Runwick.Management.IScheduleControl>(sp => sp.GetRequiredService<global::Runwick.Management.ScheduleControlService>());

        // Management session (16): transport-free; a host adds HTTP with Runwick.AspNetCore.
        services.TryAddSingleton(new global::Runwick.Management.ManagementOptions());
        services.TryAddSingleton<global::Runwick.Management.IManagementCursorProtector>(sp =>
            new global::Runwick.Management.HmacCursorProtector(sp.GetRequiredService<global::Runwick.Management.ManagementOptions>().CursorKey));
        services.AddSingleton<global::Runwick.Management.IManagementSession>(sp => new global::Runwick.Management.MeteredManagementSession(
            new global::Runwick.Management.ManagementSession(
            sp.GetRequiredService<RunwickRuntime>(), builder, sp.GetService<IManagementQueryStore>(),
            sp.GetRequiredService<global::Runwick.Management.ControlService>(), sp.GetRequiredService<global::Runwick.Management.ScheduleControlService>(),
            new global::Runwick.Management.ManagementCursors(sp.GetRequiredService<global::Runwick.Management.IManagementCursorProtector>(),
                sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<global::Runwick.Management.ManagementOptions>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<DispatchPreparer>(), sp.GetRequiredService<LocalAdmission>(), sp.GetRequiredService<RunwickHealthService>()), sp.GetRequiredService<RunwickRuntime>().Logger));

        // Telemetry and health (18): options validated here, applied at host start.
        builder.TelemetryOptions.Validate();
        services.AddSingleton(builder.TelemetryOptions);
        services.AddSingleton(sp => new RunwickHealthService(sp, sp.GetRequiredService<RunwickRuntime>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IRunwickHealth>(sp => sp.GetRequiredService<RunwickHealthService>());
        services.AddSingleton<IRunwickComponent>(sp => sp.GetRequiredService<RunwickHealthService>());
        if (builder.TelemetryOptions.CollectApplicationMetrics)
        {
            services.AddSingleton<IRunwickComponent>(sp => new global::Runwick.Telemetry.ApplicationMetricsCollector(sp.GetRequiredService<RunwickRuntime>(),
                builder.TelemetryOptions, sp.GetRequiredService<TimeProvider>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger("Runwick.Telemetry") ?? NullLogger.Instance));
        }

        if (isWorker)
        {
            // Worker settings validate with the registry (06 §3); the engine starts after the handshake.
            services.AddSingleton(sp => WorkerSettings.Validate(builder.Workers[0], sp.GetRequiredService<JobRegistry>().Queues));
            services.AddSingleton(sp => new WorkerEngine(
                sp.GetRequiredService<RunwickRuntime>(),
                sp.GetRequiredService<WorkerSettings>(),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<ILogger<WorkerEngine>>() ?? NullLogger<WorkerEngine>.Instance,
                sp.GetService<IHostApplicationLifetime>(),
                builder.Workflows.Count > 0 ? sp.GetService<global::Runwick.Workflows.IWorkflowStore>() : null));
            services.AddSingleton<IRunwickComponent>(sp => sp.GetRequiredService<WorkerEngine>());
            services.AddScoped<JobContextHolder>();
            services.AddScoped<IJobContext>(sp => sp.GetRequiredService<JobContextHolder>().Context
                ?? throw new InvalidOperationException("IJobContext is available only inside a job execution scope."));
        }

        services.AddHostedService<RunwickHostedService>();
        return services;
    }

    sealed class RunwickMarker;
}
