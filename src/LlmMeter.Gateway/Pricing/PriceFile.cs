namespace LlmMeter.Gateway.Pricing;

// The shape of pricing.json. Prices are USD per million tokens, exactly as the providers publish them.

public sealed record PriceFile(string Version, string Currency, IReadOnlyList<ProviderPrices> Providers);

public sealed record ProviderPrices(
    Provider Provider,
    string SourceUrl,
    DateOnly CheckedOn,
    decimal? WebSearchPerThousand,
    IReadOnlyList<ModelPrices> Models);

public sealed record ModelPrices(
    string Id,
    decimal? UsInferenceMultiplier,
    IReadOnlyDictionary<string, TierPrices> Tiers);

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
