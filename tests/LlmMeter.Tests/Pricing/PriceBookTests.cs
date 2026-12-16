using LlmMeter.Gateway;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;

namespace LlmMeter.Tests.Pricing;

public class PriceBookTests
{
    private static readonly PriceBook Book = PriceBook.Load(Path.Combine(AppContext.BaseDirectory, "Pricing", "pricing.json"));

    private static readonly DateTimeOffset Checked = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static PriceQuote Quote(Provider provider, ProviderUsage usage, DateTimeOffset? at = null) => Book.Quote(provider, usage, at ?? Checked);

    private static ProviderUsage Usage(string model, TokenCounts tokens) => new([new ModelCall(model, tokens)]);

    [Fact]
    public void Each_token_category_is_charged_at_its_own_rate()
    {
        var quote = Quote(Provider.Anthropic, Usage("claude-opus-5-5", new TokenCounts(
            Input: 10_000, CachedInput: 40_000, CacheWriteShort: 1_000, CacheWriteLong: 2_000, Output: 15_000)));

        // 0.04 input + 0.008 cache read + 0.005 five-minute write + 0.016 one-hour write + 0.30 output
        Assert.Equal(0.369m, quote.CostUsd);
        Assert.Equal(PricingStatus.Priced, quote.Status);
    }

    [Fact]
    public void Matches_the_input_cost_example_in_the_OpenAI_caching_guide()
    {
        // The guide's example: 1,000 ordinary, 4,000 cached at 0.1x, 3,000 short and 4,000 long writes at $1 input.
        var rates = new TokenRates(Input: 1m, Output: 0m, CachedInput: 0.10m, CacheWriteShort: 1.25m, CacheWriteLong: 2.5m);

        Assert.Equal(0.01515m, PriceBook.CostOf(new TokenCounts(1_000, 4_000, 3_000, 4_000), rates));
    }

    [Fact]
    public void Tiny_requests_keep_fractions_of_a_cent()
    {
        var quote = Quote(Provider.OpenAI, Usage("gpt-6-luna", new TokenCounts(Input: 1, Output: 1)));

        Assert.Equal(0.0000006m, quote.CostUsd);
    }

    [Fact]
    public void An_unknown_model_has_no_cost_rather_than_a_zero_cost()
    {
        var quote = Quote(Provider.OpenAI, Usage("gpt-99-imaginary", new TokenCounts(Input: 10)));

        Assert.Equal(PricingStatus.Unpriced, quote.Status);
        Assert.Null(quote.CostUsd);
        Assert.Contains("gpt-99-imaginary", quote.UnpricedReason);
    }

