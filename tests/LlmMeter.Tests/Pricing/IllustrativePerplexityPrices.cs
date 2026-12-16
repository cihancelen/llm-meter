using LlmMeter.Gateway;
using LlmMeter.Gateway.Pricing;

namespace LlmMeter.Tests.Pricing;

/// <summary>
/// Perplexity no longer publishes Sonar prices, so the real price file has none. These are the figures of
/// ExampleApp's own table (from Perplexity's former pricing page), used only to test the arithmetic. They are
/// not a statement about what Perplexity charges today.
/// </summary>
public static class IllustrativePerplexityPrices
{
    public static PriceBook Book { get; } = Create();

    private static PriceBook Create()
    {
        var real = PriceBook.Load(Path.Combine(AppContext.BaseDirectory, "Pricing", "pricing.json")).File;
        ModelPrices Model(string id, decimal input, decimal output, decimal low, decimal medium, decimal high, string? defaultSize) => new(
            id, null, null, null,
            new Dictionary<string, decimal> { ["low"] = low, ["medium"] = medium, ["high"] = high },
            defaultSize, false,
            new Dictionary<string, TierPrices> { ["standard"] = new(new TokenRates(input, output), null) },
            null);

        var perplexity = new ProviderPrices(Provider.Perplexity, "https://example.test/illustrative", new DateOnly(2026, 12, 16), null,
        [
            Model("sonar", 1m, 1m, 5m, 8m, 12m, defaultSize: "low"), // With a default size, as if it were documented.
            Model("sonar-pro", 3m, 15m, 6m, 10m, 14m, defaultSize: null),
        ]);
        return new PriceBook(real with { Providers = [.. real.Providers.Where(p => p.Provider != Provider.Perplexity), perplexity] });
    }
}
