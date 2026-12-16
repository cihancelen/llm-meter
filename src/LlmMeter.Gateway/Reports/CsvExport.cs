using System.Globalization;
using System.Text;
using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Usage;
using Microsoft.EntityFrameworkCore;

namespace LlmMeter.Gateway.Reports;

/// <summary>
/// Every request that matches a report filter, as CSV for spreadsheets and invoices. Rows are streamed from the
/// database, so a month of traffic never sits in memory. Like the reports, it holds numbers and labels only.
/// </summary>
public static class CsvExport
{
    private static readonly string[] Columns =
    [
        "started_at", "id", "app", "user", "feature", "provider", "endpoint", "requested_model", "served_model", "streamed",
        "status_code", "outcome", "usage_status", "input_tokens", "cached_input_tokens", "cache_write_tokens", "output_tokens",
        "reasoning_tokens", "pricing_status", "cost_usd", "provider_reported_cost_usd", "budget_charge_usd", "duration_ms", "note",
    ];

    public static async Task WriteAsync(HttpContext context, ReportFilter filter, MeterDbContext db, TimeProvider clock)
    {
        var cancellationToken = context.RequestAborted;
        var now = clock.GetUtcNow();
        var apps = await db.Apps.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);

        context.Response.ContentType = "text/csv; charset=utf-8";
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"llm-meter-requests-{now:yyyy-MM-dd}.csv\"";
        context.Response.Headers.CacheControl = "no-store";

        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), bufferSize: 64 * 1024);
        await writer.WriteAsync(string.Join(',', Columns) + "\r\n");
        var records = filter.Apply(db.UsageRecords.AsNoTracking(), now).OrderBy(r => r.Id).AsAsyncEnumerable();
        await foreach (var r in records.WithCancellation(cancellationToken))
        {
            await writer.WriteAsync(Row(r, apps.GetValueOrDefault(r.AppId)));
        }
    }

    private static string Row(UsageRecord r, string? app)
    {
        var fields = new[]
        {
            r.StartedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture), r.Id.ToString(), Text(app), Text(r.UserId),
            Text(r.Feature), r.Provider.ToString(), r.Endpoint, Text(r.RequestedModel), Text(r.ServedModel), r.Streamed ? "true" : "false",
            Number(r.StatusCode), r.Outcome.ToString(), r.UsageStatus.ToString(), Number(r.InputTokens), Number(r.CachedInputTokens),
            Number(r.CacheWriteTokens), Number(r.OutputTokens), Number(r.ReasoningTokens), r.PricingStatus.ToString(), Money(r.CostUsd),
            Money(r.ProviderReportedCostUsd), Money(r.BudgetChargeUsd), Number(r.DurationMs), Text(r.Note),
        };
        return string.Join(',', fields) + "\r\n";
    }

    private static string Number(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    /// <summary>Empty, not 0, when the cost is unknown: a spreadsheet sum must not count it as free.</summary>
    private static string Money(decimal? value) => value?.ToString("0.############", CultureInfo.InvariantCulture) ?? "";

    /// <summary>
    /// Quotes text as RFC 4180 asks. User ids, features and model names come from clients, so a value that a
    /// spreadsheet would run as a formula gets a leading apostrophe (OWASP's advice on CSV injection).
    /// </summary>
    public static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '|')
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n'") >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }
}
