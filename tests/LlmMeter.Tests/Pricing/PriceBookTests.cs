using LlmMeter.Gateway;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;

namespace LlmMeter.Tests.Pricing;

public class PriceBookTests
{
    private static readonly PriceBook Book = PriceBook.Load(Path.Combine(AppContext.BaseDirectory, "Pricing", "pricing.json"));

    private static ProviderUsage Usage(string model, TokenCounts tokens) => new([new ModelCall(model, tokens)]);

    [Fact]
    public void Each_token_category_is_charged_at_its_own_rate()
    {
        var quote = Book.Quote(Provider.Anthropic, Usage("claude-opus-5-5", new TokenCounts(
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
        var quote = Book.Quote(Provider.OpenAI, Usage("gpt-6-luna", new TokenCounts(Input: 1, Output: 1)));

        Assert.Equal(0.0000006m, quote.CostUsd);
    }

    [Fact]
    public void An_unknown_model_has_no_cost_rather_than_a_zero_cost()
    {
        var quote = Book.Quote(Provider.OpenAI, Usage("gpt-99-imaginary", new TokenCounts(Input: 10)));

        Assert.Equal(PricingStatus.Unpriced, quote.Status);
        Assert.Null(quote.CostUsd);
        Assert.Contains("gpt-99-imaginary", quote.UnpricedReason);
    }

    [Theory]
    [InlineData(Provider.OpenAI, "gpt-4.1-2025-04-14", "gpt-4.1")]
    [InlineData(Provider.Anthropic, "claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    public void Dated_snapshots_use_the_price_of_their_model(Provider provider, string snapshot, string expected)
    {
        var quote = Book.Quote(provider, Usage(snapshot, new TokenCounts(Input: 10)));

        Assert.Equal(expected, Assert.Single(quote.Snapshot!.Calls).Model);
    }

    [Theory]
    [InlineData("ft:gpt-4.1-2025-04-14:acme::abc")]
    [InlineData("gpt-4.1-turbo")]
    public void Lookalike_model_names_are_not_guessed(string model) =>
        Assert.Equal(PricingStatus.Unpriced, Book.Quote(Provider.OpenAI, Usage(model, new TokenCounts(Input: 10))).Status);

    [Theory]
    [InlineData(100_000, 0.01)]
    [InlineData(100_001, 0.0500005)]
    public void Long_prompts_pay_the_long_context_rate_for_the_whole_request(long cachedAndFresh, decimal expected)
    {
        var quote = Book.Quote(Provider.Anthropic, Usage("claude-haiku-5-5", new TokenCounts(Input: cachedAndFresh)));

        Assert.Equal(expected, quote.CostUsd);
    }

    [Fact]
    public void Cached_tokens_count_towards_the_long_context_threshold()
    {
        var quote = Book.Quote(Provider.Anthropic, Usage("claude-haiku-5-5", new TokenCounts(Input: 1, CachedInput: 100_000)));

        Assert.True(Assert.Single(quote.Snapshot!.Calls).LongContext);
    }

    [Fact]
    public void A_tier_without_a_published_price_is_unpriced()
    {
        var usage = Usage("claude-sonnet-5-5", new TokenCounts(Input: 10)) with { Tier = "fast" };

        Assert.Equal(PricingStatus.Unpriced, Book.Quote(Provider.Anthropic, usage).Status);
    }

    [Fact]
    public void Sub_calls_are_billed_at_the_rates_of_the_model_that_ran_them()
    {
        var usage = new ProviderUsage([
            new ModelCall("claude-sonnet-5-5", new TokenCounts(Input: 1_000_000)),
            new ModelCall("claude-opus-5-5", new TokenCounts(Input: 1_000_000)),
        ]);

        Assert.Equal(2m + 4m, Book.Quote(Provider.Anthropic, usage).CostUsd);
    }

    [Fact]
    public void Us_inference_and_web_searches_are_added()
    {
        var usage = Usage("claude-opus-5-5", new TokenCounts(Input: 1_000_000)) with { UsInference = true, WebSearches = 3 };

        Assert.Equal(4.4m + 0.03m, Book.Quote(Provider.Anthropic, usage).CostUsd);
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
}
