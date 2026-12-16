using System.Net;
using LlmMeter.Gateway.Vertex;

namespace LlmMeter.Gateway.Proxy;

/// <summary>Forwards requests the providers do not charge for. They leave no usage record.</summary>
public sealed class FreeProxy(UpstreamClient upstream)
{
    public async Task HandleAsync(HttpContext context, Provider provider, string path)
    {
        if (!upstream.IsConfigured(provider))
        {
            await GatewayError.NotConfigured(provider).WriteAsync(context, provider);
            return;
        }

        ReadOnlyMemory<byte>? body = null;
        if (context.Request.Method == HttpMethods.Post)
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            body = buffer.ToArray();
        }

        try
        {
            using var response = await upstream.SendAsync(context.Request, provider, path, body, context.RequestAborted);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await GatewayError.KeyRejected(provider).WriteAsync(context, provider);
                return;
            }

            UpstreamClient.CopyHead(response, context.Response);
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
        catch (GoogleCredentialException)
        {
            await GatewayError.NoGoogleToken.WriteAsync(context, provider);
        }
        catch (HttpRequestException)
        {
            await new GatewayError(502, "provider_unreachable", $"{provider.DisplayName} did not answer.") { ShouldRetry = true }.WriteAsync(context, provider);
        }
    }
}
