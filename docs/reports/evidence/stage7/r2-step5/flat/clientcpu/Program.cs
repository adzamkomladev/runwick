using System.Diagnostics;
using Runwick.Protocol;
using Runwick.Redis.Store;
using Runwick.Serialization;
using StackExchange.Redis;

// Client CPU and allocation to build the item arguments of one 100-item DispatchMany: the old JSON object per item vs the flat values.
var items = Enumerable.Range(0, 100).Select(_ => new DispatchItem(
    new DispatchIntent("Runwick.Workloads.LoadJob", 1, "runwick.json.v1", 1, new byte[1024], "default", "medium", null, [], [], null, null, null,
        new Dictionary<string, string>(), new Dictionary<string, string>(), ExecutionPolicy.Default, Guid.CreateVersion7()),
    [], new DispatchDigests(new byte[32], new byte[32], new byte[32]))).ToList();

void Old(List<RedisValue> args) { foreach (var it in items) { args.Add(RedisStore.Json(RedisStore.ItemJson(it))); args.Add(it.Intent.PayloadUtf8); } }
void New(List<RedisValue> args) { foreach (var it in items) RedisStore.AddItemArgs(args, it); }

long Bytes(Action<List<RedisValue>> f) { var a = new List<RedisValue>(); f(a); return a.Sum(v => (long)((byte[])v!).Length); }
Console.WriteLine($"argument bytes per call: old {Bytes(Old)}, new {Bytes(New)}");
for (var round = 0; round < 3; round++)
{
    foreach (var (name, f) in new (string, Action<List<RedisValue>>)[] { ("old", Old), ("new", New) })
    {
        for (var i = 0; i < 500; i++) f(new List<RedisValue>(1600));
        const int calls = 3000;
        var alloc = GC.GetAllocatedBytesForCurrentThread();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < calls; i++) f(new List<RedisValue>(1600));
        sw.Stop();
        var cpuUs = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMicroseconds / calls;
        Console.WriteLine($"{name}: {sw.Elapsed.TotalMicroseconds / calls:F0} us wall, {cpuUs:F0} us CPU per 100-item call; " +
            $"{(GC.GetAllocatedBytesForCurrentThread() - alloc) / calls / 1024.0:F1} KiB allocated per call");
    }
}
