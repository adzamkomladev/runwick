using System.Security.Cryptography;
using System.Text;
using Runwick.Harness.Engine;
using Runwick.Workflows;

namespace Runwick.Harness.Workflows;

/// <summary>
/// The order of the recovery drill (test plan "Two end-to-end drills", WF05): charge at a fake external service, then (full drill)
/// wait for an approval, two keyed shipments (b fails its first try), a queued receipt job as a child, and a final ship call.
/// <see cref="Probe"/> sends the calls to the non-idempotent probe instead of the idempotent service.
/// </summary>
[WorkflowName("drill.order")]
public sealed record DrillOrder(string OrderId, bool Probe = false, bool Full = false, bool CorrelateApproval = false) : IWorkflow<string>;

/// <summary>
/// Per-process drill settings. <see cref="KillAt"/> names the handler point where this process stops for good (it reports the point
/// through <see cref="Report"/>, then blocks; the fixture kills it). Store points (after a checkpoint, during settlement) are armed on
/// the fault injector instead (<see cref="Faults.WorkflowStoreFaults"/>).
/// </summary>
public sealed class DrillOptions
{
    public required string Directory { get; init; }

    public string? KillAt { get; init; }

    public Action<string>? Report { get; init; }

    public const string BeforeBody = "before-body", AfterEffectBeforeCheckpoint = "after-effect-before-checkpoint", BeforeNextStep = "before-next-step";
    public const string AfterRefund = "after-refund-before-checkpoint";
}

/// <summary>
/// A fake external service shared by processes through a directory: an append-only invocation log (one line per call, with its
/// idempotency key) and an effects ledger. The idempotent service makes one effect per key (a second call returns the first effect);
/// the probe makes an effect per call, so a repeated call is a repeated effect.
/// </summary>
public static class FakeService
{
    static readonly object Gate = new();

    public static string Call(string directory, string operation, string key, bool probe)
    {
        lock (Gate)
        {
            System.IO.Directory.CreateDirectory(Path.Combine(directory, "effects"));
            File.AppendAllText(Path.Combine(directory, "invocations.log"), operation + "|" + key + "\n");
            var effect = operation + "-" + Guid.NewGuid().ToString("N")[..8];
            if (probe)
            {
                File.AppendAllText(Path.Combine(directory, "probe.log"), operation + "|" + key + "|" + effect + "\n");
                return effect;
            }

            var path = Path.Combine(directory, "effects", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operation + "|" + key))));
            try
            {
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                file.Write(Encoding.UTF8.GetBytes(operation + "|" + key + "|" + effect));
                file.Flush(flushToDisk: true);
                return effect;
            }
            catch (IOException) when (File.Exists(path))
            {
                return File.ReadAllText(path).Split('|')[2];
            }
        }
    }

    /// <summary>Invocation log lines (<c>operation|key</c>).</summary>
    public static List<string> Invocations(string directory) => Lines(Path.Combine(directory, "invocations.log"));

    /// <summary>Idempotent effects (<c>operation|key|effect</c>), one per key.</summary>
    public static List<string> Effects(string directory) =>
        System.IO.Directory.Exists(Path.Combine(directory, "effects"))
            ? [.. System.IO.Directory.GetFiles(Path.Combine(directory, "effects")).Select(File.ReadAllText).Order(StringComparer.Ordinal)]
            : [];

    /// <summary>Probe effects (<c>operation|key|effect</c>), one per call.</summary>
    public static List<string> ProbeEffects(string directory) => Lines(Path.Combine(directory, "probe.log"));

    static List<string> Lines(string path) => File.Exists(path) ? [.. File.ReadAllLines(path).Where(l => l.Length > 0)] : [];
}

internal sealed class DrillOrderHandler(DrillOptions options) : IWorkflowHandler<DrillOrder, string>
{
    async Task Point(string point)
    {
        if (options.KillAt == point)
        {
            options.Report?.Invoke(point);
            await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None).ConfigureAwait(false); // the fixture kills this process here
        }
    }

    public async Task<string> RunAsync(DrillOrder input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await Point(DrillOptions.BeforeBody).ConfigureAwait(false);
        var charge = await wf.StepAsync("charge", async s =>
        {
            var effect = FakeService.Call(options.Directory, "charge", s.IdempotencyKey, input.Probe);
            await Point(DrillOptions.AfterEffectBeforeCheckpoint).ConfigureAwait(false);
            return effect;
        }).ConfigureAwait(false);
        await Point(DrillOptions.BeforeNextStep).ConfigureAwait(false);
        var approval = "none";
        if (input.Full)
        {
            approval = (await wf.WaitForEventAsync<string>("approval", correlationId: input.CorrelateApproval ? charge : null).ConfigureAwait(false)).Value!;
            var shipments = await Task.WhenAll(
                wf.StepAsync("shipment", s => Task.FromResult(FakeService.Call(options.Directory, "shipment", s.IdempotencyKey, input.Probe)), key: "a"),
                wf.StepAsync("shipment", s => s.Attempt == 1
                    ? throw new InvalidOperationException("carrier busy") // the first try is refused before any effect; the retry ships
                    : Task.FromResult(FakeService.Call(options.Directory, "shipment", s.IdempotencyKey, input.Probe)), key: "b")).ConfigureAwait(false);
            await wf.RunJobAsync("receipt", new WorkJob("receipt-" + input.OrderId)).ConfigureAwait(false);
            approval += "+" + string.Join("+", shipments);
        }

        var ship = await wf.StepAsync("ship", s => Task.FromResult(FakeService.Call(options.Directory, "ship", s.IdempotencyKey, input.Probe)))
            .ConfigureAwait(false);
        return charge + ":" + approval + ":" + ship;
    }
}

[WorkflowName("drill.refund")]
public sealed record RefundOrder(string OrderId) : IWorkflow<string>;

[Compensates("charge")]
internal sealed class RefundOrderHandler(DrillOptions options) : IWorkflowHandler<RefundOrder, string>, IWorkflowCompensation<RefundOrder>
{
    public Task<string> RunAsync(RefundOrder input, IWorkflowContext wf, CancellationToken cancellationToken) =>
        wf.StepAsync("charge", s => Task.FromResult(FakeService.Call(options.Directory, "charge", s.IdempotencyKey, false)));

    public async Task CompensateAsync(RefundOrder input, CompensationTarget target, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await wf.StepAsync("refund", async () =>
        {
            var refund = FakeService.Call(options.Directory, "refund", target.IdempotencyKey, false);
            if (options.KillAt == DrillOptions.AfterRefund)
            {
                options.Report?.Invoke(DrillOptions.AfterRefund);
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None).ConfigureAwait(false);
            }

            return refund;
        }).ConfigureAwait(false);
    }
}

/// <summary>Hosts of the drill workflow: one execution slot, the workflow store behind the fault injector (test code only).</summary>
internal static class DrillHosts
{
    public static WorkerHost Create(string connectionString, string application, Protocol.IFaultInjector faults, DrillOptions options,
        int maxExecutions = 5, Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? services = null) =>
        WorkerHost.Create(connectionString, application, faults, 1,
            services: s =>
            {
                Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(s, options);
                services?.Invoke(s);
            },
            configure: r => r.AddWorkflow<DrillOrder, DrillOrderHandler>().AddWorkflow<RefundOrder, RefundOrderHandler>().ConfigureJob<WorkflowActivation>()
                .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(maxExecutions),
            overrides: Faults.WorkflowStoreFaults.Install);
}
