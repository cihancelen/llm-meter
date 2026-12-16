using System.Net;
using LlmMeter.Gateway.Security;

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

    private static void Configure(IWebHostBuilder builder, string environmentName, string? key) =>
        builder.UseEnvironment(environmentName).UseSetting("Admin:Key", key);
}
