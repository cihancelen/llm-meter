using System.Security.Claims;
using System.Text.Encodings.Web;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Proxy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace LlmMeter.Gateway.Security;

/// <summary>
/// Identifies the calling app by its gateway key, sent the way each SDK sends its API key: OpenAI as a
/// bearer token, Anthropic as x-api-key, Google as x-goog-api-key.
/// </summary>
public sealed class GatewayKeyAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AppDirectory directory) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "GatewayKey";
    public const string ApiKeyHeader = "x-api-key";
    public const string GoogleApiKeyHeader = "x-goog-api-key";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers[GoogleApiKeyHeader].ToString() is { Length: > 0 } google ? google : Request.Headers[ApiKeyHeader].ToString();
        var key = header.Length > 0 ? header : BearerToken.Read(Request);
        if (key is null)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (directory.FindByKey(key) is not { } app)
        {
            return Task.FromResult(AuthenticateResult.Fail("Unknown or revoked gateway key."));
        }

        Context.Features.Set(app);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, app.Id.ToString())], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        new GatewayError(StatusCodes.Status401Unauthorized, "invalid_gateway_key", "Missing, unknown or revoked LLM Meter key. Use the key of your app, not a provider key.")
            .WriteAsync(Context, Enum.GetValues<Provider>().First(provider => Request.Path.StartsWithSegments(provider.RoutePrefix)));
}
