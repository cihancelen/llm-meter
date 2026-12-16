using System.Text.RegularExpressions;

namespace LlmMeter.Gateway.Vertex;

/// <summary>
/// Where Gemini requests go. Project and location come only from here, never from a client, because the
/// gateway's Google credentials may reach more than one project.
/// </summary>
public sealed partial class VertexOptions
{
    public const string Section = "Proxy:Google";

    /// <summary>Google Cloud project that pays for the requests. Gemini is switched off without one.</summary>
    public string? Project { get; init; }

    /// <summary>"global", a multi-region ("us", "eu") or a region such as "europe-west1".</summary>
    public string Location { get; init; } = "global";

    /// <summary>Replaces Google's address, for the mock provider.</summary>
    public Uri? BaseUrl { get; init; }

    /// <summary>A fixed token for the mock provider. The real service gets short-lived tokens from <see cref="IGoogleTokenSource"/>.</summary>
    public string? MockAccessToken { get; init; }

    public bool IsConfigured => !string.IsNullOrEmpty(Project);

    public bool IsGlobal => Location == "global";

    public bool IsGoogle => Endpoint.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase);

    /// <see href="https://cloud.google.com/vertex-ai/generative-ai/docs/learn/locations"/>
    public Uri Endpoint => BaseUrl ?? new Uri(Location switch
    {
        "global" => "https://aiplatform.googleapis.com",
        "us" or "eu" => $"https://aiplatform.{Location}.rep.googleapis.com",
        _ => $"https://{Location}-aiplatform.googleapis.com",
    });

    /// <summary>Fails at startup rather than sending a Google token to some other host.</summary>
    public void Validate()
    {
        if (!IsConfigured)
        {
            return;
        }

        if (!ProjectId().IsMatch(Project!) || !LocationId().IsMatch(Location))
        {
            throw new InvalidOperationException($"'{Section}:Project' or '{Section}:Location' is not a valid Google Cloud name.");
        }

        if (IsGoogle && (Endpoint.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(MockAccessToken)))
        {
            throw new InvalidOperationException($"Google is called over HTTPS with Application Default Credentials. Remove '{Section}:MockAccessToken' and check '{Section}:BaseUrl'.");
        }

        if (!IsGoogle && string.IsNullOrEmpty(MockAccessToken))
        {
            throw new InvalidOperationException($"'{Section}:BaseUrl' is not a Google address, so it needs '{Section}:MockAccessToken'. Google credentials are only sent to Google.");
        }
    }

    // Legacy projects can be scoped to a domain: "example.com:my-project".
    [GeneratedRegex(@"^([a-z0-9.-]+:)?[a-z0-9-]+$")]
    private static partial Regex ProjectId();

    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex LocationId();
}
