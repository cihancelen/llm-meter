using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.Gateway.Alerts;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Cluster;
using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Security;
using LlmMeter.Gateway.Usage;
using LlmMeter.MockUpstream;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LlmMeter.Tests.Integration;

/// <summary>Two gateways that share nothing but the database, as they would behind a load balancer.</summary>
public sealed class MultiInstanceTests(TestEnvironment environment) : IAsyncLifetime
{
    private readonly string _database = $"test_{Guid.NewGuid():N}";
    private readonly string _hook = Guid.NewGuid().ToString("N");
    private GatewayHost _a = null!;
    private GatewayHost _b = null!;

    public ValueTask InitializeAsync()
    {
        _a = Start();
        _b = Start();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    private GatewayHost Start(Action<IWebHostBuilder>? configure = null) => environment.StartGateway(_database, b =>
    {
        configure?.Invoke(b);
        b.UseSetting("Cluster:SyncInterval", "00:00:00.200");
        b.UseSetting("Cluster:InstanceTimeout", "00:00:01");
        b.UseSetting("Alerts:WebhookUrl", new Uri(environment.MockClient.BaseAddress!, $"/mock/webhooks/{_hook}").ToString());
        b.UseSetting("Alerts:CheckInterval", "01:00:00"); // The tests check when they want to.
    });

    private static async Task<HttpStatusCode> SendAsync(GatewayHost gateway, LlmRequest request)
    {
        using var response = await gateway.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        return response.StatusCode;
    }

    [Fact]
    public async Task Two_instances_reserving_at_the_same_moment_keep_the_budget()
    {
        // As in BudgetEnforcementTests: each request reserves a little over $0.002 and costs about that.
        var app = await _a.CreateAppAsync();
        await _a.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.02m);
        await RestartBAsync();
        var request = new LlmRequest(LlmRequest.Messages, app.Key) { User = "ada", Mock = { ["Usage"] = "input=50;output=100", ["Delay-Ms"] = "300" } };

        var statuses = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => SendAsync(i % 2 == 0 ? _a : _b, request)));
        var admitted = statuses.Count(s => s == HttpStatusCode.OK);
        var spent = (await _a.WaitForRecordsAsync(q => q.Where(r => r.AppId == app.App.Id && r.Outcome == RequestOutcome.Completed), admitted)).Sum(r => r.CostUsd);

        Assert.InRange(admitted, 1, 10);
        Assert.InRange(spent!.Value, 0m, 0.0222m); // The limit plus one request, the bound of a single instance.
    }

    [Fact]
    public async Task Spend_on_one_instance_stops_the_user_on_the_other()
    {
        var app = await _a.CreateAppAsync();
        await _a.CreateBudgetAsync(app.App.Id, BudgetScope.User, limit: 1m);
        await RestartBAsync();
        var request = new LlmRequest(LlmRequest.Messages, app.Key) { User = "ada", Mock = { ["Usage"] = "input=0;output=50000" } }; // $1

        Assert.Equal(HttpStatusCode.OK, await SendAsync(_a, request));
        await _a.WaitForRecordsAsync(q => q.Where(r => r.AppId == app.App.Id), 1);

        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(_b, request));
    }

    [Fact]
    public async Task An_alert_for_spend_on_both_instances_is_sent_once()
    {
        // gpt-6.2-sol: $0.012 per request. Five on each instance make $0.12 of a $0.10 budget, $0.06 on each.
        var app = await _a.CreateAppAsync();
        await _a.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0.10m);
        await RestartBAsync();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            SendAsync(i % 2 == 0 ? _a : _b, new LlmRequest(LlmRequest.Chat, app.Key) { Mock = { ["Usage"] = "input=1000;output=1000" } })));
        await _a.WaitForRecordsAsync(q => q.Where(r => r.AppId == app.App.Id), 10);

        await Task.WhenAll(CheckAsync(_a), CheckAsync(_b), CheckAsync(_a), CheckAsync(_b));

        var calls = (await environment.MockClient.GetFromJsonAsync<WebhookCall[]>($"/mock/webhooks/{_hook}"))!;
        var alert = JsonSerializer.Deserialize<BudgetAlertMessage>(Assert.Single(calls).Body, GatewayHost.Json)!;
        Assert.Equal((100, 0.12m), (alert.ThresholdPercent, alert.SpentUsd));
    }

    [Fact]
    public async Task Wrong_admin_keys_on_both_instances_lock_the_address_out_on_both()
    {
        using var guesserA = _a.CreateClient();
        using var guesserB = _b.CreateClient();
        await Task.WhenAll(Enumerable.Range(0, AdminKeyThrottle.MaxFailedAttempts).Select(async i =>
        {
            using var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/meta") { Headers = { { "Authorization", $"Bearer wrong-key-{i:00}-guessing" } } };
            Assert.Equal(HttpStatusCode.Unauthorized, (await (i % 2 == 0 ? guesserA : guesserB).SendAsync(wrong)).StatusCode);
        }));

        Assert.Equal(HttpStatusCode.TooManyRequests, (await _a.Admin.GetAsync("/api/meta")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _b.Admin.GetAsync("/api/meta")).StatusCode);
    }

    [Fact]
    public async Task A_key_revoked_on_one_instance_stops_working_on_the_other()
    {
        var app = await _a.CreateAppAsync();
        var request = new LlmRequest(LlmRequest.Chat, app.Key);
        Assert.Equal(HttpStatusCode.OK, await WaitForStatusAsync(_b, request, HttpStatusCode.OK));

        (await _a.Admin.PostAsync($"/api/apps/{app.App.Id}/revoke", null)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, await WaitForStatusAsync(_b, request, HttpStatusCode.Unauthorized));
    }

    [Fact]
    public async Task A_budget_created_on_one_instance_applies_on_the_other()
    {
        var app = await _a.CreateAppAsync();
        var request = new LlmRequest(LlmRequest.Chat, app.Key);
        Assert.Equal(HttpStatusCode.OK, await WaitForStatusAsync(_b, request, HttpStatusCode.OK));

        await _a.CreateBudgetAsync(app.App.Id, BudgetScope.App, limit: 0m);

        // At once, not after a sync: the reservation reads the budgets from the database.
        Assert.Equal(HttpStatusCode.TooManyRequests, await SendAsync(_b, request));
    }

    [Fact]
    public async Task The_rate_limit_is_shared_out_between_the_instances()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
        _a = Start(b => b.UseSetting("Proxy:RequestsPerMinutePerApp", "10"));
        _b = Start(b => b.UseSetting("Proxy:RequestsPerMinutePerApp", "10"));
        var app = await _a.CreateAppAsync();
        var request = new LlmRequest(LlmRequest.Chat, app.Key);
        await WaitUntilAsync(() => State(_a).LiveInstances == 2 && State(_b).LiveInstances == 2 && _b.Services.GetRequiredService<AppDirectory>().FindByKey(app.Key) is not null);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 20; i++)
        {
            statuses.Add(await SendAsync(i % 2 == 0 ? _a : _b, request));
        }

        // Five on each instance: the limit, not twice the limit.
        Assert.Equal(10, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(10, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task One_instance_leads_and_another_takes_over_when_the_leader_stops()
    {
        await WaitUntilAsync(() => Leaders() == 1);
        var (leader, follower) = State(_a).IsLeader ? (_a, _b) : (_b, _a);

        await leader.DisposeAsync();
        var replacement = Start();
        (_a, _b) = (follower, replacement);

        await WaitUntilAsync(() => State(follower).IsLeader || State(replacement).IsLeader);
    }

    [Fact]
    public async Task A_lease_whose_holder_died_is_taken_over_once_it_expires()
    {
        await WaitUntilAsync(() => Leaders() == 1);
        await using (var db = await _a.Services.GetRequiredService<IDbContextFactory<MeterDbContext>>().CreateDbContextAsync())
        {
            // As if the leader had been killed: nobody renews or releases its lease.
            await db.Database.ExecuteSqlRawAsync("UPDATE cluster_leases SET holder = gen_random_uuid(), expires_at = now() + interval '2 seconds'");
        }

        await WaitUntilAsync(() => Leaders() == 0);
        await WaitUntilAsync(() => Leaders() == 1);
    }

    private int Leaders() => new[] { _a, _b }.Count(g => State(g).IsLeader);

    private static ClusterState State(GatewayHost gateway) => gateway.Services.GetRequiredService<ClusterState>();

    /// <summary>Also checks at every step that there are never two leaders.</summary>
    private async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(Leaders() <= 1, "Two instances believed they lead.");
            Assert.True(DateTime.UtcNow < deadline, "The condition did not come true in time.");
            await Task.Delay(20);
        }
    }

    /// <summary>Lets B load what was created on A, so that a test checks one thing and not also how changes travel.</summary>
    private async Task RestartBAsync()
    {
        await _b.DisposeAsync();
        _b = Start();
    }

    private static Task CheckAsync(GatewayHost gateway) => gateway.Services.GetRequiredService<BudgetAlertService>().CheckAsync(CancellationToken.None);

    /// <summary>Changes reach other instances within the sync interval, so the test waits for at most a few of them.</summary>
    private static async Task<HttpStatusCode> WaitForStatusAsync(GatewayHost gateway, LlmRequest request, HttpStatusCode expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var status = await SendAsync(gateway, request);
            if (status == expected || DateTime.UtcNow > deadline)
            {
                return status;
            }

            await Task.Delay(100);
        }
    }
}
