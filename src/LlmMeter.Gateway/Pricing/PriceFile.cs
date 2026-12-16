namespace LlmMeter.Gateway.Pricing;

// The shape of pricing.json. Prices are USD per million tokens, exactly as the providers publish them.

public sealed record PriceFile(string Version, string Currency, IReadOnlyList<ProviderPrices> Providers);

public sealed record ProviderPrices(
    Provider Provider,
    string SourceUrl,
    DateOnly CheckedOn,
    decimal? WebSearchPerThousand,
    IReadOnlyList<ModelPrices> Models);

/// <param name="UsInferenceMultiplier">Applied when Anthropic ran the model in the US only.</param>
/// <param name="NonGlobalMultiplier">Applied when Google ran the model in a region instead of the global endpoint.</param>
/// <param name="WebSearchPerThousand">Overrides the provider's price for models with a price of their own.</param>
/// <param name="RequestFeePerThousand">
/// A fee per 1,000 requests by search context size ("low", "medium", "high"), charged on top of tokens.
/// </param>
/// <param name="DefaultSearchContext">
/// The size the provider uses when a request names none. Leave it out unless the provider documents it: a
/// request without a size then has no price, rather than a guessed one.
/// </param>
/// <param name="AudioInputAtTextRate">True if the provider lists one input price for text and audio. Otherwise audio has no price here.</param>
/// <param name="Scheduled">Announced price changes, so an introductory price ends on time even if nobody updates this file.</param>
public sealed record ModelPrices(
    string Id,
    decimal? UsInferenceMultiplier,
    decimal? NonGlobalMultiplier,
    decimal? WebSearchPerThousand,
    IReadOnlyDictionary<string, decimal>? RequestFeePerThousand,
    string? DefaultSearchContext,
    bool AudioInputAtTextRate,
    IReadOnlyDictionary<string, TierPrices> Tiers,
    IReadOnlyList<ScheduledPrices>? Scheduled)
{
    public IReadOnlyDictionary<string, TierPrices> TiersOn(DateOnly date) =>
        Scheduled?.Where(change => change.From <= date).MaxBy(change => change.From)?.Tiers ?? Tiers;
}

/// <param name="From">First day (UTC) on which <paramref name="Tiers"/> replace the earlier prices.</param>
public sealed record ScheduledPrices(DateOnly From, IReadOnlyDictionary<string, TierPrices> Tiers);

public sealed record TierPrices(TokenRates Rates, LongContextPrices? LongContext);

/// <param name="AboveInputTokens">Prompts longer than this pay <paramref name="Rates"/> for the whole request.</param>
/// <param name="Rates">Null when the provider publishes no price for long prompts on this tier.</param>
public sealed record LongContextPrices(long AboveInputTokens, TokenRates? Rates);

/// <summary>A missing cache rate means the provider has no special price for it: those tokens cost the input rate.</summary>
public sealed record TokenRates(
    decimal Input,
    decimal Output,
    decimal? CachedInput = null,
    decimal? CacheWriteShort = null,
    decimal? CacheWriteLong = null);
