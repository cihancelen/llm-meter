using LlmMeter.Gateway;
using LlmMeter.Gateway.Pricing;

namespace LlmMeter.Tests.Pricing;

public class PriceFreshnessTests
{
    private static readonly PriceFile File = PriceBook.Load(Path.Combine(AppContext.BaseDirectory, "Pricing", "pricing.json")).File;

    [Fact]
    public void Every_provider_in_the_price_file_names_its_source_and_when_it_was_checked() =>
        Assert.All(File.Providers, p =>
        {
            Assert.StartsWith("https://", p.SourceUrl, StringComparison.Ordinal);
            Assert.True(p.CheckedOn > new DateOnly(2026, 1, 1));
        });

    [Fact]
    public void Prices_become_old_the_day_after_the_limit()
    {
        var checkedOn = File.Providers.Min(p => p.CheckedOn);

        Assert.Empty(PriceFreshness.Stale(File, checkedOn.AddDays(60), maxAgeDays: 60));
        Assert.Contains(PriceFreshness.Stale(File, checkedOn.AddDays(61), maxAgeDays: 60), p => p.CheckedOn == checkedOn);
        Assert.Empty(PriceFreshness.Stale(File, checkedOn.AddYears(5), maxAgeDays: 0));
    }

    [Fact]
    public void Tool_fees_checked_earlier_than_the_token_prices_count()
    {
        var perplexity = File.Providers.Single(p => p.Provider == Provider.Perplexity);
        var file = File with { Providers = [perplexity with { Agent = perplexity.Agent! with { CheckedOn = perplexity.CheckedOn.AddDays(-100) } }] };

        Assert.Equal(perplexity.CheckedOn.AddDays(-100), Assert.Single(PriceFreshness.Stale(file, perplexity.CheckedOn, 60)).CheckedOn);
    }
}
