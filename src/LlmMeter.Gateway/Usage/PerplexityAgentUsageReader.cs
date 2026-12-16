using System.Text.Json;
using LlmMeter.Gateway.Pricing;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Perplexity's Agent API (<c>/v1/agent</c>, also <c>/v1/responses</c>). The format follows OpenAI's Responses API: a
/// stream ends with <c>response.completed</c> or <c>response.incomplete</c>, which wrap the whole response and its
/// usage, or with <c>response.failed</c> or <c>response.cancelled</c>, which carry only an error.
/// </summary>
/// <remarks>
/// One request is a run of several model calls and tool calls, and <c>usage</c> holds the totals of the run:
/// tokens (input includes cache reads and writes, output includes reasoning) and the tool calls by name in
/// <c>tool_calls_details</c>, the sandbox with its container time.
/// </remarks>
/// <see href="https://docs.perplexity.ai/docs/agent-api/output-control"/>
/// <see href="https://docs.perplexity.ai/docs/agent-api/tools/sandbox"/>
public sealed class PerplexityAgentUsageReader : UsageReader
{
    private string? _effort;

    protected override void OnBody(JsonElement body)
    {
        Model = body.String("model") ?? Model;
        _effort = body.String("effort") ?? _effort;
        SawError |= body.Object("error") is not null;

        if (body.Object("usage") is not { } usage
            || usage.Number("input_tokens") is not { } input
            || usage.Number("output_tokens") is not { } output)
        {
            return;
        }

        var details = usage.Object("input_tokens_details");
        var read = details?.Number("cache_read_input_tokens") ?? details?.Number("cached_tokens") ?? 0;
        var written = details?.Number("cache_creation_input_tokens") ?? 0;
        var tokens = new TokenCounts(
            Input: Math.Max(0, input - read - written),
            CachedInput: read,
            CacheWriteShort: written,
            Output: output,
            Reasoning: usage.Object("output_tokens_details")?.Number("reasoning_tokens") ?? 0);

        Reported = new ProviderUsage([new ModelCall(Model ?? "", tokens)])
        {
            Tier = AgentEffort.Tier(body.String("service_tier")),
            IsRunTotal = true,
            Effort = AgentEffort.Name(_effort),
            ToolCalls = ReadToolCalls(usage.Object("tool_calls_details")),
            ReportedCostUsd = usage.Object("cost") is { } cost && cost.TryGetProperty("total_cost", out var total)
                && total.ValueKind == JsonValueKind.Number && total.TryGetDecimal(out var value) ? value : null,
        };
    }

    protected override void OnEvent(JsonElement data)
    {
        if (data.Object("response") is { } response)
        {
            OnBody(response);
        }

        // Answer text, reasoning and tool arguments all arrive as "*.delta" events.
        ObservedOutputChars += data.String("delta")?.Length ?? 0;
        SawError |= data.String("type") is "error" or "response.failed" or "response.cancelled";
    }

    private static Dictionary<string, ToolUse>? ReadToolCalls(JsonElement? details)
    {
        if (details is not { } tools)
        {
            return null;
        }

        var calls = new Dictionary<string, ToolUse>();
        foreach (var tool in tools.EnumerateObject())
        {
            if (tool.Value.ValueKind == JsonValueKind.Object)
            {
                calls[tool.Name] = new ToolUse(tool.Value.Number("invocation") ?? 0, tool.Value.Number("duration_ms"));
            }
        }

        return calls;
    }
}
