namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Token counts in one vocabulary for all providers. The four input categories never overlap, so
/// each can be multiplied by its own price. <see cref="Reasoning"/> is the exception: it is the part
/// of <see cref="Output"/> spent on thinking, kept for display and never billed twice.
/// </summary>
public readonly record struct TokenCounts(
    long Input = 0,
    long CachedInput = 0,
    long CacheWriteShort = 0,
    long CacheWriteLong = 0,
    long Output = 0,
    long Reasoning = 0)
{
    /// <summary>Everything the model read. Long-context price tiers are decided by this number.</summary>
    public long PromptLength => Input + CachedInput + CacheWriteShort + CacheWriteLong;

    public static TokenCounts operator +(TokenCounts a, TokenCounts b) => new(
        a.Input + b.Input,
        a.CachedInput + b.CachedInput,
        a.CacheWriteShort + b.CacheWriteShort,
        a.CacheWriteLong + b.CacheWriteLong,
        a.Output + b.Output,
        a.Reasoning + b.Reasoning);
}

/// <summary>One billed model run. A single HTTP request can contain several (compaction, advisor, fallback).</summary>
public sealed record ModelCall(string Model, TokenCounts Tokens);

/// <summary>What a provider told us about a finished request, before any price is applied.</summary>
public sealed record ProviderUsage(IReadOnlyList<ModelCall> Calls)
{
    /// <summary>Pricing tier that actually served the request: "standard", "fast", "flex"...</summary>
    public string Tier { get; init; } = "standard";

    /// <summary>US-only inference, which Anthropic bills with a multiplier.</summary>
    public bool UsInference { get; init; }

    public int WebSearches { get; init; }

    /// <summary>How much web content Perplexity retrieved: "low", "medium" or "high". Its request fee depends on it.</summary>
    public string? SearchContext { get; init; }

    /// <summary>Served from a region rather than Google's global endpoint, which costs extra for newer models.</summary>
    public bool NonGlobal { get; init; }

    public bool HasAudioInput { get; init; }

    /// <summary>The model produced audio or images, which have prices the price book does not carry.</summary>
    public bool HasMediaOutput { get; init; }

    /// <summary>The cost the provider itself stated in the response. Recorded and compared, never used as the price.</summary>
    public decimal? ReportedCostUsd { get; init; }

    /// <summary>Something was billed on top of the tokens that has no price here. The whole cost is then unknown.</summary>
    public string? UnpricedExtra { get; init; }

    /// <summary>Tool calls billed per use, by the name the provider reports them under (Perplexity's Agent API).</summary>
    public IReadOnlyDictionary<string, ToolUse>? ToolCalls { get; init; }

    /// <summary>
    /// The counts are totals over several model calls of one run (an agent loop). A price that changes with the
    /// prompt length applies to each call, so it cannot be checked on a total that is above the limit.
    /// </summary>
    public bool IsRunTotal { get; init; }

    /// <summary>The Agent API effort level that ran the request, without its version ("low" for "low@2026-11-11.0").</summary>
    public string? Effort { get; init; }

    /// <summary>The <c>search_type</c> the request set on <c>web_search</c>: "web" or "fast".</summary>
    public string? SearchType { get; init; }

    public TokenCounts Total => Calls.Aggregate(default(TokenCounts), (sum, call) => sum + call.Tokens);
}

/// <param name="DurationMs">Container time, for tools billed by time (Perplexity's sandbox).</param>
public sealed record ToolUse(long Invocations, long? DurationMs = null);
