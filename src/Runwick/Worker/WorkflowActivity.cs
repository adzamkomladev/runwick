using System.Text.Json;
using System.Text.Json.Serialization;
using Runwick.Workflows;

namespace Runwick.Worker;

/// <summary>Step bodies currently executing on one activation. Sampled only when renewing its lease.</summary>
internal sealed class WorkflowActivity
{
    readonly Lock _gate = new();
    readonly Dictionary<string, string> _active = new(StringComparer.Ordinal);

    public void Begin(string id, string name)
    {
        lock (_gate)
        {
            _active[id] = name;
        }
    }

    public void End(string id)
    {
        lock (_gate)
        {
            _active.Remove(id);
        }
    }

    public string? Snapshot()
    {
        Dictionary<string, string>? sample = null;
        lock (_gate)
        {
            // Eight 64-digit IDs and 256 UTF-16 units per name fit in 13 KiB even
            // fully escaped, keeping 64 renewals below Redis's 4 MiB intent limit.
            foreach (var (id, name) in _active)
            {
                if (!StepStop.IsValidTarget(name))
                {
                    continue;
                }

                (sample ??= new(StringComparer.Ordinal)).Add(id, name);
                if (sample.Count == 8)
                {
                    break;
                }
            }
        }

        return sample is null ? null : JsonSerializer.Serialize(sample, WorkflowActivityJson.Default.Steps);
    }
}

[JsonSerializable(typeof(Dictionary<string, string>), TypeInfoPropertyName = "Steps")]
internal sealed partial class WorkflowActivityJson : JsonSerializerContext;
