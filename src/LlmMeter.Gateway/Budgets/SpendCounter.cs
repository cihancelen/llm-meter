namespace LlmMeter.Gateway.Budgets;

/// <summary>
/// Settled spend of one subject in one period, kept for every scope and period whether or not a budget exists yet, so
/// a budget created later sees what was spent before it.
/// </summary>
public sealed class SpendCounter
{
    public required Guid AppId { get; init; }

    public required BudgetScope Scope { get; init; }

    /// <summary>The user or feature; empty for the app scope and for requests that did not say.</summary>
    public required string Subject { get; init; }

    public required BudgetPeriod Period { get; init; }

    public required DateOnly PeriodStart { get; init; }

    public required decimal SpentUsd { get; set; }
}

/// <summary>The estimate held for a request that is still running, until its real cost replaces it.</summary>
public sealed class BudgetHold
{
    /// <summary>The id of the request and of its usage record.</summary>
    public required Guid Id { get; init; }

    /// <summary>The gateway that runs the request. If it disappears, the hold is charged at its estimate.</summary>
    public required Guid InstanceId { get; init; }

    public required Guid AppId { get; init; }

    public required string UserId { get; init; }

    public required string Feature { get; init; }

    public required DateOnly Day { get; init; }

    public required DateOnly Month { get; init; }

    public required decimal AmountUsd { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// Set when the hold was charged without its request settling it: its instance stopped reporting, or it ran for a
    /// day. The amount is then part of the spend already, and a late settlement only adds the difference.
    /// </summary>
    public DateTimeOffset? ReapedAt { get; set; }
}
