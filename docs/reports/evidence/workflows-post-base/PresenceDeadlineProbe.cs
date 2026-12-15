using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Sqlite.Store;

namespace Runwick.Sqlite.Tests;

public sealed class PresenceDeadlineProbe(ITestOutputHelper output)
{
    [Fact]
    public async Task HeldPeerWriterDuringPresenceDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await DriverFixture.StartAsync("presence_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        var runner = c.Services.GetRequiredService<SqRunner>();
        var record = new PresenceRecord(c.WorkerInstanceId, 1, 1, "ready", Environment.ProcessId,
            "host", "build", ["default"], new Dictionary<string, int>(), c.Contracts, TimeSpan.FromSeconds(30));
        Assert.True((await c.Driver.PublishPresenceAsync(c.Application, record, ct)).Accepted);
        var holder = await f.StartPeer("holder");
        var phases = new ConcurrentQueue<double>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Runwick.Diagnostics" && instrument.Name == "runwick.store.phase")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<double>((_, ms, tags, _) =>
        {
            if (tags.Length == 2 && tags[0].Value is "PublishPresence" && tags[1].Value is "beginImmediate")
                phases.Enqueue(ms);
        });
        meter.Start();
        var held = holder.SendAsync("holdWriter", new JsonObject { ["ms"] = 8500 });
        await holder.WaitForEventAsync("writerHeld");
        var before = runner.BusyConflicts;
        var sw = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Record.ExceptionAsync(async () =>
            await c.Driver.PublishPresenceAsync(c.Application, record with { PresenceSequence = 2 }, deadline.Token));
        sw.Stop();
        output.WriteLine($"elapsed={sw.Elapsed.TotalMilliseconds:F3}ms cancelled={deadline.IsCancellationRequested} busy={runner.BusyConflicts-before} attempts={phases.Count} beginMs={string.Join(",", phases)} code={(error as StoreNotAppliedException)?.Code} inner={error?.InnerException?.GetType().Name}");
        await held;
        Assert.True((await c.Driver.PublishPresenceAsync(c.Application, record with { PresenceSequence = 3 }, ct)).Accepted);
        Assert.Equal("transient_conflict_exhausted", Assert.IsType<StoreNotAppliedException>(error).Code);
        Assert.True(deadline.IsCancellationRequested);
    }
}
