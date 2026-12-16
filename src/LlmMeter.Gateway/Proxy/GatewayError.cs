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

        object body = provider == Provider.Anthropic
            ? new { type = "error", error = new { type = AnthropicType, message = Message } }
            : new { error = new { message = Message, type = "llm_meter_error", param = (string?)null, code = Code } };
        await response.WriteAsJsonAsync(body, context.RequestAborted);
    }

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
