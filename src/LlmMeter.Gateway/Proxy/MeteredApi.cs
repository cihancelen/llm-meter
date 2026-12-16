using LlmMeter.Gateway.Usage;

namespace LlmMeter.Gateway.Proxy;

/// <summary>A provider endpoint the gateway knows how to meter.</summary>
/// <param name="Path">Appended to the provider's configured base URL.</param>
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

    /// <summary>OpenAI's moderation endpoint is free, so its requests are recorded at a cost of zero.</summary>
    /// <see href="https://developers.openai.com/api/docs/guides/moderation"/>
    public static readonly MeteredApi Moderations =
        new(Provider.OpenAI, "/v1/moderations", "moderations", () => new ModerationsUsageReader())
        {
            GeneratesText = false,
            IsFree = true,
            DefaultModel = "omni-moderation-latest",
        };

    /// <summary>Z.ai follows the Chat Completions format, but always ends a stream with the usage and has no option to ask for it.</summary>
    public static readonly MeteredApi ZaiChatCompletions =
        new(Provider.Zai, "/chat/completions", "chat.completions", () => new OpenAIChatUsageReader());

    /// <summary>Perplexity's Sonar API. Its old path and the newer <c>/v1/sonar</c> are the same endpoint.</summary>
    public static readonly MeteredApi PerplexityChatCompletions =
        new(Provider.Perplexity, "/chat/completions", "chat.completions", () => new PerplexityUsageReader());

    public static readonly MeteredApi PerplexitySonar =
        new(Provider.Perplexity, "/v1/sonar", "chat.completions", () => new PerplexityUsageReader());

    /// <summary>Perplexity's Agent API. <c>/v1/responses</c> is the same endpoint under the name OpenAI's SDK uses.</summary>
    public static readonly MeteredApi PerplexityAgent =
        new(Provider.Perplexity, "/v1/agent", "agent", () => new PerplexityAgentUsageReader()) { IsAgentRun = true };

    public static readonly MeteredApi PerplexityResponses =
        new(Provider.Perplexity, "/v1/responses", "agent", () => new PerplexityAgentUsageReader()) { IsAgentRun = true };

    public static readonly MeteredApi Messages =
        new(Provider.Anthropic, "/v1/messages", "messages", () => new AnthropicUsageReader());

    /// <summary>Gemini names the model in the URL, so the path comes with each request (<see cref="UrlTarget"/>).</summary>
    public static readonly MeteredApi GenerateContent =
        new(Provider.Google, "", "generateContent", () => new GeminiUsageReader());

    /// <summary>False if only input is billed.</summary>
    public bool GeneratesText { get; init; } = true;

    public long MaxInputTokens { get; init; } = long.MaxValue;

    /// <summary>The provider documents the endpoint as free. Requests are recorded, but never priced or reserved.</summary>
    public bool IsFree { get; init; }

    /// <summary>
    /// One request runs several model and tool calls that the provider chooses (Perplexity's Agent API). It is
    /// reserved by <see cref="Pricing.PriceBook.QuoteAgentRun"/>, and a stream that ends without usage has an
    /// unknown cost instead of an estimate, because its tool fees cannot be seen in the text.
    /// </summary>
    public bool IsAgentRun { get; init; }

    /// <summary>The model the provider uses when a request names none.</summary>
    public string? DefaultModel { get; init; }

    /// <summary>
    /// Text bytes per token, for estimates only. Anthropic documents about 2.5 characters per token for
    /// its current tokenizer; four is OpenAI's long-standing rule of thumb for English.
    /// </summary>
    public double BytesPerToken => Provider == Provider.Anthropic ? 2.5 : 4;
}

/// <summary>For APIs that put the model and the choice to stream into the URL instead of the body.</summary>
public sealed record UrlTarget(string Path, string Model, bool Stream);
