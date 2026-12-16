using System.Text.Json;

namespace LlmMeter.MockUpstream;

public abstract class OpenAIResponder : MockResponder
{
    protected override bool HasValidKey(HttpRequest request) =>
        request.Headers.Authorization == $"Bearer {MockRequest.ApiKey}" && !request.Headers.ContainsKey("x-api-key");

    protected override object ErrorBody(string type, string message) => new { error = new { message, type, param = (string?)null, code = type } };
}

public sealed class ChatCompletionsResponder : OpenAIResponder
{
    protected override object Body(MockRequest request, string text) => new
    {
        id = "chatcmpl-mock",
        @object = "chat.completion",
        created = 1_766_000_000,
        model = request.Model,
        choices = new[] { new { index = 0, message = new { role = "assistant", content = text, refusal = (string?)null }, finish_reason = "stop" } },
        usage = Usage(request),
        service_tier = "default",
    };

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request)
    {
        yield return (null, Chunk(request, new { role = "assistant", content = "" }));
        foreach (var text in TextChunks(request))
        {
            yield return (null, Chunk(request, new { content = text }));
        }

        yield return (null, Chunk(request, new { }, finishReason: "stop"));
        if (request.IncludeUsage && request.Scenario != "no-usage")
        {
            yield return (null, Chunk(request, delta: null, usage: Usage(request)));
        }

        yield return (null, "[DONE]");
    }

    private static Dictionary<string, object?> Chunk(MockRequest request, object? delta, string? finishReason = null, object? usage = null)
    {
        var chunk = new Dictionary<string, object?>
        {
            ["id"] = "chatcmpl-mock",
            ["object"] = "chat.completion.chunk",
            ["created"] = 1_766_000_000,
            ["model"] = request.Model,
            ["service_tier"] = "default",
            ["choices"] = delta is null ? [] : new object[] { new { index = 0, delta, logprobs = (object?)null, finish_reason = finishReason } },
        };
        if (request.IncludeUsage)
        {
            chunk["usage"] = usage;
        }

        return chunk;
    }

    private static object Usage(MockRequest request) => new
    {
        prompt_tokens = request.Usage.TotalInput,
        completion_tokens = request.Usage.Output,
        total_tokens = request.Usage.TotalInput + request.Usage.Output,
        prompt_tokens_details = new { cached_tokens = request.Usage.Cached, cache_write_tokens = request.Usage.CacheWrite, audio_tokens = 0 },
        completion_tokens_details = new { reasoning_tokens = 0, audio_tokens = 0 },
    };
}

public sealed class ResponsesResponder : OpenAIResponder
{
    protected override object Body(MockRequest request, string text) => Response(request, "completed", text);

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request)
    {
        var sequence = 0;
        yield return Event("response.created", new() { ["response"] = Response(request, "in_progress", text: null) });
        yield return Event("response.in_progress", new() { ["response"] = Response(request, "in_progress", text: null) });
        foreach (var delta in TextChunks(request))
        {
            yield return Event("response.output_text.delta", new() { ["item_id"] = "msg_mock", ["output_index"] = 0, ["content_index"] = 0, ["delta"] = delta });
        }

        yield return Event("response.completed", new() { ["response"] = Response(request, "completed", AnswerText(request)) });

        (string, object) Event(string type, Dictionary<string, object?> data)
        {
            data["type"] = type;
            data["sequence_number"] = sequence++;
            return (type, data);
        }
    }

    private static object Response(MockRequest request, string status, string? text) => new
    {
        id = "resp_mock",
        @object = "response",
        created_at = 1_766_000_000,
        status,
        error = (object?)null,
        model = request.Model,
        output = text is null ? [] : new object[]
        {
            new { id = "msg_mock", type = "message", status, role = "assistant", content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } } },
        },
        service_tier = "default",
        usage = text is null || request.Scenario == "no-usage" ? null : new
        {
            input_tokens = request.Usage.TotalInput,
            input_tokens_details = new { cached_tokens = request.Usage.Cached, cache_write_tokens = request.Usage.CacheWrite },
            output_tokens = request.Usage.Output,
            output_tokens_details = new { reasoning_tokens = 0 },
            total_tokens = request.Usage.TotalInput + request.Usage.Output,
        },
    };
}

public sealed class EmbeddingsResponder : OpenAIResponder
{
    protected override object Body(MockRequest request, string text)
    {
        var dimensions = request.Body.TryGetProperty("dimensions", out var wanted) ? wanted.GetInt32() : 8;
        var asBase64 = request.Body.TryGetProperty("encoding_format", out var format) && format.GetString() == "base64";
        var vector = Enumerable.Repeat(0.25f, dimensions).ToArray();
        object embedding = asBase64 ? Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(vector)) : vector;
        return new
        {
            @object = "list",
            data = Enumerable.Range(0, CountInputs(request.Body.GetProperty("input"))).Select(index => new { @object = "embedding", index, embedding }),
            model = request.Model,
            usage = request.Scenario == "no-usage" ? null : new { prompt_tokens = request.Usage.Input, total_tokens = request.Usage.Input },
        };
    }

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request) => throw new NotSupportedException("Embeddings are never streamed.");

    /// <summary>A string or a flat array of token ids is one input; an array of strings or arrays is many.</summary>
    private static int CountInputs(JsonElement input) =>
        input.ValueKind == JsonValueKind.Array && input.GetArrayLength() > 0 && input[0].ValueKind != JsonValueKind.Number ? input.GetArrayLength() : 1;
}

/// <summary>Moderation results have no usage: the endpoint is free.</summary>
public sealed class ModerationsResponder : OpenAIResponder
{
    protected override object Body(MockRequest request, string text) => new
    {
        id = "modr-mock",
        model = request.Model.Length > 0 ? request.Model : "omni-moderation-latest",
        results = new[]
        {
            new
            {
                flagged = false,
                categories = new Dictionary<string, bool> { ["harassment"] = false, ["violence"] = false },
                category_scores = new Dictionary<string, double> { ["harassment"] = 0.0001, ["violence"] = 0.0002 },
                category_applied_input_types = new Dictionary<string, string[]> { ["harassment"] = ["text"], ["violence"] = ["text"] },
            },
        },
    };

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request) => throw new NotSupportedException("Moderations are never streamed.");
}
