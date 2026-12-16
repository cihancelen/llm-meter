using System.Net;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using LlmMeter.MockUpstream;

namespace LlmMeter.Tests.Integration;

public sealed class EmbeddingsTests(TestEnvironment environment) : IAsyncLifetime
{
    private const string Model = "text-embedding-3-small"; // $0.02 per million tokens.
    private GatewayHost _gateway = null!;

    public ValueTask InitializeAsync()
    {
        _gateway = environment.StartGateway();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    [Theory]
    [InlineData("\"one text\"")]
    [InlineData("[\"first\",\"second\"]")]
    [InlineData("[15496,995]")]
    [InlineData("[[15496,995],[198]]")]
    public async Task Every_input_form_is_forwarded_unchanged_and_metered(string input)
    {
        var app = await _gateway.CreateAppAsync();
        var body = $$"""{"model":"{{Model}}","input":{{input}}}""";

        using var expected = await environment.MockClient.SendAsync(Request(MockRequest.ApiKey, body).ToMessage());
        using var actual = await _gateway.SendAsync(Request(app.Key, body) with { User = "ada" });
        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), await actual.Content.ReadAsByteArrayAsync());

        var record = await _gateway.WaitForRecordAsync(actual);
        Assert.Equal(("ada", "embeddings", UsageStatus.Reported), (record.UserId, record.Endpoint, record.UsageStatus));
        Assert.Equal((5_000_000, 0), (record.InputTokens, record.OutputTokens));
        Assert.Equal(0.1m, record.CostUsd);
    }

    [Fact]
    public async Task Usage_is_found_behind_a_body_larger_than_the_buffer()
    {
        var app = await _gateway.CreateAppAsync();
        var inputs = string.Join(',', Enumerable.Repeat("\"text\"", 2048));
        using var response = await _gateway.SendAsync(Request(
            app.Key, $$"""{"model":"{{Model}}","input":[{{inputs}}],"dimensions":3072,"encoding_format":"base64"}"""));

        Assert.True((await response.Content.ReadAsByteArrayAsync()).Length > 32 * 1024 * 1024);
        Assert.Equal((UsageStatus.Reported, 0.1m), await StatusAndCostAsync(response));
    }

    [Fact]
    public async Task A_large_batch_reserves_what_it_can_cost_at_most()
    {
        // OpenAI accepts 300,000 tokens per request, which cost $0.006. The body here is far longer than
        // that, and output must not be reserved at all, so the request fits into a budget of one cent.
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.App, 0.01m);
        var text = string.Concat(Enumerable.Repeat("word ", 400_000));

        using var running = await _gateway.SendAsync(Request(app.Key, $$"""{"model":"{{Model}}","input":"{{text}}"}""") with
        {
            Mock = new() { ["Scenario"] = "no-usage" },
        });
        var record = await _gateway.WaitForRecordAsync(running);

        Assert.Equal(HttpStatusCode.OK, running.StatusCode);
        Assert.Equal((UsageStatus.Unknown, PricingStatus.Unpriced), (record.UsageStatus, record.PricingStatus));
        Assert.Equal(0.006m, record.BudgetChargeUsd);
    }

    private static LlmRequest Request(string key, string body) =>
        new(LlmRequest.Embeddings, key) { CustomBody = body, Mock = { ["Usage"] = "input=5000000" } };

    private async Task<(UsageStatus, decimal?)> StatusAndCostAsync(HttpResponseMessage response)
    {
        var record = await _gateway.WaitForRecordAsync(response);
        return (record.UsageStatus, record.CostUsd);
    }
}
