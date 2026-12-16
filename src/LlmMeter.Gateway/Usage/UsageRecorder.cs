using System.Text.Json;
using System.Threading.Channels;
using LlmMeter.Gateway.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Writes usage records to Postgres in the background, so a slow or unreachable database never slows
/// a response down.
/// </summary>
/// <remarks>
/// On graceful shutdown the host stops Kestrel first and then this service, which empties the queue
/// before it returns. A crash or SIGKILL loses whatever has not been written yet.
/// </remarks>
public sealed class UsageRecorder(IDbContextFactory<MeterDbContext> dbFactory, ILogger<UsageRecorder> logger) : BackgroundService
{
    public const int MaxModelLength = 128;
    private const int MaxBatch = 200;
    private const int BacklogWarning = 10_000;

    // Unbounded on purpose: a bounded queue would have to either block responses or drop records.
    // SingleReader is left off because that variant cannot report its Count, which the backlog warning needs.
    private readonly Channel<UsageRecord> _queue = Channel.CreateUnbounded<UsageRecord>();
    private readonly CancellationTokenSource _shutdownDeadline = new();

    public void Record(UsageRecord record)
    {
        if (!_queue.Writer.TryWrite(record))
        {
            ReportLost([record]);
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
        var batch = new List<UsageRecord>(MaxBatch);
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

    private async Task<bool> WriteWithRetryAsync(List<UsageRecord> batch)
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

    private async Task WriteAsync(List<UsageRecord> batch, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        // If a commit succeeded but its reply got lost, the retry must not insert the rows again.
        var ids = batch.ConvertAll(r => r.Id);
        var written = await db.UsageRecords.Where(r => ids.Contains(r.Id)).Select(r => r.Id).ToHashSetAsync(cancellationToken);
        db.UsageRecords.AddRange(batch.Where(r => !written.Contains(r.Id)));
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task WriteOneByOneAsync(List<UsageRecord> batch)
    {
        foreach (var record in batch)
        {
            try
            {
                await WriteAsync([record], _shutdownDeadline.Token);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Usage record {Id} was refused", record.Id);
                ReportLost([record]);
            }
        }
    }

    /// <summary>The last resort is the log: the records contain no secrets or content and can be re-imported.</summary>
    private void ReportLost(List<UsageRecord> records)
    {
        logger.LogCritical("{Count} usage records could not be saved", records.Count);
        foreach (var record in records)
        {
            logger.LogCritical("Unsaved usage record: {Record}", JsonSerializer.Serialize(record));
        }
    }
}
