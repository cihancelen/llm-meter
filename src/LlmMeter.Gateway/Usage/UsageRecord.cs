using LlmMeter.Gateway.Pricing;

namespace LlmMeter.Gateway.Usage;

public enum RequestOutcome
{
    Completed,

    /// <summary>The provider answered with an error status, or reported an error inside the stream.</summary>
    UpstreamError,

    /// <summary>No answer or an incomplete one: connection refused, reset or timed out, or the gateway shut down.</summary>
    UpstreamInterrupted,

    ClientDisconnected,

    /// <summary>Refused by the gateway because a budget was used up. Never sent to the provider.</summary>
    BudgetBlocked,
}

public enum UsageStatus
{
    /// <summary>Token counts are the provider's own final numbers.</summary>
    Reported,

    /// <summary>The response ended early or left usage out; counts are worked out from what was seen.</summary>
    Estimated,

    /// <summary>The provider may have billed something but there is nothing to base a number on.</summary>
    Unknown,

    /// <summary>The provider did not run the request, so there are no tokens.</summary>
    None,
}

/// <summary>One proxied request. Holds numbers and labels only, never prompt or completion text.</summary>
public sealed class UsageRecord
{
    public required Guid Id { get; init; }

    public required Guid AppId { get; init; }

    public string? UserId { get; init; }

    public string? Feature { get; init; }

    public required Provider Provider { get; init; }

    public required string Endpoint { get; init; }

    public required string RequestedModel { get; init; }

    /// <summary>The model named in the response, if one arrived.</summary>
    public string? ServedModel { get; init; }

    public required bool Streamed { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required int DurationMs { get; init; }

    public int? TimeToFirstByteMs { get; init; }

    public required int StatusCode { get; init; }

    public required RequestOutcome Outcome { get; init; }

    public required UsageStatus UsageStatus { get; init; }

    public long? InputTokens { get; init; }

    public long? CachedInputTokens { get; init; }

    public long? CacheWriteTokens { get; init; }

    public long? OutputTokens { get; init; }

    public long? ReasoningTokens { get; init; }

    public required PricingStatus PricingStatus { get; init; }

    /// <summary>Null when the cost is not known. Reports count those requests instead of adding zero.</summary>
    public decimal? CostUsd { get; init; }

    /// <summary>
    /// The cost the provider stated in its response, if it states one (Perplexity does). Kept next to
    /// <see cref="CostUsd"/> for comparison, and never counted in totals or budgets: what it covers is not documented.
    /// </summary>
    public decimal? ProviderReportedCostUsd { get; init; }

    /// <summary>
    /// What this request counted against budgets: the cost if known, otherwise the amount reserved for
    /// it. Stored so the ledger can be rebuilt after a restart.
    /// </summary>
    public required decimal BudgetChargeUsd { get; init; }

    /// <summary>The rates used, as they were at request time.</summary>
    public PriceSnapshot? PriceSnapshot { get; init; }

    /// <summary>Why the usage or price is missing, for the dashboard.</summary>
    public string? Note { get; init; }
}
