using LlmMeter.Gateway;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;

namespace LlmMeter.Tests.Pricing;

/// <summary>Perplexity's Agent API with the prices of 17 December 2026.</summary>
public class AgentPricingTests
{
    private static readonly PriceBook Book = PriceBook.Load(Path.Combine(AppContext.BaseDirectory, "Pricing", "pricing.json"));

    private static readonly DateTimeOffset Checked = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static ProviderUsage Run(string model, TokenCounts tokens, string? searchType = "fast", string? effort = null, params (string Name, ToolUse Use)[] tools) =>
        new([new ModelCall(model, tokens)])
        {
            IsRunTotal = true,
            SearchType = searchType,
            Effort = effort,
            ToolCalls = tools.ToDictionary(t => t.Name, t => t.Use),
        };

    private static PriceQuote Quote(ProviderUsage usage, DateTimeOffset? at = null) => Book.Quote(Provider.Perplexity, usage, at ?? Checked);

    [Fact]
    public void A_run_costs_its_tokens_plus_each_tool_call()
    {
        // 6,000 fresh input × $0.10, 4,000 cache reads × $0.01 and 1,000 output × $0.50 per million, then 2 fast
        // searches at $1 and 3 fetches at $0.50 per 1,000.
        var quote = Quote(Run("openai/gpt-6-luna", new TokenCounts(Input: 6_000, CachedInput: 4_000, Output: 1_000), "fast",
            tools: [("search_web", new ToolUse(2)), ("fetch_url", new ToolUse(3))]));

        Assert.Equal((PricingStatus.Priced, 0.00114m + 0.002m + 0.0015m), (quote.Status, quote.CostUsd));
        Assert.Equal(0.0035m, quote.Snapshot!.ToolFeesUsd);
        Assert.Equal([("search_web", 2L, 0.002m), ("fetch_url", 3L, 0.0015m)], quote.Snapshot.Tools!.Select(t => (t.Name, t.Units, t.CostUsd)));
        Assert.Null(quote.Note);
    }

    [Theory]
    [InlineData("web", null, 0.0025)] // Set on the tool.
    [InlineData(null, "low", 0.001)] // The effort level searches fast.
    [InlineData(null, "high", 0.0025)] // The effort level sets no type, so it is the standard search.
    [InlineData(null, null, 0.0025)] // No effort level: the API's default is the standard search.
    public void The_search_fee_follows_the_search_type_of_the_request_or_its_effort_level(string? searchType, string? effort, double fee)
    {
        var quote = Quote(Run("openai/gpt-6-luna", default, searchType, effort, ("search_web", new ToolUse(1))));

        Assert.Equal((decimal)fee, quote.CostUsd);
        Assert.Null(quote.Note);
    }

