using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using LlmMeter.Gateway.Vertex;
using LlmMeter.MockUpstream;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace LlmMeter.Tests.Integration;

public sealed class VertexTests(TestEnvironment environment) : IAsyncLifetime
{
    private const string Model = "publishers/google/models/gemini-4-argon"; // 4 / 0.2 / 20 USD per million tokens.
    private const string Upstream = $"/google/v1beta1/projects/{VertexResponder.Project}/locations/global/{Model}";
    private const string Usage = "input=1000;cached=2000;output=300;thoughts=200";
    private GatewayHost _gateway = null!;
    private string _key = null!;

    public async ValueTask InitializeAsync()
    {
        _gateway = environment.StartGateway();
        _key = (await _gateway.CreateAppAsync()).Key;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    [Theory]
    [InlineData($"/google/v1beta1/{Model}:generateContent", ":generateContent", false)]
    [InlineData($"/google/v1beta1/{Model}:streamGenerateContent?alt=sse", ":streamGenerateContent?alt=sse", true)]
    [InlineData($"/google/v1beta1/{Model}:streamGenerateContent", ":streamGenerateContent", true)]
    [InlineData($"/google/v1beta1/projects/mock-project/locations/global/{Model}:streamGenerateContent?alt=sse", ":streamGenerateContent?alt=sse", true)]
    public async Task Requests_reach_the_configured_project_unchanged_and_are_metered(string path, string action, bool stream)
    {
        var capture = Guid.NewGuid().ToString();
        var request = new LlmRequest(path, _key) { User = "ada", Mock = { ["Usage"] = Usage, ["Capture"] = capture } };
        var direct = (request with { Path = Upstream + action }).ToMessage();
        direct.Headers.Remove("x-goog-api-key");
        direct.Headers.Add("Authorization", "Bearer mock-key");

        using var expected = await environment.MockClient.SendAsync(direct);
        using var actual = await _gateway.SendAsync(request);
        Assert.Equal(expected.Content.Headers.ContentType, actual.Content.Headers.ContentType);
        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), await actual.Content.ReadAsByteArrayAsync());

        var seen = await environment.MockClient.GetFromJsonAsync<Capture>($"/mock/captures/{capture}");
        Assert.Equal((Upstream + action, request.Body), (seen!.Path, seen.Body));

