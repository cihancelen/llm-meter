namespace LlmMeter.Gateway.Cluster;

/// <summary>A running gateway, as the other instances see it in the database.</summary>
public sealed class GatewayInstance
{
    public required Guid Id { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>When it last reported, in the database's clock, so the instances' own clocks do not matter.</summary>
    public required DateTimeOffset SeenAt { get; set; }
}

/// <summary>Who runs the jobs that must run once. Whoever holds an unexpired lease leads; anyone may take an expired one.</summary>
public sealed class ClusterLease
{
    public required string Name { get; init; }

    public required Guid Holder { get; set; }

    public required DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Raised by triggers on every change to apps or budgets, so other instances know when to reload them.</summary>
public sealed class ConfigVersion
{
    public int Id { get; init; }

    public long Version { get; set; }
}
