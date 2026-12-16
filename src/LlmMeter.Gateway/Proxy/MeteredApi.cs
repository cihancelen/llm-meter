using LlmMeter.Gateway.Usage;

namespace LlmMeter.Gateway.Proxy;

/// <summary>A provider endpoint the gateway knows how to meter.</summary>
public sealed record MeteredApi(Provider Provider, string Path, string Name, Func<UsageReader> CreateUsageReader)
{
    public static readonly MeteredApi ChatCompletions =
        new(Provider.OpenAI, "/v1/chat/completions", "chat.completions", () => new OpenAIChatUsageReader());

    public static readonly MeteredApi Responses =
        new(Provider.OpenAI, "/v1/responses", "responses", () => new OpenAIResponsesUsageReader());

    public static readonly MeteredApi Embeddings =
        new(Provider.OpenAI, "/v1/embeddings", "embeddings", () => new EmbeddingsUsageReader())
        {
            GeneratesText = false,
            MaxInputTokens = 300_000, // OpenAI refuses larger requests, so no estimate needs to be higher.
        };

    public static readonly MeteredApi Messages =
        new(Provider.Anthropic, "/v1/messages", "messages", () => new AnthropicUsageReader());

    /// <summary>False if only input is billed.</summary>
    public bool GeneratesText { get; init; } = true;

    public long MaxInputTokens { get; init; } = long.MaxValue;

    /// <summary>
    /// Text bytes per token, for estimates only. Anthropic documents about 2.5 characters per token for
    /// its current tokenizer; four is OpenAI's long-standing rule of thumb for English.
    /// </summary>
    public double BytesPerToken => Provider == Provider.Anthropic ? 2.5 : 4;
}
