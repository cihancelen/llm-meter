namespace LlmMeter.Gateway.Alerts;

/// <summary>
/// One threshold crossed by one subject of a budget in one period. The row is written before the webhook is called,
/// and the unique index makes sure no restart or second check sends the same alert twice.
/// </summary>
public sealed class BudgetAlert
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public required Guid BudgetId { get; init; }

    /// <summary>The user or feature, or empty for an app budget.</summary>
    public required string Subject { get; init; }

    public required DateOnly PeriodStart { get; init; }

    public required int ThresholdPercent { get; init; }

    public required decimal SpentUsd { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Null if every attempt failed. Such an alert is not retried in a later check.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }
}
