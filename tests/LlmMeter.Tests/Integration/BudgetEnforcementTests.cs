using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Usage;

namespace LlmMeter.Tests.Integration;

public sealed class BudgetEnforcementTests(TestEnvironment environment) : IAsyncLifetime
{
    // Opus 5.5 output costs 20 USD per million tokens, so this answer costs exactly one dollar.
    private const string OneDollar = "input=0;output=50000";

    private GatewayHost _gateway = null!;

    public ValueTask InitializeAsync()
    {
        _gateway = environment.StartGateway();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    private static LlmRequest Ask(string key, string user = "ada", string usage = OneDollar) =>
        new(LlmRequest.Messages, key) { User = user, Feature = "chat", Mock = { ["Usage"] = usage } };

    private static async Task<HttpStatusCode> SendAsync(GatewayHost gateway, LlmRequest request)
    {
        using var response = await gateway.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        return response.StatusCode;
    }

    [Fact]
    public async Task An_expensive_user_is_stopped_and_others_are_not()
    {
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.User, limit: 5m);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, await SendAsync(_gateway, Ask(app.Key)));
        }

        using var refused = await _gateway.SendAsync(Ask(app.Key));
        var error = (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("budget_exceeded", refused.Headers.GetValues("X-Meter-Error").Single());
        Assert.Equal("false", refused.Headers.GetValues("x-should-retry").Single());
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value, TimeSpan.Zero, TimeSpan.FromDays(1));
        Assert.Contains("Daily budget of $5.00 for user 'ada' is used up.", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, await SendAsync(_gateway, Ask(app.Key, user: "bob")));

        var record = await _gateway.WaitForRecordAsync(refused);
        Assert.Equal((RequestOutcome.BudgetBlocked, 0m), (record.Outcome, record.CostUsd));
    }

    [Fact]
    public async Task A_request_after_one_that_used_up_the_budget_is_told_so_at_once()
    {
        // $0.00012, below the request's own reservation (100 output tokens), so its hold is settled later, in a batch.
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.0001m);
        var request = new LlmRequest(LlmRequest.Chat, app.Key) { Mock = { ["Usage"] = "input=10;output=10" } };
        Assert.Equal(HttpStatusCode.OK, await SendAsync(_gateway, request));

        using var refused = await _gateway.SendAsync(request);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("budget_exceeded", refused.Headers.GetValues("X-Meter-Error").Single());
        Assert.Equal("false", refused.Headers.GetValues("x-should-retry").Single());
        await _gateway.WaitForRecordAsync(refused);
        Assert.Equal(2, (await _gateway.QueryAsync(q => q.Where(r => r.AppId == app.App.Id))).Count);
    }

    [Fact]
    public async Task Parallel_requests_overshoot_by_a_bounded_amount()
    {
        // Each request reserves 100 output tokens (its max_tokens) plus its prompt: a little over $0.002. The mock
        // answers with exactly 100 tokens, so the estimates are close and the limit holds under load.
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.02m);
        var request = Ask(app.Key, usage: "input=50;output=100");
        request.Mock["Delay-Ms"] = "300";

        var statuses = await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => SendAsync(_gateway, request)));
        var admitted = statuses.Count(s => s == HttpStatusCode.OK);
        var spent = (await _gateway.WaitForRecordsAsync(q => q.Where(r => r.Outcome == RequestOutcome.Completed), admitted)).Sum(r => r.CostUsd);

        Assert.InRange(admitted, 1, 10);
        Assert.InRange(spent!.Value, 0m, 0.0222m); // The limit plus one request.
        Assert.All(statuses, s => Assert.True(s is HttpStatusCode.OK or HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task Raising_the_limit_lets_the_user_continue()
    {
        var app = await _gateway.CreateAppAsync();
        var budget = await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.User, limit: 1m);
        await SendAsync(_gateway, Ask(app.Key));
        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(_gateway, Ask(app.Key)));

        (await _gateway.Admin.PutAsJsonAsync($"/api/budgets/{budget.Id}", new UpdateBudgetRequest(10m))).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.OK, await SendAsync(_gateway, Ask(app.Key)));
    }

    [Fact]
    public async Task Spend_survives_a_restart()
    {
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.User, limit: 1m);
        await SendAsync(_gateway, Ask(app.Key));
        await _gateway.DisposeAsync();

        await using var restarted = environment.StartGateway(_gateway.Database);

        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(restarted, Ask(app.Key)));
        var status = Assert.Single((await restarted.Admin.GetFromJsonAsync<List<BudgetStatusResponse>>("/api/budgets", GatewayHost.Json))!);
        Assert.Equal(new SubjectSpend("ada", 1m, 0m), Assert.Single(status.TopSpenders));
        Assert.Equal(1, status.SubjectsOverLimit);
    }

    [Fact]
    public async Task The_admin_api_does_not_accept_gateway_keys()
    {
        var app = await _gateway.CreateAppAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/apps") { Headers = { Authorization = new("Bearer", app.Key) } };

        Assert.Equal(HttpStatusCode.Unauthorized, (await _gateway.Client.SendAsync(request)).StatusCode);
    }
}
