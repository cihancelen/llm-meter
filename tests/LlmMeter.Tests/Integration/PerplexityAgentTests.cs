using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using LlmMeter.MockUpstream;

namespace LlmMeter.Tests.Integration;

/// <summary>Perplexity's Agent API, priced from its published token rates and tool fees.</summary>
public sealed class PerplexityAgentTests(TestEnvironment environment) : IAsyncLifetime
{
    public const string Path = "/perplexity/v1/agent";

    private GatewayHost _gateway = null!;
    private string _key = null!;

    public async ValueTask InitializeAsync()
    {
        _gateway = environment.StartGateway(configure: b => b.UseSetting("Proxy:RejectUnpricedModels", "true"));
        _key = (await _gateway.CreateAppAsync()).Key;
    }

    public async ValueTask DisposeAsync() => await _gateway.DisposeAsync();

    public static string AgentBody(string? model = "openai/gpt-6-luna", string? effort = null, bool stream = false, string tools = """[{"type":"web_search","search_type":"fast"}]""")
    {
        var choice = (model is null ? "" : $"\"model\":\"{model}\",") + (effort is null ? "" : $"\"effort\":\"{effort}\",");
        return $$"""{{{choice}}"input":"What changed in the EU AI Act this month?","tools":{{tools}},"max_steps":3,"stream":{{(stream ? "true" : "false")}}}""";
    }

    private LlmRequest Agent(string body, string path = Path) =>
        new(path, _key) { CustomBody = body, User = "user-7", Feature = "news-digest", Mock = { ["Usage"] = "input=6000;cached=4000;output=1000", ["Tools"] = "search_web=2;fetch_url=3" } };

    [Theory]
    [InlineData(Path, false)]
    [InlineData(Path, true)]
    [InlineData("/perplexity/v1/responses", false)]
    [InlineData("/perplexity/v1/responses", true)]
    public async Task Runs_pass_through_unchanged_and_cost_their_tokens_plus_tool_fees(string path, bool stream)
    {
        var capture = Guid.NewGuid().ToString();
        var request = Agent(AgentBody(stream: stream), path);
        request.Mock["Capture"] = capture;
        request.Mock["Cost"] = "0.00464";
        using var expected = await environment.MockClient.SendAsync((request with { Key = MockRequest.ApiKey }).ToMessage());
        using var actual = await _gateway.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, actual.StatusCode);
        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), await actual.Content.ReadAsByteArrayAsync());
        var seen = await environment.MockClient.GetFromJsonAsync<Capture>($"/mock/captures/{capture}");
        Assert.Equal((path, "Bearer mock-key", request.Body), (seen!.Path, seen.Headers["Authorization"], seen.Body));

        var record = await _gateway.WaitForRecordAsync(actual);
        Assert.Equal(("agent", stream, "openai/gpt-6-luna", UsageStatus.Reported), (record.Endpoint, record.Streamed, record.ServedModel, record.UsageStatus));

        // 6,000 fresh input at $0.10, 4,000 cache reads at $0.01 and 1,000 output at $0.50 per million: $0.00114.
        // Two fast searches at $1 and three fetches at $0.50 per 1,000: $0.0035.
        Assert.Equal((PricingStatus.Priced, 0.00464m, 0.00464m), (record.PricingStatus, record.CostUsd, record.ProviderReportedCostUsd));
        Assert.Equal(0.0035m, record.PriceSnapshot!.ToolFeesUsd);
        Assert.Null(record.Note);
    }

    [Fact]
    public async Task An_effort_level_is_reserved_and_priced_with_the_model_and_tier_it_runs()
    {
        var request = Agent(AgentBody(model: null, effort: "fast", tools: "[]"));
        request.Mock["Tools"] = "search_web=1";
        using var response = await _gateway.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var record = await _gateway.WaitForRecordAsync(response);

        // gpt-6-luna at the priority tier (twice $0.10, $0.01 and $0.50) and one fast search.
        Assert.Equal(("effort:fast", "openai/gpt-6-luna"), (record.RequestedModel, record.ServedModel));
        Assert.Equal(0.00228m + 0.001m, record.CostUsd);
        Assert.Equal("fast", Assert.Single(record.PriceSnapshot!.Calls).Tier);
    }

    [Fact]
    public async Task An_effort_level_whose_model_has_no_published_price_is_refused_before_it_is_sent()
    {
        var capture = Guid.NewGuid().ToString();
        var request = Agent(AgentBody(model: null, effort: "high"));
        request.Mock["Capture"] = capture;
        using var response = await _gateway.SendAsync(request);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("unpriced_model", error.GetProperty("code").GetString());
        Assert.Contains("openai/gpt-6.1-terra", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await environment.MockClient.GetAsync($"/mock/captures/{capture}")).StatusCode);
    }

    [Theory]
    [InlineData("no-usage", RequestOutcome.Completed)]
    [InlineData("failed", RequestOutcome.UpstreamError)]
    public async Task A_stream_that_ends_without_usage_has_an_unknown_cost_and_keeps_its_reservation(string scenario, RequestOutcome outcome)
    {
        var request = Agent(AgentBody(stream: true));
        request.Mock["Scenario"] = scenario;
        using var response = await _gateway.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal((outcome, UsageStatus.Unknown, null), (record.Outcome, record.UsageStatus, record.CostUsd));
        Assert.True(record.BudgetChargeUsd > 0.0025m); // At least the reserved searches.
    }

    [Fact]
    public async Task An_incomplete_run_still_reports_and_costs_its_usage()
    {
        var request = Agent(AgentBody(stream: true));
        request.Mock["Scenario"] = "incomplete";
        using var response = await _gateway.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal((RequestOutcome.Completed, UsageStatus.Reported, 0.00464m), (record.Outcome, record.UsageStatus, record.CostUsd));
    }

    [Fact]
    public async Task Sandbox_time_is_charged_per_started_block()
    {
        var request = Agent(AgentBody(tools: """[{"type":"sandbox"}]"""));
        request.Mock["Tools"] = "sandbox_ms=1300000";
        using var response = await _gateway.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal(0.00114m + 0.06m, record.CostUsd);
    }

    [Fact]
    public async Task Parallel_runs_reserve_their_tool_fees_so_the_budget_holds()
    {
        // Each run reserves 4 calls of its prompt and 2,000 output tokens, plus 3 fast searches: about $0.007.
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.02m);
        var request = Agent(AgentBody()) with { Key = app.Key };
        request.Mock["Delay-Ms"] = "300";

        var statuses = await Task.WhenAll(Enumerable.Range(0, 30).Select(async _ =>
        {
            using var response = await _gateway.SendAsync(request);
            await response.Content.ReadAsByteArrayAsync();
            return response.StatusCode;
        }));
        var admitted = statuses.Count(s => s == HttpStatusCode.OK);
        var records = await _gateway.WaitForRecordsAsync(q => q.Where(r => r.AppId == app.App.Id && r.Outcome == RequestOutcome.Completed), admitted);

        Assert.InRange(admitted, 1, 6);
        Assert.InRange(records.Sum(r => r.CostUsd)!.Value, 0m, 0.02m + 0.00464m);
    }
}
