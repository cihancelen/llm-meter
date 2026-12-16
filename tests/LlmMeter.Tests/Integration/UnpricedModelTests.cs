using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.Gateway.Pricing;

namespace LlmMeter.Tests.Integration;

public sealed class UnpricedModelTests(TestEnvironment environment)
{
    private const string Unknown = "imaginary-model-9";

    [Theory]
    [InlineData("Development", null, false)]
    [InlineData("Development", "", false)]
    [InlineData("Development", "true", true)]
    [InlineData("Development", "false", false)]
    [InlineData("Staging", null, true)]
    [InlineData("Staging", "true", true)]
    [InlineData("Staging", "false", false)]
    [InlineData("Production", null, true)]
    [InlineData("Production", "", true)]
    [InlineData("Production", "true", true)]
    [InlineData("Production", "false", false)]
    public async Task Are_refused_outside_development_unless_the_setting_says_otherwise(string environmentName, string? setting, bool refused)
    {
        await using var gateway = Start(environmentName, setting);
        var app = await gateway.CreateAppAsync();

        using var unknown = await gateway.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key, Model: Unknown));
        using var known = await gateway.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key));

        Assert.Equal(refused ? HttpStatusCode.BadRequest : HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        if (!refused)
        {
            var record = await gateway.WaitForRecordAsync(unknown);
            Assert.Equal((PricingStatus.Unpriced, (decimal?)null), (record.PricingStatus, record.CostUsd));
        }
    }

    [Theory]
    [InlineData(LlmRequest.Chat)]
    [InlineData(LlmRequest.Responses)]
    [InlineData(LlmRequest.Messages)]
    public async Task The_error_has_the_providers_format_and_says_what_to_do(string path)
    {
        await using var gateway = Start("Production", setting: null);
        var app = await gateway.CreateAppAsync();

        using var response = await gateway.SendAsync(new LlmRequest(path, app.Key, Model: Unknown));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var error = body.GetProperty("error");
        var message = error.GetProperty("message").GetString();

        Assert.Equal("unpriced_model", response.Headers.GetValues("X-Meter-Error").Single());
        Assert.Equal("false", response.Headers.GetValues("x-should-retry").Single());
        Assert.Contains(Unknown, message, StringComparison.Ordinal);
        Assert.Contains("pricing.json", message, StringComparison.Ordinal);
        Assert.Contains("Proxy__RejectUnpricedModels=false", message, StringComparison.Ordinal);
        if (path == LlmRequest.Messages)
        {
            Assert.Equal("error", body.GetProperty("type").GetString());
            Assert.Equal("invalid_request_error", error.GetProperty("type").GetString());
        }
        else
        {
            Assert.Equal("unpriced_model", error.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Gemini_clients_get_the_error_in_googles_format()
    {
        await using var gateway = Start("Production", setting: null);
        var app = await gateway.CreateAppAsync();

        using var response = await gateway.SendAsync(new LlmRequest($"/google/v1beta1/publishers/google/models/{Unknown}:generateContent", app.Key));
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");

        Assert.Equal((400, "INVALID_ARGUMENT"), (error.GetProperty("code").GetInt32(), error.GetProperty("status").GetString()));
        Assert.Contains(Unknown, error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    private GatewayHost Start(string environmentName, string? setting) => environment.StartGateway(configure: builder =>
    {
        builder.UseEnvironment(environmentName);
        if (setting is not null)
        {
            builder.UseSetting("Proxy:RejectUnpricedModels", setting);
        }
    });
}
