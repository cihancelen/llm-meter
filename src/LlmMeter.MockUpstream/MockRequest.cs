using System.Collections.Concurrent;
using System.Text.Json;

namespace LlmMeter.MockUpstream;

/// <summary>
/// The parts of a request the mock reacts to. Behaviour is chosen with X-Mock-* headers, which the
/// gateway passes through like any header it does not know.
/// </summary>
public sealed record MockRequest(string Model, bool Stream, bool IncludeUsage, MockUsage Usage, string Scenario, int DelayMs, int Chunks, JsonElement Body, IHeaderDictionary Headers)
{
    /// <summary>Only this key is accepted, so a client key leaking past the gateway fails loudly.</summary>
    public const string ApiKey = "mock-key";

    public static async Task<MockRequest> ReadAsync(HttpContext context, CaptureStore captures)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        captures.Add(context, body);

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var headers = context.Request.Headers;
        var target = (context.Request.RouteValues["target"] as string)?.Split(':'); // Vertex AI: "model:action".
        return new MockRequest(
            Model: target is not null ? target[0] : root.TryGetProperty("model", out var model) ? model.GetString()! : "",
            Stream: target is not null ? target[1] == "streamGenerateContent" : root.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True,
            IncludeUsage: root.TryGetProperty("stream_options", out var options)
                && options.ValueKind == JsonValueKind.Object
                && options.TryGetProperty("include_usage", out var include)
                && include.ValueKind == JsonValueKind.True,
            Usage: MockUsage.Parse(headers["X-Mock-Usage"], defaultInput: body.Length / 4),
            Scenario: headers["X-Mock-Scenario"].ToString(),
            DelayMs: int.TryParse(headers["X-Mock-Delay-Ms"], out var delay) ? delay : 5,
            Chunks: int.TryParse(headers["X-Mock-Chunks"], out var chunks) ? chunks : 8,
            Body: root.Clone(),
            Headers: headers);
    }
}

/// <param name="Input">Input tokens that were neither read from nor written to a cache.</param>
public sealed record MockUsage(int Input, int Cached, int CacheWrite, int Output, int Thoughts)
{
    public int TotalInput => Input + Cached + CacheWrite;

    /// <summary>Reads "input=1200;cached=300;write=0;output=80;thoughts=0". Missing parts get a default.</summary>
    public static MockUsage Parse(string? header, int defaultInput)
    {
        var parts = (header ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('='))
            .ToDictionary(pair => pair[0], pair => int.Parse(pair[1], provider: null));
        return new MockUsage(
            parts.GetValueOrDefault("input", defaultInput),
            parts.GetValueOrDefault("cached"),
            parts.GetValueOrDefault("write"),
            parts.GetValueOrDefault("output", 40),
            parts.GetValueOrDefault("thoughts"));
    }
}

/// <summary>Lets tests see what reached the provider for a request sent with an X-Mock-Capture id.</summary>
public sealed class CaptureStore
{
    private readonly ConcurrentDictionary<string, Capture> _captures = new();

    public void Add(HttpContext context, string body)
    {
        var id = context.Request.Headers["X-Mock-Capture"].ToString();
        if (id.Length == 0)
        {
            return;
        }

        var headers = context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        _captures[id] = new Capture(context.Request.Path + context.Request.QueryString, headers, body, Aborted: false);
        context.RequestAborted.Register(() => _captures[id] = _captures[id] with { Aborted = true });
    }

    public Capture? Find(string id) => _captures.GetValueOrDefault(id);
}

public sealed record Capture(string Path, IReadOnlyDictionary<string, string> Headers, string Body, bool Aborted);

/// <summary>A call to the mock's webhook receiver.</summary>
public sealed record WebhookCall(string Body, string Signature);
