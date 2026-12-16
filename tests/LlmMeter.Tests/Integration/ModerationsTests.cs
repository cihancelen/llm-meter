using System.Net;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using LlmMeter.MockUpstream;

namespace LlmMeter.Tests.Integration;

public sealed class ModerationsTests(TestEnvironment environment) : IAsyncLifetime
{
    private const string Path = "/openai/v1/moderations";

    private GatewayHost _gateway = null!;

    public ValueTask InitializeAsync()
    {
        // Outside Development, so an unknown model would be refused if moderations were priced like the rest.
        _gateway = environment.StartGateway(configure: b => b.UseSetting("Proxy:RejectUnpricedModels", "true"));
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    [Theory]
    [InlineData("""{"model":"omni-moderation-latest","input":"A friendly logo for a bakery."}""", "omni-moderation-latest")]
    [InlineData("""{"input":"A friendly logo for a bakery."}""", "omni-moderation-latest")] // As OpenAI does, the default model.
    public async Task Moderations_pass_through_unchanged_and_are_recorded_as_free(string body, string model)
    {
        var app = await _gateway.CreateAppAsync();
        var request = new LlmRequest(Path, app.Key) { CustomBody = body, User = "user-42", Feature = "logo-guard" };
        using var expected = await environment.MockClient.SendAsync((request with { Key = MockRequest.ApiKey }).ToMessage());
        using var response = await _gateway.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), await response.Content.ReadAsByteArrayAsync());
        var record = await _gateway.WaitForRecordAsync(response);
        Assert.Equal(("moderations", model, "logo-guard"), (record.Endpoint, record.RequestedModel, record.Feature));
        Assert.Equal((UsageStatus.Reported, PricingStatus.Priced, 0m, 0m), (record.UsageStatus, record.PricingStatus, record.CostUsd, record.BudgetChargeUsd));
    }

    [Fact]
    public async Task A_used_up_budget_does_not_stop_a_free_request()
    {
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0m);

        using var response = await _gateway.SendAsync(new LlmRequest(Path, app.Key) { CustomBody = """{"input":"hi"}""" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