    [Theory]
    [InlineData(Provider.OpenAI, "gpt-4.1-2025-04-14", "gpt-4.1")]
    [InlineData(Provider.Anthropic, "claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData(Provider.Google, "gemini-2.5-flash-001", "gemini-2.5-flash")]
    [InlineData(Provider.OpenAI, "text-embedding-ada-002", "text-embedding-ada-002")]
    public void Dated_snapshots_use_the_price_of_their_model(Provider provider, string snapshot, string expected)
    {
        var quote = Quote(provider, Usage(snapshot, new TokenCounts(Input: 10)));

        Assert.Equal(expected, Assert.Single(quote.Snapshot!.Calls).Model);
    }

    [Theory]
    [InlineData("ft:gpt-4.1-2025-04-14:acme::abc")]
    [InlineData("gpt-4.1-turbo")]
    public void Lookalike_model_names_are_not_guessed(string model) =>
        Assert.Equal(PricingStatus.Unpriced, Quote(Provider.OpenAI, Usage(model, new TokenCounts(Input: 10))).Status);

    [Theory]
    [InlineData(100_000, 0.01)]
    [InlineData(100_001, 0.0500005)]
    public void Long_prompts_pay_the_long_context_rate_for_the_whole_request(long cachedAndFresh, decimal expected)
    {
        var quote = Quote(Provider.Anthropic, Usage("claude-haiku-5-5", new TokenCounts(Input: cachedAndFresh)));

        Assert.Equal(expected, quote.CostUsd);
    }

    [Fact]
    public void Cached_tokens_count_towards_the_long_context_threshold()
    {
        var quote = Quote(Provider.Anthropic, Usage("claude-haiku-5-5", new TokenCounts(Input: 1, CachedInput: 100_000)));

        Assert.True(Assert.Single(quote.Snapshot!.Calls).LongContext);
    }

    [Fact]
    public void A_tier_without_a_published_price_is_unpriced()
    {
        var usage = Usage("claude-sonnet-5-5", new TokenCounts(Input: 10)) with { Tier = "fast" };

        Assert.Equal(PricingStatus.Unpriced, Quote(Provider.Anthropic, usage).Status);
    }

    [Fact]
    public void Sub_calls_are_billed_at_the_rates_of_the_model_that_ran_them()
    {
        var usage = new ProviderUsage([
            new ModelCall("claude-sonnet-5-5", new TokenCounts(Input: 1_000_000)),
            new ModelCall("claude-opus-5-5", new TokenCounts(Input: 1_000_000)),
        ]);

        Assert.Equal(2m + 4m, Quote(Provider.Anthropic, usage).CostUsd);
    }

    [Fact]
    public void Us_inference_and_web_searches_are_added()
    {
        var usage = Usage("claude-opus-5-5", new TokenCounts(Input: 1_000_000)) with { UsInference = true, WebSearches = 3 };

        Assert.Equal(4.4m + 0.03m, Quote(Provider.Anthropic, usage).CostUsd);
    }

    [Fact]
    public void Every_price_in_the_file_names_its_source_and_the_day_it_was_checked()
    {
        Assert.All(Book.File.Providers, p =>
        {
            Assert.StartsWith("https://", p.SourceUrl);
            Assert.NotEqual(default, p.CheckedOn);
            Assert.All(p.Models, m => Assert.Contains("standard", m.Tiers.Keys));
        });
    }

    [Theory]
    [InlineData("2026-12-31T23:59:59Z", 0.75)]
    [InlineData("2027-01-01T00:00:00Z", 1.5)]
    [InlineData("2027-06-01T00:00:00Z", 1.5)]
    public void Introductory_prices_end_on_the_announced_day(string at, decimal expected)
    {
        var usage = Usage("gemini-3.8-flash", new TokenCounts(Input: 1_000_000));

        Assert.Equal(expected, Quote(Provider.Google, usage, DateTimeOffset.Parse(at, null)).CostUsd);
    }

    [Theory]
    [InlineData("gemini-4-argon", 4.4)] // "Non-global" costs 10% more since Gemini 3.
    [InlineData("gemini-2.5-pro", 2.5)] // One price for every location, long context here.
    public void Regional_endpoints_cost_extra_where_google_says_so(string model, decimal expected)
    {
        var usage = Usage(model, new TokenCounts(Input: 1_000_000)) with { NonGlobal = true };

        Assert.Equal(expected, Quote(Provider.Google, usage).CostUsd);
    }

    [Theory]
    [InlineData(200_000, 0.25)]
    [InlineData(200_001, 0.5000025)]
    public void Gemini_charges_the_whole_request_at_the_long_context_rate(long input, decimal expected) =>
        Assert.Equal(expected, Quote(Provider.Google, Usage("gemini-2.5-pro", new TokenCounts(Input: input))).CostUsd);

    [Theory]
    [InlineData("gemini-4-argon", PricingStatus.Priced)]
    [InlineData("gemini-2.5-flash", PricingStatus.Unpriced)]
    public void Audio_input_is_priced_only_where_it_costs_the_same_as_text(string model, PricingStatus expected) =>
        Assert.Equal(expected, Quote(Provider.Google, Usage(model, new TokenCounts(Input: 10)) with { HasAudioInput = true }).Status);

    [Theory]
    [InlineData("gemini-4-argon", 0.028)]
    [InlineData("gemini-2.5-pro", null)]
    public void Searches_are_charged_per_query_or_have_no_price(string model, double? expected) =>
        Assert.Equal((decimal?)expected, Quote(Provider.Google, Usage(model, default) with { WebSearches = 2 }).CostUsd);

    [Fact]
    public void An_unpriced_extra_makes_the_whole_cost_unknown()
    {
        var quote = Quote(Provider.Zai, Usage("glm-5.4", new TokenCounts(Input: 10)) with { UnpricedExtra = "A fee." });

        Assert.Equal((PricingStatus.Unpriced, null, "A fee."), (quote.Status, quote.CostUsd, quote.UnpricedReason));
    }

    [Theory]
    [InlineData("low", 0.0165)]
    [InlineData("medium", 0.0205)]
    [InlineData("high", 0.0245)]
    public void Perplexity_adds_the_request_fee_of_the_search_context_size_to_the_tokens(string size, decimal expected)
    {
        // 1,000 input tokens at $3 and 500 output tokens at $15 per million are $0.0105; the fee is $6, $10 or $14 per 1,000 requests.
        var usage = Usage("sonar-pro", new TokenCounts(Input: 1_000, Output: 500)) with { SearchContext = size };

        var quote = IllustrativePerplexityPrices.Book.Quote(Provider.Perplexity, usage, Checked);

        Assert.Equal(expected, quote.CostUsd);
        Assert.Equal((expected - 0.0105m, size), (quote.Snapshot!.RequestFeeUsd, quote.Snapshot.SearchContext));
    }

    [Fact]
    public void A_documented_default_size_is_charged_when_the_request_names_none() =>
        Assert.Equal(0.005m + 0.000002m, IllustrativePerplexityPrices.Book.Quote(Provider.Perplexity, Usage("sonar", new TokenCounts(Input: 1, Output: 1)), Checked).CostUsd);

    [Theory]
    [InlineData(null, "the size is not known")]
    [InlineData("maximum", "No request fee for search context size 'maximum'")]
    public void Without_a_known_size_and_fee_the_cost_is_unknown_rather_than_tokens_only(string? size, string reason)
    {
        var usage = Usage("sonar-pro", new TokenCounts(Input: 1_000)) with { SearchContext = size };

        var quote = IllustrativePerplexityPrices.Book.Quote(Provider.Perplexity, usage, Checked);

        Assert.Equal((PricingStatus.Unpriced, null), (quote.Status, quote.CostUsd));
        Assert.Contains(reason, quote.UnpricedReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sonar")]
    [InlineData("sonar-pro")]
    [InlineData("sonar-reasoning-pro")]
    [InlineData("sonar-deep-research")]
    public void Sonar_models_have_no_price_because_perplexity_no_longer_publishes_one(string model)
    {
        var quote = Quote(Provider.Perplexity, Usage(model, new TokenCounts(Input: 10)) with { SearchContext = "low" });

        Assert.Equal(PricingStatus.Unpriced, quote.Status);
    }
}