        var record = await _gateway.WaitForRecordAsync(actual);
        Assert.Equal((Gateway.Provider.Google, "gemini-4-argon", UsageStatus.Reported, stream), (record.Provider, record.ServedModel, record.UsageStatus, record.Streamed));
        Assert.Equal((1000, 2000, 500, 200), (record.InputTokens, record.CachedInputTokens, record.OutputTokens, record.ReasoningTokens));
        Assert.Equal(0.0144m, record.CostUsd); // Thoughts are billed as output.
    }

    [Theory]
    [InlineData("/google/v1/projects/someone-else/locations/global/publishers/google/models/gemini-4-argon:generateContent", null, 403)]
    [InlineData("/google/v1/projects/mock-project/locations/europe-west1/publishers/google/models/gemini-4-argon:generateContent", null, 403)]
    [InlineData(LlmRequest.Gemini, """{"contents":[],"cachedContent":"projects/someone-else/locations/global/cachedContents/1"}""", 403)]
    [InlineData(LlmRequest.Gemini, """{"contents":[],"cached_content":"projects\/someone-else/locations/global/cachedContents/1"}""", 403)]
    [InlineData(LlmRequest.Gemini, """{"tools":[{"retrieval":{"vertexAiSearch":{"datastore":"projects/someone-else/locations/eu/x"}}}],"contents":[]}""", 403)]
    [InlineData("/google/v1/publishers/google/models/..%2F..%2Fsecret:generateContent", null, 404)]
    [InlineData("/google/v1/publishers/google/models/gemini-4-argon:predict", null, 404)]
    [InlineData("/google/v1/publishers/anthropic/models/claude-opus-5-5:rawPredict", null, 404)]
    [InlineData("/google/v1beta/models/gemini-4-argon:generateContent", null, 404)]
    public async Task Nothing_but_gemini_in_the_configured_project_can_be_reached(string path, string? body, int status)
    {
        var capture = Guid.NewGuid().ToString();
        using var response = await _gateway.SendAsync(new LlmRequest(path, _key) { CustomBody = body, Mock = { ["Capture"] = capture } });

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(status, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await environment.MockClient.GetAsync($"/mock/captures/{capture}")).StatusCode);
    }

    [Theory]
    [InlineData("""{"contents":[{"role":"user","parts":[{"text":"projects/someone-else/locations/global"}]}]}""")]
    [InlineData("""{"contents":[],"cachedContent":"projects/mock-project/locations/global/cachedContents/1"}""")]
    public async Task Prompt_text_and_own_resources_may_name_a_project(string body)
    {
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Gemini, _key) { CustomBody = body });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Clients_cannot_pass_on_google_credentials_or_billing_options()
    {
        var capture = Guid.NewGuid().ToString();
        var message = new LlmRequest(LlmRequest.GeminiStream + "&key=client-key&access_token=client-token", _key) { Mock = { ["Capture"] = capture } }.ToMessage();
        message.Headers.Add("Authorization", "Bearer client-google-token");
        message.Headers.Add("x-goog-user-project", "someone-else");

        using var response = await _gateway.Client.SendAsync(message);
        var seen = await environment.MockClient.GetFromJsonAsync<Capture>($"/mock/captures/{capture}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.EndsWith(":streamGenerateContent?alt=sse", seen!.Path, StringComparison.Ordinal);
        Assert.Equal("Bearer mock-key", seen.Headers["Authorization"]);
        Assert.DoesNotContain("x-goog-user-project", seen.Headers.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Counting_tokens_is_forwarded_without_a_record()
    {
        using var response = await _gateway.SendAsync(new LlmRequest($"/google/v1beta1/{Model}:countTokens", _key));

        Assert.Equal(42, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("totalTokens").GetInt32());
        Assert.False(response.Headers.Contains("X-Meter-Request-Id"));
    }

    [Fact]
    public async Task Priority_traffic_and_searches_have_their_own_prices()
    {
        var message = new LlmRequest(LlmRequest.GeminiStream, _key) { Mock = { ["Usage"] = "input=1000000;output=0", ["Scenario"] = "web-search" } }.ToMessage();
        message.Headers.Add("X-Vertex-AI-LLM-Shared-Request-Type", "priority");
        using var response = await _gateway.Client.SendAsync(message);

        Assert.Equal(7.2m + 0.028m, (await _gateway.WaitForRecordAsync(response)).CostUsd); // Two queries in all, though every chunk repeats them.
    }

    [Fact]
    public async Task A_regional_location_is_used_in_the_url_and_in_the_price()
    {
        await using var regional = environment.StartGateway(configure: b => b.UseSetting("Proxy:Google:Location", "europe-west1"));
        var app = await regional.CreateAppAsync();
        var capture = Guid.NewGuid().ToString();

        using var response = await regional.SendAsync(new LlmRequest(LlmRequest.Gemini, app.Key) { Mock = { ["Usage"] = "input=1000000;output=0", ["Capture"] = capture } });
        var seen = await environment.MockClient.GetFromJsonAsync<Capture>($"/mock/captures/{capture}");

        Assert.Contains("/locations/europe-west1/", seen!.Path, StringComparison.Ordinal);
        Assert.Equal(4.4m, (await regional.WaitForRecordAsync(response)).CostUsd);
    }

    [Theory]
    [InlineData("cut", UsageStatus.Estimated, RequestOutcome.UpstreamInterrupted)]
    [InlineData("no-usage", UsageStatus.Estimated, RequestOutcome.Completed)]
    public async Task Streams_without_final_usage_are_estimated(string scenario, UsageStatus status, RequestOutcome outcome)
    {
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.GeminiStream, _key) { Mock = { ["Scenario"] = scenario } });
        try
        {
            await response.Content.ReadAsByteArrayAsync();
        }
        catch (HttpRequestException)
        {
            // The connection was cut on purpose.
        }

        var record = await _gateway.WaitForRecordAsync(response);
        Assert.Equal((status, outcome, PricingStatus.Priced), (record.UsageStatus, record.Outcome, record.PricingStatus));
        Assert.True(record.OutputTokens > 0);
    }

    [Fact]
    public async Task Every_request_asks_for_a_current_token()
    {
        var tokens = new FakeTokens("expired-token", MockRequest.ApiKey);
        await using var gateway = StartWith(tokens);
        var app = await gateway.CreateAppAsync();

        using var rejected = await gateway.SendAsync(new LlmRequest(LlmRequest.Gemini, app.Key));
        using var accepted = await gateway.SendAsync(new LlmRequest(LlmRequest.Gemini, app.Key));

        Assert.Equal(("provider_rejected_key", HttpStatusCode.BadGateway), (rejected.Headers.GetValues("X-Meter-Error").Single(), rejected.StatusCode));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task Without_a_token_nothing_is_sent_or_charged()
    {
        await using var gateway = StartWith(new FakeTokens());
        var app = await gateway.CreateAppAsync();

        using var response = await gateway.SendAsync(new LlmRequest(LlmRequest.Gemini, app.Key));
        var record = await gateway.WaitForRecordAsync(response);

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "google_credentials_unavailable"), (response.StatusCode, response.Headers.GetValues("X-Meter-Error").Single()));
        Assert.DoesNotContain("secret detail", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal((UsageStatus.None, 0m, 0m), (record.UsageStatus, record.CostUsd, record.BudgetChargeUsd));
    }

    [Fact]
    public async Task Gemini_is_off_without_a_project()
    {
        await using var gateway = environment.StartGateway(configure: b => b.UseSetting("Proxy:Google:Project", ""));
        var app = await gateway.CreateAppAsync();

        using var response = await gateway.SendAsync(new LlmRequest(LlmRequest.Gemini, app.Key));

        Assert.Equal("provider_not_configured", response.Headers.GetValues("X-Meter-Error").Single());
    }

    private GatewayHost StartWith(IGoogleTokenSource tokens) =>
        environment.StartGateway(configure: b => b.ConfigureTestServices(services => services.AddSingleton(tokens)));

    private sealed class FakeTokens(params string[] tokens) : IGoogleTokenSource
    {
        private readonly Queue<string> _tokens = new(tokens);

        public Task<string> GetTokenAsync(CancellationToken cancellationToken) =>
            _tokens.TryDequeue(out var token) ? Task.FromResult(token) : throw new InvalidOperationException("secret detail");
    }
}
