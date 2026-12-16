namespace LlmMeter.MockUpstream;

/// <summary>
/// Chat Completions the way Z.ai documents them: the usage shares the last chunk with the finish reason,
/// whether or not the client asked for it, and knows neither cache writes nor reasoning tokens.
/// </summary>
public sealed class ZaiChatResponder : OpenAIResponder
{
    protected override object ErrorBody(string type, string message) => new { error = new { code = "1234", message } };

    protected override object Body(MockRequest request, string text) => new
    {
        id = "zai-mock",
        request_id = "req-mock",
        created = 1_766_000_000,
        model = request.Model,
        choices = new[] { new { index = 0, message = new { role = "assistant", content = text, reasoning_content = "Mock reasoning." }, finish_reason = "stop" } },
        usage = Usage(request),
        web_search = SearchResults(request),
    };

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request)
    {
        yield return (null, Chunk(request, new { role = "assistant", reasoning_content = "Mock reasoning." }));
        foreach (var content in TextChunks(request))
        {
            yield return (null, Chunk(request, new { content }));
        }

        var last = Chunk(request, new { role = "assistant", content = "" }, finishReason: "stop");
        if (request.Scenario != "no-usage")
        {
            last["usage"] = Usage(request);
        }

        if (SearchResults(request) is { } results)
        {
            last["web_search"] = results;
        }

        yield return (null, last);
        yield return (null, "[DONE]");
    }

    private static Dictionary<string, object?> Chunk(MockRequest request, object delta, string? finishReason = null) => new()
    {
        ["id"] = "zai-mock",
        ["created"] = 1_766_000_000,
        ["model"] = request.Model,
        ["choices"] = new[] { new { index = 0, delta, finish_reason = finishReason } },
    };

    private static object Usage(MockRequest request) => new
    {
        prompt_tokens = request.Usage.TotalInput,
        completion_tokens = request.Usage.Output,
        total_tokens = request.Usage.TotalInput + request.Usage.Output,
        prompt_tokens_details = new { cached_tokens = request.Usage.Cached },
    };

    private static object[]? SearchResults(MockRequest request) =>
        request.Scenario == "web-search" ? [new { title = "Mock result", link = "https://example.com" }] : null;
}
