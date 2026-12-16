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
    /// <summary>Something the dashboard should say about a known cost, such as a rate chosen as an upper bound.</summary>
    public string? Note { get; init; }

    public static PriceQuote Unpriced(string reason) => new(PricingStatus.Unpriced, null, null, reason);

    /// <summary>For endpoints the provider documents as free of charge.</summary>
    public static PriceQuote Free { get; } = new(PricingStatus.Priced, 0m, null, null);
}

/// <summary>Stored with every request so a later price change never rewrites history.</summary>
/// <param name="RequestFeeUsd">A flat fee per request, which Perplexity charges by search context size.</param>
/// <param name="SearchContext">The search context size the request fee was charged for.</param>
/// <param name="ToolFeesUsd">Fees for tool calls of an Agent API run, itemised in <paramref name="Tools"/>.</param>
public sealed record PriceSnapshot(
    string PricingVersion,
    string SourceUrl,
    IReadOnlyList<PricedCall> Calls,
    decimal WebSearchUsd,
    decimal RequestFeeUsd = 0m,
    string? SearchContext = null,
    decimal ToolFeesUsd = 0m,
    IReadOnlyList<PricedTool>? Tools = null);

/// <param name="Units">Calls, or started blocks of container time for the sandbox.</param>
public sealed record PricedTool(string Name, long Units, decimal UnitPriceUsd, decimal CostUsd);

