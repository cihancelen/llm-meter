using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Proxy;
using LlmMeter.Gateway.Usage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LlmMeter.Gateway.Reports;

/// <param name="CostUsd">Sum of all known costs, including estimated ones.</param>
/// <param name="EstimatedUsd">The part of <paramref name="CostUsd"/> that rests on estimated tokens.</param>
/// <param name="UnknownCostRequests">Requests the provider may have billed but whose cost is missing from the sum.</param>
public sealed record SummaryResponse(
    decimal CostUsd, decimal EstimatedUsd, int Requests, int EstimatedRequests, int UnknownCostRequests, int UnpricedRequests,
    int FailedRequests, int BlockedRequests, long InputTokens, long CachedInputTokens, long OutputTokens);

public sealed record SpendPoint(DateTimeOffset Start, decimal CostUsd, int Requests, int UnknownCostRequests, int BlockedRequests);

public sealed record TimeSeriesResponse(bool Hourly, IReadOnlyList<SpendPoint> Points);

public enum BreakdownDimension
{
    User,
    Feature,
    Model,
    Provider,
}

/// <param name="Key">Null for requests that were sent without the header.</param>
/// <param name="ActiveDays">Days with at least one request, to tell a daily habit from a one-off.</param>
public sealed record BreakdownRow(Guid? AppId, string? Key, decimal CostUsd, int Requests, int UnknownCostRequests, int BlockedRequests, int ActiveDays);

public sealed record RequestRow(
    Guid Id, Guid AppId, string? User, string? Feature, Provider Provider, string Endpoint, string Model, bool Streamed,
    DateTimeOffset StartedAt, int DurationMs, int? TimeToFirstByteMs, int StatusCode, RequestOutcome Outcome, UsageStatus UsageStatus,
    long? InputTokens, long? CachedInputTokens, long? CacheWriteTokens, long? OutputTokens, long? ReasoningTokens,
    PricingStatus PricingStatus, decimal? CostUsd, decimal? ProviderReportedCostUsd, PriceSnapshot? PriceSnapshot, string? Note);

/// <param name="PricesAreOld">Checked longer ago than Pricing:MaxAgeDays, so they may no longer match the provider's page.</param>
public sealed record ProviderStatus(
    Provider Provider, bool HasKey, bool IsOfficial, string Host, string PriceSourceUrl, DateOnly PricesCheckedOn, int PricedModels, bool PricesAreOld);

/// <param name="UnpricedModelsAllowed">True if requests to models without a price are forwarded, which leaves gaps in every total.</param>
public sealed record MetaResponse(string PricingVersion, bool UnpricedModelsAllowed, IReadOnlyList<ProviderStatus> Providers);

public static class ReportEndpoints
{
    private const int MaxRows = 100;

    public static void MapReportEndpoints(this IEndpointRouteBuilder admin)
    {
        var reports = admin.MapGroup("/reports");
        reports.MapGet("/summary", SummaryAsync);
        reports.MapGet("/timeseries", TimeSeriesAsync);
        reports.MapGet("/breakdown", BreakdownAsync);
        reports.MapGet("/requests", RequestsAsync);
        reports.MapGet("/requests.csv", ([AsParameters] ReportFilter filter, HttpContext context, MeterDbContext db, TimeProvider clock) =>
            CsvExport.WriteAsync(context, filter, db, clock));
        admin.MapGet("/meta", Meta);
    }

    private static async Task<SummaryResponse> SummaryAsync(
        [AsParameters] ReportFilter filter, MeterDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var summary = await filter.Apply(db.UsageRecords, clock.GetUtcNow())
            .GroupBy(_ => 1)
            .Select(g => new SummaryResponse(
                g.Sum(r => r.CostUsd) ?? 0m,
                g.Sum(r => r.UsageStatus == UsageStatus.Estimated ? r.CostUsd : 0m) ?? 0m,
                g.Count(r => r.Outcome != RequestOutcome.BudgetBlocked),
                g.Count(r => r.UsageStatus == UsageStatus.Estimated),
                g.Count(r => r.CostUsd == null),
                g.Count(r => r.PricingStatus == PricingStatus.Unpriced && r.UsageStatus != UsageStatus.Unknown),
                g.Count(r => r.Outcome == RequestOutcome.UpstreamError || r.Outcome == RequestOutcome.UpstreamInterrupted),
                g.Count(r => r.Outcome == RequestOutcome.BudgetBlocked),
                g.Sum(r => r.InputTokens) ?? 0,
                g.Sum(r => r.CachedInputTokens) ?? 0,
                g.Sum(r => r.OutputTokens) ?? 0))
            .SingleOrDefaultAsync(cancellationToken);
        return summary ?? new SummaryResponse(0m, 0m, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    }

    private static async Task<TimeSeriesResponse> TimeSeriesAsync(
        [AsParameters] ReportFilter filter, MeterDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var buckets = await filter.Apply(db.UsageRecords, now)
            .GroupBy(r => new { Day = r.StartedAt.Date, Hour = filter.IsHourly ? r.StartedAt.Hour : 0 })
            .Select(g => new
            {
                g.Key.Day,
                g.Key.Hour,
                Cost = g.Sum(r => r.CostUsd) ?? 0m,
                Requests = g.Count(r => r.Outcome != RequestOutcome.BudgetBlocked),
                Unknown = g.Count(r => r.CostUsd == null),
                Blocked = g.Count(r => r.Outcome == RequestOutcome.BudgetBlocked),
            })
            .ToDictionaryAsync(x => new DateTimeOffset(x.Day, TimeSpan.Zero).AddHours(x.Hour), cancellationToken);

        // SQL returns only buckets that have rows; a chart needs the quiet ones as well.
        var step = filter.IsHourly ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1);
        var points = new List<SpendPoint>();
        for (var start = filter.From(now); start <= now; start += step)
        {
            var bucket = buckets.GetValueOrDefault(start);
            points.Add(new SpendPoint(start, bucket?.Cost ?? 0m, bucket?.Requests ?? 0, bucket?.Unknown ?? 0, bucket?.Blocked ?? 0));
        }

        return new TimeSeriesResponse(filter.IsHourly, points);
    }

