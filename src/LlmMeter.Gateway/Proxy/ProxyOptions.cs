namespace LlmMeter.Gateway.Proxy;

public sealed class UpstreamOptions
{
    public required Uri BaseUrl { get; init; }

    /// <summary>Comes from the environment or user secrets. Sent to the provider and nowhere else.</summary>
    public string? ApiKey { get; init; }
}

/// <summary>What happens to a request that a budget applies to while the database cannot be asked.</summary>
public enum BudgetOutagePolicy
{
    /// <summary>Refuse it with 503, so that no budget can be overspent.</summary>
    Refuse,

    /// <summary>Forward it without checking. Its cost is counted once the database is back, so budgets can be overspent meanwhile.</summary>
    Allow,
}

public sealed class ProxyOptions
{
    public const string Section = "Proxy";

    public Dictionary<Provider, UpstreamOptions> Providers { get; init; } = [];

    public int RequestsPerMinutePerApp { get; init; } = 600;

    /// <summary>
    /// Upper bound for the output part of a budget reservation. Clients often send a max_tokens far above
    /// what they use, and reserving all of it would let one request lock a user's whole budget.
    /// </summary>
    public int MaxReservedOutputTokens { get; init; } = 2_000;

    /// <summary>
    /// Most steps of an agent run (Perplexity's Agent API) that a budget reservation counts. Effort levels allow
    /// up to 300, and reserving all of them would lock a budget for one request.
    /// </summary>
    public int MaxReservedAgentSteps { get; init; } = 10;

    /// <summary>
    /// Refuse models without a known price, because budgets cannot see what they cost. When not set, this
    /// is on everywhere except in Development.
    /// </summary>
    public bool? RejectUnpricedModels { get; set; }

    /// <summary>
    /// Whether requests under a budget are refused or forwarded while Postgres cannot be reached. Refusing keeps
    /// every budget; allowing keeps the application running and lets budgets be overspent for as long as the
    /// outage lasts.
    /// </summary>
    public BudgetOutagePolicy WhenBudgetsUnavailable { get; init; } = BudgetOutagePolicy.Refuse;

    /// <summary>How long the provider may stay silent. Non-streaming answers can take minutes.</summary>
    public TimeSpan UpstreamIdleTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long running responses may continue after shutdown was requested. A non-streaming answer that is cut
    /// off has an unknown cost although the provider bills it, so this is as long as a slow completion can take
    /// (serverless callers often allow 300 seconds). Shutdown waits only for requests that are still running.
    /// </summary>
    public TimeSpan ShutdownDrain { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Time after the drain for writing the queued usage records.</summary>
    public static readonly TimeSpan RecordFlushAllowance = TimeSpan.FromSeconds(25);
}
