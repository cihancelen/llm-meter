using System.Buffers;
using System.Text.Json;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Collects usage from one response. Fed either the whole JSON body or each SSE event in turn. Only
/// numbers and the model name are kept; generated text is measured for its length and dropped.
/// </summary>
public abstract class UsageReader
{
    private const int MaxBufferedBody = 32 * 1024 * 1024;
    private readonly ArrayBufferWriter<byte> _body = new();

    /// <summary>Final usage as stated by the provider, or null if it has not been seen.</summary>
    public ProviderUsage? Reported { get; protected set; }

    /// <summary>Input counts that arrived before the response was finished (Anthropic sends them first).</summary>
    public TokenCounts? EarlyInput { get; protected set; }

    /// <summary>The model that answered, which can differ from the one requested.</summary>
    public string? Model { get; protected set; }

    public long ObservedOutputChars { get; protected set; }

    /// <summary>The provider sent an error inside a response that had started with HTTP 200.</summary>
    public bool SawError { get; protected set; }

    /// <summary>Takes the next piece of a response that is one JSON document.</summary>
    public virtual void PushBody(ReadOnlySpan<byte> chunk)
    {
        if (_body.WrittenCount + chunk.Length <= MaxBufferedBody)
        {
            _body.Write(chunk);
        }
    }

    /// <summary>Called once the whole document has been pushed.</summary>
    public virtual void CompleteBody() => Parse(_body.WrittenMemory, root =>
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in root.EnumerateArray())
            {
                OnEvent(element);
            }
        }
        else
        {
            OnBody(root);
        }
    });

    public void ReadEvent(ReadOnlyMemory<byte> json)
    {
        if (json.Span.SequenceEqual("[DONE]"u8))
        {
            return;
        }

        Parse(json, OnEvent);
    }

    /// <summary>Called once a stream of events has ended normally.</summary>
    public virtual void CompleteEvents()
    {
    }

    protected abstract void OnBody(JsonElement body);

    protected abstract void OnEvent(JsonElement data);

    private static void Parse(ReadOnlyMemory<byte> json, Action<JsonElement> read)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                read(document.RootElement);
            }
        }
        catch (JsonException)
        {
            // A truncated or unexpected payload is not our error to raise: the client gets the same
            // bytes. The missing usage shows up as an estimated or unknown record.
        }
    }
}

internal static class JsonElementExtensions
{
    /// <summary>Returns a property only if it is an object, so callers can chain past null and missing values.</summary>
    public static JsonElement? Object(this JsonElement element, string name) => element.Of(name, JsonValueKind.Object);

    public static JsonElement? Array(this JsonElement element, string name) => element.Of(name, JsonValueKind.Array);

    public static string? String(this JsonElement element, string name) => element.Of(name, JsonValueKind.String)?.GetString();

    public static long? Number(this JsonElement element, string name) =>
        element.Of(name, JsonValueKind.Number) is { } value && value.TryGetInt64(out var number) ? number : null;

    private static JsonElement? Of(this JsonElement element, string name, JsonValueKind kind) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value
            : null;
}