    private static async Task<IReadOnlyList<BreakdownRow>> BreakdownAsync(
        BreakdownDimension by, [AsParameters] ReportFilter filter, MeterDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        // The same user id in two apps can be two people, so users and features are grouped per app.
        var grouped = filter.Apply(db.UsageRecords, clock.GetUtcNow()).GroupBy(r => new
        {
            AppId = by == BreakdownDimension.User || by == BreakdownDimension.Feature ? (Guid?)r.AppId : null,
            Key = by == BreakdownDimension.User ? r.UserId
                : by == BreakdownDimension.Feature ? r.Feature
                : by == BreakdownDimension.Provider ? r.Provider.ToString()
                : r.ServedModel ?? r.RequestedModel,
        });
        return await grouped
            .Select(g => new
            {
                g.Key,
                Cost = g.Sum(r => r.CostUsd) ?? 0m,
                Requests = g.Count(r => r.Outcome != RequestOutcome.BudgetBlocked),
                Unknown = g.Count(r => r.CostUsd == null),
                Blocked = g.Count(r => r.Outcome == RequestOutcome.BudgetBlocked),
                Days = g.Select(r => r.StartedAt.Date).Distinct().Count(),
            })
            .OrderByDescending(x => x.Cost).ThenByDescending(x => x.Requests)
            .Take(MaxRows)
            .Select(x => new BreakdownRow(x.Key.AppId, x.Key.Key, x.Cost, x.Requests, x.Unknown, x.Blocked, x.Days))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Newest first. Ids are version 7 UUIDs and therefore sort by time, so the last id is the page cursor.</summary>
    private static async Task<IReadOnlyList<RequestRow>> RequestsAsync(
        [AsParameters] ReportFilter filter, MeterDbContext db, TimeProvider clock, CancellationToken cancellationToken, Guid? before = null, int limit = 50)
    {
        var records = filter.Apply(db.UsageRecords, clock.GetUtcNow());
        if (before is { } cursor)
        {
            records = records.Where(r => r.Id < cursor);
        }

        return await records
            .OrderByDescending(r => r.Id)
            .Take(Math.Clamp(limit, 1, MaxRows))
            .Select(r => new RequestRow(
                r.Id, r.AppId, r.UserId, r.Feature, r.Provider, r.Endpoint, r.ServedModel ?? r.RequestedModel, r.Streamed,
                r.StartedAt, r.DurationMs, r.TimeToFirstByteMs, r.StatusCode, r.Outcome, r.UsageStatus,
                r.InputTokens, r.CachedInputTokens, r.CacheWriteTokens, r.OutputTokens, r.ReasoningTokens,
                r.PricingStatus, r.CostUsd, r.ProviderReportedCostUsd, r.PriceSnapshot, r.Note))
            .ToListAsync(cancellationToken);
    }

    private static MetaResponse Meta(
        PriceBook prices, UpstreamClient upstream, IOptions<ProxyOptions> options, IOptions<PricingOptions> pricing, TimeProvider clock)
    {
        var old = PriceFreshness.Stale(prices.File, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), pricing.Value.MaxAgeDays)
            .Select(p => p.Provider)
            .ToHashSet();
        return new(
            prices.File.Version,
            options.Value.RejectUnpricedModels == false,
            [.. prices.File.Providers.Select(p =>
            {
                var host = upstream.BaseUrl(p.Provider).Host;
                var official = host is "api.openai.com" or "api.anthropic.com" or "api.z.ai" or "api.perplexity.ai" || host.EndsWith(".googleapis.com", StringComparison.Ordinal);
                return new ProviderStatus(p.Provider, upstream.IsConfigured(p.Provider), official, host, p.SourceUrl, p.CheckedOn, p.Models.Count, old.Contains(p.Provider));
            })]);
    }
}
