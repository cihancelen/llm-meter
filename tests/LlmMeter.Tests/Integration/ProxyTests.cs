using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using LlmMeter.MockUpstream;

namespace LlmMeter.Tests.Integration;

public sealed class ProxyTests(TestEnvironment environment) : IAsyncLifetime
{
    private GatewayHost _gateway = null!;
    private string _key = null!;

    public async ValueTask InitializeAsync()
    {
        _gateway = environment.StartGateway();
        _key = (await _gateway.CreateAppAsync()).Key;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    public static TheoryData<string, bool> AllApis => new()
    {
        { LlmRequest.Chat, false }, { LlmRequest.Chat, true },
        { LlmRequest.Responses, false }, { LlmRequest.Responses, true },
        { LlmRequest.Messages, false }, { LlmRequest.Messages, true },
    };

    [Theory, MemberData(nameof(AllApis))]
    public async Task The_client_gets_exactly_the_bytes_the_provider_sent(string path, bool stream)
    {
        // Compare with the mock's answer to the same request sent without the gateway in between. For
        // chat streams that request includes the usage option, because the gateway adds it.
        var direct = new LlmRequest(path, MockRequest.ApiKey, Stream: stream).ToMessage();
        if (path == LlmRequest.Chat && stream)
        {
            var body = await direct.Content!.ReadAsStringAsync();
            direct.Content = new StringContent(body.Replace("{\"model\"", "{\"stream_options\":{\"include_usage\":true},\"model\"", StringComparison.Ordinal));
        }

        using var expected = await environment.MockClient.SendAsync(direct);
        using var actual = await _gateway.SendAsync(new LlmRequest(path, _key, Stream: stream));

        Assert.Equal(HttpStatusCode.OK, actual.StatusCode);
        Assert.Equal(expected.Content.Headers.ContentType, actual.Content.Headers.ContentType);
        Assert.Equal(await expected.Content.ReadAsByteArrayAsync(), await actual.Content.ReadAsByteArrayAsync());
    }

    [Theory, MemberData(nameof(AllApis))]
    public async Task Usage_and_cost_are_recorded(string path, bool stream)
    {
        using var response = await _gateway.SendAsync(new LlmRequest(path, _key, Stream: stream)
        {
            User = "ada", Feature = "chat", Mock = { ["Usage"] = "input=1000;cached=2000;write=400;output=500" },
        });
        await response.Content.ReadAsByteArrayAsync();
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal(("ada", "chat"), (record.UserId, record.Feature));
        Assert.Equal((RequestOutcome.Completed, UsageStatus.Reported, PricingStatus.Priced), (record.Outcome, record.UsageStatus, record.PricingStatus));
        Assert.Equal((1000, 2000, 400, 500), (record.InputTokens, record.CachedInputTokens, record.CacheWriteTokens, record.OutputTokens));

        // Opus 5.5: 4 / 0.2 / 5 / 20 USD per million tokens. GPT-6.2 Sol: 2 / 0.1 / 2.5 / 10.
        Assert.Equal(path == LlmRequest.Messages ? 0.0164m : 0.0082m, record.CostUsd);
        Assert.Equal(record.CostUsd, record.BudgetChargeUsd);
        Assert.Equal(stream, record.Streamed);
        Assert.NotNull(record.TimeToFirstByteMs);

        var priced = Assert.Single(record.PriceSnapshot!.Calls);
        Assert.Equal(path == LlmRequest.Messages ? 4m : 2m, priced.RatesPerMillion.Input);
        Assert.StartsWith("https://", record.PriceSnapshot.SourceUrl);
    }

    [Theory]
    [InlineData(LlmRequest.Chat)]
    [InlineData(LlmRequest.Responses)]
    [InlineData(LlmRequest.Messages)]
    public async Task Events_reach_the_client_while_the_provider_is_still_generating(string path)
    {
        // The mock sends four events and then nothing, so this would time out if anything on the way buffered.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await _gateway.SendAsync(new LlmRequest(path, _key, Stream: true) { Mock = { ["Scenario"] = "stall" } }, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        var events = 0;
        while (events < 4)
        {
            var line = await reader.ReadLineAsync(timeout.Token);
            events += line!.StartsWith("data:", StringComparison.Ordinal) ? 1 : 0;
        }

        Assert.Equal(4, events);
    }

    [Theory]
    [InlineData(LlmRequest.Chat)]
    [InlineData(LlmRequest.Messages)]
    public async Task A_client_that_hangs_up_stops_the_provider_and_is_recorded_as_an_estimate(string path)
    {
        var capture = Guid.NewGuid().ToString();
        var response = await _gateway.SendAsync(new LlmRequest(path, _key, Stream: true)
        {
            Mock = { ["Scenario"] = "stall", ["Capture"] = capture, ["Usage"] = "input=5000" },
        });
        var stream = await response.Content.ReadAsStreamAsync();
        await stream.ReadExactlyAsync(new byte[50]);

        response.Dispose();
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal((RequestOutcome.ClientDisconnected, UsageStatus.Estimated), (record.Outcome, record.UsageStatus));
        Assert.True(record.CostUsd > 0);
        if (path == LlmRequest.Messages)
        {
            Assert.Equal(5000, record.InputTokens); // Anthropic had already stated the input.
        }

        Assert.True((await GetCaptureAsync(capture, until: c => c.Aborted)).Aborted);
    }

    [Fact]
    public async Task A_client_that_leaves_before_any_answer_has_unknown_cost_but_still_uses_budget()
    {
        using var impatient = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _gateway.SendAsync(new LlmRequest(LlmRequest.Messages, _key) { User = "impatient", Mock = { ["Scenario"] = "hang" } }, impatient.Token));

        var record = (await _gateway.WaitForRecordsAsync(q => q.Where(r => r.UserId == "impatient"), 1)).Single();

        Assert.Equal((RequestOutcome.ClientDisconnected, UsageStatus.Unknown), (record.Outcome, record.UsageStatus));
        Assert.Null(record.CostUsd);
        Assert.Null(record.OutputTokens);
        Assert.True(record.BudgetChargeUsd > 0);
    }

