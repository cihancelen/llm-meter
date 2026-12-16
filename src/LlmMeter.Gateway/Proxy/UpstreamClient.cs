using System.Collections.Frozen;
using System.Net.Http.Headers;
using LlmMeter.Gateway.Security;
using LlmMeter.Gateway.Usage;
using LlmMeter.Gateway.Vertex;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace LlmMeter.Gateway.Proxy;

/// <summary>Sends a request on to the provider with the client's headers and the provider's key.</summary>
public sealed class UpstreamClient(
    IHttpClientFactory httpClientFactory, IOptions<ProxyOptions> options, IOptions<VertexOptions> vertex, IGoogleTokenSource googleTokens)
{
    public const string HttpClientName = "upstream";

    // Hop-by-hop headers describe one connection, not the message (RFC 9110, section 7.6.1).
    private static readonly string[] HopByHop =
        ["Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade"];

    private static readonly FrozenSet<string> DroppedFromRequest = HopByHop
        .Concat([
            "Host", "Content-Length", "Expect", "Cookie", "Authorization", GatewayKeyAuthentication.ApiKeyHeader, GatewayKeyAuthentication.GoogleApiKeyHeader,
            "Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto",
            Attribution.UserHeader, Attribution.FeatureHeader,

            // Would let a client bill its quota to another Google project, or turn the request into a different one.
            "X-Goog-User-Project", "X-HTTP-Method-Override",

            // Without it the provider answers uncompressed, so usage can be read from the same bytes the client gets.
            "Accept-Encoding",
        ])
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> DroppedFromResponse = HopByHop.Append("Set-Cookie").ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public bool IsConfigured(Provider provider) => provider == Provider.Google
        ? vertex.Value.IsConfigured
        : options.Value.Providers.TryGetValue(provider, out var upstream) && !string.IsNullOrEmpty(upstream.ApiKey);

    public Uri BaseUrl(Provider provider) => provider == Provider.Google ? vertex.Value.Endpoint : options.Value.Providers[provider].BaseUrl;

    /// <summary>Returns as soon as the response headers are in; the body is still on its way.</summary>
    /// <exception cref="GoogleCredentialException">There is no access token for Google, so nothing was sent.</exception>
    public async Task<HttpResponseMessage> SendAsync(
        HttpRequest source, Provider provider, string path, ReadOnlyMemory<byte>? body, CancellationToken cancellationToken)
    {
        // Google also accepts keys and other options in the query string. Only the stream format is taken over from there.
        var query = provider != Provider.Google ? source.QueryString.Value : source.Query["alt"] == "sse" ? "?alt=sse" : "";
        var target = BaseUrl(provider).AbsoluteUri.TrimEnd('/') + path + query;
        using var request = new HttpRequestMessage(new HttpMethod(source.Method), target)
        {
            Content = body is { } bytes ? new ReadOnlyMemoryContent(bytes) : null,
        };

        var nominated = source.Headers.Connection.SelectMany(value => value?.Split(',', StringSplitOptions.TrimEntries) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in source.Headers)
        {
            if (!DroppedFromRequest.Contains(name) && !nominated.Contains(name)
                && !request.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values))
            {
                request.Content?.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)values);
            }
        }

        if (provider == Provider.Anthropic)
        {
            request.Headers.Add(GatewayKeyAuthentication.ApiKeyHeader, options.Value.Providers[provider].ApiKey);
        }
        else
        {
            var token = provider == Provider.Google ? await GetGoogleTokenAsync(cancellationToken) : options.Value.Providers[provider].ApiKey;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private async Task<string> GetGoogleTokenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await googleTokens.GetTokenAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The library throws many types: no credentials found, token endpoint unreachable, access revoked...
            throw new GoogleCredentialException(exception);
        }
    }

    public static void CopyHead(HttpResponseMessage source, HttpResponse target)
    {
        target.StatusCode = (int)source.StatusCode;
        foreach (var (name, values) in source.Headers.Concat(source.Content.Headers))
        {
            if (!DroppedFromResponse.Contains(name))
            {
                target.Headers[name] = new StringValues([.. values]);
            }
        }
    }
}
