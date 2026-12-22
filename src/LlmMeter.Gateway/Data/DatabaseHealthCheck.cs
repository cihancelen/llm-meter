using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace LlmMeter.Gateway.Data;

/// <summary>
/// Answers /readyz. A running gateway keeps forwarding requests that no budget applies to while Postgres is away,
/// and refuses the others, because budgets live in Postgres. It cannot write usage records then either. So this is
/// kept apart from the liveness check.
/// </summary>
public sealed class DatabaseHealthCheck(IDbContextFactory<MeterDbContext> databases) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        return await db.Database.CanConnectAsync(cancellationToken) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Postgres does not answer.");
    }
}
