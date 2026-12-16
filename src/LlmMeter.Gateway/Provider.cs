namespace LlmMeter.Gateway;

public enum Provider
{
    OpenAI,
    Anthropic,
    Zai,

    /// <summary>Gemini models on Vertex AI.</summary>
    Google,

    /// <summary>Sonar models, which search the web for every request.</summary>
    Perplexity,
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
