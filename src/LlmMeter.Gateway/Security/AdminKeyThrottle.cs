using System.Net;
using System.Threading.RateLimiting;

namespace LlmMeter.Gateway.Security;

/// <summary>
/// Limits wrong admin keys per client address. After <see cref="MaxFailedAttempts"/> failures within
/// <see cref="Window"/>, every admin request from that address is refused until the window ends, the right key
/// included, so guessing cannot go on at network speed.
/// </summary>
/// <remarks>
/// Behind a reverse proxy all clients share the proxy's address, and a lockout then applies to everybody's
/// dashboard for one window. It never affects the proxied provider traffic, which uses gateway keys.
/// </remarks>
public sealed class AdminKeyThrottle : IDisposable
{
    public const int MaxFailedAttempts = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private readonly PartitionedRateLimiter<IPAddress> _failures = PartitionedRateLimiter.Create<IPAddress, IPAddress>(address =>
        RateLimitPartition.GetFixedWindowLimiter(address, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = MaxFailedAttempts,
            Window = Window,
            QueueLimit = 0,
        }));

    public bool IsLockedOut(IPAddress address) => _failures.GetStatistics(address)?.CurrentAvailablePermits == 0;

    public void RecordFailure(IPAddress address)
    {
        using var _ = _failures.AttemptAcquire(address);
    }

    public void Dispose() => _failures.Dispose();
}
