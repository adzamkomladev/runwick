using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Dispatching;
using Runwick.Hosting;
using Runwick.Postgres.Store;
using Runwick.Protocol;
using Runwick.Registration;

namespace Runwick.Workloads;

internal static partial class Stage2Mode
{
    static async Task<int> AcceptanceAsync(Args a)
    {
        var store = a.Str("store");
        var fastPath = a.Str("fast-path");
        if (store is not ("sqlite" or "postgres" or "redis") ||
            (fastPath != "off" && !(store == "postgres" && fastPath is ("pg-no-group" or "pg-four-slots") && !a.Has("no-pg-group"))))
        {
            throw new ArgumentException($"Unsupported acceptance configuration: {store}/{fastPath}.");
        }

        var bulk = a.OptStr("part") != "concurrent";
        var callers = a.Int("callers", 1);
        var batch = bulk ? a.Int("batch", 100) : 1;
        var ops = bulk ? a.Int("batch-n", store == "postgres" ? 15 : 30) : a.Int("n", store == "redis" ? 12000 : 3000);
        var payload = a.Int("payload", 1024);
        var mixedPayload = a.Has("mixed-payload");
        if (mixedPayload && !bulk)
        {
            throw new ArgumentException("--mixed-payload requires dispatch.");
        }
        var slots = a.Int("producer-calls", callers);
        if (fastPath == "pg-four-slots" && slots != 8)
        {
            throw new ArgumentException("pg-four-slots requires an eight-slot control (--producer-calls 8).");
        }
        var effectiveSlots = fastPath == "pg-four-slots" ? 4 : slots;
        var renewEveryMs = a.Int("renew-every-ms", 0);
        if (renewEveryMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(a), "Renewal interval cannot be negative.");
        }
        if (ops < 1 || callers < 1 || batch < 1 || slots < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(a), "Callers, slots, batch size and operations must be positive.");
        }

        await using var setup = await BuildAsync(new Args([.. a.Raw, "--producer-calls", effectiveSlots.ToString()]), store).ConfigureAwait(false);
        var dispatcher = setup.Provider.GetRequiredService<JobDispatcher>();
        var queries = setup.Provider.GetRequiredService<IManagementQueryStore>();
        var driver = setup.Provider.GetRequiredService<IRunwickStore>();
        var pg = driver as PgStore;
        await setup.Provider.GetRequiredService<RunwickRuntime>().EnsureReadyAsync(CancellationToken.None).ConfigureAwait(false);
        long seq = 0;
        LoadJob Job()
        {
            var id = Interlocked.Increment(ref seq);
            return LoadJob.Create(id, mixedPayload && id % 5 == 0 ? 65536 : payload);
        }
        List<BatchDispatchItem> Items() => [.. Enumerable.Range(0, batch).Select(_ => new BatchDispatchItem(Job()))];
        for (var i = 0; i < 20; i++)
        {
            if (bulk) { await dispatcher.DispatchManyAsync(Items()).ConfigureAwait(false); }
            else { await dispatcher.DispatchAsync(Job()).ConfigureAwait(false); }
        }

        var renewal = renewEveryMs == 0 ? null : await PrepareRenewalAsync(driver,
            setup.Provider.GetRequiredService<JobRegistry>()).ConfigureAwait(false);
        var singles = new DispatchReceipt?[ops];
        var batches = new BatchDispatchReceipt?[ops];
        var failures = new string?[ops];
        var latency = new double[ops];
        var next = -1;
        var groups = pg?.DispatchGroups ?? 0;
        var grouped = pg?.GroupedDispatches ?? 0;
        var fallbacks = pg?.GroupFallbacks ?? 0;
        var before = setup.Counters is null ? null : await setup.Counters().ConfigureAwait(false);
        var cgroup = a.OptStr("container") is { } container ? CgroupCpuFile(container) : null;
        var cpu = cgroup is null ? 0 : ReadCgroupUsec(cgroup);
        var renewLatencies = new LatencyReservoir();
        using var stopRenewal = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var renewTask = renewal is null ? Task.CompletedTask :
            MeasureRenewalAsync(renewal, renewEveryMs, renewLatencies, stopRenewal.Token);
        await Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Task.Run(async () =>
        {
            for (var i = Interlocked.Increment(ref next); i < ops; i = Interlocked.Increment(ref next))
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    if (bulk) { batches[i] = await dispatcher.DispatchManyAsync(Items()).ConfigureAwait(false); }
                    else { singles[i] = await dispatcher.DispatchAsync(Job()).ConfigureAwait(false); }
                }
                catch (Exception ex)
                {
                    failures[i] = ex.GetType().Name;
                }
                latency[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        }))).ConfigureAwait(false);
        clock.Stop();
        var storeCpuMs = cgroup is null ? (double?)null : (ReadCgroupUsec(cgroup) - cpu) / 1000.0;
        stopRenewal.Cancel();
        string? renewalError = null;
        try
        {
            await renewTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            renewalError = ex.Message;
        }
        var after = setup.Counters is null ? null : await setup.Counters().ConfigureAwait(false);

        int receipts = 0, matched = 0;
        var ids = new HashSet<JobId>();
        async Task CountJobAsync(DispatchReceipt? receipt)
        {
            if (receipt?.Disposition == DispatchDisposition.Created && ids.Add(receipt.JobId) &&
                (await queries.GetJobAsync("bench", receipt.JobId.Value, CancellationToken.None).ConfigureAwait(false)).Value is not null)
            {
                matched++;
            }
        }

        foreach (var single in singles.OfType<DispatchReceipt>())
        {
            var resolved = await dispatcher.ResolveAsync(single.OperationId).ConfigureAwait(false);
            if (resolved.Receipt == single) { receipts++; }
            await CountJobAsync(single).ConfigureAwait(false);
        }

        foreach (var result in batches.OfType<BatchDispatchReceipt>())
        {
            var resolved = (await dispatcher.ResolveAsync(result.OperationId).ConfigureAwait(false)).BatchReceipt;
            if (resolved is not null && resolved.OperationId == result.OperationId &&
                resolved.ConfirmedAcknowledgementProfile == result.ConfirmedAcknowledgementProfile &&
                result.Items.Count == batch && result.Items.SequenceEqual(resolved.Items))
            {
                receipts++;
            }
            foreach (var item in result.Items) { await CountJobAsync(item.Receipt).ConfigureAwait(false); }
        }

        var expected = checked(ops * batch);
        var errors = failures.OfType<string>().GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        Array.Sort(latency);
        double Percentile(double p) => latency[(int)Math.Ceiling(p * ops) - 1];
        var resultJson = new JsonObject
        {
            ["store"] = store, ["fastPath"] = fastPath, ["callers"] = callers, ["batchItems"] = batch,
            ["producerCalls"] = slots, ["effectiveProducerCalls"] = effectiveSlots, ["payloadBytes"] = payload, ["mixedPayload"] = mixedPayload, ["jobs"] = expected, ["confirmed"] = matched,
            ["uniqueJobIds"] = ids.Count, ["expectedReceipts"] = ops, ["confirmedReceipts"] = receipts,
            ["jobsPerSec"] = matched / clock.Elapsed.TotalSeconds, ["p95Ms"] = Percentile(0.95), ["p99Ms"] = Percentile(0.99),
            ["storeCpuMsPerJob"] = storeCpuMs / expected, ["dispatchGroups"] = (pg?.DispatchGroups ?? 0) - groups,
            ["groupedDispatches"] = (pg?.GroupedDispatches ?? 0) - grouped, ["groupFallbacks"] = (pg?.GroupFallbacks ?? 0) - fallbacks,
            ["failures"] = System.Text.Json.JsonSerializer.SerializeToNode(errors),
            ["renewEveryMs"] = renewEveryMs, ["renewals"] = renewLatencies.Count, ["renewalError"] = renewalError,
            ["renewP99Ms"] = renewLatencies.Count == 0 ? null : renewLatencies.Quantile(0.99),
        };
        if (before is not null && after is not null)
        {
            foreach (var key in new[] { "commandCalls", "cpuSeconds", "walBytes" })
            {
                if (before[key] is not null && after[key] is not null)
                {
                    resultJson[key + "PerJob"] = ((double?)after[key] - (double?)before[key]) / expected;
                }
            }
        }

        var json = resultJson.ToJsonString(Json.Indented);
        if (a.OptStr("out") is { } file) { await File.WriteAllTextAsync(file, json).ConfigureAwait(false); }
        else { Console.WriteLine(json); }
        return matched == expected && receipts == ops && errors.Count == 0 &&
            (renewal is null || (renewalError is null && renewLatencies.Count > 0)) ? 0 : 1;
    }

    static async Task<Func<Task>> PrepareRenewalAsync(IRunwickStore driver, JobRegistry registry)
    {
        var contracts = registry.Capabilities.Select(c =>
            new JobContract(c.Name, c.PayloadVersion, c.SerializerProfileId, c.SerializerProfileVersion)).ToArray();
        var leaseDuration = TimeSpan.FromMinutes(2);
        StoreCommand<T> Command<T>(T body) => new(registry.Application, Guid.CreateVersion7(),
            DateTimeOffset.UtcNow.AddSeconds(15), body);
        var claimed = await ((IReserveAndBeginStore)driver).ReserveAndBeginAsync(Command(new ReserveAndBeginRequest(
            Guid.CreateVersion7(), LoadRegistration.Queue, "medium", contracts, null, leaseDuration, 1)), CancellationToken.None).ConfigureAwait(false);
        var lease = claimed.Value?.Outcomes.SingleOrDefault()?.Begun?.Lease.Handle ??
            throw new InvalidOperationException("Could not claim the job for renewal traffic.");
        return async () =>
        {
            var reply = await driver.RenewAsync(Command(new RenewRequest(lease, leaseDuration)), CancellationToken.None).ConfigureAwait(false);
            if (reply is not { Status: StoreStatus.Applied, Value: { } renewed })
            {
                throw new InvalidOperationException($"Renewal failed: {reply.Status}");
            }
            lease = renewed.Lease.Handle;
        };
    }

    static async Task MeasureRenewalAsync(Func<Task> renew, int intervalMs, LatencyReservoir latencies, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                var started = Stopwatch.GetTimestamp();
                await renew().ConfigureAwait(false);
                if (!stop.IsCancellationRequested)
                {
                    latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

}
