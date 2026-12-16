using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LlmMeter.Gateway.Usage;

namespace LlmMeter.Gateway.Pricing;

public enum PricingStatus
{
    /// <summary>The cost is known.</summary>
    Priced,

    /// <summary>Tokens were billed by the provider but we have no price for them. Never shown as $0.</summary>
    Unpriced,

    /// <summary>Nothing to price: the provider rejected the request or it never left the gateway.</summary>
    NotBilled,
}

/// <summary>The outcome of pricing a request, including a copy of the rates that were used.</summary>
public sealed record PriceQuote(PricingStatus Status, decimal? CostUsd, PriceSnapshot? Snapshot, string? UnpricedReason)
{
    public static PriceQuote Unpriced(string reason) => new(PricingStatus.Unpriced, null, null, reason);

    /// <summary>For endpoints the provider documents as free of charge.</summary>
    public static PriceQuote Free { get; } = new(PricingStatus.Priced, 0m, null, null);
}

/// <summary>Stored with every request so a later price change never rewrites history.</summary>
/// <param name="RequestFeeUsd">A flat fee per request, which Perplexity charges by search context size.</param>
/// <param name="SearchContext">The search context size the request fee was charged for.</param>
public sealed record PriceSnapshot(
    string PricingVersion,
    string SourceUrl,
    IReadOnlyList<PricedCall> Calls,
    decimal WebSearchUsd,
    decimal RequestFeeUsd = 0m,
    string? SearchContext = null);

public sealed record PricedCall(
    string Model,
    string Tier,
    bool LongContext,
    decimal Multiplier,
    TokenRates RatesPerMillion,
    TokenCounts Tokens,
    decimal CostUsd);

public sealed partial class PriceBook
{
    private const decimal TokensPerUnit = 1_000_000m;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Dictionary<(Provider, string), ModelPrices> _models;
    private readonly Dictionary<Provider, ProviderPrices> _providers;

    public PriceBook(PriceFile file)
    {
        File = file;
        _providers = file.Providers.ToDictionary(p => p.Provider);
        _models = file.Providers
            .SelectMany(p => p.Models.Select(m => (Key: (p.Provider, m.Id), Model: m)))
            .ToDictionary(x => x.Key, x => x.Model);
    }

    public PriceFile File { get; }

    public static PriceBook Load(string path)
    {
        using var stream = System.IO.File.OpenRead(path);
        var file = JsonSerializer.Deserialize<PriceFile>(stream, JsonOptions)
            ?? throw new InvalidDataException($"Price file '{path}' is empty.");
        return new PriceBook(file);
    }

    /// <param name="at">When the request was made, because prices change.</param>
    public PriceQuote Quote(Provider provider, ProviderUsage usage, DateTimeOffset at)
    {
        if (usage.HasMediaOutput)
        {
            return PriceQuote.Unpriced("Audio and image output have separate prices that are not in the price file.");
        }

        if (usage.UnpricedExtra is { } extra)
        {
            return PriceQuote.Unpriced(extra);
        }

        var calls = new List<PricedCall>(usage.Calls.Count);
        var source = _providers[provider];
        var webSearchPrice = source.WebSearchPerThousand;
        var requestFee = 0m;
        string? searchContext = null;
        foreach (var call in usage.Calls)
        {
            if (!TryFindRates(provider, call, usage.Tier, DateOnly.FromDateTime(at.UtcDateTime), out var match, out var reason))
            {
                return PriceQuote.Unpriced(reason);
            }

            if (usage.HasAudioInput && !match.Model.AudioInputAtTextRate)
            {
                return PriceQuote.Unpriced("Audio input has a separate price that is not in the price file.");
            }

            if (match.Model.RequestFeePerThousand is { } fees)
            {
                searchContext = usage.SearchContext ?? match.Model.DefaultSearchContext;
                if (searchContext is null || !fees.TryGetValue(searchContext, out var fee))
                {
                    return PriceQuote.Unpriced(searchContext is null
                        ? $"Model '{match.Model.Id}' charges a request fee by search context size, and the size is not known."
                        : $"No request fee for search context size '{searchContext}' of model '{match.Model.Id}'.");
                }

                requestFee += fee / 1000m;
            }

            webSearchPrice = match.Model.WebSearchPerThousand ?? webSearchPrice;
            var multiplier = (usage.UsInference ? match.Model.UsInferenceMultiplier ?? 1m : 1m)
                * (usage.NonGlobal ? match.Model.NonGlobalMultiplier ?? 1m : 1m);
            var cost = CostOf(call.Tokens, match.Rates) * multiplier;
            calls.Add(new PricedCall(match.Model.Id, usage.Tier, match.LongContext, multiplier, match.Rates, call.Tokens, cost));
        }

        if (usage.WebSearches > 0 && webSearchPrice is null)
        {
            return PriceQuote.Unpriced("No web search price for this model.");
        }

        var webSearch = usage.WebSearches * (webSearchPrice ?? 0m) / 1000m;
        var snapshot = new PriceSnapshot(File.Version, source.SourceUrl, calls, webSearch, requestFee, searchContext);
        return new PriceQuote(PricingStatus.Priced, calls.Sum(c => c.CostUsd) + webSearch + requestFee, snapshot, null);
    }

    public static decimal CostOf(TokenCounts tokens, TokenRates rates) =>
        (tokens.Input * rates.Input
            + tokens.CachedInput * (rates.CachedInput ?? rates.Input)
            + tokens.CacheWriteShort * (rates.CacheWriteShort ?? rates.Input)
            + tokens.CacheWriteLong * (rates.CacheWriteLong ?? rates.Input)
            + tokens.Output * rates.Output) / TokensPerUnit;

    private bool TryFindRates(
        Provider provider,
        ModelCall call,
        string tier,
        DateOnly date,
        out (ModelPrices Model, TokenRates Rates, bool LongContext) match,
        out string reason)
    {
        match = default;
        reason = "";

        // Providers answer with a snapshot ("gpt-4.1-2025-04-14", "gemini-2.5-flash-001") when asked for an alias.
        // Anything else that is not listed, such as a fine-tune, stays unpriced on purpose.
        if (!_models.TryGetValue((provider, call.Model), out var model)
            && !_models.TryGetValue((provider, SnapshotSuffix().Replace(call.Model, "")), out model))
        {
            reason = $"Model '{call.Model}' is not in the price file.";
            return false;
        }

        if (!model.TiersOn(date).TryGetValue(tier, out var prices))
        {
            reason = $"No '{tier}' tier price for model '{model.Id}'.";
            return false;
        }

        var longContext = prices.LongContext is { } limit && call.Tokens.PromptLength > limit.AboveInputTokens;
        var rates = longContext ? prices.LongContext!.Rates : prices.Rates;
        if (rates is null)
        {
            reason = $"No long-context price for model '{model.Id}' on the '{tier}' tier.";
            return false;
        }

        match = (model, rates, longContext);
        return true;
    }

    [GeneratedRegex(@"-(\d{4}-\d{2}-\d{2}|\d{8}|\d{3})$")]
    private static partial Regex SnapshotSuffix();
}
