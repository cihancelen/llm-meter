using System.Collections.Concurrent;
using System.Data.Common;
using LlmMeter.Gateway.Cluster;
using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace LlmMeter.Gateway.Budgets;

/// <summary>Who a request's cost is attributed to. Empty means the client did not say.</summary>
public readonly record struct SpendOwner(Guid AppId, string User, string Feature)
{
    public string SubjectFor(BudgetScope scope) => scope switch
    {
        BudgetScope.User => User,
        BudgetScope.Feature => Feature,
        _ => "",
    };
}

public sealed record BudgetDenial(Budget Budget, string Subject, decimal SpentUsd, decimal ReservedUsd, DateTimeOffset ResetsAt)
{
    /// <summary>False when only the reservations of requests still running fill the budget, so a retry may work soon.</summary>
    public bool IsExhausted => SpentUsd >= Budget.LimitUsd;
}

public sealed record SubjectSpend(string Subject, decimal SpentUsd, decimal ReservedUsd);

/// <summary>The outcome of a reservation: admitted with or without a hold, refused by a budget, or not decidable.</summary>
public sealed record ReserveResult(BudgetLedger.Reservation? Reservation, BudgetDenial? Denial, bool Unavailable = false)
{
    public static readonly ReserveResult AdmittedWithoutHold = new(null, null);
}

/// <summary>An amount to add to the counters of one request's owner, for the day and month it started in.</summary>
public readonly record struct SpendDelta(SpendOwner Owner, DateOnly Day, DateOnly Month, decimal AmountUsd)
{
    public static SpendDelta For(SpendOwner owner, DateTimeOffset at, decimal amountUsd) =>
        new(owner, BudgetPeriod.Daily.StartOn(at), BudgetPeriod.Monthly.StartOn(at), amountUsd);
}

