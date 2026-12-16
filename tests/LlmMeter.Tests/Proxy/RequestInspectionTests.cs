using System.Text;
using System.Text.Json;
using LlmMeter.Gateway.Proxy;

namespace LlmMeter.Tests.Proxy;

public class RequestInspectionTests
{
    private static RequestInspection? Read(string json) => RequestInspection.Read(Encoding.UTF8.GetBytes(json));

    private static string Inject(string json, out bool injected) =>
        Encoding.UTF8.GetString(Read(json)!.WithStreamUsage(out injected).Span);

    [Fact]
    public void Reads_root_properties_and_ignores_the_same_names_deeper_down()
    {
        var request = Read("""{"messages":[{"model":"nested","stream":false}],"model":"gpt-6-luna","stream":true,"max_completion_tokens":50}""")!;

        Assert.Equal("gpt-6-luna", request.Model);
        Assert.True(request.Stream);
        Assert.Equal(50, request.MaxOutputTokens);
        Assert.False(request.Background);
    }

    [Theory]
    [InlineData("""{"stream":true,"model":"m"}""", """{"stream_options":{"include_usage":true},"stream":true,"model":"m"}""")]
    [InlineData("""{"stream":true,"stream_options":{}}""", """{"stream":true,"stream_options":{"include_usage":true}}""")]
    [InlineData("""{"stream_options": { "include_obfuscation":false},"stream":true}""", """{"stream_options": {"include_usage":true, "include_obfuscation":false},"stream":true}""")]
    public void Asks_for_stream_usage_by_inserting_bytes(string json, string expected)
    {
        var result = Inject(json, out var injected);

        Assert.True(injected);
        Assert.Equal(expected, result);
        using var _ = JsonDocument.Parse(result);
    }

    [Theory]
    [InlineData("""{"model":"m"}""")]
    [InlineData("""{"model":"m","stream":false}""")]
    [InlineData("""{"stream":true,"stream_options":{"include_usage":true}}""")]
    [InlineData("""{"stream":true,"stream_options":{"include_usage":false}}""")]
    [InlineData("""{"stream":true,"stream_options":null}""")]
    public void Leaves_other_bodies_alone(string json)
    {
        Assert.Equal(json, Inject(json, out var injected));
        Assert.False(injected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"model\":\"m\"")]
    public void Rejects_what_is_not_a_json_object(string json) => Assert.Null(Read(json));

    [Fact]
    public void Embedded_files_count_as_a_flat_amount()
    {
        var image = Convert.ToBase64String(new byte[300_000]);
        var withImage = Read($$"""{"model":"m","image_url":"data:image/png;base64,{{image}}"}""")!;
        var withText = Read($$"""{"model":"m","content":"{{string.Concat(Enumerable.Repeat("word ", 80_000))}}"}""")!;

        Assert.InRange(withImage.EstimateInputTokens(4), 1_500, 1_600);
        Assert.InRange(withText.EstimateInputTokens(4), 100_000, 100_100);
    }

    [Theory]
    [InlineData("""{"input":[15496,995,198],"model":"m"}""", 3)]
    [InlineData("""{"input":[[15496,995],[198],[1,2,3,4]],"model":"m","dimensions":256}""", 7)]
    public void Token_ids_count_as_one_token_each(string json, int tokens)
    {
        // The rest of the body is a few bytes of JSON, which adds at most a dozen tokens.
        Assert.InRange(Read(json)!.EstimateInputTokens(4), tokens, tokens + 12);
    }

    [Fact]
    public void A_large_batch_of_token_ids_is_not_measured_by_its_length()
    {
        var ids = string.Join(',', Enumerable.Repeat("100000", 200_000));

        Assert.InRange(Read($$"""{"input":[{{ids}}],"model":"m"}""")!.EstimateInputTokens(4), 200_000, 200_050);
    }

    [Theory]
    [InlineData("""{"model":"sonar","web_search_options":{"search_type":"fast","search_context_size":"high"},"messages":[]}""", "high")]
    [InlineData("""{"model":"sonar","web_search_options":{},"messages":[{"web_search_options":{"search_context_size":"low"}}]}""", null)]
    [InlineData("""{"model":"sonar","web_search_options":{"search_context_size":3}}""", null)]
    [InlineData("""{"model":"sonar"}""", null)]
    public void Reads_the_search_context_size_from_the_root_only(string json, string? expected) =>
        Assert.Equal(expected, Read(json)!.SearchContextSize);

    [Fact]
    public void Reads_what_an_agent_api_run_is_priced_by()
    {
        var request = Read("""
            {"effort":"low@2026-11-11.0","models":["openai/gpt-6.2-sol","anthropic/claude-sonnet-5-5"],"max_steps":8,"service_tier":"flex",
             "tools":[{"type":"function","name":"lookup","parameters":{"type":"object"}},{"type":"web_search","search_type":"fast","max_tokens":4000},{"type":"fetch_url"}],
             "input":[{"role":"user","content":"type web_search"}]}
            """)!;

        Assert.Equal(("low@2026-11-11.0", 8, "flex", "fast"), (request.Effort, request.MaxSteps, request.ServiceTier, request.SearchType));
        Assert.Equal(["openai/gpt-6.2-sol", "anthropic/claude-sonnet-5-5"], request.Models);
        Assert.Equal(["function", "web_search", "fetch_url"], request.Tools);
        Assert.False(request.HasProfile);
        Assert.Null(request.Model);
    }

    [Theory]
    [InlineData("""{"profile":"prof_123","input":"x"}""", true)]
    [InlineData("""{"profile":null,"input":"x"}""", false)]
    public void Notices_a_saved_profile(string json, bool expected) => Assert.Equal(expected, Read(json)!.HasProfile);
}
