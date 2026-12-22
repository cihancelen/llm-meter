using LlmMeter.Gateway.Data;
using Microsoft.EntityFrameworkCore;

namespace LlmMeter.Gateway.Apps;

/// <summary>What the proxy needs to know about an app.</summary>
public sealed record AppIdentity(Guid Id, string Name, bool InjectStreamUsage);

/// <summary>
/// An in-memory copy of the active apps, so authenticating a request needs no database round trip and
/// keeps working while the database is away. Reloaded whenever an admin changes an app on this instance, and within
/// one <see cref="Cluster.ClusterOptions.SyncInterval"/> when it was changed on another.
/// </summary>
public sealed class AppDirectory(IDbContextFactory<MeterDbContext> dbFactory)
{
    private volatile IReadOnlyDictionary<string, AppIdentity> _byKeyHash = new Dictionary<string, AppIdentity>();

    public AppIdentity? FindByKey(string key) => _byKeyHash.GetValueOrDefault(Convert.ToHexString(ApiKeys.Hash(key)));

    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        _byKeyHash = await db.Apps
            .Where(a => a.RevokedAt == null)
            .ToDictionaryAsync(
                a => Convert.ToHexString(a.KeyHash),
                a => new AppIdentity(a.Id, a.Name, a.InjectStreamUsage),
                cancellationToken);
    }
}
