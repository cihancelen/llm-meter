using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlmMeter.MockUpstream;

/// <summary>Sends a canned answer in the shapes the gateway supports, or misbehaves on request.</summary>
public abstract class MockResponder
{
    private static readonly string[] Words = "This answer is synthetic and comes from the mock provider .".Split(' ');

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public async Task RespondAsync(HttpContext context, CaptureStore captures)
    {
        if (!HasValidKey(context.Request))
        {
            await SendErrorAsync(context, 401, "authentication_error", "The mock provider expects its own key.");
            return;
        }

        var request = await MockRequest.ReadAsync(context, captures);
        var cancelled = context.RequestAborted;
        switch (request.Scenario)
        {
            case "error-429":
                context.Response.Headers.RetryAfter = "7";
                await SendErrorAsync(context, 429, "rate_limit_error", "Mock rate limit.");
                return;
            case "error-500":
                await SendErrorAsync(context, 500, "api_error", "Mock failure.");
                return;
            case "hang":
                await Task.Delay(Timeout.Infinite, cancelled);
                return;
            case "drop":
                context.Abort();
                return;
        }

        if (!request.Stream)
        {
            await Task.Delay(request.DelayMs, cancelled);
            await context.Response.WriteAsJsonAsync(Body(request, AnswerText(request)), Json, cancelled);
            return;
        }

        var asEvents = StreamsEvents(context.Request);
        context.Response.ContentType = asEvents ? "text/event-stream; charset=utf-8" : "application/json; charset=utf-8";
        var sent = 0;
        foreach (var (name, data) in Events(request))
        {
            // A cut connection looks like this from outside: some events, then nothing.
            if (request.Scenario == "cut" && sent == 4)
            {
                context.Abort();
                return;
            }

            if (request.Scenario == "stall" && sent == 4)
            {
                await Task.Delay(Timeout.Infinite, cancelled);
            }

            if (request.Scenario == "stream-error" && sent == 4)
            {
                await SendEventAsync(context, "error", new { type = "error", error = new { type = "overloaded_error", message = "Overloaded" } });
                return;
            }

            if (asEvents)
            {
                await SendEventAsync(context, name, data);
            }
            else
            {
                await SendAsync(context, (sent == 0 ? "[" : ",\n") + JsonSerializer.Serialize(data, Json));
            }

            sent++;
            await Task.Delay(request.DelayMs, cancelled);
        }

        if (!asEvents)
        {
            await SendAsync(context, "]");
        }
    }

    /// <summary>False if this request asked for a stream in the form of one JSON array.</summary>
    protected virtual bool StreamsEvents(HttpRequest request) => true;

    protected abstract bool HasValidKey(HttpRequest request);

    protected abstract object ErrorBody(string type, string message);

    protected abstract object Body(MockRequest request, string text);

    /// <summary>Events in order. A null name sends only a data line, as Chat Completions does.</summary>
    protected abstract IEnumerable<(string? Name, object Data)> Events(MockRequest request);

    protected static IEnumerable<string> TextChunks(MockRequest request) =>
        Enumerable.Range(0, request.Chunks).Select(i => Words[i % Words.Length] + " ");

    protected static string AnswerText(MockRequest request) => string.Concat(TextChunks(request));

    private async Task SendErrorAsync(HttpContext context, int status, string type, string message)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(ErrorBody(type, message), Json);
    }

    private static async Task SendEventAsync(HttpContext context, string? name, object data)
    {
        var payload = data as string ?? JsonSerializer.Serialize(data, Json);
        await SendAsync(context, name is null ? $"data: {payload}\n\n" : $"event: {name}\ndata: {payload}\n\n");
    }

    private static async Task SendAsync(HttpContext context, string text)
    {
        await context.Response.WriteAsync(text, context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
    }
}
