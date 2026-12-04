using Runwick.Protocol;

namespace Runwick.Postgres.Store;

internal sealed partial class PgStore : IFinishAndClaimStore
{
    // ------------------------------------------------------------------ FinishAndClaim (05 §12.7, 04 §5.4)

    /// <summary>
    /// The finishes (as FinishMany/1) and the claim (as ReserveAndBegin/1) in one transaction and one commit, through
    /// runwick.finish_and_claim_v1, which runs finish_many_v3 and then reserve_and_begin_v3 unchanged. The call runs under the
    /// claim's command (its ID, fingerprint and fault points) on the settlement pool, as finishes do, so settlement never waits
    /// behind admission. The server declines (UnsupportedVersion, <c>combined_call_declined</c>, nothing applied) when a job
    /// being finished has a uniqueness key, a concurrency requirement or a rate requirement (04 §5.4); the worker then
    /// finishes and claims with separate calls.
    /// </summary>
    public Task<StoreReply<FinishedAndClaimed>> FinishAndClaimAsync(FinishAndClaimRequest request, CancellationToken ct)
    {
        var items = request.Finishes;
        var claim = request.Claim;
        if (items.Count > IFinishAndClaimStore.MaxFinishes || !ValidFinishItems(items, claim.Application) || !ValidClaim(claim.Body)
            || items.Any(i => i.CommandId == claim.CommandId))
        {
            return Task.FromResult(StoreReply<FinishedAndClaimed>.NoEffect(StoreStatus.InvalidRequest, new StoreError("invalid_request"), time.GetUtcNow()));
        }

        // The finish half has no receipt of its own (as FinishMany/1): its ID and NotAfter only pass the gates.
        var call = FinishItems(ClaimArgs(new PgCall("finish_and_claim_v1"), claim.Body), items, "p_finish_")
            .P("p_finish_command_id", Guid.NewGuid())
            .P("p_finish_not_after", PgTime.Floor(items.Max(i => i.NotAfter)))
            .P("p_finish_class", Operations.RetentionClass(Operations.FinishMany))
            .P("p_finish_deadline_cap", Operations.DeadlineCap(Operations.FinishMany));
        return runner.CallAsync(ClaimOp(claim, PgLane.Settlement), call, MapFinishAndClaim, ct);
    }

    /// <summary>
    /// Row 1 is the finish half's reply (or the decline / a refusal, alone); then the claim's reply row and its payload rows.
    /// A replayed claim carries no finishes: each resolves from its own receipt, as on Redis.
    /// </summary>
    static StoreReply<FinishedAndClaimed> MapFinishAndClaim(PgRow row)
    {
        if (!row.HasValue || row.More.Count == 0)
        {
            return row.Reject<FinishedAndClaimed>();
        }

        var claimRow = row.More[0];
        claimRow.More.AddRange(row.More.Skip(1));
        var claimed = claimRow.HasValue ? claimRow.Applied(ReadClaimed(claimRow)) : claimRow.Reject<ClaimedJobs>();
        var finished = claimRow.Replayed ? null : ReadFinishedMany(row);
        return new StoreReply<FinishedAndClaimed>(StoreStatus.Applied, StoreEffect.Applied, claimRow.Replayed,
            new FinishedAndClaimed(finished, claimed), null, row.Decided);
    }
}
