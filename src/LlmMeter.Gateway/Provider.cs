namespace LlmMeter.Gateway;

public enum Provider
{
    OpenAI,
    Anthropic,
    Zai,

    /// <summary>Gemini models on Vertex AI.</summary>
    Google,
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
