using System.Text.Json;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Perplexity's Chat Completions. The format is OpenAI's with search on top: the answer carries
/// <c>citations</c> and <c>search_results</c>, and <c>usage</c> may name the <c>search_context_size</c> that was
/// billed and state a <c>cost</c> of its own. A stream may repeat the usage in several chunks, so the last
/// one seen wins.
/// </summary>
/// <remarks>
/// Perplexity ended support for this API on 27 September 2026 and now turns these requests into Agent API
/// requests, model by model. The fields below are read only when they are there, and units this file has
/// no price for make the cost unknown instead of too low.
/// </remarks>
/// <see href="https://docs.perplexity.ai/docs/agent-api/migrate-from-sonar/overview"/>
public sealed class PerplexityUsageReader : UsageReader
{
    // Billed by some Sonar models on top of input and output, never by an amount the price file knows.
    private static readonly (string Field, string Name)[] ExtraUnits =
        [("citation_tokens", "citation tokens"), ("num_search_queries", "search queries"), ("reasoning_tokens", "reasoning tokens")];

    protected override void OnBody(JsonElement body)
    {
        Model = body.String("model") ?? Model;
        SawError |= body.Object("error") is not null;

        if (body.Object("usage") is not { } usage
            || usage.Number("prompt_tokens") is not { } prompt
            || usage.Number("completion_tokens") is not { } completion)
        {
            return;
        }

        var extras = ExtraUnits.Where(unit => usage.Number(unit.Field) > 0).Select(unit => unit.Name).ToList();
        Reported = new ProviderUsage([new ModelCall(Model ?? "", new TokenCounts(Input: prompt, Output: completion))])
        {
            SearchContext = usage.String("search_context_size"),
            ReportedCostUsd = usage.Object("cost") is { } cost && cost.TryGetProperty("total_cost", out var total)
                && total.ValueKind == JsonValueKind.Number && total.TryGetDecimal(out var value) ? value : null,
            UnpricedExtra = extras.Count > 0 ? $"Perplexity reported {string.Join(" and ", extras)}, which have no price in the price file." : null,
        };
    }

    protected override void OnEvent(JsonElement data)
    {
        OnBody(data);
        foreach (var choice in data.Array("choices")?.EnumerateArray() ?? default)
        {
            ObservedOutputChars += choice.Object("delta")?.String("content")?.Length ?? 0;
        }
    }
}
