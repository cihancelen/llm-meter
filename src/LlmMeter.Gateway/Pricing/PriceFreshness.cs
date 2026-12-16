namespace LlmMeter.Gateway.Pricing;

/// <summary>
/// Prices are copied by hand from the providers' pages, and the providers change them without notice. A price file
/// that has not been compared with those pages for a while may be wrong, so the gateway says so.
/// </summary>
public sealed class PricingOptions
{
    public const string Section = "Pricing";

    /// <summary>Days after <c>checkedOn</c> from which a provider's prices count as old. 0 turns the warning off.</summary>
    public int MaxAgeDays { get; init; } = 60;
}

public static class PriceFreshness
{
    /// <summary>The providers whose prices or tool fees were last checked more than <paramref name="maxAgeDays"/> ago.</summary>
    public static IReadOnlyList<(Provider Provider, DateOnly CheckedOn)> Stale(PriceFile file, DateOnly today, int maxAgeDays) =>
        maxAgeDays <= 0
            ? []
            : [.. file.Providers
                .Select(p => (p.Provider, CheckedOn: p.Agent is { } agent && agent.CheckedOn < p.CheckedOn ? agent.CheckedOn : p.CheckedOn))
                .Where(p => p.CheckedOn.AddDays(maxAgeDays) < today)];
}
