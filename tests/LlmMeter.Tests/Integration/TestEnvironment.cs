using LlmMeter.Tests.Integration;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(TestEnvironment))]

namespace LlmMeter.Tests.Integration;

/// <summary>One Postgres container and one mock provider, shared by every integration test.</summary>
public sealed class TestEnvironment : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly MockFactory _mock = new();

    public HttpClient MockClient { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();
        MockClient = _mock.CreateClient();
    }

    /// <summary>Starts a gateway on a database of its own, or on an existing one to simulate a restart.</summary>
    public GatewayHost StartGateway(string? database = null, Action<IWebHostBuilder>? configure = null)
    {
        database ??= $"test_{Guid.NewGuid():N}";
        var connectionString = $"{_postgres.GetConnectionString()};Database={database}";
        return new GatewayHost(database, connectionString, MockClient.BaseAddress!, configure);
    }

    public async ValueTask DisposeAsync()
    {
        await _mock.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}
