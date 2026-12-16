using System.Net.Http.Json;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Reports;
using LlmMeter.Gateway.Usage;

namespace LlmMeter.Tests.Integration;

public sealed class ReportTests(TestEnvironment environment) : IAsyncLifetime
{
    private GatewayHost _gateway = null!;

    public async ValueTask InitializeAsync()
    {
        _gateway = environment.StartGateway();
        var key = (await _gateway.CreateAppAsync()).Key;

        // Opus 5.5 output: 20 USD per million tokens. Ada spends 3 dollars, Bob 1, and somebody without a name 2.
        LlmRequest[] requests =
        [
            Ask("ada", "chat", 100_000), Ask("ada", "search", 50_000), Ask("bob", "chat", 50_000), Ask(null, "chat", 100_000),
            Ask("bob", "chat", 0) with { Model = "claude-imaginary" },
            Ask("bob", "chat", 0) with { Mock = new() { ["Scenario"] = "error-500" } },
        ];
        foreach (var request in requests)
        {
            using var response = await _gateway.SendAsync(request with { Key = key });
            await _gateway.WaitForRecordAsync(response);
        }

        static LlmRequest Ask(string? user, string feature, int output) =>
            new(LlmRequest.Messages, "") { User = user, Feature = feature, Mock = { ["Usage"] = $"input=0;output={output}" } };
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    private async Task<T> GetAsync<T>(string path) => (await _gateway.Admin.GetFromJsonAsync<T>(path, GatewayHost.Json))!;

    [Fact]
    public async Task Summary_counts_missing_costs_instead_of_hiding_them()
    {
        var summary = await GetAsync<SummaryResponse>("/api/reports/summary");

        Assert.Equal(6m, summary.CostUsd);
        Assert.Equal((6, 1, 1, 1), (summary.Requests, summary.UnknownCostRequests, summary.UnpricedRequests, summary.FailedRequests));
    }

    [Theory]
    [InlineData("user=ada", 3)]
    [InlineData("user=", 2)]
    [InlineData("feature=chat&user=ada", 2)]
    [InlineData("model=claude-imaginary", 0)]
    [InlineData("provider=Anthropic", 6)]
    [InlineData("provider=OpenAI", 0)]
    public async Task Filters_combine(string query, decimal expected) =>
        Assert.Equal(expected, (await GetAsync<SummaryResponse>($"/api/reports/summary?{query}")).CostUsd);

    [Theory]
    [InlineData("User", "ada,,bob", "3,2,1")]
    [InlineData("Feature", "chat,search", "5,1")]
    [InlineData("Model", "claude-opus-5-5,claude-imaginary", "6,0")]
    [InlineData("Provider", "Anthropic", "6")]
    public async Task Breakdowns_put_the_biggest_spender_first(string dimension, string keys, string costs)
    {
        var rows = await GetAsync<List<BreakdownRow>>($"/api/reports/breakdown?by={dimension}");

        Assert.Equal(keys.Split(','), rows.Select(r => r.Key ?? ""));
        Assert.Equal(costs.Split(',').Select(decimal.Parse), rows.Select(r => r.CostUsd));
        Assert.All(rows, r => Assert.Equal(1, r.ActiveDays));
    }

    [Theory]
    [InlineData("Day", 24)]
    [InlineData("Week", 7)]
    [InlineData("Month", 30)]
    public async Task Time_series_have_a_point_for_every_bucket(string range, int expected)
    {
        var series = await GetAsync<TimeSeriesResponse>($"/api/reports/timeseries?range={range}");

        Assert.Equal(expected, series.Points.Count);
        Assert.Equal(6m, series.Points.Sum(p => p.CostUsd));
        Assert.Equal(1, series.Points.Sum(p => p.UnknownCostRequests));
    }

    [Fact]
    public async Task Requests_with_an_unknown_cost_can_be_listed()
    {
        var rows = await GetAsync<List<RequestRow>>("/api/reports/requests?unknownCost=true");

        Assert.Equal("claude-imaginary", Assert.Single(rows).Model);
    }

    [Fact]
    public async Task Requests_are_paged_from_newest_to_oldest()
    {
        var first = await GetAsync<List<RequestRow>>("/api/reports/requests?limit=4");
        var second = await GetAsync<List<RequestRow>>($"/api/reports/requests?limit=4&before={first[^1].Id}");

        Assert.Equal((4, 2), (first.Count, second.Count));
        Assert.Equal(first.Concat(second).OrderByDescending(r => r.StartedAt), first.Concat(second));
        Assert.Equal((RequestOutcome.UpstreamError, 500), (first[0].Outcome, first[0].StatusCode));
        Assert.Equal(PricingStatus.Unpriced, first[1].PricingStatus);
        Assert.Equal(20m, first[2].PriceSnapshot!.Calls[0].RatesPerMillion.Output);
    }

    [Fact]
    public async Task Meta_warns_about_the_mock_provider_and_about_unpriced_models()
    {
        var meta = await GetAsync<MetaResponse>("/api/meta");

        Assert.All(meta.Providers, p => Assert.True(p is { HasKey: true, IsOfficial: false }));

        // Perplexity no longer publishes prices for its Sonar models.
        Assert.All(meta.Providers, p => Assert.Equal(p.Provider != Gateway.Provider.Perplexity, p.PricedModels > 0));
        Assert.Equal(Enum.GetValues<Gateway.Provider>().Order(), meta.Providers.Select(p => p.Provider).Order());
        Assert.True(meta.UnpricedModelsAllowed); // These tests run in Development.
    }
}
