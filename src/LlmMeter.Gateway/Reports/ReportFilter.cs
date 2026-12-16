using LlmMeter.Gateway.Usage;

namespace LlmMeter.Gateway.Reports;

public enum ReportRange
{
    Day,
    Week,
    Month,
}

/// <summary>
/// Query string shared by all reports. An empty <paramref name="User"/> or <paramref name="Feature"/>
/// ("?user=") selects requests that were sent without that header; leaving it out selects all.
/// <paramref name="UnknownCost"/> selects only requests that are missing from the totals.
/// </summary>
public sealed record ReportFilter(
    ReportRange Range = ReportRange.Week, Guid? AppId = null, string? User = null, string? Feature = null, string? Model = null,
    Provider? Provider = null, bool UnknownCost = false)
{
    public bool IsHourly => Range == ReportRange.Day;

    /// <summary>Starts on a whole hour or day, so the first bucket of a chart is never a partial one.</summary>
    public DateTimeOffset From(DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        return Range switch
        {
            ReportRange.Day => today.AddHours(now.UtcDateTime.Hour - 23),
            ReportRange.Week => today.AddDays(-6),
            _ => today.AddDays(-29),
        };
    }

    public IQueryable<UsageRecord> Apply(IQueryable<UsageRecord> records, DateTimeOffset now)
    {
        var from = From(now);
        records = records.Where(r => r.StartedAt >= from);
        if (AppId is { } appId)
        {
            records = records.Where(r => r.AppId == appId);
        }

        if (User is { } user)
        {
            records = user.Length == 0 ? records.Where(r => r.UserId == null) : records.Where(r => r.UserId == user);
        }

        if (Feature is { } feature)
        {
            records = feature.Length == 0 ? records.Where(r => r.Feature == null) : records.Where(r => r.Feature == feature);
        }

        if (!string.IsNullOrEmpty(Model))
        {
            records = records.Where(r => (r.ServedModel ?? r.RequestedModel) == Model);
        }

        if (Provider is { } provider)
        {
            records = records.Where(r => r.Provider == provider);
        }

        if (UnknownCost)
        {
            records = records.Where(r => r.CostUsd == null);
        }

        return records;
    }
}
