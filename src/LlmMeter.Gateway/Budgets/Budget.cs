namespace LlmMeter.Gateway.Budgets;

public enum BudgetScope
{
    App,
    User,
    Feature,
}

public enum BudgetPeriod
{
    Daily,
    Monthly,
}

/// <summary>A spending limit inside one app. Periods follow the UTC calendar.</summary>
public sealed class Budget
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public required Guid AppId { get; init; }

    public required BudgetScope Scope { get; init; }

    /// <summary>
    /// The user or feature this limit is for. Null means "each one separately" and is overridden by a
    /// budget that names the subject. Always null for <see cref="BudgetScope.App"/>.
    /// </summary>
    public string? Subject { get; init; }

    public required BudgetPeriod Period { get; init; }

    public required decimal LimitUsd { get; set; }
}

public static class BudgetPeriodExtensions
{
    public static DateOnly StartOn(this BudgetPeriod period, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        return period == BudgetPeriod.Daily ? today : new DateOnly(today.Year, today.Month, 1);
    }

    public static DateTimeOffset ResetsAt(this BudgetPeriod period, DateTimeOffset now)
    {
        var start = period.StartOn(now);
        var next = period == BudgetPeriod.Daily ? start.AddDays(1) : start.AddMonths(1);
        return new DateTimeOffset(next, TimeOnly.MinValue, TimeSpan.Zero);
    }
}
