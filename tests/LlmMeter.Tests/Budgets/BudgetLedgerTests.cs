using LlmMeter.Gateway.Budgets;

namespace LlmMeter.Tests.Budgets;

public class BudgetLedgerTests
{
    private static readonly Guid AppId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    private static readonly SpendOwner Ada = new(AppId, "ada", "chat");

    private readonly BudgetLedger _ledger = new();

    private static Budget Limit(decimal usd, BudgetScope scope = BudgetScope.User, string? subject = null, BudgetPeriod period = BudgetPeriod.Daily) =>
        new() { AppId = AppId, Scope = scope, Subject = subject, Period = period, LimitUsd = usd };

    private bool Spend(SpendOwner owner, decimal usd, DateTimeOffset? at = null)
    {
        if (_ledger.TryReserve(owner, at ?? Now, usd, out var reservation) is not null)
        {
            return false;
        }

        reservation!.Settle(usd);
        return true;
    }

    [Fact]
    public void Requests_stop_once_the_limit_is_reached()
    {
        _ledger.SetBudgets([Limit(1m)]);

        Assert.True(Spend(Ada, 0.6m));
        Assert.True(Spend(Ada, 0.6m)); // Crosses the limit: the price was unknown when it started.
        var denial = _ledger.TryReserve(Ada, Now, 0.1m, out _);

        Assert.NotNull(denial);
        Assert.True(denial.IsExhausted);
        Assert.Equal(1.2m, denial.SpentUsd);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero), denial.ResetsAt);
    }

    [Fact]
    public void Parallel_requests_cannot_all_slip_past_the_check()
    {
        _ledger.SetBudgets([Limit(1m)]);
        var admitted = 0;

        Parallel.For(0, 1_000, _ =>
        {
            if (_ledger.TryReserve(Ada, Now, 0.1m, out var _) is null)
            {
                Interlocked.Increment(ref admitted);
            }
        });

        Assert.Equal(10, admitted);
    }

    [Fact]
    public void A_budget_full_of_running_requests_is_not_called_exhausted()
    {
        _ledger.SetBudgets([Limit(1m)]);
        _ledger.TryReserve(Ada, Now, 1m, out var running);

        Assert.False(_ledger.TryReserve(Ada, Now, 0.1m, out _)!.IsExhausted);

        running!.Settle(0.05m);
        Assert.Null(_ledger.TryReserve(Ada, Now, 0.1m, out _));
    }

    [Fact]
    public void Settling_twice_charges_once()
    {
        var budget = Limit(1m);
        _ledger.SetBudgets([budget]);
        _ledger.TryReserve(Ada, Now, 0.5m, out var reservation);

        reservation!.Settle(0.2m);
        reservation.Settle(0.2m);

        Assert.Equal(new SubjectSpend("ada", 0.2m, 0m), Assert.Single(_ledger.SpendUnder(budget, Now)));
    }

    [Fact]
    public void A_budget_for_each_user_counts_users_separately()
    {
        _ledger.SetBudgets([Limit(1m)]);
        Spend(Ada, 2m);

        Assert.False(Spend(Ada, 0.1m));
        Assert.True(Spend(Ada with { User = "bob" }, 0.1m));
    }

    [Fact]
    public void A_budget_for_a_named_user_replaces_the_general_one()
    {
        _ledger.SetBudgets([Limit(1m), Limit(5m, subject: "ada")]);

        Assert.True(Spend(Ada, 2m));
        Assert.True(Spend(Ada, 2m));
    }

    [Fact]
    public void Leaving_out_the_user_header_is_not_a_way_around_the_user_budget()
    {
        var anonymous = Ada with { User = "" };
        _ledger.SetBudgets([Limit(1m)]);
        Spend(anonymous, 1m);

        Assert.False(Spend(anonymous, 0.1m));
    }

    [Theory]
    [InlineData(BudgetScope.App, null)]
    [InlineData(BudgetScope.Feature, "chat")]
    public void App_and_feature_budgets_add_up_all_users(BudgetScope scope, string? subject)
    {
        _ledger.SetBudgets([Limit(1m, scope, subject)]);
        Spend(Ada, 0.5m);
        Spend(Ada with { User = "bob" }, 0.5m);

        Assert.False(Spend(Ada with { User = "eve" }, 0.1m));
    }

    [Fact]
    public void Daily_budgets_reset_at_midnight_utc_and_monthly_ones_do_not()
    {
        var tomorrow = Now.AddDays(1);
        _ledger.SetBudgets([Limit(1m)]);
        Spend(Ada, 1m);
        Assert.True(Spend(Ada, 0.1m, tomorrow));

        _ledger.SetBudgets([Limit(1m, period: BudgetPeriod.Monthly)]);
        Assert.False(Spend(Ada, 0.1m, tomorrow));
        Assert.True(Spend(Ada, 0.1m, Now.AddMonths(1)));
    }

    [Fact]
    public void A_request_running_over_midnight_is_charged_to_the_day_it_started()
    {
        var budget = Limit(1m);
        _ledger.SetBudgets([budget]);
        _ledger.TryReserve(Ada, Now, 0.5m, out var overnight);
        Spend(Ada, 0.1m, Now.AddDays(1));

        overnight!.Settle(0.5m);

        Assert.Equal(0.1m, Assert.Single(_ledger.SpendUnder(budget, Now.AddDays(1))).SpentUsd);
    }

    [Fact]
    public void Spend_is_tracked_before_a_budget_exists()
    {
        Spend(Ada, 3m);
        _ledger.SetBudgets([Limit(1m)]);

        Assert.False(Spend(Ada, 0.1m));
    }
}
