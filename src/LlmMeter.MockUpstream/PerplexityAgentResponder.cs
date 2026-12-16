using System.Globalization;
using System.Text.Json;

namespace LlmMeter.MockUpstream;

/// <summary>
/// Perplexity's Agent API as documented on 17 December 2026: a Responses-style body with a <c>search_results</c> item
/// before the answer, and a <c>usage</c> with run totals, <c>tool_calls_details</c> and a stated <c>cost</c>. A stream
/// sends typed events and ends with <c>response.completed</c>, <c>response.incomplete</c> or <c>response.failed</c>.
/// </summary>
/// <remarks>
/// An effort level picks the model as Perplexity's effort page describes. X-Mock-Tools sets the reported tool calls
/// ("search_web=3;fetch_url=1;sandbox_ms=90000"); without it, a request with web search reports one search.
/// X-Mock-Cost sets <c>usage.cost.total_cost</c>. Scenarios: "no-usage", "incomplete", "failed".
/// </remarks>
/// <see href="https://docs.perplexity.ai/docs/agent-api/models"/>
public sealed class PerplexityAgentResponder : OpenAIResponder
{
    private const string EffortVersion = "2026-11-11.0";

    protected override object Body(MockRequest request, string text) => Response(request, "completed", text);

    protected override IEnumerable<(string? Name, object Data)> Events(MockRequest request)
    {
        var sequence = 0;
        yield return Event("response.created", new() { ["response"] = Response(request, "in_progress", text: null) });
        yield return Event("response.in_progress", new() { ["response"] = Response(request, "in_progress", text: null) });
        foreach (var delta in TextChunks(request))
        {
            yield return Event("response.output_text.delta", new() { ["item_id"] = "msg_mock", ["output_index"] = 1, ["content_index"] = 0, ["delta"] = delta });
        }

        yield return request.Scenario switch
        {
            "failed" => Event("response.failed", new() { ["error"] = new { code = "internal_error", message = "Mock failure after the stream started.", type = "server_error" } }),
            "incomplete" => Event("response.incomplete", new() { ["response"] = Response(request, "incomplete", AnswerText(request)) }),
            _ => Event("response.completed", new() { ["response"] = Response(request, "completed", AnswerText(request)) }),
        };

        (string, object) Event(string type, Dictionary<string, object?> data)
        {
            data["type"] = type;
            data["sequence_number"] = sequence++;
            return (type, data);
        }
    }

    private static Dictionary<string, object?> Response(MockRequest request, string status, string? text)
    {
        var effort = request.Body.TryGetProperty("effort", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Split('@')[0] : null;
        var response = new Dictionary<string, object?>
        {
            ["id"] = "resp_mock",
            ["object"] = "response",
            ["created_at"] = 1_766_000_000,
            ["status"] = status,
            ["error"] = null,
            ["model"] = Model(request, effort),
            ["service_tier"] = request.Body.TryGetProperty("service_tier", out var tier) ? tier.GetString() : effort == "fast" ? "priority" : "default",
            ["output"] = text is null ? Array.Empty<object>() : new object[]
            {
                new
                {
                    type = "search_results",
                    queries = new[] { "mock query" },
                    results = new[] { new { id = 1, url = "https://example.com/market-report", title = "Mock market report", snippet = "Synthetic snippet.", date = "2026-11-02", last_updated = "2026-11-30", source = "web" } },
                },
                new { id = "msg_mock", type = "message", status, role = "assistant", content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } } },
            },
            ["usage"] = text is null || request.Scenario == "no-usage" ? null : Usage(request, effort),
        };

        if (effort is not null)
        {
            response["effort"] = $"{effort}@{EffortVersion}";
        }

        if (status == "incomplete")
        {
            response["incomplete_details"] = new { reason = "max_output_tokens" };
        }

        return response;
    }

    private static string Model(MockRequest request, string? effort)
    {
        if (request.Model.Length > 0)
        {
            return request.Model;
        }

        if (request.Body.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array && models.GetArrayLength() > 0)
        {
            return models[0].GetString()!;
        }

        return effort switch
        {
            "high" => "openai/gpt-6.1-terra",
            "xhigh" => "openai/gpt-6.2-sol",
            "ultra" => "anthropic/claude-opus-5-5",
            _ => "openai/gpt-6-luna",
        };
    }

    private static Dictionary<string, object?> Usage(MockRequest request, string? effort)
    {
        var usage = new Dictionary<string, object?>
        {
            ["input_tokens"] = request.Usage.TotalInput,
            ["output_tokens"] = request.Usage.Output,
            ["total_tokens"] = request.Usage.TotalInput + request.Usage.Output,
            ["input_tokens_details"] = new { cache_creation_input_tokens = request.Usage.CacheWrite, cache_read_input_tokens = request.Usage.Cached, cached_tokens = request.Usage.Cached },
            ["output_tokens_details"] = new { reasoning_tokens = request.Usage.Thoughts },
        };

        var tools = ToolCalls(request, effort);
        if (tools.Count > 0)
        {
            usage["tool_calls_details"] = tools;
        }

        if (decimal.TryParse(request.Headers["X-Mock-Cost"], NumberStyles.Number, CultureInfo.InvariantCulture, out var cost))
        {
            usage["cost"] = new { currency = "USD", total_cost = cost };
        }

        return usage;
    }

    private static Dictionary<string, object> ToolCalls(MockRequest request, string? effort)
    {
        var header = request.Headers["X-Mock-Tools"].ToString();
        if (header.Length == 0)
        {
            var searches = effort is not null || request.Body.GetRawText().Contains("\"web_search\"", StringComparison.Ordinal);
            return searches ? new() { ["search_web"] = new { invocation = 1 } } : [];
        }

        var calls = new Dictionary<string, object>();
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var (name, count) = (part.Split('=')[0], long.Parse(part.Split('=')[1], CultureInfo.InvariantCulture));
            calls[name == "sandbox_ms" ? "sandbox" : name] = name == "sandbox_ms"
                ? new { invocation = 1, duration_ms = count }
                : new { invocation = count };
        }

        return calls;
    }
}
