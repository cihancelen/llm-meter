using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LlmMeter.DemoTraffic;

// Fills a development gateway with clearly labelled demo data: an invented history first, then live
// requests through the real proxy. Meant for a gateway that points at the mock provider.
const string AppName = "Storyloom (demo)";

var gateway = new Uri(Option("--gateway", "http://localhost:5140"));
var adminKey = Option("--admin-key", "local-dev-admin-key");
var historyDays = int.Parse(Option("--days", "29"), provider: null);
var liveRequests = int.Parse(Option("--requests", "120"), provider: null);

using var admin = new HttpClient { BaseAddress = gateway };
admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
using var client = new HttpClient { BaseAddress = gateway };

var meta = await admin.GetFromJsonAsync<JsonElement>("/api/meta");
if (meta.GetProperty("providers").EnumerateArray().Any(p => p.GetProperty("isOfficial").GetBoolean() && p.GetProperty("hasKey").GetBoolean()))
{
    Console.Error.WriteLine("This gateway points at a real provider. Demo traffic would cost money, so nothing was sent.");
    return 1;
}

var profile = new DemoProfile(seed: 7);
var key = await PrepareAppAsync();
await SendLiveTrafficAsync(key);
Console.WriteLine("Sign in to the dashboard with the admin key to see the result.");
return 0;

async Task<string> PrepareAppAsync()
{
    var apps = await admin.GetFromJsonAsync<JsonElement>("/api/apps");
    var existing = apps.EnumerateArray().FirstOrDefault(a => a.GetProperty("name").GetString() == AppName);
    if (existing.ValueKind == JsonValueKind.Object)
    {
        // Only a hash of the old key exists, so running again needs a new one.
        var rotated = await PostAsync($"/api/apps/{existing.GetProperty("id").GetString()}/rotate-key", new { });
        return rotated.GetProperty("key").GetString()!;
    }

    var created = await PostAsync("/api/apps", new { name = AppName, isDemo = true });
    var appId = created.GetProperty("app").GetProperty("id").GetString();
    var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
    var history = profile.History(today, historyDays).ToList();
    await PostAsync($"/api/demo/{appId}/history", history);
    Console.WriteLine($"Imported {history.Count} invented requests for the last {historyDays} days.");

    await PostAsync("/api/budgets", new { appId, scope = "User", period = "Daily", limitUsd = 1m });
    await PostAsync("/api/budgets", new { appId, scope = "Feature", subject = "chapter-writer", period = "Daily", limitUsd = 8m });
    await PostAsync("/api/budgets", new { appId, scope = "App", period = "Monthly", limitUsd = 150m });
    return created.GetProperty("key").GetString()!;
}

async Task SendLiveTrafficAsync(string appKey)
{
    // Random is not thread-safe, so the calls are drawn before they are sent in parallel.
    var calls = Enumerable.Range(0, liveRequests).Select(i => (Call: profile.LiveCall(), Scenario: ScenarioFor(i))).ToList();
    var ok = 0;
    var blocked = 0;
    var failed = 0;
    await Parallel.ForEachAsync(calls, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (item, _) =>
    {
        switch (await SendAsync(appKey, item.Call, item.Scenario))
        {
            case HttpStatusCode.OK: Interlocked.Increment(ref ok); break;
            case HttpStatusCode.TooManyRequests: Interlocked.Increment(ref blocked); break;
            default: Interlocked.Increment(ref failed); break;
        }
    });
    Console.WriteLine($"Sent {liveRequests} live requests: {ok} answered, {blocked} stopped by a budget, {failed} failed on purpose.");
}

// A few requests go wrong, so the dashboard's handling of errors, estimates and missing prices can be seen.
static string ScenarioFor(int index) => (index % 40) switch
{
    11 => "error-500",
    23 => "cut",
    31 => "unpriced",
    _ => "ok",
};

async Task<HttpStatusCode> SendAsync(string appKey, DemoCall call, string scenario)
{
    const string Prompt = "Synthetic demo prompt.";
    var model = scenario == "unpriced" ? "brand-new-model" : call.Model;
    var isEmbedding = model.StartsWith("text-embedding-", StringComparison.Ordinal);
    var path = call.Provider switch
    {
        "Anthropic" => "/anthropic/v1/messages",
        "Google" => $"/google/v1/publishers/google/models/{model}:streamGenerateContent?alt=sse",
        "Zai" => "/zai/chat/completions",
        "Perplexity" => "/perplexity/chat/completions",
        _ => isEmbedding ? "/openai/v1/embeddings" : "/openai/v1/chat/completions",
    };
    object body = call.Provider == "Google"
        ? new { contents = new[] { new { role = "user", parts = new[] { new { text = Prompt } } } }, generationConfig = new { maxOutputTokens = 8_000 } }
        : isEmbedding
            ? new { model, input = Prompt }
            : call.Provider == "Perplexity"
                ? new { model, max_tokens = 2_500, web_search_options = new { search_context_size = "high" }, messages = new[] { new { role = "user", content = Prompt } } }
                : new { model, max_tokens = 8_000, stream = true, messages = new[] { new { role = "user", content = Prompt } } };

    using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", appKey);
    request.Headers.Add("X-Meter-User", call.User);
    request.Headers.Add("X-Meter-Feature", call.Feature);
    request.Headers.Add("X-Mock-Usage", $"input={call.InputTokens};cached={call.CachedInputTokens};output={call.OutputTokens}");
    request.Headers.Add("X-Mock-Scenario", scenario);
    request.Headers.Add("X-Mock-Delay-Ms", "15");
    try
    {
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
    catch (HttpRequestException)
    {
        return HttpStatusCode.BadGateway;
    }
}

async Task<JsonElement> PostAsync(string path, object body)
{
    using var response = await admin.PostAsJsonAsync(path, body);
    if (!response.IsSuccessStatusCode)
    {
        throw new InvalidOperationException($"POST {path} failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    return await response.Content.ReadFromJsonAsync<JsonElement>();
}

string Option(string name, string fallback)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
}
