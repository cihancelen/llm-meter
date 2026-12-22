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

    public void Validate()
    {
        if (SyncInterval <= TimeSpan.Zero || InstanceTimeout < SyncInterval * 3)
        {
            throw new InvalidOperationException("Cluster:SyncInterval must be positive and Cluster:InstanceTimeout at least three times as long.");
        }
    }
}