    [Fact]
    public void An_unknown_search_type_is_counted_at_the_higher_rate_and_says_so()
    {
        var quote = Quote(Run("openai/gpt-6-luna", default, searchType: null, effort: "next-level", ("search_web", new ToolUse(4))));

        Assert.Equal(0.01m, quote.CostUsd);
        Assert.Contains("higher standard rate", quote.Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(90_000, 1)]
    [InlineData(1_200_000, 1)]
    [InlineData(1_200_001, 2)]
    public void The_sandbox_costs_each_started_block_of_twenty_minutes(long durationMs, long blocks)
    {
        var quote = Quote(Run("openai/gpt-6-luna", default, tools: ("sandbox", new ToolUse(1, durationMs))));

        Assert.Equal(blocks * 0.03m, quote.CostUsd);
        Assert.Equal(blocks, Assert.Single(quote.Snapshot!.Tools!).Units);
    }

    [Fact]
    public void A_browser_run_pays_for_its_container_although_it_reports_no_sandbox_call() =>
        Assert.Equal(0.03m, Quote(Run("openai/gpt-6-luna", default, tools: ("sandbox", new ToolUse(0, 23_592)))).CostUsd);

    [Theory]
    [InlineData("sandbox", "container time")]
    [InlineData("browser_actions", "'browser_actions', which has no price")]
    public void Tool_use_without_a_price_makes_the_cost_unknown(string tool, string reason)
    {
        var quote = Quote(Run("openai/gpt-6-luna", new TokenCounts(Input: 100), tools: (tool, new ToolUse(1))));

        Assert.Equal((PricingStatus.Unpriced, null), (quote.Status, quote.CostUsd));
        Assert.Contains(reason, quote.UnpricedReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("standard", 0.0006)]
    [InlineData("fast", 0.0012)] // Priority, as the fast effort level uses: twice the token price.
    [InlineData("flex", 0.0003)]
    public void Service_tiers_scale_token_prices_but_not_tool_fees(string tier, double tokens)
    {
        var usage = Run("openai/gpt-6-luna", new TokenCounts(Input: 1_000, Output: 1_000), tools: ("search_web", new ToolUse(1))) with { Tier = tier };

        Assert.Equal((decimal)tokens + 0.001m, Quote(usage).CostUsd);
    }

    [Fact]
    public void A_run_above_the_long_context_limit_cannot_be_priced_from_its_totals()
    {
        var tokens = new TokenCounts(Input: 300_000, Output: 10);

        var run = Quote(Run("openai/gpt-6-luna", tokens));
        var single = Quote(Run("openai/gpt-6-luna", tokens) with { IsRunTotal = false });

        Assert.Equal(PricingStatus.Unpriced, run.Status);
        Assert.Contains("how the total was split", run.UnpricedReason, StringComparison.Ordinal);
        Assert.Equal(0.06m + 0.0000075m, single.CostUsd); // One call: the whole prompt at the long-context rate.
    }

    [Fact]
    public void A_price_published_only_until_a_date_ends_on_that_date()
    {
        var usage = Run("google/gemini-3.7-flash", new TokenCounts(Input: 1_000_000));

        Assert.Equal(0.75m, Quote(usage, new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.Zero)).CostUsd);
        var after = Quote(usage, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(PricingStatus.Unpriced, after.Status);
        Assert.Contains("ended before 2027-01-01", after.UnpricedReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sonar-pro")]
    [InlineData("openai/gpt-6.1-terra")] // Run by the high effort level, but not on the models page.
    public void Models_without_a_published_agent_price_stay_unpriced(string model) =>
        Assert.Equal(PricingStatus.Unpriced, Quote(Run(model, new TokenCounts(Input: 10))).Status);

    private static AgentRunPlan Plan(
        string? effort = null, string[]? models = null, int? maxSteps = null, string[]? tools = null, string? searchType = null,
        string? tier = null, bool profile = false, long? maxOutput = null) =>
        new(models ?? [], effort, profile, tier, maxSteps, tools ?? [], searchType, InputTokens: 1_000, OutputTokens: 2_000, maxOutput, StepCap: 10);

    [Fact]
    public void The_fast_effort_level_reserves_its_dearer_fallback_model_at_the_priority_tier()
    {
        // One step and the answer: two calls of 1,000 input and 2,000 output tokens on gpt-5.6-luna at twice
        // $0.20 and $1.20 per million, plus one fast search.
        var quote = Book.QuoteAgentRun(Plan("fast@latest"), Checked);

        Assert.Equal(0.0008m + 0.0096m + 0.001m, quote.CostUsd);
        Assert.Equal("openai/gpt-5.6-luna", Assert.Single(quote.Snapshot!.Calls).Model);
    }

    [Fact]
    public void A_direct_model_request_reserves_one_step_and_the_tools_it_lists()
    {
        // gpt-6.2-sol: 2 × 1,000 input at $2 and 4,000 output at $10, one standard search and one fetch.
        var quote = Book.QuoteAgentRun(Plan(models: ["openai/gpt-6.2-sol"], tools: ["web_search", "fetch_url", "function"]), Checked);

        Assert.Equal(0.004m + 0.04m + 0.0025m + 0.0005m, quote.CostUsd);
    }

    [Fact]
    public void Steps_are_capped_and_the_output_limit_of_the_request_is_respected()
    {
        // xhigh allows 300 steps; 10 count. 11 calls read 1,000 tokens each, output stops at the request's 5,000,
        // ten fast searches and finance searches, and one sandbox block.
        var quote = Book.QuoteAgentRun(Plan("xhigh", maxOutput: 5_000), Checked);

        Assert.Equal(0.022m + 0.05m + 0.01m + 0.05m + 0.03m, quote.CostUsd);
    }

    [Theory]
    [InlineData("high", null, false, "openai/gpt-6.1-terra")]
    [InlineData("turbo", null, false, "'turbo' is not in the price file")]
    [InlineData(null, null, true, "saved profile")]
    [InlineData(null, null, false, "neither a model nor an effort level")]
    public void A_run_whose_model_has_no_known_price_cannot_be_reserved(string? effort, string? model, bool profile, string reason)
    {
        var quote = Book.QuoteAgentRun(Plan(effort, models: model is null ? null : [model], profile: profile), Checked);

        Assert.Equal(PricingStatus.Unpriced, quote.Status);
        Assert.Contains(reason, quote.UnpricedReason, StringComparison.Ordinal);
    }
}