    [Theory]
    [InlineData(LlmRequest.Chat)]
    [InlineData(LlmRequest.Messages)]
    public async Task A_provider_connection_that_breaks_also_breaks_for_the_client(string path)
    {
        using var response = await _gateway.SendAsync(new LlmRequest(path, _key, Stream: true) { Mock = { ["Scenario"] = "cut" } });

        await Assert.ThrowsAnyAsync<Exception>(() => response.Content.ReadAsByteArrayAsync());
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal((RequestOutcome.UpstreamInterrupted, UsageStatus.Estimated), (record.Outcome, record.UsageStatus));
    }

    [Fact]
    public async Task An_error_inside_a_stream_is_recorded_as_an_error()
    {
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Messages, _key, Stream: true) { Mock = { ["Scenario"] = "stream-error" } });

        Assert.Contains("overloaded_error", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal((RequestOutcome.UpstreamError, UsageStatus.Estimated), (record.Outcome, record.UsageStatus));
    }

    [Fact]
    public async Task Provider_errors_pass_through_and_cost_nothing()
    {
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Messages, _key) { Mock = { ["Scenario"] = "error-429" } });

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), response.Headers.RetryAfter?.Delta);
        Assert.False(response.Headers.Contains("X-Meter-Error"));
        Assert.Contains("Mock rate limit.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var record = await _gateway.WaitForRecordAsync(response);
        Assert.Equal((RequestOutcome.UpstreamError, UsageStatus.None, PricingStatus.NotBilled), (record.Outcome, record.UsageStatus, record.PricingStatus));
        Assert.Equal(0m, record.CostUsd);
    }

    [Fact]
    public async Task A_stream_without_usage_is_marked_as_estimated()
    {
        var app = await _gateway.CreateAppAsync(injectStreamUsage: false);
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key, Stream: true));
        var body = await response.Content.ReadAsStringAsync();
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.DoesNotContain("\"usage\"", body, StringComparison.Ordinal);
        Assert.Equal((RequestOutcome.Completed, UsageStatus.Estimated), (record.Outcome, record.UsageStatus));
        Assert.True(record.OutputTokens > 0);
        Assert.NotNull(record.Note);
    }

    [Fact]
    public async Task A_model_without_a_price_is_flagged_and_has_no_cost()
    {
        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Chat, _key, Model: "gpt-99-imaginary"));
        var record = await _gateway.WaitForRecordAsync(response);

        Assert.Equal((UsageStatus.Reported, PricingStatus.Unpriced), (record.UsageStatus, record.PricingStatus));
        Assert.Null(record.CostUsd);
        Assert.Contains("gpt-99-imaginary", record.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unpriced_models_can_be_refused()
    {
        await using var strict = environment.StartGateway(configure: b => b.UseSetting("Proxy:RejectUnpricedModels", "true"));
        var app = await strict.CreateAppAsync();

        using var response = await strict.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key, Model: "gpt-99-imaginary"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("unpriced_model", response.Headers.GetValues("X-Meter-Error").Single());
    }

    [Theory]
    [InlineData(LlmRequest.Chat, "Authorization", "Bearer mock-key")]
    [InlineData(LlmRequest.Messages, "x-api-key", "mock-key")]
    public async Task The_provider_gets_its_own_key_and_nothing_about_the_gateway(string path, string header, string expected)
    {
        var capture = Guid.NewGuid().ToString();
        var request = new LlmRequest(path, _key) { User = "ada", Feature = "chat", Mock = { ["Capture"] = capture } };
        using var response = await _gateway.SendAsync(request);
        var seen = await GetCaptureAsync(capture);

        Assert.Equal(expected, seen.Headers[header]);
        Assert.Equal(request.Body, seen.Body);
        Assert.DoesNotContain(seen.Headers, h => h.Key.StartsWith("X-Meter", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(seen.Headers, h => h.Value.Contains(_key, StringComparison.Ordinal));
        Assert.Equal(path == LlmRequest.Messages, seen.Headers.ContainsKey("anthropic-version"));
    }

    [Fact]
    public async Task A_rejected_provider_key_is_not_shown_to_the_client()
    {
        await using var misconfigured = environment.StartGateway(configure: b => b.UseSetting("Proxy:Providers:OpenAI:ApiKey", "wrong-provider-key"));
        var app = await misconfigured.CreateAppAsync();

        using var response = await misconfigured.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("provider_rejected_key", response.Headers.GetValues("X-Meter-Error").Single());
        Assert.DoesNotContain("wrong-provider-key", response + await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreachable_provider_gives_502_and_is_not_billed()
    {
        await using var offline = environment.StartGateway(configure: b => b.UseSetting("Proxy:Providers:OpenAI:BaseUrl", "http://127.0.0.1:1"));
        var app = await offline.CreateAppAsync();

        using var response = await offline.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key));
        var record = await offline.WaitForRecordAsync(response);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal((RequestOutcome.UpstreamInterrupted, PricingStatus.NotBilled), (record.Outcome, record.PricingStatus));
    }

    [Theory]
    [InlineData(LlmRequest.Chat)]
    [InlineData(LlmRequest.Messages)]
    public async Task Requests_without_a_valid_gateway_key_are_refused(string path)
    {
        using var response = await _gateway.SendAsync(new LlmRequest(path, "llmm_wrong"));
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(path == LlmRequest.Messages, error.TryGetProperty("type", out _)); // Each SDK gets its own error shape.
    }

    [Fact]
    public async Task A_revoked_key_stops_working_at_once()
    {
        var app = await _gateway.CreateAppAsync();
        (await _gateway.Admin.PostAsync($"/api/apps/{app.App.Id}/revoke", null)).EnsureSuccessStatusCode();

        using var response = await _gateway.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/openai/v1/embeddings")]
    [InlineData("/openai/v1/images/generations")]
    [InlineData("/anthropic/v1/messages/batches")]
    public async Task Endpoints_that_cannot_be_metered_are_refused(string path)
    {
        using var response = await _gateway.SendAsync(new LlmRequest(path, _key));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("endpoint_not_supported", response.Headers.GetValues("X-Meter-Error").Single());
    }

    [Fact]
    public async Task Free_endpoints_are_forwarded()
    {
        using var response = await _gateway.SendAsync(new LlmRequest("/anthropic/v1/messages/count_tokens", _key));

        Assert.Contains("42", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apps_over_the_rate_limit_get_429()
    {
        await using var limited = environment.StartGateway(configure: b => b.UseSetting("Proxy:RequestsPerMinutePerApp", "2"));
        var app = await limited.CreateAppAsync();
        var other = await limited.CreateAppAsync();

        for (var i = 0; i < 2; i++)
        {
            using var allowed = await limited.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key));
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }

        using var refused = await limited.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key));
        using var unaffected = await limited.SendAsync(new LlmRequest(LlmRequest.Chat, other.Key));

        Assert.Equal("rate_limited", refused.Headers.GetValues("X-Meter-Error").Single());
        Assert.NotNull(refused.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, unaffected.StatusCode);
    }

    private async Task<Capture> GetCaptureAsync(string id, Func<Capture, bool>? until = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var capture = (await environment.MockClient.GetFromJsonAsync<Capture>($"/mock/captures/{id}"))!;
            if (until is null || until(capture) || attempt == 100)
            {
                return capture;
            }

            await Task.Delay(25);
        }
    }
}