/// <summary>What is known about an Agent API request before it is sent, for its budget reservation.</summary>
/// <param name="Models">The model, or the fallback chain, the request names. Empty if an effort level chooses.</param>
/// <param name="InputTokens">Estimated size of the input that each model call reads.</param>
/// <param name="OutputTokens">Output tokens to reserve for each model call.</param>
/// <param name="MaxOutputTokens">The request's own limit on output across the run.</param>
/// <param name="StepCap">Most steps a reservation counts, whatever the request allows.</param>
public sealed record AgentRunPlan(
    IReadOnlyList<string> Models,
    string? Effort,
    bool HasProfile,
    string? ServiceTier,
    int? MaxSteps,
    IReadOnlyList<string> Tools,
    string? SearchType,
    long InputTokens,
    long OutputTokens,
    long? MaxOutputTokens,
    int StepCap);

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
            if (!TryFindRates(provider, call, usage.Tier, usage.IsRunTotal, DateOnly.FromDateTime(at.UtcDateTime), out var match, out var reason))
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
        IReadOnlyList<PricedTool>? tools = null;
        string? note = null;
        if (usage.ToolCalls is { Count: > 0 } toolCalls)
        {
            if (!TryPriceTools(source.Agent, usage, toolCalls, out tools, out note, out var reason))
            {
                return PriceQuote.Unpriced(reason);
            }
        }

        var toolFees = tools?.Sum(t => t.CostUsd) ?? 0m;
        var snapshot = new PriceSnapshot(File.Version, source.SourceUrl, calls, webSearch, requestFee, searchContext, toolFees, tools);
        return new PriceQuote(PricingStatus.Priced, calls.Sum(c => c.CostUsd) + webSearch + requestFee + toolFees, snapshot, null) { Note = note };
    }

    /// <summary>
    /// Prices the budget reservation of an Agent API run before it starts. The run chooses its own number of
    /// steps and tool calls, so this is a rule rather than a bound: every model call reads the estimated input,
    /// each step calls every enabled per-call tool once, a sandbox runs one block, and steps are capped at
    /// <see cref="AgentRunPlan.StepCap"/>. With a fallback chain, the most expensive model counts.
    /// </summary>
    public PriceQuote QuoteAgentRun(AgentRunPlan plan, DateTimeOffset at)
    {
        if (_providers.GetValueOrDefault(Provider.Perplexity)?.Agent is not { } agent)
        {
            return PriceQuote.Unpriced("The price file has no Agent API prices.");
        }

        if (plan.HasProfile)
        {
            return PriceQuote.Unpriced("The request uses a saved profile, whose model and tools LLM Meter cannot see.");
        }

        EffortLevel? level = null;
        var effort = AgentEffort.Name(plan.Effort);
        if (effort is not null && !agent.Efforts.TryGetValue(effort, out level))
        {
            return PriceQuote.Unpriced($"Effort level '{effort}' is not in the price file.");
        }

        var models = plan.Models.Count > 0 ? plan.Models : level?.Models ?? [];
        if (models.Count == 0)
        {
            return PriceQuote.Unpriced("The request names neither a model nor an effort level.");
        }

        // Without an effort level the API runs one step unless told otherwise. A step is a round of tool calls,
        // and the answer after the last one is one more model call.
        var steps = Math.Min(plan.MaxSteps ?? level?.MaxSteps ?? (level is null ? 1 : int.MaxValue), plan.StepCap);
        var modelCalls = steps + 1L;
        IEnumerable<string> enabled = plan.Tools;
        if (level is not null)
        {
            enabled = enabled.Concat(level.Tools ?? ["web_search", "sandbox", .. agent.ToolsPerThousand.Keys]);
        }

        var toolCalls = new Dictionary<string, ToolUse>();
        foreach (var tool in enabled.Distinct())
        {
            if (tool is "sandbox" or "browser")
            {
                toolCalls["sandbox"] = new ToolUse(1, agent.SandboxBlockMinutes * 60_000L);
            }
            else if (AgentEffort.ReportedName(tool) is { } name && (name == AgentEffort.SearchTool || agent.ToolsPerThousand.ContainsKey(name)))
            {
                toolCalls[name] = new ToolUse(steps);
            }
        }

        var date = DateOnly.FromDateTime(at.UtcDateTime);
        var tier = AgentEffort.Tier(plan.ServiceTier ?? level?.Tier);
        var output = Math.Min(plan.OutputTokens * modelCalls, plan.MaxOutputTokens ?? long.MaxValue);
        PriceQuote? highest = null;
        foreach (var model in models)
        {
            // The API ignores a tier the model does not offer and runs it at the default one.
            var modelTier = _models.TryGetValue((Provider.Perplexity, model), out var prices) && prices.TiersOn(date).ContainsKey(tier) ? tier : "standard";
            var usage = new ProviderUsage([new ModelCall(model, new TokenCounts(Input: plan.InputTokens * modelCalls, Output: output))])
            {
                Tier = modelTier,
                ToolCalls = toolCalls,
                Effort = effort,
                SearchType = plan.SearchType ?? level?.SearchType ?? AgentEffort.StandardSearch,
            };
            var quote = Quote(Provider.Perplexity, usage, at);
            if (quote.Status != PricingStatus.Priced)
            {
                return quote;
            }

            highest = highest is null || quote.CostUsd > highest.CostUsd ? quote : highest;
        }

        return highest!;
    }

    private static bool TryPriceTools(
        AgentPrices? agent,
        ProviderUsage usage,
        IReadOnlyDictionary<string, ToolUse> toolCalls,
        out IReadOnlyList<PricedTool>? tools,
        out string? note,
        out string reason)
    {
        (tools, note, reason) = (null, null, "");
        if (agent is null)
        {
            reason = "The response reports tool calls, and the price file has no tool prices for this provider.";
            return false;
        }

        var priced = new List<PricedTool>();
        foreach (var (name, use) in toolCalls)
        {
            if (name == "sandbox")
            {
                if (use.DurationMs is not { } duration)
                {
                    if (use.Invocations == 0)
                    {
                        continue;
                    }

                    reason = "Perplexity reported sandbox use without its container time, which decides the fee.";
                    return false;
                }

                var blocks = (long)Math.Ceiling(duration / (agent.SandboxBlockMinutes * 60_000m));
                priced.Add(new PricedTool(name, blocks, agent.SandboxPerThousandBlocks / 1000m, blocks * agent.SandboxPerThousandBlocks / 1000m));
                continue;
            }

            if (use.Invocations == 0)
            {
                continue;
            }

            decimal perThousand;
            if (name == AgentEffort.SearchTool)
            {
                // Standard and fast searches are reported under one name. The request or its effort level says which ran.
                var type = usage.SearchType ?? (usage.Effort is { } effort
                    ? agent.Efforts.GetValueOrDefault(effort) is { } level ? level.SearchType ?? AgentEffort.StandardSearch : null
                    : AgentEffort.StandardSearch);
                if (type is null || !agent.SearchPerThousand.TryGetValue(type, out perThousand))
                {
                    perThousand = agent.SearchPerThousand.Values.Max();
                    note = "The search type is not known, so web searches are counted at the higher standard rate.";
                }
            }
            else if (!agent.ToolsPerThousand.TryGetValue(name, out perThousand))
            {
                reason = $"Perplexity reported calls of the tool '{name}', which has no price in the price file.";
                return false;
            }

            priced.Add(new PricedTool(name, use.Invocations, perThousand / 1000m, use.Invocations * perThousand / 1000m));
        }

        tools = priced;
        return true;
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
        bool isRunTotal,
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

        var tiers = model.TiersOn(date);
        if (tiers.Count == 0)
        {
            reason = $"The published price of model '{model.Id}' ended before {date:yyyy-MM-dd}. Update the price file.";
            return false;
        }

        if (!tiers.TryGetValue(tier, out var prices))
        {
            reason = $"No '{tier}' tier price for model '{model.Id}'.";
            return false;
        }

        var longContext = prices.LongContext is { } limit && call.Tokens.PromptLength > limit.AboveInputTokens;
        if (longContext && isRunTotal)
        {
            reason = $"The run read {call.Tokens.PromptLength:N0} tokens over several model calls. Model '{model.Id}' costs more above {prices.LongContext!.AboveInputTokens:N0} tokens per call, and the response does not say how the total was split.";
            return false;
        }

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

/// <summary>Names and values of Perplexity's Agent API that pricing depends on.</summary>
public static class AgentEffort
{
    /// <summary>The name web searches are reported under in <c>usage.tool_calls_details</c>, fast or not.</summary>
    public const string SearchTool = "search_web";

    public const string StandardSearch = "web";

    /// <summary>"low@2026-11-11.0" and "low@latest" ran the level "low". The price file describes the current version only.</summary>
    public static string? Name(string? effort) => effort?.Split('@')[0];

    /// <summary>The request's tool type as the response reports it.</summary>
    public static string? ReportedName(string tool) => tool switch
    {
        "web_search" => SearchTool,
        "fetch_url" or "image_search" or "people_search" or "finance_search" => tool,
        _ => null, // Custom functions, MCP servers and Code Mode have no fee of their own.
    };

    /// <summary>"priority" and its alias "fast" double token prices, "flex" halves them, on models that offer them.</summary>
    public static string Tier(string? serviceTier) => serviceTier switch
    {
        null or "default" or "auto" => "standard",
        "priority" => "fast",
        _ => serviceTier,
    };
}
