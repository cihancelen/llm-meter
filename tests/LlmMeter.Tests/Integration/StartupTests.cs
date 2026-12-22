using System.Collections.Concurrent;
using System.Net;
using LlmMeter.Gateway.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LlmMeter.Tests.Integration;

public sealed class StartupTests(TestEnvironment environment)
{
    [Theory]
    [InlineData("Production", null)]
    [InlineData("Production", "")]
    [InlineData("Production", "too-short")]
    [InlineData("Production", AdminKeyAuthentication.DevelopmentKey)]
    [InlineData("Staging", AdminKeyAuthentication.DevelopmentKey)]
    [InlineData("Development", "")]
    public void The_gateway_does_not_start_without_a_safe_admin_key(string environmentName, string? key)
    {
        var error = Assert.ThrowsAny<InvalidOperationException>(() => environment.StartGateway(configure: b => Configure(b, environmentName, key)));

        Assert.Contains("Admin:Key", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Production", "a-key-of-sufficient-length")]
    [InlineData("Development", AdminKeyAuthentication.DevelopmentKey)]
    public async Task The_gateway_starts_with_a_key_that_suits_the_environment(string environmentName, string key)
    {
        await using var gateway = environment.StartGateway(configure: b => Configure(b, environmentName, key));

        Assert.Equal(HttpStatusCode.OK, (await gateway.Client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task Readiness_follows_the_database_but_liveness_does_not()
    {
        await using var gateway = environment.StartGateway();
        Assert.Equal(HttpStatusCode.OK, (await gateway.Client.GetAsync("/readyz")).StatusCode);

        await environment.DropDatabaseAsync(gateway.Database);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await gateway.Client.GetAsync("/readyz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await gateway.Client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task The_first_start_on_a_new_database_logs_no_error()
    {
        var logs = new CapturingLoggerProvider();
        await using var gateway = environment.StartGateway(configure: b => b.ConfigureServices(s => s.AddLogging(l => l.AddProvider(logs))));

        Assert.Equal(HttpStatusCode.OK, (await gateway.Client.GetAsync("/readyz")).StatusCode);
        Assert.Empty(logs.Entries.Where(e => e.Level >= LogLevel.Error).Select(e => $"{e.Category}: {e.Message}"));
    }

    [Fact]
    public async Task Instances_that_start_together_on_a_new_database_all_start()
    {
        var database = $"test_{Guid.NewGuid():N}";
        var gateways = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => environment.StartGateway(database))));
        try
        {
            foreach (var gateway in gateways)
            {
                Assert.Equal(HttpStatusCode.OK, (await gateway.Client.GetAsync("/readyz")).StatusCode);
            }
        }
        finally
        {
            foreach (var gateway in gateways)
            {
                await gateway.DisposeAsync();
            }
        }
    }

    private static void Configure(IWebHostBuilder builder, string environmentName, string? key) =>
        builder.UseEnvironment(environmentName).UseSetting("Admin:Key", key);
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            provider.Entries.Enqueue((category, logLevel, formatter(state, exception)));
    }
}
