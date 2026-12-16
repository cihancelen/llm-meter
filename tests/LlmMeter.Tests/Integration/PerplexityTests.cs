using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using LlmMeter.MockUpstream;
using LlmMeter.Tests.Pricing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace LlmMeter.Tests.Integration;

public sealed class PerplexityTests(TestEnvironment environment) : IAsyncLifetime
{
    public const string Path = "/perplexity/chat/completions";

    private GatewayHost _gateway = null!;
    private GatewayHost _priced = null!;
    private string _key = null!;
    private string _pricedKey = null!;

    public async ValueTask InitializeAsync()
    {
        _gateway = environment.StartGateway();
        _key = (await _gateway.CreateAppAsync()).Key;

        // Sonar has no published price, so the arithmetic is tested with illustrative ones.
        _priced = environment.StartGateway(configure: b => b.ConfigureTestServices(s => s.AddSingleton(IllustrativePerplexityPrices.Book)));
        _pricedKey = (await _priced.CreateAppAsync()).Key;
    }

    public async ValueTask DisposeAsync()
    {
        await _gateway.DisposeAsync();
        await _priced.DisposeAsync();
    }

    /// <summary>The body ExampleApp's providerCall.ts sends: its sanitized parameters first, then model, messages and stream.</summary>
    public static string ExampleAppBody(string model = "sonar-pro", string? contextSize = "high", bool stream = false, int maxTokens = 1800)
    {
        const string Format = """{"type":"json_schema","json_schema":{"schema":{"type":"object","properties":{"competitors":{"type":"array","items":{"type":"string"}}}}}}""";
        const string Messages = """[{"role":"system","content":"You are a market research analyst. Answer in English."},{"role":"user","content":"Find the top competitors of a meal-planning app for students."}]""";
        var search = contextSize is null ? "" : $"\"web_search_options\":{{\"search_context_size\":\"{contextSize}\"}},";
        return $"{{\"temperature\":0.1,\"response_format\":{Format},{search}\"max_tokens\":{maxTokens},\"model\":\"{model}\",\"messages\":{Messages},\"stream\":{(stream ? "true" : "false")}}}";
    }

    private static LlmRequest ExampleApp(string key, string? contextSize = "high", bool stream = false, string model = "sonar-pro", string path = Path) =>
        new(path, key) { CustomBody = ExampleAppBody(model, contextSize, stream), User = "user-42", Feature = "analysis-research", Mock = { ["Usage"] = "input=1000;output=500" } };

