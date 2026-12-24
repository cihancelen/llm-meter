using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Data;
using LlmMeter.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LlmMeter.Tests.Budgets;

/// <summary>The ledger's rules, run against Postgres, where its reservations live.</summary>
public sealed class BudgetLedgerTests(TestEnvironment environment) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    private GatewayHost _gateway = null!;
    private BudgetLedger _ledger = null!;
    private Guid _appId;

    private SpendOwner Ada => new(_appId, "ada", "chat");

    public async ValueTask InitializeAsync()
    {
        // Ticks would reap the hold that one test leaves without an instance before the test has looked at it.
        _gateway = environment.StartGateway(configure: b => b.UseSetting("Cluster:SyncInterval", "01:00:00").UseSetting("Cluster:InstanceTimeout", "03:00:00"));
        _ledger = _gateway.Services.GetRequiredService<BudgetLedger>();
        _appId = (await _gateway.CreateAppAsync()).App.Id;
    }

    public ValueTask DisposeAsync() => _gateway.DisposeAsync();

    private Budget Limit(decimal usd, BudgetScope scope = BudgetScope.User, string? subject = null, BudgetPeriod period = BudgetPeriod.Daily) =>
        new() { AppId = _appId, Scope = scope, Subject = subject, Period = period, LimitUsd = usd };

    private async Task SetBudgetsAsync(params Budget[] budgets)
    {
        await using var db = await DbAsync();
        await db.Budgets.Where(b => b.AppId == _appId).ExecuteDeleteAsync();
        db.Budgets.AddRange(budgets);
        await db.SaveChangesAsync();
        await _ledger.ReloadBudgetsAsync(CancellationToken.None);
    }

    private Task<MeterDbContext> DbAsync() => _gateway.Services.GetRequiredService<IDbContextFactory<MeterDbContext>>().CreateDbContextAsync();

    private Task<ReserveResult> ReserveAsync(SpendOwner owner, decimal usd, DateTimeOffset? at = null) =>
        _ledger.TryReserveAsync(owner, Guid.CreateVersion7(), at ?? Now, usd, CancellationToken.None);

    private async Task<bool> SpendAsync(SpendOwner owner, decimal usd, DateTimeOffset? at = null)
    {
        var result = await ReserveAsync(owner, usd, at);
        if (result.Reservation is null)
        {
            return false;
        }

        Assert.True(await _ledger.TrySettleAsync(result.Reservation, usd));
        return true;
    }

    private async Task<SubjectSpend> SpendUnderAsync(Budget budget, DateTimeOffset at)
    {
        await using var db = await DbAsync();
        return Assert.Single(await BudgetLedger.SpendUnderAsync(db, budget, at, CancellationToken.None));
    }

    [Fact]
    public async Task Requests_stop_once_the_limit_is_reached()
    {
        await SetBudgetsAsync(Limit(1m));

        Assert.True(await SpendAsync(Ada, 0.6m));
        Assert.True(await SpendAsync(Ada, 0.6m)); // Crosses the limit: the price was unknown when it started.
        var denial = (await ReserveAsync(Ada, 0.1m)).Denial;

        Assert.NotNull(denial);
        Assert.True(denial.IsExhausted);
        Assert.Equal(1.2m, denial.SpentUsd);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero), denial.ResetsAt);
    }

    [Fact]
    public async Task Parallel_requests_cannot_all_slip_past_the_check()
    {
        await SetBudgetsAsync(Limit(1m));

        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => ReserveAsync(Ada, 0.1m))));

        Assert.Equal(10, results.Count(r => r.Reservation is not null));
    }

    [Fact]
    public async Task A_budget_full_of_running_requests_is_not_called_exhausted()
    {
        await SetBudgetsAsync(Limit(1m));
        var running = (await ReserveAsync(Ada, 1m)).Reservation!;

        Assert.False((await ReserveAsync(Ada, 0.1m)).Denial!.IsExhausted);

        await _ledger.TrySettleAsync(running, 0.05m);
        Assert.NotNull((await ReserveAsync(Ada, 0.1m)).Reservation);
    }

    [Fact]
    public async Task Settling_twice_charges_once()
    {
        var budget = Limit(1m);
        await SetBudgetsAsync(budget);
        var reservation = (await ReserveAsync(Ada, 0.5m)).Reservation!;

        await _ledger.TrySettleAsync(reservation, 0.2m);
        await _ledger.TrySettleAsync(reservation, 0.2m);

        Assert.Equal(new SubjectSpend("ada", 0.2m, 0m), await SpendUnderAsync(budget, Now));
    }

    [Fact]
    public async Task A_budget_for_each_user_counts_users_separately()
    {
        await SetBudgetsAsync(Limit(1m));
        await SpendAsync(Ada, 2m);

        Assert.False(await SpendAsync(Ada, 0.1m));
        Assert.True(await SpendAsync(Ada with { User = "bob" }, 0.1m));
    }

    [Fact]
    public async Task A_budget_for_a_named_user_replaces_the_general_one()
    {
        await SetBudgetsAsync(Limit(1m), Limit(5m, subject: "ada"));

        Assert.True(await SpendAsync(Ada, 2m));
        Assert.True(await SpendAsync(Ada, 2m));
    }

    [Fact]
    public async Task Leaving_out_the_user_header_is_not_a_way_around_the_user_budget()
    {
        var anonymous = Ada with { User = "" };
        await SetBudgetsAsync(Limit(1m));
        await SpendAsync(anonymous, 1m);

        Assert.False(await SpendAsync(anonymous, 0.1m));
    }

    [Theory]
    [InlineData(BudgetScope.App, null)]
    [InlineData(BudgetScope.Feature, "chat")]
    public async Task App_and_feature_budgets_add_up_all_users(BudgetScope scope, string? subject)
    {
        await SetBudgetsAsync(Limit(1m, scope, subject));
        await SpendAsync(Ada, 0.5m);
        await SpendAsync(Ada with { User = "bob" }, 0.5m);

        Assert.False(await SpendAsync(Ada with { User = "eve" }, 0.1m));
    }

    [Fact]
    public async Task Daily_budgets_reset_at_midnight_utc_and_monthly_ones_do_not()
    {
        var tomorrow = Now.AddDays(1);
        await SetBudgetsAsync(Limit(1m));
        await SpendAsync(Ada, 1m);
        Assert.True(await SpendAsync(Ada, 0.1m, tomorrow));

        await SetBudgetsAsync(Limit(1m, period: BudgetPeriod.Monthly));
        Assert.False(await SpendAsync(Ada, 0.1m, tomorrow));
        Assert.True(await SpendAsync(Ada, 0.1m, Now.AddMonths(1)));
    }

    [Fact]
    public async Task A_request_running_over_midnight_is_charged_to_the_day_it_started()
    {
        var budget = Limit(1m);
        await SetBudgetsAsync(budget);
        var overnight = (await ReserveAsync(Ada, 0.5m)).Reservation!;
        await SpendAsync(Ada, 0.1m, Now.AddDays(1));

        await _ledger.TrySettleAsync(overnight, 0.5m);

        Assert.Equal(0.1m, (await SpendUnderAsync(budget, Now.AddDays(1))).SpentUsd);
    }

    [Fact]
    public async Task Spend_is_tracked_before_a_budget_exists()
    {
        await SpendAsync(Ada, 3m);
        await SetBudgetsAsync(Limit(1m));

        Assert.False(await SpendAsync(Ada, 0.1m));
    }

    [Fact]
    public async Task The_hold_of_an_instance_that_disappeared_is_charged_at_its_estimate_and_corrected_by_a_late_settlement()
    {
        var budget = Limit(1m);
        await SetBudgetsAsync(budget);
        var orphan = Guid.CreateVersion7();
        await using (var db = await DbAsync())
        {
            db.BudgetHolds.Add(new BudgetHold
            {
                Id = orphan, InstanceId = Guid.NewGuid(), AppId = _appId, UserId = "ada", Feature = "chat",
                Day = BudgetPeriod.Daily.StartOn(Now), Month = BudgetPeriod.Monthly.StartOn(Now), AmountUsd = 0.4m, CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(new SubjectSpend("ada", 0m, 0.4m), await SpendUnderAsync(budget, Now));

        await _ledger.ReapAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
        Assert.Equal(new SubjectSpend("ada", 0.4m, 0m), await SpendUnderAsync(budget, Now));

        // The instance was only slow, and its request turned out cheaper than the estimate.
        await _ledger.TrySettleAsync(new BudgetLedger.Reservation(orphan, 0.4m), 0.1m);
        Assert.Equal(new SubjectSpend("ada", 0.1m, 0m), await SpendUnderAsync(budget, Now));
    }

    [Fact]
    public async Task Without_the_database_only_requests_that_no_budget_applies_to_go_through()
    {
        await SetBudgetsAsync(Limit(1m, subject: "ada"));
        await using (var db = await DbAsync())
        {
            await db.Database.ExecuteSqlRawAsync("ALTER FUNCTION meter_reserve RENAME TO meter_reserve_away");
        }

        try
        {
            var bob = await ReserveAsync(Ada with { User = "bob" }, 0.1m);
            var ada = await ReserveAsync(Ada, 0.1m);

            Assert.Equal((null, null, false), (bob.Reservation, bob.Denial, bob.Unavailable));
            Assert.True(ada.Unavailable);
        }
        finally
        {
            await using var db = await DbAsync();
            await db.Database.ExecuteSqlRawAsync("ALTER FUNCTION meter_reserve_away RENAME TO meter_reserve");
        }
    }

    [Fact]
    public async Task Without_the_database_budgeted_requests_go_through_unchecked_when_configured_so()
    {
        await SetBudgetsAsync(Limit(1m, subject: "ada"));
        await using var lenient = environment.StartGateway(_gateway.Database, b => b
            .UseSetting("Proxy:WhenBudgetsUnavailable", "Allow")
            .UseSetting("Cluster:SyncInterval", "01:00:00").UseSetting("Cluster:InstanceTimeout", "03:00:00"));
        var ledger = lenient.Services.GetRequiredService<BudgetLedger>();
        await ledger.ReloadBudgetsAsync(CancellationToken.None);
        await using (var db = await DbAsync())
        {
            await db.Database.ExecuteSqlRawAsync("ALTER FUNCTION meter_reserve RENAME TO meter_reserve_away");
        }

        try
        {
            var ada = await ledger.TryReserveAsync(Ada, Guid.CreateVersion7(), Now, 0.1m, CancellationToken.None);

            Assert.Equal((null, null, false), (ada.Reservation, ada.Denial, ada.Unavailable));
        }
        finally
        {
            await using var db = await DbAsync();
            await db.Database.ExecuteSqlRawAsync("ALTER FUNCTION meter_reserve_away RENAME TO meter_reserve");
        }
    }

    [Theory]
    [InlineData("00:00:02", true)]
    [InlineData("00:00:00", false)]
    public async Task A_request_that_just_finished_on_another_instance_is_waited_for_once(string wait, bool final)
    {
        await SetBudgetsAsync(Limit(1m));
        await using var first = environment.StartGateway(_gateway.Database, b => b.UseSetting("Cluster:SyncInterval", "00:00:00.2"));
        await using var second = environment.StartGateway(_gateway.Database, b => b
            .UseSetting("Cluster:SyncInterval", "00:00:00.2").UseSetting("Cluster:PeerSettleWait", wait));
        var running = first.Services.GetRequiredService<BudgetLedger>();
        var asked = second.Services.GetRequiredService<BudgetLedger>();
        var cluster = second.Services.GetRequiredService<LlmMeter.Gateway.Cluster.ClusterState>();
        for (var i = 0; cluster.LiveInstances < 2 && i < 100; i++)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        Assert.True(cluster.LiveInstances >= 2);
        var hold = (await running.TryReserveAsync(Ada, Guid.CreateVersion7(), Now, 1m, CancellationToken.None)).Reservation;
        Assert.NotNull(hold);

        // The first instance's request ends while the second one is being asked.
        var settled = Task.Run(async () =>
        {
            await Task.Delay(300);
            Assert.True(await running.TrySettleAsync(hold, 1m));
        }, TestContext.Current.CancellationToken);
        var denial = (await asked.TryReserveAsync(Ada, Guid.CreateVersion7(), Now, 0.1m, CancellationToken.None)).Denial;
        await settled;

        Assert.NotNull(denial);
        Assert.Equal(final, denial.IsExhausted);
    }
}
