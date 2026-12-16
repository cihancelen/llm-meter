using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using LlmMeter.MockUpstream;

namespace LlmMeter.Tests.Integration;

public sealed class ZaiTests(TestEnvironment environment) : IAsyncLifetime
{
    private GatewayHost _gateway = null!;
    private string _key = null!;

    public async ValueTask InitializeAsync()
    {
        _gateway = environment.StartGateway();
        _key = (await _gateway.CreateAppAsync()).Key;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    [Theory]
    [InlineData("/zai/chat/completions", false)]
    [InlineData("/zai/chat/completions", true)]
    [InlineData("/zai/api/paas/v4/chat/completions", false)]
    [InlineData("/zai/api/paas/v4/chat/completions", true)]
    public async Task Both_base_urls_reach_the_provider_unchanged_and_are_metered(string path, bool stream)
    {
        var capture = Guid.NewGuid().ToString();
        var request = new LlmRequest(path, _key, "glm-5.4", stream)
        {
            User = "ada", Mock = { ["Usage"] = "input=1000;cached=2000;output=500", ["Capture"] = capture },
        };
        using var expected = await environment.MockClient.SendAsync((request with { Path = LlmRequest.Zai, Key = MockRequest.ApiKey }).ToMessage());
        using var actual = await _gateway.SendAsync(request);
        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), await actual.Content.ReadAsByteArrayAsync());

        var seen = await environment.MockClient.GetFromJsonAsync<Capture>($"/mock/captures/{capture}");
        Assert.Equal("/zai/api/paas/v4/chat/completions", seen!.Path);
        Assert.Equal("Bearer mock-key", seen.Headers["Authorization"]);
        Assert.Equal(request.Body, seen.Body); // In particular, no stream_options were added.

        var record = await _gateway.WaitForRecordAsync(actual);
        Assert.Equal((Gateway.Provider.Zai, UsageStatus.Reported), (record.Provider, record.UsageStatus));
        Assert.Equal((1000, 2000, 500), (record.InputTokens, record.CachedInputTokens, record.OutputTokens));
        Assert.Equal(0.00412m, record.CostUsd); // 1.4 / 0.26 / 4.4 USD per million tokens.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_web_search_makes_the_cost_unknown_instead_of_too_low(bool stream)
    {
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Zai, _key, Stream: stream) { Mock = { ["Scenario"] = "web-search" } });
        await response.Content.ReadAsByteArrayAsync();
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal((PricingStatus.Unpriced, (decimal?)null), (record.PricingStatus, record.CostUsd));
        Assert.True(record.BudgetChargeUsd > 0);
    }

    [Fact]
    public async Task A_stream_without_usage_is_estimated_with_its_reasoning()
    {
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Zai, _key, Stream: true) { Mock = { ["Scenario"] = "no-usage", ["Chunks"] = "0" } });
        await response.Content.ReadAsByteArrayAsync();
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal((UsageStatus.Estimated, 4), (record.UsageStatus, record.OutputTokens)); // "Mock reasoning." has 15 characters.
    }

    [Fact]
    public async Task Errors_use_the_shape_of_the_openai_sdk()
    {
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Zai, "llmm_wrong"));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_gateway_key", body.GetProperty("error").GetProperty("code").GetString());
    }
}
