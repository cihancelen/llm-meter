using System.Text;
using LlmMeter.Gateway.Usage;

namespace LlmMeter.Tests.Usage;

public class UsageReaderTests
{
    private const string ChatStream = """
        data: {"id":"c1","model":"gpt-6.2-sol","service_tier":"default","choices":[{"index":0,"delta":{"content":"Hello"}}],"usage":null}

        data: {"id":"c1","model":"gpt-6.2-sol","service_tier":"default","choices":[{"index":0,"delta":{"tool_calls":[{"function":{"arguments":"{}"}}]}}],"usage":null}

        data: {"id":"c1","model":"gpt-6.2-sol","service_tier":"default","choices":[],"usage":{"prompt_tokens":2000,"completion_tokens":300,"prompt_tokens_details":{"cached_tokens":1200,"cache_write_tokens":500},"completion_tokens_details":{"reasoning_tokens":40}}}

        data: [DONE]


        """;

    private const string ResponsesStream = """
        event: response.created
        data: {"type":"response.created","response":{"model":"gpt-6.2-sol","usage":null}}

        event: response.output_text.delta
        data: {"type":"response.output_text.delta","delta":"Hello"}

        event: response.completed
        data: {"type":"response.completed","response":{"model":"gpt-6.2-sol","service_tier":"priority","error":null,"usage":{"input_tokens":12000,"input_tokens_details":{"cached_tokens":4000,"cache_write_tokens":7000,"cache_write_tokens_details":{"ttl_30m_tokens":3000,"ttl_12h_tokens":4000}},"output_tokens":90,"output_tokens_details":{"reasoning_tokens":64}}}}


        """;

    private const string AnthropicStream = """
        event: message_start
        data: {"type":"message_start","message":{"model":"claude-opus-5-5","usage":{"input_tokens":25,"cache_read_input_tokens":4000,"cache_creation_input_tokens":300,"cache_creation":{"ephemeral_5m_input_tokens":100,"ephemeral_1h_input_tokens":200},"output_tokens":1}}}

        event: ping
        data: {"type":"ping"}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello"}}

        event: message_delta
        data: {"type":"message_delta","delta":{},"usage":{"output_tokens":10}}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":15,"server_tool_use":{"web_search_requests":2}}}

        event: message_stop
        data: {"type":"message_stop"}


        """;

    private static T ReadStream<T>(T reader, string stream, int chunkSize) where T : UsageReader
    {
        var splitter = new SseEventSplitter(reader.ReadEvent);
        foreach (var chunk in Encoding.UTF8.GetBytes(stream).Chunk(chunkSize))
        {
            splitter.Push(chunk);
        }

        splitter.Complete();
        return reader;
    }

    private static T ReadBody<T>(T reader, string json) where T : UsageReader
    {
        reader.PushBody(Encoding.UTF8.GetBytes(json));
        reader.CompleteBody();
        return reader;
    }

    public static TheoryData<int> ChunkSizes => [1, 2, 3, 7, 64, 100_000];

    [Theory, MemberData(nameof(ChunkSizes))]
    public void Chat_stream_usage_comes_from_the_extra_chunk(int chunkSize)
    {
        var reader = ReadStream(new OpenAIChatUsageReader(), ChatStream, chunkSize);

        Assert.Equal(new TokenCounts(Input: 300, CachedInput: 1200, CacheWriteShort: 500, Output: 300, Reasoning: 40), reader.Reported?.Total);
        Assert.Equal("gpt-6.2-sol", reader.Model);
        Assert.Equal("Hello{}".Length, reader.ObservedOutputChars);
    }

    [Theory, MemberData(nameof(ChunkSizes))]
    public void Responses_stream_usage_comes_from_the_terminal_event(int chunkSize)
    {
        var reader = ReadStream(new OpenAIResponsesUsageReader(), ResponsesStream, chunkSize);

        Assert.Equal(
            new TokenCounts(Input: 1000, CachedInput: 4000, CacheWriteShort: 3000, CacheWriteLong: 4000, Output: 90, Reasoning: 64),
            reader.Reported?.Total);
        Assert.Equal("fast", reader.Reported?.Tier);
        Assert.False(reader.SawError);
    }

