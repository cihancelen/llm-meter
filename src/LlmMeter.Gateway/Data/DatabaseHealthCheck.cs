using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace LlmMeter.Gateway.Data;

/// <summary>
/// Answers /readyz. A running gateway keeps forwarding requests while Postgres is away, because it decides
/// from memory, but it cannot write usage records then. So this is kept apart from the liveness check.
/// </summary>
public sealed class DatabaseHealthCheck(IDbContextFactory<MeterDbContext> databases) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        return await db.Database.CanConnectAsync(cancellationToken) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Postgres does not answer.");
    }
}
