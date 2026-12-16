using Google.Apis.Auth.OAuth2;

namespace LlmMeter.Gateway.Vertex;

/// <summary>Supplies the OAuth access token for a request to Vertex AI.</summary>
public interface IGoogleTokenSource
{
    Task<string> GetTokenAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Tokens from Application Default Credentials: the service account of the machine, or the file named in
/// GOOGLE_APPLICATION_CREDENTIALS. Google's library caches each token and fetches a new one before it expires.
/// </summary>
/// <param name="load">Finds the credential. Runs on the first Gemini request, so a gateway without Gemini never looks for one.</param>
public sealed class GoogleCredentialTokenSource(Func<CancellationToken, Task<GoogleCredential>> load) : IGoogleTokenSource
{
    private const string Scope = "https://www.googleapis.com/auth/cloud-platform";
    private ITokenAccess? _credential;

    public GoogleCredentialTokenSource()
        : this(GoogleCredential.GetApplicationDefaultAsync)
    {
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        // Two first requests may both load it, which is harmless. A failure is not kept, so the next request tries again.
        _credential ??= (await load(cancellationToken)).CreateScoped(Scope);
        return await _credential.GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
    }
}

public sealed class MockTokenSource(string token) : IGoogleTokenSource
{
    public Task<string> GetTokenAsync(CancellationToken cancellationToken) => Task.FromResult(token);
}

/// <summary>The gateway could not get a token, so nothing was sent to Google.</summary>
public sealed class GoogleCredentialException(Exception inner) : Exception("No Google access token.", inner);