/// <summary>
/// Decides whether a request may start, against spend that all instances share through Postgres.
/// </summary>
/// <remarks>
/// The price of a request is only known once it ends, so checking recorded spend alone would let any number of
/// parallel requests through. Each admitted request therefore holds an estimate, and the check and the hold happen in
/// one database function that locks the balance of every budget that applies (<c>meter_reserve</c> in the
/// <c>SeveralInstances</c> migration). Requests on all instances queue on that lock, so the guarantee is the same as
/// with one process: a request is admitted while spent + reserved is below the limit, which means the last one
/// admitted can still cross it, by that request plus whatever the estimates got wrong.
///
/// The real cost replaces the hold when the usage record is written, in the same transaction and in batches. Until then
/// the hold counts, which is on the safe side as long as it covers the cost. A request that cost more than its hold
/// settles at once instead (<see cref="TrySettleAsync"/>), so that the next request sees it. Holds of an instance that
/// stops reporting are charged at their estimate by the leader (<see cref="ReapAsync"/>), so a crash cannot make spend
/// disappear.
///
/// The budgets themselves are also kept in memory, for one purpose: if Postgres cannot be reached, requests that no
/// budget applies to still go through, and the others are refused, unless
/// <see cref="ProxyOptions.WhenBudgetsUnavailable"/> lets them through unchecked.
/// </remarks>
public sealed class BudgetLedger(
    NpgsqlDataSource database,
    IDbContextFactory<MeterDbContext> dbFactory,
    ClusterState cluster,
    IOptions<ProxyOptions> proxyOptions,
    IOptions<ClusterOptions> clusterOptions,
    ILogger<BudgetLedger> logger)
{
    /// <summary>How long a reservation may wait for the database before the request is treated as undecidable.</summary>
    public static readonly TimeSpan DatabaseTimeout = TimeSpan.FromSeconds(3);

    /// <summary>A request that runs this long without settling is charged at its estimate, even if its instance is alive.</summary>
    public static readonly TimeSpan MaxHoldAge = TimeSpan.FromDays(1);

    // Every writer adds to counters in this order, so that two transactions never wait for each other in a circle.
    private static readonly (BudgetScope Scope, BudgetPeriod Period)[] CounterOrder =
    [
        (BudgetScope.App, BudgetPeriod.Daily), (BudgetScope.App, BudgetPeriod.Monthly),
        (BudgetScope.Feature, BudgetPeriod.Daily), (BudgetScope.Feature, BudgetPeriod.Monthly),
        (BudgetScope.User, BudgetPeriod.Daily), (BudgetScope.User, BudgetPeriod.Monthly),
    ];

    private readonly ConcurrentDictionary<Guid, FinishedHold> _finished = new();
    private volatile ILookup<Guid, Budget> _budgets = Array.Empty<Budget>().ToLookup(b => b.AppId);

    public IReadOnlyList<Budget> Budgets => [.. _budgets.SelectMany(g => g)];

    public async Task ReloadBudgetsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        _budgets = (await db.Budgets.AsNoTracking().ToListAsync(cancellationToken)).ToLookup(b => b.AppId);
    }

    public async Task<ReserveResult> TryReserveAsync(SpendOwner owner, Guid requestId, DateTimeOffset now, decimal estimateUsd, CancellationToken cancellationToken)
    {
        var result = await ReserveOnceAsync(owner, requestId, now, estimateUsd, cancellationToken);

        // "Requests are still running" must not be said because of requests that have finished and only wait for their
        // batch. On this path alone, which is rare, this instance's finished requests are settled now, and the check is
        // made once more in any case: a batch may have been committing during the first one.
        if (result.Denial is { IsExhausted: false })
        {
            await SettleFinishedAsync(owner.AppId, cancellationToken);
            result = await ReserveOnceAsync(owner, requestId, now, estimateUsd, cancellationToken);
        }

        // A request that finished on another instance is settled by that instance, normally within milliseconds. One
        // short wait lets that happen, so the answer is the final one instead of "try again" followed by a refusal.
        var wait = clusterOptions.Value.PeerSettleWait;
        if (result.Denial is { IsExhausted: false } && cluster.LiveInstances > 1 && wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken);
            result = await ReserveOnceAsync(owner, requestId, now, estimateUsd, cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Remembers a request that has finished while its hold, which covers the charge, waits for the usage record.
    /// </summary>
    public void MarkFinished(Reservation reservation, SpendOwner owner, DateTimeOffset startedAt, decimal chargeUsd) =>
        _finished[reservation.HoldId] = new FinishedHold(owner, startedAt, chargeUsd);

    /// <summary>Called once the usage records of these requests are written or given up, which settles or ends their holds.</summary>
    public void Forget(IEnumerable<Guid> requestIds)
    {
        foreach (var id in requestIds)
        {
            _finished.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Settles the holds of an app's finished requests on this instance at once instead of in the next batch. A hold
    /// that the usage record settled in the meantime is gone, and is not counted again.
    /// </summary>
    private async Task SettleFinishedAsync(Guid appId, CancellationToken cancellationToken)
    {
        var finished = _finished.Where(f => f.Value.Owner.AppId == appId).ToList();
        if (finished.Count == 0)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DatabaseTimeout);
        try
        {
            await using var connection = await database.OpenConnectionAsync(timeout.Token);
            await using var transaction = await connection.BeginTransactionAsync(timeout.Token);
            var released = await ReleaseHoldsAsync(connection, transaction, [.. finished.Select(f => f.Key)], timeout.Token);
            var deltas = finished
                .Where(f => released.ContainsKey(f.Key))
                .Select(f => SpendDelta.For(f.Value.Owner, f.Value.StartedAt, f.Value.ChargeUsd - (released[f.Key].Reaped ? released[f.Key].AmountUsd : 0m)));
            await AddSpendAsync(connection, transaction, deltas, timeout.Token);
            await transaction.CommitAsync(timeout.Token);
            Forget(finished.Select(f => f.Key));
        }
        catch (Exception exception) when (exception is DbException or TimeoutException or ObjectDisposedException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The check below then answers as it can.
        }
    }

    private async Task<ReserveResult> ReserveOnceAsync(SpendOwner owner, Guid requestId, DateTimeOffset now, decimal estimateUsd, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DatabaseTimeout);
        try
        {
            await using var command = database.CreateCommand("SELECT * FROM meter_reserve($1, $2, $3, $4, $5, $6, $7, $8)");
            command.Parameters.Add(new() { Value = requestId });
            command.Parameters.Add(new() { Value = cluster.InstanceId });
            command.Parameters.Add(new() { Value = owner.AppId });
            command.Parameters.Add(new() { Value = owner.User, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new() { Value = owner.Feature, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new() { Value = BudgetPeriod.Daily.StartOn(now) });
            command.Parameters.Add(new() { Value = BudgetPeriod.Monthly.StartOn(now) });
            command.Parameters.Add(new() { Value = estimateUsd });
            await using var reader = await command.ExecuteReaderAsync(timeout.Token);
            if (!await reader.ReadAsync(timeout.Token))
            {
                return new ReserveResult(new Reservation(requestId, estimateUsd), null);
            }

            var budget = new Budget
            {
                Id = reader.GetGuid(0),
                AppId = owner.AppId,
                Scope = Enum.Parse<BudgetScope>(reader.GetString(1)),
                Subject = reader.IsDBNull(2) ? null : reader.GetString(2),
                Period = Enum.Parse<BudgetPeriod>(reader.GetString(3)),
                LimitUsd = reader.GetDecimal(4),
            };
            return new ReserveResult(null, new BudgetDenial(budget, owner.SubjectFor(budget.Scope), reader.GetDecimal(5), reader.GetDecimal(6), budget.Period.ResetsAt(now)));
        }
        catch (Exception exception) when (exception is DbException or TimeoutException or ObjectDisposedException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            if (!ApplicableBudgets(owner).Any())
            {
                return ReserveResult.AdmittedWithoutHold;
            }

            if (proxyOptions.Value.WhenBudgetsUnavailable == BudgetOutagePolicy.Allow)
            {
                logger.LogWarning("Budgets could not be checked, and a request went through unchecked as configured: {Error}", exception.Message);
                return ReserveResult.AdmittedWithoutHold;
            }

            logger.LogWarning("Budgets could not be checked, so a request was refused: {Error}", exception.Message);
            return new ReserveResult(null, null, Unavailable: true);
        }
    }

    /// <summary>Replaces the hold with the final charge. False if the database could not confirm it; the usage record then does it.</summary>
    public async Task<bool> TrySettleAsync(Reservation reservation, decimal chargeUsd)
    {
        using var timeout = new CancellationTokenSource(DatabaseTimeout);
        try
        {
            await using var command = database.CreateCommand("SELECT meter_settle($1, $2)");
            command.Parameters.Add(new() { Value = reservation.HoldId });
            command.Parameters.Add(new() { Value = chargeUsd });
            await command.ExecuteNonQueryAsync(timeout.Token);
            return true;
        }
        catch (Exception exception) when (exception is DbException or TimeoutException or ObjectDisposedException or OperationCanceledException)
        {
            logger.LogWarning("A reservation could not be settled now and is settled with its usage record: {Error}", exception.Message);
            return false;
        }
    }

    /// <summary>Current spend under a budget, highest first. A budget for "each user" yields one entry per user.</summary>
    public static async Task<IReadOnlyList<SubjectSpend>> SpendUnderAsync(MeterDbContext db, Budget budget, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var start = budget.Period.StartOn(now);
        var counters = db.SpendCounters.AsNoTracking()
            .Where(c => c.AppId == budget.AppId && c.Scope == budget.Scope && c.Period == budget.Period && c.PeriodStart == start);
        var holds = db.BudgetHolds.AsNoTracking()
            .Where(h => h.AppId == budget.AppId && h.ReapedAt == null);
        holds = budget.Period == BudgetPeriod.Daily ? holds.Where(h => h.Day == start) : holds.Where(h => h.Month == start);

        var single = budget.Scope == BudgetScope.App || budget.Subject is not null;
        var named = budget.Subject ?? "";
        if (single)
        {
            counters = counters.Where(c => c.Subject == named);
            holds = budget.Scope switch
            {
                BudgetScope.User => holds.Where(h => h.UserId == named),
                BudgetScope.Feature => holds.Where(h => h.Feature == named),
                _ => holds,
            };
        }

        var spent = await counters.ToDictionaryAsync(c => c.Subject, c => c.SpentUsd, cancellationToken);
        var grouped = budget.Scope switch
        {
            BudgetScope.User => holds.GroupBy(h => h.UserId),
            BudgetScope.Feature => holds.GroupBy(h => h.Feature),
            _ => holds.GroupBy(h => ""),
        };
        var reserved = await grouped
            .Select(g => new { Subject = g.Key, Amount = g.Sum(h => h.AmountUsd) })
            .ToDictionaryAsync(x => x.Subject, x => x.Amount, cancellationToken);

        if (single)
        {
            return [new SubjectSpend(named, spent.GetValueOrDefault(named), reserved.GetValueOrDefault(named))];
        }

        // Subjects that have a budget of their own are listed under that one.
        var overridden = await db.Budgets.AsNoTracking()
            .Where(b => b.AppId == budget.AppId && b.Scope == budget.Scope && b.Period == budget.Period && b.Subject != null)
            .Select(b => b.Subject!)
            .ToListAsync(cancellationToken);

        return [.. spent.Keys.Union(reserved.Keys)
            .Except(overridden)
            .Select(subject => new SubjectSpend(subject, spent.GetValueOrDefault(subject), reserved.GetValueOrDefault(subject)))
            .OrderByDescending(s => s.SpentUsd)
            .ThenBy(s => s.Subject, StringComparer.Ordinal)];
    }

    /// <summary>Adds settled spend to the counters of every scope and period, inside the caller's transaction.</summary>
    public static async Task AddSpendAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IEnumerable<SpendDelta> deltas, CancellationToken cancellationToken)
    {
        var rows = deltas
            .SelectMany(d => CounterOrder.Select(k => (
                d.Owner.AppId, Scope: k.Scope.ToString(), Subject: d.Owner.SubjectFor(k.Scope), Period: k.Period.ToString(),
                Start: k.Period == BudgetPeriod.Daily ? d.Day : d.Month, d.AmountUsd)))
            .GroupBy(r => (r.AppId, r.Scope, r.Subject, r.Period, r.Start))
            .Select(g => (g.Key, Amount: g.Sum(r => r.AmountUsd)))
            .Where(r => r.Amount != 0)
            .OrderBy(r => r.Key.AppId)
            .ThenBy(r => r.Key.Scope, StringComparer.Ordinal)
            .ThenBy(r => r.Key.Period, StringComparer.Ordinal)
            .ThenBy(r => r.Key.Subject, StringComparer.Ordinal)
            .ThenBy(r => r.Key.Start)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO spend_counters (app_id, scope, subject, period, period_start, spent_usd)
            SELECT k.app_id, k.scope, k.subject, k.period, k.period_start, k.amount
            FROM unnest($1, $2, $3, $4, $5, $6) WITH ORDINALITY AS k(app_id, scope, subject, period, period_start, amount, n)
            ORDER BY k.n
            ON CONFLICT (app_id, scope, subject, period, period_start)
            DO UPDATE SET spent_usd = spend_counters.spent_usd + excluded.spent_usd
            """,
            connection,
            transaction);
        command.Parameters.Add(new() { Value = rows.ConvertAll(r => r.Key.AppId).ToArray() });
        command.Parameters.Add(new() { Value = rows.ConvertAll(r => r.Key.Scope).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        command.Parameters.Add(new() { Value = rows.ConvertAll(r => r.Key.Subject).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        command.Parameters.Add(new() { Value = rows.ConvertAll(r => r.Key.Period).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        command.Parameters.Add(new() { Value = rows.ConvertAll(r => r.Key.Start).ToArray() });
        command.Parameters.Add(new() { Value = rows.ConvertAll(r => r.Amount).ToArray() });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Removes the holds of the given requests and returns them by id, with whether they were reaped, so the caller can
    /// add the right amount: the whole charge, or only its difference from an estimate that was charged already.
    /// </summary>
    public static async Task<Dictionary<Guid, (decimal AmountUsd, bool Reaped)>> ReleaseHoldsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid[] ids, CancellationToken cancellationToken)
    {
        var released = new Dictionary<Guid, (decimal, bool)>();
        if (ids.Length == 0)
        {
            return released;
        }

        await using var command = new NpgsqlCommand(
            "DELETE FROM budget_holds WHERE id = ANY($1) RETURNING id, amount_usd, reaped_at IS NOT NULL", connection, transaction);
        command.Parameters.Add(new() { Value = ids });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            released[reader.GetGuid(0)] = (reader.GetDecimal(1), reader.GetBoolean(2));
        }

        return released;
    }

    /// <summary>
    /// Charges the holds of instances that stopped reporting, and of requests older than <see cref="MaxHoldAge"/>, at
    /// their estimate, as a crashed request whose record was lost would have been charged. Run by the leader.
    /// </summary>
    public async Task ReapAsync(TimeSpan instanceTimeout, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var reaped = new List<SpendDelta>();
        await using (var command = new NpgsqlCommand(
            """
            UPDATE budget_holds h SET reaped_at = now()
            WHERE h.reaped_at IS NULL
              AND (h.created_at < now() - $2
                   OR NOT EXISTS (SELECT 1 FROM gateway_instances i WHERE i.id = h.instance_id AND i.seen_at > now() - $1))
            RETURNING app_id, user_id, feature, day, month, amount_usd
            """,
            connection,
            transaction))
        {
            command.Parameters.Add(new() { Value = instanceTimeout });
            command.Parameters.Add(new() { Value = MaxHoldAge });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var owner = new SpendOwner(reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
                reaped.Add(new SpendDelta(owner, reader.GetFieldValue<DateOnly>(3), reader.GetFieldValue<DateOnly>(4), reader.GetDecimal(5)));
            }
        }

        await AddSpendAsync(connection, transaction, reaped, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (reaped.Count > 0)
        {
            logger.LogWarning("{Count} reservations of requests that never settled were charged at their estimate", reaped.Count);
        }
    }

    /// <summary>Deletes what no budget or report needs any more: old counters, reaped holds and instances long gone.</summary>
    public async Task PruneAsync(CancellationToken cancellationToken)
    {
        await using var batch = database.CreateBatch();
        batch.BatchCommands.Add(new(
            """
            DELETE FROM spend_counters
            WHERE (period = 'Daily' AND period_start < (now() AT TIME ZONE 'UTC')::date - 7)
               OR (period = 'Monthly' AND period_start < (date_trunc('month', now() AT TIME ZONE 'UTC') - interval '3 months')::date)
            """));
        batch.BatchCommands.Add(new("DELETE FROM budget_holds WHERE reaped_at < now() - interval '7 days'"));
        batch.BatchCommands.Add(new("DELETE FROM gateway_instances WHERE seen_at < now() - interval '1 day'"));
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>For each scope and period, the budget naming the subject wins over the one for everybody.</summary>
    private IEnumerable<Budget> ApplicableBudgets(SpendOwner owner) => _budgets[owner.AppId]
        .Where(b => b.Subject is null || b.Subject == owner.SubjectFor(b.Scope))
        .GroupBy(b => (b.Scope, b.Period))
        .Select(g => g.FirstOrDefault(b => b.Subject is not null) ?? g.First());

    /// <summary>The estimate held for a running request. Its id is the request's, so the usage record can settle it too.</summary>
    public sealed record Reservation(Guid HoldId, decimal EstimateUsd);

    private sealed record FinishedHold(SpendOwner Owner, DateTimeOffset StartedAt, decimal ChargeUsd);
}
