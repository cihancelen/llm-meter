using System.Text.Json;

namespace LlmMeter.Gateway.Usage;

/// <summary>OpenAI's moderation results. They carry no usage because the endpoint is free; a result means it ran.</summary>
/// <see href="https://developers.openai.com/api/docs/guides/moderation"/>
public sealed class ModerationsUsageReader : UsageReader
{
    protected override void OnBody(JsonElement body)
    {
        Model = body.String("model") ?? Model;
        SawError |= body.Object("error") is not null;
        if (body.Array("results") is not null)
        {
            Reported = new ProviderUsage([new ModelCall(Model ?? "", default)]);
        }
    }

    protected override void OnEvent(JsonElement data) => OnBody(data);
}