    [Theory]
    [InlineData(Path, false)]
    [InlineData(Path, true)]
    [InlineData("/perplexity/v1/sonar", false)]
    [InlineData("/perplexity/v1/sonar", true)]
    public async Task Requests_and_answers_with_their_sources_pass_through_unchanged(string path, bool stream)
    {
        var capture = Guid.NewGuid().ToString();
        var request = ExampleApp(_key, stream: stream, path: path);
        request.Mock["Capture"] = capture;
        request.Mock["Cost"] = "0.0245";
        using var expected = await environment.MockClient.SendAsync((request with { Key = MockRequest.ApiKey }).ToMessage());
        using var actual = await _gateway.SendAsync(request);
        var bytes = await actual.Content.ReadAsByteArrayAsync();

        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), bytes);
        Assert.Contains("\"search_results\"", System.Text.Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        var seen = await environment.MockClient.GetFromJsonAsync<Capture>($"/mock/captures/{capture}");
        Assert.Equal((path, "Bearer mock-key"), (seen!.Path, seen.Headers["Authorization"]));
        Assert.Equal(request.Body, seen.Body);
        Assert.False(seen.Headers.ContainsKey("X-Meter-User"));

        var record = await _gateway.WaitForRecordAsync(actual);
        Assert.Equal((Gateway.Provider.Perplexity, "chat.completions", stream), (record.Provider, record.Endpoint, record.Streamed));
        Assert.Equal(("user-42", "analysis-research"), (record.UserId, record.Feature));
        Assert.Equal((UsageStatus.Reported, 1000L, 500L), (record.UsageStatus, record.InputTokens, record.OutputTokens));

        // No price, so no cost: the provider's own statement is kept, but not trusted.
        Assert.Equal((PricingStatus.Unpriced, null, 0.0245m), (record.PricingStatus, record.CostUsd, record.ProviderReportedCostUsd));
        Assert.Contains("not in the price file", record.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Outside_development_an_unpriced_sonar_model_is_refused_before_it_is_sent()
    {
        await using var strict = environment.StartGateway(configure: b => b.UseSetting("Proxy:RejectUnpricedModels", "true"));
        var key = (await strict.CreateAppAsync()).Key;
        var capture = Guid.NewGuid().ToString();
        var request = ExampleApp(key);
        request.Mock["Capture"] = capture;

        using var response = await strict.SendAsync(request);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("unpriced_model", error.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await environment.MockClient.GetAsync($"/mock/captures/{capture}")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_a_price_the_cost_is_the_tokens_plus_the_request_fee_of_the_context_size(bool stream)
    {
        var request = ExampleApp(_pricedKey, stream: stream);
        request.Mock["Cost"] = "0.0245";
        using var response = await _priced.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var record = await _priced.WaitForRecordAsync(response);

        // 1,000 × $3 + 500 × $15 per million, plus $14 per 1,000 requests with a high context size.
        Assert.Equal((PricingStatus.Priced, 0.0245m, 0.0245m), (record.PricingStatus, record.CostUsd, record.ProviderReportedCostUsd));
        Assert.Equal((0.014m, "high"), (record.PriceSnapshot!.RequestFeeUsd, record.PriceSnapshot.SearchContext));
        Assert.Null(record.Note);
    }

    [Fact]
    public async Task A_stated_cost_that_differs_from_the_list_price_is_pointed_out()
    {
        var request = ExampleApp(_pricedKey);
        request.Mock["Cost"] = "0.0105"; // As if the request fee were left out.
        using var response = await _priced.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var record = await _priced.WaitForRecordAsync(response);

        Assert.Equal(0.0245m, record.CostUsd);
        Assert.Equal("The provider stated a cost of $0.0105, which differs from the list price.", record.Note);
    }

    [Theory]
    [InlineData("sonar", PricingStatus.Priced, 0.0065)] // Its default size is known: 1,500 tokens at $1 plus $5 per 1,000.
    [InlineData("sonar-pro", PricingStatus.Unpriced, null)] // Its default is not, so the fee could be anything.
    public async Task Without_a_context_size_only_a_documented_default_is_charged(string model, PricingStatus status, double? cost)
    {
        using var response = await _priced.SendAsync(ExampleApp(_pricedKey, contextSize: null, model: model));
        await response.Content.ReadAsByteArrayAsync();
        var record = await _priced.WaitForRecordAsync(response);

        Assert.Equal((status, (decimal?)cost), (record.PricingStatus, record.CostUsd));
    }

    [Fact]
    public async Task Units_without_a_price_make_the_cost_unknown_even_for_a_priced_model()
    {
        var request = ExampleApp(_pricedKey);
        request.Mock["Scenario"] = "extra-units";
        using var response = await _priced.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var record = await _priced.WaitForRecordAsync(response);

        Assert.Equal((PricingStatus.Unpriced, null), (record.PricingStatus, record.CostUsd));
        Assert.Contains("citation tokens and search queries", record.Note, StringComparison.Ordinal);
        Assert.True(record.BudgetChargeUsd >= 0.014m); // The reservation, fee included, stands in for the cost.
    }

    [Theory]
    [InlineData(false, UsageStatus.Unknown)]
    [InlineData(true, UsageStatus.Estimated)]
    public async Task Missing_usage_is_never_recorded_as_a_certain_cost(bool stream, UsageStatus expected)
    {
        var request = ExampleApp(_pricedKey, stream: stream);
        request.Mock["Scenario"] = "no-usage";
        using var response = await _priced.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        var record = await _priced.WaitForRecordAsync(response);

        Assert.Equal(expected, record.UsageStatus);
        Assert.True(record.BudgetChargeUsd >= 0.014m);
        if (stream)
        {
            Assert.Equal(PricingStatus.Priced, record.PricingStatus); // An estimate, marked as one, with the fee.
            Assert.True(record.CostUsd >= 0.014m);
        }
        else
        {
            Assert.Null(record.CostUsd);
        }
    }

    [Fact]
    public async Task Rate_limits_and_errors_from_perplexity_reach_the_client_unchanged_and_cost_nothing()
    {
        var request = ExampleApp(_pricedKey);
        request.Mock["Scenario"] = "error-429";
        using var expected = await environment.MockClient.SendAsync((request with { Key = MockRequest.ApiKey }).ToMessage());
        using var response = await _priced.SendAsync(request);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), response.Headers.RetryAfter!.Delta);
        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), await response.Content.ReadAsByteArrayAsync());
        Assert.False(response.Headers.Contains("X-Meter-Error"));
        var record = await _priced.WaitForRecordAsync(response);
        Assert.Equal((RequestOutcome.UpstreamError, PricingStatus.NotBilled, 0m), (record.Outcome, record.PricingStatus, record.BudgetChargeUsd));
    }

    [Fact]
    public async Task A_client_that_hangs_up_mid_stream_is_charged_an_estimate_with_the_fee()
    {
        var request = ExampleApp(_pricedKey, stream: true);
        request.Mock["Scenario"] = "stall";
        var response = await _priced.SendAsync(request);
        await (await response.Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[50]);

        response.Dispose();
        var record = await _priced.WaitForRecordAsync(response);

        Assert.Equal((RequestOutcome.ClientDisconnected, UsageStatus.Estimated), (record.Outcome, record.UsageStatus));
        Assert.Equal(0.014m, record.PriceSnapshot!.RequestFeeUsd);
    }

    [Fact]
    public async Task Parallel_searches_reserve_their_fee_so_the_budget_holds()
    {
        // Each request reserves its prompt, 100 output tokens and the $0.014 fee: about $0.016. Without the fee it
        // would reserve about $0.002, and some 25 requests would get past a $0.05 limit before the first one settles.
        var app = await _priced.CreateAppAsync();
        await _priced.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.05m);
        var request = new LlmRequest(Path, app.Key)
        {
            CustomBody = ExampleAppBody(maxTokens: 100),
            Mock = { ["Usage"] = "input=100;output=100", ["Delay-Ms"] = "300" },
        };

        var statuses = await Task.WhenAll(Enumerable.Range(0, 40).Select(async _ =>
        {
            using var response = await _priced.SendAsync(request);
            await response.Content.ReadAsByteArrayAsync();
            return response.StatusCode;
        }));
        var admitted = statuses.Count(s => s == HttpStatusCode.OK);
        var records = await _priced.WaitForRecordsAsync(q => q.Where(r => r.AppId == app.App.Id && r.Outcome == RequestOutcome.Completed), admitted);

        Assert.InRange(admitted, 1, 4);
        Assert.All(records, r => Assert.Equal(0.0158m, r.CostUsd)); // 100 × $3 + 100 × $15 per million, plus $0.014.
        Assert.InRange(records.Sum(r => r.CostUsd)!.Value, 0m, 0.05m + 0.0158m);
        Assert.All(statuses, s => Assert.True(s is HttpStatusCode.OK or HttpStatusCode.TooManyRequests));
    }
}