    [Theory, MemberData(nameof(ChunkSizes))]
    public void Anthropic_stream_totals_are_cumulative_and_not_summed(int chunkSize)
    {
        var reader = ReadStream(new AnthropicUsageReader(), AnthropicStream, chunkSize);

        Assert.Equal(
            new TokenCounts(Input: 25, CachedInput: 4000, CacheWriteShort: 100, CacheWriteLong: 200, Output: 15),
            reader.Reported?.Total);
        Assert.Equal(2, reader.Reported?.WebSearches);
    }

    [Fact]
    public void A_cut_Anthropic_stream_still_knows_its_input()
    {
        var cut = AnthropicStream[..AnthropicStream.IndexOf("event: message_delta", StringComparison.Ordinal)];
        var reader = ReadStream(new AnthropicUsageReader(), cut, 5);

        Assert.Null(reader.Reported);
        Assert.Equal(25, reader.EarlyInput?.Input);
        Assert.Equal(0, reader.EarlyInput?.Output);
        Assert.Equal(5, reader.ObservedOutputChars);
    }

    [Fact]
    public void A_chat_stream_without_the_usage_chunk_reports_nothing()
    {
        var withoutUsage = ChatStream.Split("\n\n").Where(e => !e.Contains("prompt_tokens", StringComparison.Ordinal));
        var reader = ReadStream(new OpenAIChatUsageReader(), string.Join("\n\n", withoutUsage), 10);

        Assert.Null(reader.Reported);
        Assert.Equal(7, reader.ObservedOutputChars);
    }

    [Fact]
    public void Anthropic_iterations_replace_the_top_level_totals()
    {
        // From the compaction docs: the top-level totals leave out the billed compaction run.
        var reader = ReadBody(new AnthropicUsageReader(), """
            {"type":"message","model":"claude-sonnet-5-5","usage":{"input_tokens":23000,"output_tokens":1000,"iterations":[
              {"type":"compaction","input_tokens":180000,"output_tokens":3500},
              {"type":"advisor_message","model":"claude-opus-5-5","input_tokens":823,"output_tokens":1612},
              {"type":"message","input_tokens":23000,"output_tokens":1000}]}}
            """);

        Assert.Equal(["claude-sonnet-5-5", "claude-opus-5-5", "claude-sonnet-5-5"], reader.Reported!.Calls.Select(c => c.Model));
        Assert.Equal(new TokenCounts(Input: 203_823, Output: 6_112), reader.Reported.Total);
    }

    [Fact]
    public void Non_streaming_bodies_are_read_for_every_api()
    {
        var chat = ReadBody(new OpenAIChatUsageReader(), """{"model":"gpt-6-luna","usage":{"prompt_tokens":19,"completion_tokens":10}}""");
        var responses = ReadBody(new OpenAIResponsesUsageReader(), """{"model":"gpt-6-luna","usage":{"input_tokens":36,"output_tokens":87}}""");
        var messages = ReadBody(new AnthropicUsageReader(), """
            {"type":"message","model":"claude-haiku-5-5","usage":{"input_tokens":12,"output_tokens":6,"cache_creation_input_tokens":null,"speed":"standard","inference_geo":"us"}}
            """);

        Assert.Equal(new TokenCounts(Input: 19, Output: 10), chat.Reported?.Total);
        Assert.Equal(new TokenCounts(Input: 36, Output: 87), responses.Reported?.Total);
        Assert.Equal(new TokenCounts(Input: 12, Output: 6), messages.Reported?.Total);
        Assert.True(messages.Reported?.UsInference);
    }

    [Fact]
    public void Audio_tokens_are_noticed()
    {
        var reader = ReadBody(new OpenAIChatUsageReader(), """
            {"model":"gpt-4o","usage":{"prompt_tokens":19,"completion_tokens":10,"prompt_tokens_details":{"audio_tokens":9}}}
            """);

        Assert.True(reader.Reported?.HasAudioInput);
    }

