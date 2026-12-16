using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Usage;
using LlmMeter.MockUpstream;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace LlmMeter.Tests.Integration;

public sealed class MockFactory : WebApplicationFactory<MockRequest>
{
    // Real sockets: disconnects and chunk boundaries do not exist on the in-memory test server.
    public MockFactory() => UseKestrel(0);

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureLogging(logging => logging.ClearProviders());
}

public sealed class GatewayHost : WebApplicationFactory<MeterDbContext>
{
    public const string AdminKey = "integration-test-admin-key";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly string _connectionString;
    private readonly Uri _upstream;
    private readonly Action<IWebHostBuilder>? _configure;

    public GatewayHost(string database, string connectionString, Uri upstream, Action<IWebHostBuilder>? configure)
    {
        (Database, _connectionString, _upstream, _configure) = (database, connectionString, upstream, configure);
        UseKestrel(0);
        Client = CreateClient();
        Admin = CreateClient();
        Admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminKey);
    }

    public string Database { get; }

    public HttpClient Client { get; }

    public HttpClient Admin { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.UseSetting("ConnectionStrings:Postgres", _connectionString);
        builder.UseSetting("Admin:Key", AdminKey);
        builder.UseSetting("Proxy:Providers:OpenAI:BaseUrl", new Uri(_upstream, "openai").ToString());
        builder.UseSetting("Proxy:Providers:OpenAI:ApiKey", MockRequest.ApiKey);
        builder.UseSetting("Proxy:Providers:Anthropic:BaseUrl", new Uri(_upstream, "anthropic").ToString());
        builder.UseSetting("Proxy:Providers:Anthropic:ApiKey", MockRequest.ApiKey);
        builder.UseSetting("Proxy:Providers:Zai:BaseUrl", new Uri(_upstream, "zai/api/paas/v4").ToString());
        builder.UseSetting("Proxy:Providers:Zai:ApiKey", MockRequest.ApiKey);
        builder.UseSetting("Proxy:Providers:Perplexity:BaseUrl", new Uri(_upstream, "perplexity").ToString());
        builder.UseSetting("Proxy:Providers:Perplexity:ApiKey", MockRequest.ApiKey);
        builder.UseSetting("Proxy:Google:Project", VertexResponder.Project);
        builder.UseSetting("Proxy:Google:BaseUrl", new Uri(_upstream, "google").ToString());
        builder.UseSetting("Proxy:Google:MockAccessToken", MockRequest.ApiKey);
        _configure?.Invoke(builder);
    }

    public async Task<AppWithKeyResponse> CreateAppAsync(bool injectStreamUsage = true)
    {
        var response = await Admin.PostAsJsonAsync("/api/apps", new CreateAppRequest($"app-{Guid.NewGuid():N}", InjectStreamUsage: injectStreamUsage));
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<AppWithKeyResponse>(Json))!;
    }

    public async Task<BudgetStatusResponse> CreateBudgetAsync(Guid appId, BudgetScope scope, decimal limit, string? subject = null)
    {
        var response = await Admin.PostAsJsonAsync("/api/budgets", new CreateBudgetRequest(appId, scope, subject, BudgetPeriod.Daily, limit), Json);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<BudgetStatusResponse>(Json))!;
    }

    public Task<HttpResponseMessage> SendAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
        Client.SendAsync(request.ToMessage(), HttpCompletionOption.ResponseHeadersRead, cancellationToken);

    /// <summary>Records are written in the background, so tests wait for them to show up.</summary>
    public async Task<UsageRecord> WaitForRecordAsync(HttpResponseMessage response) =>
        await WaitForRecordAsync(Guid.Parse(response.Headers.GetValues("X-Meter-Request-Id").Single()));

    public async Task<UsageRecord> WaitForRecordAsync(Guid id) =>
        (await WaitForRecordsAsync(records => records.Where(r => r.Id == id), count: 1)).Single();

    public async Task<List<UsageRecord>> WaitForRecordsAsync(Func<IQueryable<UsageRecord>, IQueryable<UsageRecord>> filter, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var records = await QueryAsync(filter);
            if (records.Count >= count)
            {
                return records;
            }

            await Task.Delay(25, timeout.Token);
        }
    }

    public async Task<List<UsageRecord>> QueryAsync(Func<IQueryable<UsageRecord>, IQueryable<UsageRecord>> filter)
    {
        var options = new DbContextOptionsBuilder<MeterDbContext>().UseNpgsql(_connectionString).UseSnakeCaseNamingConvention().Options;
        await using var db = new MeterDbContext(options);
        return await filter(db.UsageRecords.AsNoTracking()).ToListAsync();
    }
}

/// <summary>A request as one of the official SDKs would send it, plus X-Mock-* headers for the mock provider.</summary>
public sealed record LlmRequest(string Path, string Key, string Model = "", bool Stream = false)
{
    public const string Chat = "/openai/v1/chat/completions";
    public const string Responses = "/openai/v1/responses";
    public const string Embeddings = "/openai/v1/embeddings";
    public const string Zai = "/zai/api/paas/v4/chat/completions";
    public const string Gemini = "/google/v1beta1/publishers/google/models/gemini-4-argon:generateContent";
    public const string GeminiStream = "/google/v1beta1/publishers/google/models/gemini-4-argon:streamGenerateContent?alt=sse";
    public const string Messages = "/anthropic/v1/messages";

    public string? User { get; init; }

    public string? Feature { get; init; }

    public string Prompt { get; init; } = "Hello";

    /// <summary>Replaces the generated chat body.</summary>
    public string? CustomBody { get; init; }

    public string Body => CustomBody ?? (IsGoogle ? GeminiBody : ChatBody);

    private string GeminiBody => $$"""
        {"contents":[{"role":"user","parts":[{"text":"{{Prompt}}"}]}],"generationConfig":{"maxOutputTokens":100} }
        """;

    private string ChatBody => $$"""
        {"model":"{{(Model.Length > 0 ? Model : IsAnthropic ? "claude-opus-5-5" : Path.StartsWith("/zai", StringComparison.Ordinal) ? "glm-5.4" : "gpt-6.2-sol")}}","stream":{{(Stream ? "true" : "false")}},"max_tokens":100,"messages":[{"role":"user","content":"{{Prompt}}"}]}
        """;

    public Dictionary<string, string> Mock { get; init; } = [];

    private bool IsGoogle => Path.StartsWith("/google", StringComparison.Ordinal);

    private bool IsAnthropic => Path.StartsWith("/anthropic", StringComparison.Ordinal);

    public HttpRequestMessage ToMessage()
    {
        var message = new HttpRequestMessage(HttpMethod.Post, Path) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        if (IsAnthropic)
        {
            message.Headers.Add("x-api-key", Key);
            message.Headers.Add("anthropic-version", "2026-10-21");
        }
        else if (IsGoogle)
        {
            message.Headers.Add("x-goog-api-key", Key);
        }
        else
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        }

        if (User is not null)
        {
            message.Headers.Add(Attribution.UserHeader, User);
        }

        if (Feature is not null)
        {
            message.Headers.Add(Attribution.FeatureHeader, Feature);
        }

        foreach (var (name, value) in Mock)
        {
            message.Headers.Add($"X-Mock-{name}", value);
        }

        return message;
    }
}
