namespace LlmMeter.DemoTraffic;

public sealed record DemoCall(
    DateTimeOffset StartedAt, string User, string Feature, string Provider, string Model,
    int InputTokens, int CachedInputTokens, int OutputTokens, int DurationMs);

/// <summary>
/// An invented product with two dozen ordinary users and one who generates chapters all day. At the
/// prices in pricing.json that one costs about five dollars a day.
/// </summary>
public sealed class DemoProfile(int seed)
{
    public const string HeavyUser = "user-07";
    private const int HeavyCallsPerDay = 60;

    private readonly Random _random = new(seed);

    public IEnumerable<DemoCall> History(DateTimeOffset today, int days)
    {
        for (var day = today.AddDays(-days); day < today; day = day.AddDays(1))
        {
            var ordinaryCalls = Vary(day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 70 : 130);
            for (var i = 0; i < ordinaryCalls; i++)
            {
                yield return OrdinaryCall(day.AddMinutes(_random.Next(24 * 60)));
            }

            var heavyCalls = Vary(HeavyCallsPerDay);
            for (var i = 0; i < heavyCalls; i++)
            {
                yield return Chapter(HeavyUser, day.AddMinutes(_random.Next(8 * 60, 23 * 60)));
            }
        }
    }

    /// <summary>A mix for right now, in which every third call is the heavy user's.</summary>
    public DemoCall LiveCall() => _random.Next(3) == 0 ? Chapter(HeavyUser, DateTimeOffset.UtcNow) : OrdinaryCall(DateTimeOffset.UtcNow);

    private DemoCall OrdinaryCall(DateTimeOffset at)
    {
        var user = $"user-{_random.Next(1, 25):00}";
        return _random.Next(100) switch
        {
            < 40 => new(at, user, "chat", "Anthropic", "claude-haiku-5-5", Vary(2_500), Vary(4_000), Vary(350), Vary(900)),
            < 55 => new(at, user, "summarise", "OpenAI", "gpt-6-luna", Vary(9_000), 0, Vary(400), Vary(1_100)),
            < 63 => new(at, user, "cover-brief", "OpenAI", "gpt-6.2-sol", Vary(1_800), Vary(1_000), Vary(900), Vary(5_200)),
            < 75 => new(at, user, "outline", "Google", "gemini-3.8-flash", Vary(6_000), Vary(2_000), Vary(1_500), Vary(2_800)),
            < 85 => new(at, user, "translate", "Zai", "glm-5.4", Vary(3_500), Vary(500), Vary(3_000), Vary(9_000)),

            // Perplexity's Agent API at the "low" effort level, which runs gpt-6-luna with searches.
            < 89 => new(at, user, "market-research", "Perplexity", "openai/gpt-6-luna", Vary(9_000), Vary(3_000), Vary(1_500), Vary(14_000)),
            < 95 => new(at, user, "search-index", "OpenAI", "text-embedding-3-small", Vary(12_000), 0, 0, Vary(300)),
            _ => Chapter(user, at),
        };
    }

    private DemoCall Chapter(string user, DateTimeOffset at) =>
        new(at, user, "chapter-writer", "Anthropic", "claude-opus-5-5", Vary(3_000), Vary(8_000), Vary(3_500), Vary(42_000));

    private int Vary(int typical) => (int)(typical * (0.6 + (_random.NextDouble() * 0.8)));
}
