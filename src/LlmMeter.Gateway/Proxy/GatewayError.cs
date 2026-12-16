using System.Globalization;

namespace LlmMeter.Gateway.Proxy;

/// <summary>
/// Errors made by the gateway itself, in the shape the provider's SDK expects so that clients get
/// their usual exception type. The X-Meter-Error header tells them apart from provider errors.
/// </summary>
public sealed record GatewayError(int Status, string Code, string Message)
{
    public const string Header = "X-Meter-Error";

    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Both official SDKs retry 429 and 5xx by default and obey this header.</summary>
    public bool ShouldRetry { get; init; }

    public async Task WriteAsync(HttpContext context, Provider provider)
    {
        var response = context.Response;
        response.StatusCode = Status;
        response.Headers[Header] = Code;
        response.Headers["x-should-retry"] = ShouldRetry ? "true" : "false";
        if (RetryAfter is { } delay)
        {
            response.Headers.RetryAfter = Math.Ceiling(delay.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        object body = provider switch
        {
            Provider.Anthropic => new { type = "error", error = new { type = AnthropicType, message = Message } },
            Provider.Google => new { error = new { code = Status, message = Message, status = GoogleStatus } },
            _ => new { error = new { message = Message, type = "llm_meter_error", param = (string?)null, code = Code } },
        };
        await response.WriteAsJsonAsync(body, context.RequestAborted);
    }

    public static GatewayError NotConfigured(Provider provider) =>
        new(503, "provider_not_configured", provider == Provider.Google
            ? "LLM Meter has no Google Cloud project for Gemini."
            : $"LLM Meter has no API key for {provider.DisplayName}.");

    public static GatewayError KeyRejected(Provider provider) =>
        new(502, "provider_rejected_key", $"{provider.DisplayName} rejected the credentials configured in LLM Meter.");

    public static GatewayError NoGoogleToken { get; } =
        new(503, "google_credentials_unavailable", "LLM Meter could not get a Google access token. Check its Application Default Credentials.");

    public static GatewayError EndpointNotSupported(HttpRequest request) =>
        new(404, "endpoint_not_supported", $"LLM Meter does not forward {request.Method} {request.Path}, because it could not meter it.");

    private string GoogleStatus => Status switch
    {
        400 => "INVALID_ARGUMENT",
        401 => "UNAUTHENTICATED",
        403 => "PERMISSION_DENIED",
        404 => "NOT_FOUND",
        429 => "RESOURCE_EXHAUSTED",
        503 => "UNAVAILABLE",
        504 => "DEADLINE_EXCEEDED",
        _ => "INTERNAL",
    };

    private string AnthropicType => Status switch
    {
        400 => "invalid_request_error",
        401 => "authentication_error",
        404 => "not_found_error",
        413 => "request_too_large",
        429 => "rate_limit_error",
        _ => "api_error",
    };
}
