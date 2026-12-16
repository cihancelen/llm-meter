using System.Text.Json;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Messages API. A stream reports usage twice: <c>message_start</c> has the input counts, and each
/// <c>message_delta</c> has cumulative totals that replace (not add to) what came before.
/// </summary>
/// <see href="https://platform.claude.com/docs/en/build-with-claude/streaming"/>
public sealed class AnthropicUsageReader : UsageReader
{
    private long _input;
    private long _cacheRead;
    private long _cacheWrite;
    private long _cacheWriteLong;
    private long _output;
    private long _thinking;
    private long _webSearches;
    private string _tier = "standard";
    private bool _usInference;
    private IReadOnlyList<ModelCall>? _iterations;

    protected override void OnBody(JsonElement body)
    {
        Model = body.String("model") ?? Model;
        SawError |= body.String("type") == "error";

        if (body.Object("usage") is { } usage && usage.Number("output_tokens") is not null)
        {
            Merge(usage);
            Reported = Build();
        }
    }

    protected override void OnEvent(JsonElement data)
    {
        switch (data.String("type"))
        {
            case "message_start" when data.Object("message") is { } message:
                Model = message.String("model") ?? Model;
                if (message.Object("usage") is { } initial)
                {
                    Merge(initial);
                    EarlyInput = Tokens() with { Output = 0, Reasoning = 0 };
                }

                break;

            case "content_block_delta" when data.Object("delta") is { } delta:
                ObservedOutputChars += (delta.String("text") ?? delta.String("partial_json") ?? delta.String("thinking"))?.Length ?? 0;
                break;

            case "message_delta" when data.Object("usage") is { } final && final.Number("output_tokens") is not null:
                Merge(final);
                Reported = Build();
                break;

            case "error":
                SawError = true;
                break;
        }
    }

    private void Merge(JsonElement usage)
    {
        _input = usage.Number("input_tokens") ?? _input;
        _cacheRead = usage.Number("cache_read_input_tokens") ?? _cacheRead;
        _cacheWrite = usage.Number("cache_creation_input_tokens") ?? _cacheWrite;
        _cacheWriteLong = usage.Object("cache_creation")?.Number("ephemeral_1h_input_tokens") ?? _cacheWriteLong;
        _output = usage.Number("output_tokens") ?? _output;
        _thinking = usage.Object("output_tokens_details")?.Number("thinking_tokens") ?? _thinking;
        _webSearches = usage.Object("server_tool_use")?.Number("web_search_requests") ?? _webSearches;
        _tier = usage.String("speed") ?? _tier;
        _usInference = usage.String("inference_geo") is { } geo ? geo == "us" : _usInference;

        if (usage.Array("iterations") is { } iterations && iterations.GetArrayLength() > 0)
        {
            _iterations = [.. iterations.EnumerateArray().Select(ReadIteration)];
        }
    }

    private TokenCounts Tokens() => ToTokens(_input, _cacheRead, _cacheWrite, _cacheWriteLong, _output, _thinking);

    private ProviderUsage Build() => new(_iterations ?? [new ModelCall(Model ?? "", Tokens())])
    {
        Tier = _tier,
        UsInference = _usInference,
        WebSearches = (int)_webSearches,
    };

    /// <summary>
    /// "iterations" lists every model run behind one request. The top-level totals leave out compaction,
    /// advisor and declined fallback runs although they are billed, so the list wins when it is present.
    /// </summary>
    private ModelCall ReadIteration(JsonElement iteration) => new(
        iteration.String("model") ?? Model ?? "",
        ToTokens(
            iteration.Number("input_tokens") ?? 0,
            iteration.Number("cache_read_input_tokens") ?? 0,
            iteration.Number("cache_creation_input_tokens") ?? 0,
            iteration.Object("cache_creation")?.Number("ephemeral_1h_input_tokens") ?? 0,
            iteration.Number("output_tokens") ?? 0,
            reasoning: 0));

    private static TokenCounts ToTokens(long input, long cacheRead, long cacheWrite, long cacheWriteLong, long output, long reasoning) => new(
        Input: input,
        CachedInput: cacheRead,
        CacheWriteShort: Math.Max(0, cacheWrite - cacheWriteLong),
        CacheWriteLong: cacheWriteLong,
        Output: output,
        Reasoning: reasoning);
}
