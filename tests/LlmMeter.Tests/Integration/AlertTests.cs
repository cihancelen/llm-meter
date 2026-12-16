using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlmMeter.Gateway.Alerts;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Data;
using LlmMeter.MockUpstream;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LlmMeter.Tests.Integration;

public sealed class AlertTests(TestEnvironment environment) : IAsyncLifetime
{
    private const string Secret = "test-webhook-secret";
    private readonly string _hook = Guid.NewGuid().ToString("N");
    private readonly string _database = $"test_{Guid.NewGuid():N}";
    private GatewayHost _gateway = null!;

    public ValueTask InitializeAsync()
    {
        _gateway = Start();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _gateway.DisposeAsync();

    private GatewayHost Start(string? status = null) => environment.StartGateway(_database, b =>
    {
        b.UseSetting("Alerts:WebhookUrl", new Uri(environment.MockClient.BaseAddress!, $"/mock/webhooks/{_hook}{status}").ToString());
        b.UseSetting("Alerts:Secret", Secret);
        b.UseSetting("Alerts:CheckInterval", "01:00:00"); // The tests check when they want to.
        b.UseSetting("Alerts:RetryDelay", "00:00:00.010");
    });

    private static Task CheckAsync(GatewayHost gateway) => gateway.Services.GetRequiredService<BudgetAlertService>().CheckAsync(CancellationToken.None);

    private async Task<WebhookCall[]> CallsAsync() => (await environment.MockClient.GetFromJsonAsync<WebhookCall[]>($"/mock/webhooks/{_hook}"))!;

    /// <summary>gpt-6.2-sol: 1,000 input tokens at $2 and 1,000 output tokens at $10 per million, so $0.012 each.</summary>
    private static async Task SpendAsync(GatewayHost gateway, string key, int requests, string user = "user-1")
    {
        for (var i = 0; i < requests; i++)
        {
            using var response = await gateway.SendAsync(new LlmRequest(LlmRequest.Chat, key) { User = user, Mock = { ["Usage"] = "input=1000;output=1000" } });
            await response.Content.ReadAsByteArrayAsync();
            await gateway.WaitForRecordAsync(response);
        }
    }

    [Fact]
    public async Task Each_threshold_is_sent_once_per_period_with_a_signature()
    {
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.10m);

        await SpendAsync(_gateway, app.Key, 6); // $0.072: below 80%.
        await CheckAsync(_gateway);
        Assert.Empty(await CallsAsync());

        await SpendAsync(_gateway, app.Key, 1); // $0.084
        await CheckAsync(_gateway);
        await CheckAsync(_gateway);
        var first = Assert.Single(await CallsAsync());

        await SpendAsync(_gateway, app.Key, 2); // $0.108
        await CheckAsync(_gateway);
        await SpendAsync(_gateway, app.Key, 1);
        await CheckAsync(_gateway);
        var calls = await CallsAsync();
        Assert.Equal(2, calls.Length);

        var alerts = calls.Select(c => JsonSerializer.Deserialize<BudgetAlertMessage>(c.Body, GatewayHost.Json)!).ToList();
        Assert.Equal([80, 100], alerts.Select(a => a.ThresholdPercent));
        Assert.Equal(("budget.threshold", "App", null, 0.084m), (alerts[0].Type, alerts[0].Scope, alerts[0].Subject, alerts[0].SpentUsd));
        Assert.StartsWith("LLM Meter: app ", alerts[0].Text, StringComparison.Ordinal);
        Assert.Contains("84%", alerts[0].Text, StringComparison.Ordinal);

        var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(first.Body)));
        Assert.Equal(expected, first.Signature);
    }

    [Fact]
    public async Task A_budget_for_each_user_alerts_per_user_and_a_restart_sends_nothing_twice()
    {
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.User, limit: 0.01m);

        await SpendAsync(_gateway, app.Key, 1, "user-a");
        await SpendAsync(_gateway, app.Key, 1, "user-b");
        await CheckAsync(_gateway);
        var alerts = (await CallsAsync()).Select(c => JsonSerializer.Deserialize<BudgetAlertMessage>(c.Body, GatewayHost.Json)!).ToList();
        Assert.Equal(["user-a", "user-b"], alerts.Select(a => a.Subject).Order());
        Assert.All(alerts, a => Assert.Equal(100, a.ThresholdPercent)); // Straight past 80%: only the highest is sent.

        await _gateway.DisposeAsync();
        _gateway = Start();
        await CheckAsync(_gateway);
        Assert.Equal(2, (await CallsAsync()).Length);
    }

    [Fact]
    public async Task A_failing_webhook_is_tried_three_times_and_not_again_in_later_checks()
    {
        await _gateway.DisposeAsync();
        _gateway = Start("?status=500");
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.01m);
        await SpendAsync(_gateway, app.Key, 1);

        await CheckAsync(_gateway);
        await CheckAsync(_gateway);

        Assert.Equal(3, (await CallsAsync()).Length);
    }

    [Fact]
    public async Task An_alert_is_still_sent_after_the_database_was_unavailable()
    {
        var app = await _gateway.CreateAppAsync();
        await _gateway.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.01m);
        await SpendAsync(_gateway, app.Key, 1);

        await RenameAlertsTableAsync("budget_alerts", "budget_alerts_away");
        await Assert.ThrowsAnyAsync<Exception>(() => CheckAsync(_gateway));
        Assert.Empty(await CallsAsync());

        await RenameAlertsTableAsync("budget_alerts_away", "budget_alerts");
        await CheckAsync(_gateway);
        await CheckAsync(_gateway);
        Assert.Single(await CallsAsync());
    }

    /// <summary>Makes every query for alerts fail, as a database that cannot be reached would.</summary>
    private async Task RenameAlertsTableAsync(string from, string to)
    {
        await using var db = await _gateway.Services.GetRequiredService<IDbContextFactory<MeterDbContext>>().CreateDbContextAsync();
#pragma warning disable EF1002 // Constant names from this class.
        await db.Database.ExecuteSqlRawAsync($"ALTER TABLE {from} RENAME TO {to}");
#pragma warning restore EF1002
    }
}
