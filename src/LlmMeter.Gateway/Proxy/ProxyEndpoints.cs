using System.Threading.RateLimiting;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Security;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace LlmMeter.Gateway.Proxy;

public static class ProxyEndpoints
{
    private const string RateLimitPolicy = "per-app";
    private const long MaxRequestBytes = 50 * 1024 * 1024;

    public static void AddProxy(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ProxyOptions>()
            .Bind(configuration.GetSection(ProxyOptions.Section))
            .PostConfigure<IHostEnvironment>((options, environment) => options.RejectUnpricedModels ??= !environment.IsDevelopment());
        services.AddSingleton<UpstreamClient>();
        services.AddSingleton<ShutdownDrain>();
        services.AddSingleton<MeteredProxy>();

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
            limiter.AddPolicy(RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Features.GetRequiredFeature<AppIdentity>().Id,
                _ => new FixedWindowRateLimiterOptions
                {
                    Window = TimeSpan.FromMinutes(1),
                    PermitLimit = context.RequestServices.GetRequiredService<IOptions<ProxyOptions>>().Value.RequestsPerMinutePerApp,
                }));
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
        openAI.MapFree(HttpMethods.Get, "/v1/models/{**rest}", Provider.OpenAI);

        // Z.ai's base URL ends in a path of its own. Clients may replace the whole URL or only the host.
        var zai = endpoints.MapProviderGroup(Provider.Zai);
        zai.MapMetered(MeteredApi.ZaiChatCompletions);
        zai.MapMetered(MeteredApi.ZaiChatCompletions, "/api/paas/v4/chat/completions");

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
        group.Map("/{**path}", (HttpContext context) =>
            new GatewayError(404, "endpoint_not_supported", $"LLM Meter does not forward {context.Request.Method} {context.Request.Path}, because it could not meter it.")
                .WriteAsync(context, provider));
        return group;
    }

    private static void MapMetered(this RouteGroupBuilder group, MeteredApi api, string? pattern = null) =>
        group.MapPost(pattern ?? api.Path, (HttpContext context, MeteredProxy proxy) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = MaxRequestBytes;
            }

            return proxy.HandleAsync(context, api);
        });

    /// <summary>Endpoints the providers do not charge for are forwarded without a usage record.</summary>
    private static void MapFree(this RouteGroupBuilder group, string method, string pattern, Provider provider) =>
        group.MapMethods(pattern, [method], async (HttpContext context, UpstreamClient upstream) =>
        {
            if (!upstream.IsConfigured(provider))
            {
                await new GatewayError(503, "provider_not_configured", $"LLM Meter has no API key for {provider.DisplayName}.").WriteAsync(context, provider);
                return;
            }

            ReadOnlyMemory<byte>? body = null;
            if (method == HttpMethods.Post)
            {
                using var buffer = new MemoryStream();
                await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
                body = buffer.ToArray();
            }

            var path = context.Request.Path.Value![provider.RoutePrefix.Length..];
            try
            {
                using var response = await upstream.SendAsync(context.Request, provider, path, body, context.RequestAborted);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    await new GatewayError(502, "provider_rejected_key", $"{provider.DisplayName} rejected the API key configured in LLM Meter.").WriteAsync(context, provider);
                    return;
                }

                UpstreamClient.CopyHead(response, context.Response);
                await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
            catch (HttpRequestException)
            {
                await new GatewayError(502, "provider_unreachable", $"{provider.DisplayName} did not answer.") { ShouldRetry = true }.WriteAsync(context, provider);
            }
        });

    private sealed record ProviderMetadata(Provider Provider);
}
