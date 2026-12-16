using System.Text.Json;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Gemini on Vertex AI. A stream is a sequence of complete responses, each with the usage so far; only the
/// last one counts. Without <c>alt=sse</c>, the same sequence arrives as one JSON array.
/// </summary>
/// <see href="https://cloud.google.com/vertex-ai/generative-ai/docs/reference/rest/v1/GenerateContentResponse"/>
public sealed class GeminiUsageReader : UsageReader
{
    private ProviderUsage? _latest;
    private int _searches;
    private bool _usedOtherGrounding;

    public override void CompleteBody()
    {
        base.CompleteBody();
        CompleteEvents();
    }

    public override void CompleteEvents() => Reported = _latest;

    protected override void OnEvent(JsonElement data) => OnBody(data);

    protected override void OnBody(JsonElement body)
    {
        Model = body.String("modelVersion") ?? Model;
        SawError |= body.Object("error") is not null;
        foreach (var candidate in body.Array("candidates")?.EnumerateArray() ?? default)
        {
            ReadCandidate(candidate);
        }

        if (body.Object("usageMetadata") is { } usage && usage.Number("promptTokenCount") is { } prompt)
        {
            ReadUsage(usage, prompt);
        }
    }

    private void ReadCandidate(JsonElement candidate)
    {
        foreach (var part in candidate.Object("content")?.Array("parts")?.EnumerateArray() ?? default)
        {
            ObservedOutputChars += part.String("text")?.Length ?? 0;
            ObservedOutputChars += part.Object("functionCall")?.GetRawText().Length ?? 0;
        }

        if (candidate.Object("groundingMetadata") is { } grounding)
        {
            // Later chunks repeat the queries of earlier ones.
            _searches = Math.Max(_searches, grounding.Array("webSearchQueries")?.GetArrayLength() ?? 0);
            foreach (var chunk in grounding.Array("groundingChunks")?.EnumerateArray() ?? default)
            {
                _usedOtherGrounding |= chunk.Object("maps") is not null || chunk.Object("retrievedContext") is not null;
            }
        }
    }

    private void ReadUsage(JsonElement usage, long prompt)
    {
        // The prompt count includes cached tokens. Thoughts are billed as output but counted separately.
        var cached = usage.Number("cachedContentTokenCount") ?? 0;
        var thoughts = usage.Number("thoughtsTokenCount") ?? 0;

        // What tools returned to the model is input as well, except for search results, which Google does not charge for.
        var toolResults = _searches > 0 ? 0 : usage.Number("toolUsePromptTokenCount") ?? 0;
        var tokens = new TokenCounts(
            Input: Math.Max(0, prompt - cached) + toolResults,
            CachedInput: cached,
            Output: (usage.Number("candidatesTokenCount") ?? 0) + thoughts,
            Reasoning: thoughts);

        EarlyInput = tokens with { Output = 0, Reasoning = 0 };
        _latest = new ProviderUsage([new ModelCall(Model ?? "", tokens)])
        {
            Tier = usage.String("trafficType") switch
            {
                null or "ON_DEMAND" or "TRAFFIC_TYPE_UNSPECIFIED" => "standard",
                "ON_DEMAND_PRIORITY" => "priority",
                "ON_DEMAND_FLEX" => "flex",
                var other => other, // Provisioned throughput is paid by the month, so no token price fits.
            },
            WebSearches = _searches,
            HasAudioInput = Includes(usage, "promptTokensDetails", "AUDIO"),
            HasMediaOutput = Includes(usage, "candidatesTokensDetails", "AUDIO") || Includes(usage, "candidatesTokensDetails", "IMAGE"),
            UnpricedExtra = _usedOtherGrounding ? "Grounding with Google Maps or your own data has a fee that is not in the price file." : null,
        };
    }

    private static bool Includes(JsonElement usage, string details, string modality)
    {
        foreach (var entry in usage.Array(details)?.EnumerateArray() ?? default)
        {
            if (entry.String("modality") == modality && entry.Number("tokenCount") > 0)
            {
                return true;
            }
        }

        return false;
    }
}
