using Microsoft.Extensions.Options;

namespace LlmMeter.Gateway.Proxy;

/// <summary>
/// Ends running responses some time after shutdown was requested. Without it a long stream could use
/// up the host's whole shutdown timeout and leave none for writing the usage records.
/// </summary>
public sealed class ShutdownDrain : IDisposable
{
    private readonly CancellationTokenSource _deadline = new();
    private readonly CancellationTokenRegistration _registration;

    public ShutdownDrain(IHostApplicationLifetime lifetime, IOptions<ProxyOptions> options)
    {
        Token = _deadline.Token;
        _registration = lifetime.ApplicationStopping.Register(() => _deadline.CancelAfter(options.Value.ShutdownDrain));
    }

    public CancellationToken Token { get; }

    public void Dispose()
    {
        _registration.Dispose();
        _deadline.Dispose();
    }
}
