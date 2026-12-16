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

        Assert.All(meta.Providers, p => Assert.True(p.PricedModels > 0));
        Assert.Equal(Enum.GetValues<Gateway.Provider>().Order(), meta.Providers.Select(p => p.Provider).Order());
        Assert.True(meta.UnpricedModelsAllowed); // These tests run in Development.
    }

    [Fact]
    public async Task Csv_export_lists_every_matching_request_and_leaves_unknown_costs_empty()
    {
        using var response = await _gateway.Admin.GetAsync("/api/reports/requests.csv?user=bob");
        var lines = (await response.Content.ReadAsStringAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.StartsWith("started_at,id,app,user,feature,provider,", lines[0], StringComparison.Ordinal);
        Assert.Equal(4, lines.Length); // Header and Bob's three requests, oldest first.

        var columns = lines[0].Split(',');
        string Field(int line, string column) => lines[line].Split(',')[Array.IndexOf(columns, column)];
        Assert.Equal(("bob", "chat", "1"), (Field(1, "user"), Field(1, "feature"), Field(1, "cost_usd")));
        Assert.Equal(("claude-imaginary", "Unpriced", ""), (Field(2, "requested_model"), Field(2, "pricing_status"), Field(2, "cost_usd")));
        Assert.Equal(("UpstreamError", "0"), (Field(3, "outcome"), Field(3, "budget_charge_usd")));
    }

    [Fact]
    public async Task Csv_export_needs_the_admin_key()
    {
        using var response = await _gateway.Client.GetAsync("/api/reports/requests.csv");

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("user-1", "user-1")]
    [InlineData("=HYPERLINK(\"https://evil.example\")", "\"'=HYPERLINK(\"\"https://evil.example\"\")\"")]
    [InlineData("+1", "\"'+1\"")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("", "")]
    public void Csv_text_is_quoted_and_never_runs_as_a_formula(string value, string expected) => Assert.Equal(expected, CsvExport.Text(value));
}
