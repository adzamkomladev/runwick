using System.Globalization;
using Runwick.Harness.Workflows;
using Runwick.ReferenceModel;
using Runwick.Workflows;

namespace Runwick.Harness.Store;

/// <summary>
/// The workflow snapshot readers of the race sweeps (plan item 1): a real store's run turned into the reference model's shape
/// (<see cref="WfObserved"/>). The rows come from the store's own <see cref="IWorkflowStore.ReadRunAsync"/> (one read at one point in
/// time on PostgreSQL, SQLite and Redis); wait IDs become model labels (kind, address, occurrence in creation order) and step IDs names.
/// Activation jobs are counted from the job rows of each store.
/// </summary>
internal static class WorkflowModelReader
{
    /// <summary>The run, or null when no run of that ID is stored. <paramref name="input"/> labels the stored input bytes.</summary>
    public static async Task<WfObserved?> ReadAsync(IWorkflowStore store, Guid runId, Func<byte[], string?>? input = null)
    {
        var read = await store.ReadRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
        if (read is null)
        {
            return null;
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in read.Superseded.Where(s => s.Kind == "step" && s.Name is not null))
        {
            names[s.RecordId] = s.Name!;
        }

        foreach (var s in read.Steps)
        {
            names[s.StepId] = s.Name;
        }

        var waits = new List<(string, string)>();
        foreach (var group in read.Waits.GroupBy(w => WfLabels.Prefix(w.Kind, w.EventName), StringComparer.Ordinal))
        {
            var n = 0;
            foreach (var w in group.OrderBy(w => w.CreatedAt).ThenBy(w => w.WaitId, StringComparer.Ordinal))
            {
                waits.Add((group.Key + "#" + (++n).ToString(CultureInfo.InvariantCulture), w.State));
            }
        }

        var h = read.Head;
        return new WfObserved(h.State, h.Paused, h.AbandonReason, h.CleanupState, h.ErrorCode, h.Generation, input?.Invoke(read.Input),
            [.. read.Steps.Select(s => (s.Kind, s.Name, s.State, s.Generation))],
            [.. read.Attempts.Select(a => (names.GetValueOrDefault(a.StepId, a.StepId), a.Attempt, a.Outcome == "succeeded"))],
            waits,
            [.. read.Inbox.OrderBy(m => m.Seq).Select(m => (m.MessageId, m.EventName, m.ConsumedByWait is not null))], // acceptance order
            [.. read.Superseded.Select(s => s.Kind + " " + (s.Name ?? s.RecordId))],
            [.. read.History.OrderBy(x => x.ResultingRevision).ThenBy(x => x.CommandId).Select(x => x.Operation)]);
    }

    /// <summary>Activation jobs of the application in any state (PostgreSQL and SQLite: the jobs table; Redis: the job hashes).</summary>
    public static async Task<long> ActivationJobsAsync(DriverFixture f) => f.Kind == StoreKind.Redis
        ? await new RedisWorkflowProbe(f.Application).ActivationsAsync().ConfigureAwait(false)
        // The job name is a parameter: a literal 'runwick.…' must never meet the SQLite table-name rewrite.
        : await WorkflowSql.CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE job_name = @name", ("name", "runwick.workflow.activation"))
            .ConfigureAwait(false);
}
