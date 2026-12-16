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
}

/// <summary>Stored with every request so a later price change never rewrites history.</summary>
public sealed record PriceSnapshot(string PricingVersion, string SourceUrl, IReadOnlyList<PricedCall> Calls, decimal WebSearchUsd);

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

    public PriceQuote Quote(Provider provider, ProviderUsage usage)
    {
        if (usage.HasAudioTokens)
        {
            return PriceQuote.Unpriced("Audio tokens have separate prices that are not in the price file.");
        }

        if (usage.UnpricedExtra is { } extra)
        {
            return PriceQuote.Unpriced(extra);
        }

        var calls = new List<PricedCall>(usage.Calls.Count);
        foreach (var call in usage.Calls)
        {
            if (!TryFindRates(provider, call, usage.Tier, out var match, out var reason))
            {
                return PriceQuote.Unpriced(reason);
            }

            var multiplier = usage.UsInference ? match.Model.UsInferenceMultiplier ?? 1m : 1m;
            var cost = CostOf(call.Tokens, match.Rates) * multiplier;
            calls.Add(new PricedCall(match.Model.Id, usage.Tier, match.LongContext, multiplier, match.Rates, call.Tokens, cost));
        }

        var source = _providers[provider];
        if (usage.WebSearches > 0 && source.WebSearchPerThousand is null)
        {
            return PriceQuote.Unpriced("No web search price for this provider.");
        }

        var webSearch = usage.WebSearches * (source.WebSearchPerThousand ?? 0m) / 1000m;
        var snapshot = new PriceSnapshot(File.Version, source.SourceUrl, calls, webSearch);
        return new PriceQuote(PricingStatus.Priced, calls.Sum(c => c.CostUsd) + webSearch, snapshot, null);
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
        out (ModelPrices Model, TokenRates Rates, bool LongContext) match,
        out string reason)
    {
        match = default;
        reason = "";

        // Providers answer with a dated snapshot ("gpt-4.1-2025-04-14") when asked for an alias.
        // Anything else that is not listed, such as a fine-tune, stays unpriced on purpose.
        if (!_models.TryGetValue((provider, call.Model), out var model)
            && !_models.TryGetValue((provider, SnapshotDate().Replace(call.Model, "")), out model))
        {
            reason = $"Model '{call.Model}' is not in the price file.";
            return false;
        }

        if (!model.Tiers.TryGetValue(tier, out var prices))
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

    [GeneratedRegex(@"-(\d{4}-\d{2}-\d{2}|\d{8})$")]
    private static partial Regex SnapshotDate();
}