    [Theory]
    [InlineData("""data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""")]
    public void Errors_inside_a_stream_are_noticed(string data)
    {
        Assert.True(ReadStream(new AnthropicUsageReader(), data, 10).SawError);
        Assert.True(ReadStream(new OpenAIResponsesUsageReader(), data, 10).SawError);
        Assert.True(ReadStream(new OpenAIChatUsageReader(), data, 10).SawError);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"usage\":{\"prompt_tokens\":\"many\"}}")]
    public void Garbage_is_reported_as_missing_usage(string body) =>
        Assert.Null(ReadBody(new OpenAIChatUsageReader(), body).Reported);

    [Theory]
    [InlineData("""{"object":"list","data":[{"embedding":"AACAPgAAgD4=","index":0,"usage":{"prompt_tokens":7}}],"model":"text-embedding-3-small","usage":{"prompt_tokens":1234,"total_tokens":1234}}""")]
    [InlineData("""{"usage":{"total_tokens":1234,"prompt_tokens":1234},"data":[{"embedding":[0.25,-1e-3]}],"model":"text-embedding-3-small"}""")]
    public void Embeddings_usage_survives_any_split(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        for (var size = 1; size <= bytes.Length; size++)
        {
            var reader = new EmbeddingsUsageReader();
            foreach (var chunk in bytes.Chunk(size))
            {
                reader.PushBody(chunk);
            }

            reader.CompleteBody();
            Assert.Equal(new ModelCall("text-embedding-3-small", new TokenCounts(Input: 1234)), Assert.Single(reader.Reported!.Calls));
        }
    }

    [Theory]
    [InlineData("<html>")]
    [InlineData("""{"model":"text-embedding-3-small","data":[]}""")]
    [InlineData("""{"model":"text-embedding-3-small","usage":{"prompt_tokens":"many"}}""")]
    public void Embeddings_without_usable_usage_report_none(string body) => Assert.Null(ReadBody(new EmbeddingsUsageReader(), body).Reported);

    // The legacy Sonar shape: sources in every chunk, and the usage repeated with growing numbers.
    private const string PerplexityStream = """
        data: {"id":"p1","model":"sonar-pro","citations":["https://example.com"],"search_results":[{"title":"t","url":"https://example.com"}],"object":"chat.completion.chunk","choices":[{"index":0,"delta":{"role":"assistant","content":"Hello"}}],"usage":{"prompt_tokens":900,"completion_tokens":1,"total_tokens":901}}

        data: {"id":"p1","model":"sonar-pro","citations":["https://example.com"],"object":"chat.completion.chunk","choices":[{"index":0,"finish_reason":"stop","delta":{"role":"assistant","content":" world"}}],"usage":{"prompt_tokens":900,"completion_tokens":120,"total_tokens":1020,"search_context_size":"high","cost":{"input_tokens_cost":0.0027,"output_tokens_cost":0.0018,"request_cost":0.014,"total_cost":0.0185}}}

        data: [DONE]


        """;

    [Theory, MemberData(nameof(ChunkSizes))]
    public void Perplexity_streams_count_the_last_usage_with_its_context_size_and_stated_cost(int chunkSize)
    {
        var reader = ReadStream(new PerplexityUsageReader(), PerplexityStream, chunkSize);

        var usage = reader.Reported!;
        Assert.Equal(new TokenCounts(Input: 900, Output: 120), usage.Total);
        Assert.Equal(("sonar-pro", "high", 0.0185m), (reader.Model, usage.SearchContext, usage.ReportedCostUsd));
        Assert.Null(usage.UnpricedExtra);
        Assert.Equal(11, reader.ObservedOutputChars);
    }

    [Fact]
    public void Perplexity_bodies_without_size_or_cost_leave_them_unknown()
    {
        var usage = ReadBody(new PerplexityUsageReader(), """
            {"model":"sonar","citations":[],"choices":[{"message":{"content":"x"}}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
            """).Reported!;

        Assert.Equal((null, null), (usage.SearchContext, usage.ReportedCostUsd));
    }

    [Fact]
    public void Perplexity_units_without_a_price_make_the_cost_unknown()
    {
        var usage = ReadBody(new PerplexityUsageReader(), """
            {"model":"sonar-deep-research","usage":{"prompt_tokens":10,"completion_tokens":5,"citation_tokens":300,"num_search_queries":4,"reasoning_tokens":0}}
            """).Reported!;

        Assert.Equal("Perplexity reported citation tokens and search queries, which have no price in the price file.", usage.UnpricedExtra);
    }

    [Fact]
    public void Perplexity_errors_are_noticed()
    {
        var reader = ReadBody(new PerplexityUsageReader(), """{"error":{"message":"Invalid model","type":"invalid_model","code":400}}""");

        Assert.True(reader.SawError);
        Assert.Null(reader.Reported);
    }

    // Perplexity's Agent API, as in its streaming documentation: typed events, usage in the last one.
    private const string AgentStream = """
        event: response.created
        data: {"type":"response.created","response":{"model":"openai/gpt-6-luna","status":"in_progress","usage":null}}

        event: response.output_text.delta
        data: {"type":"response.output_text.delta","delta":"Hello"}

        event: response.completed
        data: {"type":"response.completed","response":{"model":"openai/gpt-6-luna","effort":"fast@2026-11-11.0","service_tier":"priority","status":"completed","error":null,"usage":{"input_tokens":6599,"output_tokens":657,"total_tokens":7256,"cost":{"currency":"USD","total_cost":0.02913,"tool_calls_cost":0.0025},"input_tokens_details":{"cache_creation_input_tokens":0,"cache_read_input_tokens":3584,"cached_tokens":3584},"tool_calls_details":{"search_web":{"invocation":1},"sandbox":{"cost_usd":0.03,"duration_ms":23592,"invocation":0}},"output_tokens_details":{"reasoning_tokens":12}}}}


        """;

    [Theory, MemberData(nameof(ChunkSizes))]
    public void Perplexity_agent_runs_report_totals_tools_tier_and_effort(int chunkSize)
    {
        var reader = ReadStream(new PerplexityAgentUsageReader(), AgentStream, chunkSize);

        var usage = reader.Reported!;
        Assert.Equal(new TokenCounts(Input: 3015, CachedInput: 3584, Output: 657, Reasoning: 12), usage.Total);
        Assert.Equal(("openai/gpt-6-luna", "fast", "fast", 0.02913m), (reader.Model, usage.Tier, usage.Effort, usage.ReportedCostUsd));
        Assert.True(usage.IsRunTotal);
        Assert.Equal(new ToolUse(1), usage.ToolCalls!["search_web"]);
        Assert.Equal(new ToolUse(0, 23_592), usage.ToolCalls["sandbox"]);
        Assert.Equal(5, reader.ObservedOutputChars);
        Assert.False(reader.SawError);
    }

    [Fact]
    public void Perplexity_agent_runs_that_fail_after_the_stream_started_are_noticed()
    {
        var reader = ReadStream(new PerplexityAgentUsageReader(), """
            data: {"type":"response.output_text.delta","delta":"Hel"}

            data: {"type":"response.failed","error":{"code":"internal_error","message":"x","type":"server_error"}}


            """, 64);

        Assert.True(reader.SawError);
        Assert.Null(reader.Reported);
    }

    [Fact]
    public void Perplexity_agent_bodies_without_tools_have_none()
    {
        var usage = ReadBody(new PerplexityAgentUsageReader(), """
            {"model":"anthropic/claude-sonnet-5-5","service_tier":"default","usage":{"input_tokens":100,"output_tokens":20,"input_tokens_details":{"cache_creation_input_tokens":30,"cache_read_input_tokens":50}}}
            """).Reported!;

        Assert.Equal(new TokenCounts(Input: 20, CachedInput: 50, CacheWriteShort: 30, Output: 20), usage.Total);
        Assert.Equal(("standard", null), (usage.Tier, usage.ToolCalls));
    }
}
