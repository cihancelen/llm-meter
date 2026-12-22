using System.Threading.RateLimiting;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Cluster;
using LlmMeter.Gateway.Security;
using LlmMeter.Gateway.Vertex;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace LlmMeter.Gateway.Proxy;

public static class ProxyEndpoints
{
    private const string RateLimitPolicy = "per-app";

    public static void AddProxy(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ProxyOptions>()
            .Bind(configuration.GetSection(ProxyOptions.Section))
            .PostConfigure<IHostEnvironment>((options, environment) => options.RejectUnpricedModels ??= !environment.IsDevelopment());
        services.AddSingleton<UpstreamClient>();
        services.AddSingleton<ShutdownDrain>();
        services.AddSingleton<MeteredProxy>();
        services.AddSingleton<FreeProxy>();

        services.AddOptions<VertexOptions>().Bind(configuration.GetSection(VertexOptions.Section)).PostConfigure(options => options.Validate()).ValidateOnStart();
        services.AddSingleton<IGoogleTokenSource>(provider =>
            provider.GetRequiredService<IOptions<VertexOptions>>().Value.MockAccessToken is { Length: > 0 } token
                ? new MockTokenSource(token)
                : new GoogleCredentialTokenSource());

        services.AddHttpClient(UpstreamClient.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ActivityHeadersPropagator = null,
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan) // The handler above already renews its connections.
            .RemoveAllLoggers(); // At Trace level they would print headers, and one of those is the provider key.

        services.AddRateLimiter(limiter =>
        {
            // Counting every request in the database would cost a round trip and a contended row per request, so each
            // instance allows its share of the limit: with N instances that report, ceil(limit / N). Together they
            // admit at most N - 1 more than the limit, and less when the load balancer spreads an app unevenly. A
            // change in N starts a new window on each instance.
            limiter.AddPolicy(RateLimitPolicy, context =>
            {
                var limit = context.RequestServices.GetRequiredService<IOptions<ProxyOptions>>().Value.RequestsPerMinutePerApp;
                var instances = context.RequestServices.GetRequiredService<ClusterState>().LiveInstances;
                var share = (limit + instances - 1) / instances;
                return RateLimitPartition.GetFixedWindowLimiter(
                    (context.Features.GetRequiredFeature<AppIdentity>().Id, share),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(1),
                        PermitLimit = share,
                    });
            });
            limiter.OnRejected = async (rejected, _) =>
            {
                rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter);
                var error = new GatewayError(429, "rate_limited", "This app sent too many requests to LLM Meter in the last minute.")
                {
                    RetryAfter = retryAfter,
                    ShouldRetry = true,
                };
                await error.WriteAsync(rejected.HttpContext, rejected.HttpContext.GetEndpoint()!.Metadata.GetRequiredMetadata<ProviderMetadata>().Provider);
            };
        });
    }

    public static void MapProxy(this IEndpointRouteBuilder endpoints)
    {
        var openAI = endpoints.MapProviderGroup(Provider.OpenAI);
        openAI.MapMetered(MeteredApi.ChatCompletions);
        openAI.MapMetered(MeteredApi.Responses);
        openAI.MapMetered(MeteredApi.Embeddings);
        openAI.MapMetered(MeteredApi.Moderations);
        openAI.MapFree(HttpMethods.Get, "/v1/models/{**rest}", Provider.OpenAI);

        // Z.ai's base URL ends in a path of its own. Clients may replace the whole URL or only the host.
        var zai = endpoints.MapProviderGroup(Provider.Zai);
        zai.MapMetered(MeteredApi.ZaiChatCompletions);
        zai.MapMetered(MeteredApi.ZaiChatCompletions, "/api/paas/v4/chat/completions");

        // The OpenAI SDK with base URL ".../perplexity" posts to /chat/completions, like Perplexity's own examples.
        var perplexity = endpoints.MapProviderGroup(Provider.Perplexity);
        perplexity.MapMetered(MeteredApi.PerplexityChatCompletions);
        perplexity.MapMetered(MeteredApi.PerplexitySonar);
        perplexity.MapMetered(MeteredApi.PerplexityAgent);
        perplexity.MapMetered(MeteredApi.PerplexityResponses);

        endpoints.MapProviderGroup(Provider.Google).MapVertex();

        var anthropic = endpoints.MapProviderGroup(Provider.Anthropic);
        anthropic.MapMetered(MeteredApi.Messages);
        anthropic.MapFree(HttpMethods.Post, "/v1/messages/count_tokens", Provider.Anthropic);
        anthropic.MapFree(HttpMethods.Get, "/v1/models/{**rest}", Provider.Anthropic);
    }

    private static RouteGroupBuilder MapProviderGroup(this IEndpointRouteBuilder endpoints, Provider provider)
    {
        var group = endpoints.MapGroup(provider.RoutePrefix)
            .RequireAuthorization(GatewayKeyAuthentication.SchemeName)
            .RequireRateLimiting(RateLimitPolicy)
            .WithMetadata(new ProviderMetadata(provider));

        // Everything that is not listed is refused. Forwarding it would spend money that no report shows.
        group.Map("/{**path}", (HttpContext context) => GatewayError.EndpointNotSupported(context.Request).WriteAsync(context, provider));
        return group;
    }

    private static void MapMetered(this RouteGroupBuilder group, MeteredApi api, string? pattern = null) =>
        group.MapPost(pattern ?? api.Path, (HttpContext context, MeteredProxy proxy) => proxy.HandleAsync(context, api));

    /// <summary>Endpoints the providers do not charge for are forwarded without a usage record.</summary>
    private static void MapFree(this RouteGroupBuilder group, string method, string pattern, Provider provider) =>
        group.MapMethods(pattern, [method], (HttpContext context, FreeProxy proxy) =>
            proxy.HandleAsync(context, provider, context.Request.Path.Value![provider.RoutePrefix.Length..]));

    private sealed record ProviderMetadata(Provider Provider);
}
