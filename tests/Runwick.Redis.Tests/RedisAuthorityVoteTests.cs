using System.Net;
using Runwick.Redis.Store;

namespace Runwick.Redis.Tests;

[Trait("Category", "Contract")]
[Trait("Item", "PF2-R")]
public sealed class RedisAuthorityVoteTests
{
    const string Primary = "127.0.0.1:7000";
    static readonly RxAuthority.Vote Healthy = new(Primary, false);
    static readonly RxAuthority.Vote Silent = new(null, false);

    [Theory]
    [InlineData(true, "cluster_majority_unreachable")]
    [InlineData(false, "sentinel_majority_unreachable")]
    public void Silence_allows_a_majority_to_renew_and_a_minority_only_to_finish_its_lease(bool cluster, string reason)
    {
        var majority = RxAuthority.TallyVotes([Healthy, Silent, Healthy], 3, cluster);
        Assert.Null(majority.Reason);
        Assert.Equal(Primary, majority.Clean?.Key);

        var minority = RxAuthority.TallyVotes([Healthy, Silent, Silent], 3, cluster);
        Assert.Equal(reason, minority.Reason);
        Assert.False(minority.CloseNow);
    }

    [Theory]
    [InlineData(true, "cluster_nodes_disagree")]
    [InlineData(false, "sentinels_disagree")]
    public void A_different_primary_closes_authority_even_with_two_agreeing_voters(bool cluster, string reason)
    {
        var result = RxAuthority.TallyVotes([Healthy, Healthy, new("127.0.0.1:7001", false)], 3, cluster);
        Assert.Equal(reason, result.Reason);
        Assert.True(result.CloseNow);
    }

    [Fact]
    public void One_Sentinel_reporting_a_failing_primary_overrides_two_healthy_votes()
    {
        var result = RxAuthority.TallyVotes([Healthy, Healthy, new(Primary, true)], 3, cluster: false);
        Assert.Equal("primary_reported_down_or_failing_over", result.Reason);
        Assert.True(result.CloseNow);
    }

    [Theory]
    [InlineData("master,fail", "0-5460")]
    [InlineData("master,fail?", "0-5460")]
    [InlineData("master", "0-5460 [100->-bbbb]")]
    [InlineData("master", "5461-10922 [100-<-aaaa]")]
    public void One_node_reporting_a_failed_owner_or_moving_slot_overrides_two_healthy_votes(string flags, string slots)
    {
        var warning = RxAuthority.ParseClusterView($"aaaa {Primary}@17000 {flags} - 0 0 1 connected {slots}", new IPEndPoint(IPAddress.Loopback, 7000), 100);
        var result = RxAuthority.TallyVotes([Healthy, Healthy, warning], 3, cluster: true);
        Assert.Equal("slot_owner_failing_or_moving", result.Reason);
        Assert.True(result.CloseNow);
    }
}
