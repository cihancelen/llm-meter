using System.Data.Common;
using System.Net;
using System.Threading.RateLimiting;
using Npgsql;

namespace LlmMeter.Gateway.Security;

/// <summary>Wrong admin keys from one address in the current window, shared by all instances.</summary>
public sealed class AdminKeyFailure
{
    public required string Address { get; init; }

    public required DateTimeOffset WindowStartedAt { get; set; }

    public required int Failures { get; set; }
}

/// <summary>
/// Limits wrong admin keys per client address. After <see cref="MaxFailedAttempts"/> failures within
/// <see cref="Window"/>, every admin request from that address is refused until the window ends, the right key
/// included, so guessing cannot go on at network speed.
/// </summary>
/// <remarks>
/// The count is kept in Postgres, so the limit holds for all instances together: ten wrong keys spread over two
/// instances lock the address out on both. A count in memory backs it up, so a database that cannot be reached does
/// not lift the limit on this instance.
///
/// Behind a reverse proxy all clients share the proxy's address, and a lockout then applies to everybody's
/// dashboard for one window. It never affects the proxied provider traffic, which uses gateway keys.
/// </remarks>
public sealed class AdminKeyThrottle(NpgsqlDataSource database, ILogger<AdminKeyThrottle> logger) : IDisposable
{
    public const int MaxFailedAttempts = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DatabaseTimeout = TimeSpan.FromSeconds(3);

    private readonly PartitionedRateLimiter<IPAddress> _local = PartitionedRateLimiter.Create<IPAddress, IPAddress>(address =>
        RateLimitPartition.GetFixedWindowLimiter(address, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = MaxFailedAttempts,
            Window = Window,
            QueueLimit = 0,
        }));

    public async Task<bool> IsLockedOutAsync(IPAddress address, CancellationToken cancellationToken)
    {
        if (_local.GetStatistics(address)?.CurrentAvailablePermits == 0)
        {
            return true;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DatabaseTimeout);
        try
        {
            await using var command = database.CreateCommand(
                "SELECT failures >= $3 FROM admin_key_failures WHERE address = $1 AND window_started_at > now() - $2");
            command.Parameters.Add(new() { Value = address.ToString() });
            command.Parameters.Add(new() { Value = Window });
            command.Parameters.Add(new() { Value = MaxFailedAttempts });
            return await command.ExecuteScalarAsync(timeout.Token) is true;
        }
        catch (Exception exception) when (exception is DbException or TimeoutException or ObjectDisposedException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Wrong admin keys of other instances are not known: {Error}", exception.Message);
            return false;
        }
    }

    public async Task RecordFailureAsync(IPAddress address, CancellationToken cancellationToken)
    {
        using (_local.AttemptAcquire(address))
        {
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DatabaseTimeout);
        try
        {
            // A fixed window per address that starts with its first failure, as the limiter in memory counts.
            await using var command = database.CreateCommand(
                """
                INSERT INTO admin_key_failures (address, window_started_at, failures) VALUES ($1, now(), 1)
                ON CONFLICT (address) DO UPDATE SET
                    failures = CASE WHEN admin_key_failures.window_started_at <= now() - $2 THEN 1 ELSE admin_key_failures.failures + 1 END,
                    window_started_at = CASE WHEN admin_key_failures.window_started_at <= now() - $2 THEN now() ELSE admin_key_failures.window_started_at END
                """);
            command.Parameters.Add(new() { Value = address.ToString() });
            command.Parameters.Add(new() { Value = Window });
            await command.ExecuteNonQueryAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is DbException or TimeoutException or ObjectDisposedException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("A wrong admin key was counted on this instance only: {Error}", exception.Message);
        }
    }

    public void Dispose() => _local.Dispose();
}
