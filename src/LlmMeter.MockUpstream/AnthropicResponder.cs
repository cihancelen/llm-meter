namespace LlmMeter.MockUpstream;

public sealed class MessagesResponder : MockResponder
{
    protected override bool HasValidKey(HttpRequest request) =>
        request.Headers["x-api-key"] == MockRequest.ApiKey && !request.Headers.ContainsKey("Authorization");

    protected override object ErrorBody(string type, string message) => new { type = "error", error = new { type, message }, request_id = "req_mock" };

    protected override object Body(MockRequest request, string text) =>
        Message(request, new object[] { new { type = "text", text } }, "end_turn", Usage(request, request.Usage.Output));

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request)
    {
        // As in the real API, the first event already carries the input counts and a token or so of output.
        yield return ("message_start", new { type = "message_start", message = Message(request, [], stopReason: null, Usage(request, output: 1)) });
        yield return ("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } });
        yield return ("ping", new { type = "ping" });
        foreach (var text in TextChunks(request))
        {
            yield return ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } });
        }

        yield return ("content_block_stop", new { type = "content_block_stop", index = 0 });
        if (request.Scenario != "no-usage")
        {
            yield return ("message_delta", new
            {
                type = "message_delta",
                delta = new { stop_reason = "end_turn", stop_sequence = (string?)null },
                usage = new { output_tokens = request.Usage.Output },
            });
        }

        yield return ("message_stop", new { type = "message_stop" });
    }

    private static object Message(MockRequest request, object[] content, string? stopReason, object usage) => new
    {
        id = "msg_mock",
        type = "message",
        role = "assistant",
        model = request.Model,
        content,
        stop_reason = stopReason,
        stop_sequence = (string?)null,
        usage,
    };

    private static object Usage(MockRequest request, int output) => new
    {
        input_tokens = request.Usage.Input,
        cache_creation_input_tokens = request.Usage.CacheWrite,
        cache_read_input_tokens = request.Usage.Cached,
        cache_creation = new { ephemeral_5m_input_tokens = request.Usage.CacheWrite, ephemeral_1h_input_tokens = 0 },
        output_tokens = output,
        service_tier = "standard",
        speed = "standard",
        inference_geo = "global",
    };
}
