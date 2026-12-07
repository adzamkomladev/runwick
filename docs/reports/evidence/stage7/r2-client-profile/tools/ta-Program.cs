using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
// usage: ta file.nettrace -> per type and per type+stack aggregate of GC AllocationTick amounts (bytes represented by ticks)
var path = args[0];
var etlx = TraceLog.CreateFromEventPipeDataFile(path);
var byType = new Dictionary<string, long>(); var byStack = new Dictionary<string, long>(); long total = 0;
using var log = new TraceLog(etlx);
foreach (var ev in log.Events)
{
    if (ev is not GCAllocationTickTraceData t) continue;
    long amt = t.AllocationAmount64; total += amt;
    var type = t.TypeName ?? "?";
    byType[type] = byType.GetValueOrDefault(type) + amt;
    var st = ev.CallStack();
    var frames = new List<string>();
    for (var f = st; f != null && frames.Count < 40; f = f.Caller)
    {
        var m = f.CodeAddress.FullMethodName; if (string.IsNullOrEmpty(m)) continue;
        if (m.StartsWith("Runwick") || m.StartsWith("StackExchange") || m.StartsWith("System.Text.Json") || m.StartsWith("System.Security")) { frames.Add(m); if (frames.Count >= 3) break; }
    }
    var key = type + " <- " + string.Join(" < ", frames.Count == 0 ? new[] { "(no runwick frame)" } : frames);
    byStack[key] = byStack.GetValueOrDefault(key) + amt;
}
Console.WriteLine($"TOTAL {total}");
foreach (var kv in byType.OrderByDescending(k => k.Value).Take(40)) Console.WriteLine($"TYPE\t{kv.Value}\t{kv.Key}");
foreach (var kv in byStack.OrderByDescending(k => k.Value).Take(60)) Console.WriteLine($"STACK\t{kv.Value}\t{kv.Key}");
