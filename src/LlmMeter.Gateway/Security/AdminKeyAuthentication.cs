using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using LlmMeter.Gateway.Apps;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace LlmMeter.Gateway.Security;

/// <summary>Protects the dashboard API with the single key from configuration.</summary>
/// <remarks>
/// The key travels in the Authorization header, not a cookie, so other sites cannot make a signed-in
/// browser send it and no CSRF protection is needed.
/// </remarks>
public sealed class AdminKeyAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IConfiguration configuration,
    AdminKeyThrottle throttle) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AdminKey";
    public const string ConfigurationKey = "Admin:Key";
    public const string DevelopmentKey = "local-dev-admin-key";
    private const int MinimumLength = 16;
    private const string LockedOutItem = "llm-meter-admin-locked-out";

    /// <summary>Fails at startup rather than exposing a dashboard with a missing or well-known key.</summary>
    public static void EnsureConfigured(IConfiguration configuration, IHostEnvironment environment)
    {
        var key = configuration[ConfigurationKey];
        if (key is null || key.Length < MinimumLength)
        {
            throw new InvalidOperationException($"Set '{ConfigurationKey}' (env Admin__Key) to at least {MinimumLength} characters.");
        }

        if (key == DevelopmentKey && !environment.IsDevelopment())
        {
            throw new InvalidOperationException($"'{ConfigurationKey}' still has the public development value.");
        }
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (BearerToken.Read(Request) is not { } presented)
        {
            return AuthenticateResult.NoResult();
        }

        var address = Context.Connection.RemoteIpAddress ?? System.Net.IPAddress.None;
        if (await throttle.IsLockedOutAsync(address, Context.RequestAborted))
        {
            Context.Items[LockedOutItem] = true;
            return AuthenticateResult.Fail("Too many wrong admin keys from this address.");
        }

        // Comparing hashes gives FixedTimeEquals inputs of equal length, so not even the length leaks.
        var expected = ApiKeys.Hash(configuration[ConfigurationKey]!);
        if (!CryptographicOperations.FixedTimeEquals(expected, ApiKeys.Hash(presented)))
        {
            await throttle.RecordFailureAsync(address, Context.RequestAborted);
            Logger.LogWarning("Wrong admin key from {Address}", address);
            return AuthenticateResult.Fail("Wrong admin key.");
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (!Context.Items.ContainsKey(LockedOutItem))
        {
            return base.HandleChallengeAsync(properties);
        }

        Response.StatusCode = StatusCodes.Status429TooManyRequests;
        Response.Headers.RetryAfter = ((int)AdminKeyThrottle.Window.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Task.CompletedTask;
    }
}

public static class BearerToken
{
    private const string Scheme = "Bearer ";

    public static string? Read(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ? header[Scheme.Length..].Trim() : null;
    }
}
