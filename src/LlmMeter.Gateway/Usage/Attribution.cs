namespace LlmMeter.Gateway.Usage;

/// <summary>The headers a client uses to say who and what a request is for.</summary>
public static class Attribution
{
    public const string UserHeader = "X-Meter-User";
    public const string FeatureHeader = "X-Meter-Feature";
    public const int MaxLength = 128;

    /// <returns>False if the value is too long to store. A missing or blank header gives null.</returns>
    public static bool TryRead(IHeaderDictionary headers, string name, out string? value)
    {
        value = headers[name].ToString().Trim();
        if (value.Length == 0)
        {
            value = null;
        }

        return value is null || value.Length <= MaxLength;
    }
}
