using System.Globalization;
using System.Text.Json;

namespace LlmMeter.MockUpstream;

/// <summary>
/// Sonar Chat Completions as Perplexity described them before it stopped documenting them: OpenAI's format with
/// <c>citations</c> and <c>search_results</c>, and a <c>usage</c> that names the search context size and states
/// a cost. A stream repeats sources in every chunk and has the usage in the last one before "[DONE]".
/// </summary>
/// <remarks>
/// X-Mock-Cost sets <c>usage.cost.total_cost</c> (left out without it). Scenario "extra-units" adds citation
/// tokens and search queries, which Perplexity bills separately on some models.
/// </remarks>
public sealed class PerplexityResponder : OpenAIResponder
{
    private static readonly string[] Citations = ["https://example.com/market-report", "https://example.org/funding-news"];

    private static readonly object[] SearchResults =
    [
        new { title = "Mock market report", url = Citations[0], date = "2026-11-02", last_updated = "2026-11-30", snippet = "Synthetic snippet." },
        new { title = "Mock funding news", url = Citations[1], date = (string?)null, last_updated = (string?)null, snippet = "Synthetic snippet." },
    ];

    protected override object Body(MockRequest request, string text) => new
    {
        id = "pplx-mock",
        model = request.Model,
        created = 1_766_000_000,
        usage = request.Scenario == "no-usage" ? null : Usage(request),
        citations = Citations,
        search_results = SearchResults,
        @object = "chat.completion",
        choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = text } } },
    };

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request)
    {
        foreach (var content in TextChunks(request))
        {
            yield return (null, Chunk(request, new { role = "assistant", content }, finishReason: null));
        }

        var last = Chunk(request, new { role = "assistant", content = "" }, finishReason: "stop");
        if (request.Scenario != "no-usage")
        {
            last["usage"] = Usage(request);
        }

        yield return (null, last);
        yield return (null, "[DONE]");
    }

    private static Dictionary<string, object?> Chunk(MockRequest request, object delta, string? finishReason) => new()
    {
        ["id"] = "pplx-mock",
        ["model"] = request.Model,
        ["created"] = 1_766_000_000,
        ["citations"] = Citations,
        ["search_results"] = SearchResults,
        ["object"] = "chat.completion.chunk",
        ["choices"] = new[] { new { index = 0, finish_reason = finishReason, delta } },
    };

    private static Dictionary<string, object?> Usage(MockRequest request)
    {
        var usage = new Dictionary<string, object?>
        {
            ["prompt_tokens"] = request.Usage.TotalInput,
            ["completion_tokens"] = request.Usage.Output,
            ["total_tokens"] = request.Usage.TotalInput + request.Usage.Output,
        };

        // The mock does not know Perplexity's default, so it names a size only when the request did.
        if (request.Body.TryGetProperty("web_search_options", out var options)
            && options.ValueKind == JsonValueKind.Object
            && options.TryGetProperty("search_context_size", out var size))
        {
            usage["search_context_size"] = size.GetString();
        }

        if (request.Scenario == "extra-units")
        {
            usage["citation_tokens"] = 1200;
            usage["num_search_queries"] = 3;
        }

        if (decimal.TryParse(request.Headers["X-Mock-Cost"], NumberStyles.Number, CultureInfo.InvariantCulture, out var cost))
        {
            usage["cost"] = new { request_cost = cost, total_cost = cost };
        }

        return usage;
    }
}
