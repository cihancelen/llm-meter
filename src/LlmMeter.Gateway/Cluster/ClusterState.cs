using System.Diagnostics;

namespace LlmMeter.Gateway.Cluster;

/// <summary>What this instance knows about itself and the others, as of the last <see cref="ClusterService"/> tick.</summary>
public sealed class ClusterState
{
    private long _leaderUntil;
    private int _liveInstances = 1;

    public Guid InstanceId { get; } = Guid.CreateVersion7();

    /// <summary>
    /// True while this instance holds the lease for the jobs that must run once. It stops believing so a little before
    /// the lease could have expired in the database, measured on its own monotonic clock, so two instances never both
    /// act as leader as long as their clocks run at about the same speed.
    /// </summary>
    public bool IsLeader => Stopwatch.GetTimestamp() < Interlocked.Read(ref _leaderUntil);

    /// <summary>Instances that reported within the instance timeout, this one included. Never less than one.</summary>
    public int LiveInstances => Volatile.Read(ref _liveInstances);

    internal void Update(int liveInstances, bool leads, long renewedAt, TimeSpan validFor)
    {
        Volatile.Write(ref _liveInstances, Math.Max(1, liveInstances));
        Interlocked.Exchange(ref _leaderUntil, leads ? renewedAt + (long)(validFor.TotalSeconds * Stopwatch.Frequency) : 0);
    }

    internal void StepDown() => Interlocked.Exchange(ref _leaderUntil, 0);
}
