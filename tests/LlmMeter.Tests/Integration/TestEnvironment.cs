using LlmMeter.Tests.Integration;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(TestEnvironment))]

namespace LlmMeter.Tests.Integration;

/// <summary>One Postgres container and one mock provider, shared by every integration test.</summary>
public sealed class TestEnvironment : IAsyncLifetime
{
    // Every test starts its own gateway with its own connection pool, which adds up to more than the default of 100.
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").WithCommand("-c", "max_connections=500").Build();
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
        return new GatewayHost(database, ConnectionString(database), MockClient.BaseAddress!, configure);
    }

    public string ConnectionString(string database) => $"{_postgres.GetConnectionString()};Database={database}";

    public Task DropDatabaseAsync(string database) =>
        _postgres.ExecAsync(["psql", "-U", PostgreSqlBuilder.DefaultUsername, "-c", $"DROP DATABASE {database} WITH (FORCE)"]);

    public async ValueTask DisposeAsync()
    {
        await _mock.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}
