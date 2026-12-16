namespace LlmMeter.Gateway.Alerts;

/// <summary>
/// A webhook that is told when spend under a budget passes a share of its limit. Set only through configuration, so
/// whoever can change it can already change the provider URLs and keys.
/// </summary>
public sealed class AlertOptions
{
    public const string Section = "Alerts";

    /// <summary>Where alerts are posted. Off when empty. Must use HTTPS outside Development.</summary>
    public Uri? WebhookUrl { get; init; }

    /// <summary>Signs each body with HMAC-SHA256 in the X-Meter-Signature header, if set.</summary>
    public string? Secret { get; init; }

    /// <summary>Percentages of a budget's limit. Each is sent at most once per budget, subject and period.</summary>
    public int[] Thresholds { get; set; } = [];

    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Wait before the second attempt; the third waits five times as long.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    public bool IsEnabled => WebhookUrl is not null;

    public void Validate(bool isDevelopment)
    {
        if (Thresholds.Length == 0)
        {
            Thresholds = [80, 100];
        }

        if (Thresholds.Any(t => t is < 1 or > 1000))
        {
            throw new InvalidOperationException("Alerts:Thresholds must be percentages between 1 and 1000.");
        }

        if (WebhookUrl is { } url && (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttps && !(isDevelopment && url.Scheme == Uri.UriSchemeHttp))))
        {
            throw new InvalidOperationException("Alerts:WebhookUrl must be an absolute https URL (http is accepted only in Development).");
        }
    }
}
