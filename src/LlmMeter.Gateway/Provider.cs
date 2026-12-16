namespace LlmMeter.Gateway;

public enum Provider
{
    OpenAI,
    Anthropic,
    Zai,
}

public static class ProviderExtensions
{
    extension(Provider provider)
    {
        public string DisplayName => provider == Provider.Zai ? "Z.ai" : provider.ToString();

        /// <summary>First segment of the gateway's own URLs for this provider.</summary>
        public string RoutePrefix => "/" + provider.ToString().ToLowerInvariant();
    }
}
