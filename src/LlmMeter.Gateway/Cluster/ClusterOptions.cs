namespace LlmMeter.Gateway.Cluster;

/// <summary>How the gateways that share one database learn about each other.</summary>
public sealed class ClusterOptions
{
    public const string Section = "Cluster";

    /// <summary>
    /// How often each instance reports that it is alive, checks for apps and budgets changed elsewhere, and, if it
    /// leads, runs the jobs that must run once. A revoked key keeps working on other instances for at most this long.
    /// </summary>
    public TimeSpan SyncInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// An instance that has not reported for this long counts as gone: another one takes over its jobs, and its
    /// unsettled reservations are charged at their estimate.
    /// </summary>
    public TimeSpan InstanceTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a request waits, once, before it is told that a budget is filled by requests still running, when
    /// other instances are alive: a request that has just finished on one of them is settled within milliseconds,
    /// and the answer after the wait is then the final one. Zero turns the wait off.
    /// </summary>
    public TimeSpan PeerSettleWait { get; init; } = TimeSpan.FromMilliseconds(25);

    public void Validate()
    {
        if (PeerSettleWait < TimeSpan.Zero || PeerSettleWait > TimeSpan.FromSeconds(2))
        {
            throw new InvalidOperationException("Cluster:PeerSettleWait must be between zero and two seconds.");
        }

        if (SyncInterval <= TimeSpan.Zero || InstanceTimeout < SyncInterval * 3)
        {
            throw new InvalidOperationException("Cluster:SyncInterval must be positive and Cluster:InstanceTimeout at least three times as long.");
        }
    }
}
