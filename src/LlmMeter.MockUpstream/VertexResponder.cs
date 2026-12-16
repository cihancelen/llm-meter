namespace LlmMeter.MockUpstream;

/// <summary>
/// Gemini on Vertex AI. Model and action are in the URL, and every stream chunk is a complete response of
/// which only the last one has the token counts. Without alt=sse the chunks form one JSON array.
/// </summary>
public sealed class VertexResponder : MockResponder
{
    public const string Project = "mock-project";
    public const string Path = $"/google/{{version}}/projects/{Project}/locations/{{location}}/publishers/google/models/{{target}}";

    protected override bool HasValidKey(HttpRequest request) =>
        request.Headers.Authorization == $"Bearer {MockRequest.ApiKey}" && !request.Headers.ContainsKey("x-goog-api-key");

    protected override bool StreamsEvents(HttpRequest request) => request.Query["alt"] == "sse";

    protected override object ErrorBody(string type, string message) => new { error = new { code = 500, message, status = "INTERNAL" } };

    protected override object Body(MockRequest request, string text) => Response(request, text, isLast: true);

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request)
    {
        foreach (var text in TextChunks(request))
        {
            yield return (null, Response(request, text, isLast: false));
        }

        yield return (null, Response(request, "", isLast: true));
    }

    private static Dictionary<string, object?> Response(MockRequest request, string text, bool isLast)
    {
        var candidate = new Dictionary<string, object?> { ["content"] = new { role = "model", parts = new[] { new { text } } } };
        if (isLast)
        {
            candidate["finishReason"] = "STOP";
        }

        if (request.Scenario == "web-search")
        {
            candidate["groundingMetadata"] = new { webSearchQueries = new[] { "first query", "second query" } };
        }

        return new()
        {
            ["candidates"] = new[] { candidate },
            ["modelVersion"] = request.Model,
            ["createTime"] = "2026-12-16T12:00:00Z",
            ["responseId"] = "vertex-mock",
            ["usageMetadata"] = isLast && request.Scenario != "no-usage" ? Usage(request) : new { trafficType = TrafficType(request) },
        };
    }

    private static object Usage(MockRequest request) => new
    {
        promptTokenCount = request.Usage.TotalInput,
        candidatesTokenCount = request.Usage.Output,
        thoughtsTokenCount = request.Usage.Thoughts,
        cachedContentTokenCount = request.Usage.Cached,
        totalTokenCount = request.Usage.TotalInput + request.Usage.Output + request.Usage.Thoughts,
        trafficType = TrafficType(request),
        promptTokensDetails = new[] { new { modality = "TEXT", tokenCount = request.Usage.TotalInput } },
        candidatesTokensDetails = new[] { new { modality = "TEXT", tokenCount = request.Usage.Output } },
    };

    private static string TrafficType(MockRequest request) =>
        request.Headers["X-Vertex-AI-LLM-Shared-Request-Type"] == "priority" ? "ON_DEMAND_PRIORITY" : "ON_DEMAND";
}
