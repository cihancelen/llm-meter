using LlmMeter.MockUpstream;

// Imitates the providers closely enough to demo and test the gateway without keys or cost.
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<CaptureStore>();

var app = builder.Build();

Map("/openai/v1/chat/completions", new ChatCompletionsResponder());
Map("/openai/v1/responses", new ResponsesResponder());
Map("/openai/v1/embeddings", new EmbeddingsResponder());
Map("/openai/v1/moderations", new ModerationsResponder());
Map("/zai/api/paas/v4/chat/completions", new ZaiChatResponder());
Map("/anthropic/v1/messages", new MessagesResponder());
var perplexity = new PerplexityResponder();
Map("/perplexity/chat/completions", perplexity);
Map("/perplexity/v1/sonar", perplexity);
var agent = new PerplexityAgentResponder();
Map("/perplexity/v1/agent", agent);
Map("/perplexity/v1/responses", agent);

var vertex = new VertexResponder();
app.MapPost(VertexResponder.Path, (HttpContext context, CaptureStore captures, string target) => target.EndsWith(":countTokens", StringComparison.Ordinal)
    ? context.Response.WriteAsJsonAsync(new { totalTokens = 42 })
    : vertex.RespondAsync(context, captures));

app.MapGet("/openai/v1/models", () => new { @object = "list", data = new[] { new { id = "gpt-6-luna", @object = "model" } } });
app.MapGet("/anthropic/v1/models", () => new { data = new[] { new { id = "claude-haiku-5-5", type = "model" } }, has_more = false });
app.MapPost("/anthropic/v1/messages/count_tokens", () => new { input_tokens = 42 });

// A webhook receiver for budget alerts: ?status=500 makes it fail.
var webhooks = new System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<WebhookCall>>();
app.MapPost("/mock/webhooks/{id}", async (string id, HttpRequest request, int? status) =>
{
    using var reader = new StreamReader(request.Body);
    var call = new WebhookCall(await reader.ReadToEndAsync(), request.Headers["X-Meter-Signature"].ToString());
    webhooks.GetOrAdd(id, _ => new()).Enqueue(call);
    return Results.StatusCode(status ?? 204);
});
app.MapGet("/mock/webhooks/{id}", (string id) => webhooks.TryGetValue(id, out var calls) ? calls.ToArray() : []);

app.MapGet("/mock/captures/{id}", (string id, CaptureStore captures) =>
    captures.Find(id) is { } capture ? Results.Ok(capture) : Results.NotFound());

app.Run();

void Map(string path, MockResponder responder) =>
    app.MapPost(path, (HttpContext context, CaptureStore captures) => responder.RespondAsync(context, captures));
