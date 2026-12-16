using System.Text.Json;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Chat Completions. In a stream, usage arrives in one extra chunk before "[DONE]", and only if the
/// request set <c>stream_options.include_usage</c>. Z.ai uses the same format with three differences: usage
/// comes unasked in the last regular chunk, thinking is in <c>reasoning_content</c>, and the results of its
/// paid web search are in <c>web_search</c>.
/// </summary>
/// <see href="https://docs.z.ai/api-reference/llm/chat-completion"/>
/// <see href="https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create"/>
public sealed class OpenAIChatUsageReader : UsageReader
{
    private bool _searchedTheWeb;

    protected override void OnBody(JsonElement body)
    {
        Model = body.String("model") ?? Model;
        SawError |= body.Object("error") is not null;
        _searchedTheWeb |= body.Array("web_search")?.GetArrayLength() > 0;

        if (body.Object("usage") is { } usage
            && usage.Number("prompt_tokens") is { } prompt
            && usage.Number("completion_tokens") is { } completion)
        {
            Reported = OpenAIUsage.Create(
                Model, body.String("service_tier"), prompt, completion,
                usage.Object("prompt_tokens_details"), usage.Object("completion_tokens_details")) with
            {
                UnpricedExtra = _searchedTheWeb ? "Web searches are charged per use, and the response does not say how many there were." : null,
            };
        }
    }

    protected override void OnEvent(JsonElement data)
    {
        OnBody(data);

        foreach (var choice in data.Array("choices")?.EnumerateArray() ?? default)
        {
            if (choice.Object("delta") is not { } delta)
            {
                continue;
            }

            ObservedOutputChars += delta.String("content")?.Length ?? 0;
            ObservedOutputChars += delta.String("reasoning_content")?.Length ?? 0;
            ObservedOutputChars += delta.String("refusal")?.Length ?? 0;
            foreach (var toolCall in delta.Array("tool_calls")?.EnumerateArray() ?? default)
            {
                ObservedOutputChars += toolCall.Object("function")?.String("arguments")?.Length ?? 0;
            }
        }
    }
}

/// <summary>Responses API. The terminal event of a stream carries the full response object, usage included.</summary>
/// <see href="https://developers.openai.com/api/reference/resources/responses/methods/create"/>
public sealed class OpenAIResponsesUsageReader : UsageReader
{
    protected override void OnBody(JsonElement body)
    {
        Model = body.String("model") ?? Model;
        SawError |= body.Object("error") is not null;

        if (body.Object("usage") is { } usage
            && usage.Number("input_tokens") is { } input
            && usage.Number("output_tokens") is { } output)
        {
            Reported = OpenAIUsage.Create(
                Model, body.String("service_tier"), input, output,
                usage.Object("input_tokens_details"), usage.Object("output_tokens_details"));
        }
    }

    protected override void OnEvent(JsonElement data)
    {
        // response.created, response.completed, response.incomplete and response.failed all wrap a response.
        if (data.Object("response") is { } response)
        {
            OnBody(response);
        }

        // Every "*.delta" event (text, refusal, function arguments...) puts its new text in "delta".
        ObservedOutputChars += data.String("delta")?.Length ?? 0;
        SawError |= data.String("type") == "error";
    }
}

internal static class OpenAIUsage
{
    /// <summary>OpenAI's input total includes cached and cache-write tokens, so they are subtracted here.</summary>
    public static ProviderUsage Create(
        string? model, string? serviceTier, long input, long output, JsonElement? inputDetails, JsonElement? outputDetails)
    {
        var cached = inputDetails?.Number("cached_tokens") ?? 0;
        var written = inputDetails?.Number("cache_write_tokens") ?? 0;

        // Only some Responses models split writes by lifetime; without a split they have the default, short one.
        var writtenLong = inputDetails?.Object("cache_write_tokens_details")?.Number("ttl_12h_tokens") ?? 0;

        var tokens = new TokenCounts(
            Input: Math.Max(0, input - cached - written),
            CachedInput: cached,
            CacheWriteShort: Math.Max(0, written - writtenLong),
            CacheWriteLong: writtenLong,
            Output: output,
            Reasoning: outputDetails?.Number("reasoning_tokens") ?? 0);

        return new ProviderUsage([new ModelCall(model ?? "", tokens)])
        {
            Tier = serviceTier switch
            {
                null or "default" or "auto" => "standard",
                "priority" => "fast", // Fast mode's former name, still used in responses.
                _ => serviceTier,
            },
            HasAudioInput = inputDetails?.Number("audio_tokens") > 0,
            HasMediaOutput = outputDetails?.Number("audio_tokens") > 0,
        };
    }
}
