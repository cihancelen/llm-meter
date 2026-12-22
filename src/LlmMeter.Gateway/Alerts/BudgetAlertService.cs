using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Cluster;
using LlmMeter.Gateway.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LlmMeter.Gateway.Alerts;

/// <summary>The body posted to the webhook. <c>text</c> lets chat tools that accept a plain message show it as is.</summary>
public sealed record BudgetAlertMessage(
    string Type, string Text, Guid AppId, string AppName, Guid BudgetId, string Scope, string? Subject, string Period,
    decimal LimitUsd, decimal SpentUsd, int ThresholdPercent, DateOnly PeriodStart, DateTimeOffset ResetsAt);

/// <summary>
/// Looks at the spend under every budget at a fixed interval and posts an alert when a subject passes one of the
/// configured thresholds. Checking from outside the request path keeps the proxy free of network calls it does not
/// need, at the cost of an alert arriving up to one interval late.
/// </summary>
/// <remarks>
/// With several instances, only the leader checks (<see cref="ClusterState.IsLeader"/>), and the spend it sees is
/// that of all instances. Each alert is claimed by a row before it is sent, so even two instances that both believed
/// they lead could not send it twice. The price is that an alert is sent at most once: if the instance dies between
/// the claim and the delivery, that alert is lost.
/// </remarks>
public sealed class BudgetAlertService(
    ClusterState cluster,
    IDbContextFactory<MeterDbContext> dbFactory,
    IHttpClientFactory httpClientFactory,
    IOptions<AlertOptions> options,
    TimeProvider clock,
    ILogger<BudgetAlertService> logger) : BackgroundService
{
    public const string HttpClientName = "alerts";
    public const string SignatureHeader = "X-Meter-Signature";
    private const int Attempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Alerts this process has already claimed, so a budget that stays above a threshold costs no query per check.
    private readonly HashSet<(Guid, string, DateOnly, int)> _claimed = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.IsEnabled)
        {
            return;
        }

        // The webhook URL can carry a secret token in its path, so only the host is ever logged.
        logger.LogInformation("Budget alerts go to {Host} at {Thresholds}% of each limit", options.Value.WebhookUrl!.Host, string.Join("%, ", options.Value.Thresholds));
        using var timer = new PeriodicTimer(options.Value.CheckInterval, clock);
        do
        {
            try
            {
                if (cluster.IsLeader)
                {
                    await CheckAsync(stoppingToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Checking budgets for alerts failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Sends every alert that is due now. Public for tests.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var due = new List<(Budget Budget, string Subject, decimal Spent, int Threshold)>();
        foreach (var budget in await db.Budgets.AsNoTracking().Where(b => b.LimitUsd > 0).ToListAsync(cancellationToken))
        {
            foreach (var spend in await BudgetLedger.SpendUnderAsync(db, budget, now, cancellationToken))
            {
                // Only the highest threshold passed is sent, so a sudden jump past two thresholds gives one alert.
                var passed = options.Value.Thresholds.Where(t => spend.SpentUsd >= budget.LimitUsd * t / 100m).DefaultIfEmpty().Max();
                if (passed > 0)
                {
                    due.Add((budget, spend.Subject, spend.SpentUsd, passed));
                }
            }
        }

        if (due.Count == 0)
        {
            return;
        }

        var apps = await db.Apps.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
        foreach (var (budget, subject, spent, threshold) in due)
        {
            var periodStart = budget.Period.StartOn(now);
            var alert = new BudgetAlert
            {
                BudgetId = budget.Id,
                Subject = subject,
                PeriodStart = periodStart,
                ThresholdPercent = threshold,
                SpentUsd = spent,
                CreatedAt = now,
            };

            // A lower threshold that was skipped counts as sent: nobody needs "80%" after "100%".
            if (!await TryClaimAsync(db, alert, cancellationToken))
            {
                continue;
            }

            var message = Describe(budget, subject, spent, threshold, periodStart, now, apps.GetValueOrDefault(budget.AppId) ?? "unknown app");
            if (await DeliverAsync(message, cancellationToken))
            {
                alert.DeliveredAt = clock.GetUtcNow();
                await db.SaveChangesAsync(cancellationToken);
            }
        }
    }

    private async Task<bool> TryClaimAsync(MeterDbContext db, BudgetAlert alert, CancellationToken cancellationToken)
    {
        var key = (alert.BudgetId, alert.Subject, alert.PeriodStart, alert.ThresholdPercent);
        if (_claimed.Contains(key))
        {
            return false;
        }

        // Remembered only once the database has answered: if it cannot be reached, the next check tries again.
        // The lock makes the check and the insert one step for everyone, so "80%" and "100%" cannot both be claimed.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({alert.BudgetId.ToString()} || '/' || {alert.Subject} || '/' || {alert.PeriodStart.ToString("O", CultureInfo.InvariantCulture)}, 0))",
            cancellationToken);
        var isNew = !await db.BudgetAlerts.AnyAsync(
            a => a.BudgetId == alert.BudgetId && a.Subject == alert.Subject && a.PeriodStart == alert.PeriodStart && a.ThresholdPercent >= alert.ThresholdPercent,
            cancellationToken);

        if (isNew)
        {
            db.BudgetAlerts.Add(alert);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                db.Entry(alert).State = EntityState.Detached;
                isNew = false;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        _claimed.Add(key);
        return isNew;
    }

    private async Task<bool> DeliverAsync(BudgetAlertMessage message, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        var client = httpClientFactory.CreateClient(HttpClientName);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, options.Value.WebhookUrl) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new("application/json");
            if (options.Value.Secret is { Length: > 0 } secret)
            {
                request.Headers.Add(SignatureHeader, "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
            }

            string failure;
            try
            {
                // The answer is never read or passed on: the webhook gets no way to make the gateway fetch anything.
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }

                failure = $"HTTP {(int)response.StatusCode}";
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                failure = exception.GetType().Name;
            }

            if (attempt + 1 >= Attempts)
            {
                logger.LogWarning("Budget alert for budget {Budget} could not be delivered to {Host}: {Failure}", message.BudgetId, options.Value.WebhookUrl!.Host, failure);
                return false;
            }

            await Task.Delay(options.Value.RetryDelay * (attempt == 0 ? 1 : 5), clock, cancellationToken);
        }
    }

    private static BudgetAlertMessage Describe(Budget budget, string subject, decimal spent, int threshold, DateOnly periodStart, DateTimeOffset now, string appName)
    {
        var who = budget.Scope switch
        {
            BudgetScope.App => $"app {appName}",
            var scope when subject.Length == 0 => $"requests without a {scope.ToString().ToLowerInvariant()} in {appName}",
            var scope => $"{scope.ToString().ToLowerInvariant()} {subject} in {appName}",
        };
        var text = string.Create(CultureInfo.InvariantCulture,
            $"LLM Meter: {who} has used {spent / budget.LimitUsd * 100:0}% of its {budget.Period.ToString().ToLowerInvariant()} budget (${spent:0.00} of ${budget.LimitUsd:0.00}).");
        return new BudgetAlertMessage(
            "budget.threshold", text, budget.AppId, appName, budget.Id, budget.Scope.ToString(), budget.Scope == BudgetScope.App ? null : subject,
            budget.Period.ToString(), budget.LimitUsd, spent, threshold, periodStart, budget.Period.ResetsAt(now));
    }
}
