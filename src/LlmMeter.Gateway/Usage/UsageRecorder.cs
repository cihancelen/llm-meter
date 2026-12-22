using System.Text.Json;
using System.Threading.Channels;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace LlmMeter.Gateway.Usage;

/// <summary>What writing a usage record still has to do for the budgets.</summary>
public enum SpendSettlement
{
    /// <summary>The request settled its reservation itself.</summary>
    Done,

    /// <summary>
    /// The request had a hold and did not settle it, because the hold covered the charge or because the database did
    /// not confirm the settlement. The record settles it if it is still there, so a settlement whose answer got lost is
    /// not counted twice.
    /// </summary>
    IfHeld,

    /// <summary>The request had no hold, so its charge is added when the record is written.</summary>
    Always,
}

/// <summary>
/// Writes usage records to Postgres in the background, so a slow or unreachable database never slows
/// a response down.
/// </summary>
/// <remarks>
/// On graceful shutdown the host stops Kestrel first and then this service, which empties the queue
/// before it returns. A crash or SIGKILL loses whatever has not been written yet; the reservations of those requests
/// are then charged at their estimate (<see cref="BudgetLedger.ReapAsync"/>).
///
/// A record and the spend it adds to budgets are written in one transaction, so a retry after a lost commit
/// reply neither inserts the record twice nor counts its cost twice.
/// </remarks>
public sealed class UsageRecorder(IDbContextFactory<MeterDbContext> dbFactory, BudgetLedger ledger, ILogger<UsageRecorder> logger) : BackgroundService
{
    public const int MaxModelLength = 128;
    private const int MaxBatch = 200;
    private const int BacklogWarning = 10_000;

    // Unbounded on purpose: a bounded queue would have to either block responses or drop records.
    // SingleReader is left off because that variant cannot report its Count, which the backlog warning needs.
    private readonly Channel<PendingRecord> _queue = Channel.CreateUnbounded<PendingRecord>();
    private readonly CancellationTokenSource _shutdownDeadline = new();

    public void Record(UsageRecord record, SpendSettlement settlement)
    {
        if (!_queue.Writer.TryWrite(new PendingRecord(record, settlement)))
        {
            ReportLost([new PendingRecord(record, settlement)]);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Not calling base.StopAsync first: it would cancel the loop instead of letting it finish.
        _queue.Writer.TryComplete();
        await using var _ = cancellationToken.Register(_shutdownDeadline.Cancel);
        if (ExecuteTask is { } loop)
        {
            await loop;
        }

        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _shutdownDeadline.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<PendingRecord>(MaxBatch);
        while (await _queue.Reader.WaitToReadAsync(CancellationToken.None))
        {
            while (batch.Count < MaxBatch && _queue.Reader.TryRead(out var record))
            {
                batch.Add(record);
            }

            if (_queue.Reader.Count > BacklogWarning)
            {
                logger.LogWarning("{Count} usage records are waiting to be written", _queue.Reader.Count);
            }

            if (!await WriteWithRetryAsync(batch))
            {
                while (_queue.Reader.TryRead(out var record))
                {
                    batch.Add(record);
                }

                ReportLost(batch);
                return;
            }

            batch.Clear();
        }
    }

    private async Task<bool> WriteWithRetryAsync(List<PendingRecord> batch)
    {
        for (var delay = TimeSpan.FromMilliseconds(250); ; delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 15)))
        {
            try
            {
                await WriteAsync(batch, _shutdownDeadline.Token);
                return true;
            }
            catch (Exception) when (_shutdownDeadline.IsCancellationRequested)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                // The host is being torn down around this service. Retrying cannot work any more.
                return false;
            }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException { IsTransient: false })
            {
                // Postgres understood the rows and refused one. Retrying cannot help, and it must not block the rest.
                await WriteOneByOneAsync(batch);
                return true;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not write {Count} usage records, retrying in {Delay}", batch.Count, delay);
            }

            try
            {
                await Task.Delay(delay, _shutdownDeadline.Token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    private async Task WriteAsync(List<PendingRecord> batch, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // If a commit succeeded but its reply got lost, the retry must not insert the rows again.
        var ids = batch.ConvertAll(r => r.Record.Id);
        var written = await db.UsageRecords.Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToHashSetAsync(cancellationToken);
        var pending = batch.Where(r => !written.Contains(r.Record.Id)).ToList();
        db.UsageRecords.AddRange(pending.Select(r => r.Record));

        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var unsettled = pending.Where(r => r.Settlement != SpendSettlement.Done).ToList();
        var released = await BudgetLedger.ReleaseHoldsAsync(
            connection, (NpgsqlTransaction)transaction.GetDbTransaction(), [.. unsettled.Select(r => r.Record.Id)], cancellationToken);
        var deltas = new List<SpendDelta>();
        foreach (var (record, settlement) in unsettled)
        {
            var held = released.TryGetValue(record.Id, out var hold);
            if (settlement == SpendSettlement.IfHeld && !held)
            {
                continue;
            }

            var owner = new SpendOwner(record.AppId, record.UserId ?? "", record.Feature ?? "");
            deltas.Add(SpendDelta.For(owner, record.StartedAt, record.BudgetChargeUsd - (held && hold.Reaped ? hold.AmountUsd : 0m)));
        }

        await BudgetLedger.AddSpendAsync(connection, (NpgsqlTransaction)transaction.GetDbTransaction(), deltas, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        ledger.Forget(ids);
    }

    private async Task WriteOneByOneAsync(List<PendingRecord> batch)
    {
        foreach (var record in batch)
        {
            try
            {
                await WriteAsync([record], _shutdownDeadline.Token);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Usage record {Id} was refused", record.Record.Id);
                ReportLost([record]);
            }
        }
    }

    /// <summary>The last resort is the log: the records contain no secrets or content and can be re-imported.</summary>
    private void ReportLost(List<PendingRecord> records)
    {
        ledger.Forget(records.Select(r => r.Record.Id));
        logger.LogCritical("{Count} usage records could not be saved", records.Count);
        foreach (var record in records)
        {
            logger.LogCritical("Unsaved usage record: {Record}", JsonSerializer.Serialize(record.Record));
        }
    }

    private readonly record struct PendingRecord(UsageRecord Record, SpendSettlement Settlement);
}
