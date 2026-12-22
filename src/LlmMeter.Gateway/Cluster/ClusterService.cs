using System.Diagnostics;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Budgets;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LlmMeter.Gateway.Cluster;

/// <summary>
/// Lets the gateways that share one database work as one. At every tick an instance reports that it is alive, counts
/// the others, renews or takes the lease for the jobs that must run once, and reloads apps and budgets if any instance
/// changed them. The leader then charges the reservations of instances that disappeared.
/// </summary>
/// <remarks>
/// The lease is a row with an expiry rather than an advisory lock: a lock lives as long as its connection, and a
/// leader cut off by the network keeps it until Postgres notices the dead connection, which can take hours. A lease
/// ends after <see cref="ClusterOptions.InstanceTimeout"/> whatever happened to its holder.
/// </remarks>
public sealed class ClusterService(
    NpgsqlDataSource database,
    ClusterState state,
    AppDirectory directory,
    BudgetLedger ledger,
    IOptions<ClusterOptions> options,
    TimeProvider clock,
    ILogger<ClusterService> logger) : BackgroundService
{
    public const string JobsLease = "jobs";
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private long? _configVersion;
    private DateTimeOffset _lastPruned = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.SyncInterval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException or ObjectDisposedException)
            {
                // Leadership runs out on its own once the lease is no longer renewed.
                logger.LogWarning("Could not reach Postgres to sync with other instances: {Error}", exception.Message);
            }
        }
    }

    /// <summary>One round of reporting, syncing and leading. Run once at startup before requests are accepted.</summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        var timeout = options.Value.InstanceTimeout;
        var sentAt = Stopwatch.GetTimestamp();
        await using var batch = database.CreateBatch();
        batch.BatchCommands.Add(Command(
            "INSERT INTO gateway_instances (id, started_at, seen_at) VALUES ($1, now(), now()) ON CONFLICT (id) DO UPDATE SET seen_at = now()",
            state.InstanceId));
        batch.BatchCommands.Add(Command("SELECT count(*)::int FROM gateway_instances WHERE seen_at > now() - $1", timeout));
        batch.BatchCommands.Add(Command(
            """
            INSERT INTO cluster_leases (name, holder, expires_at) VALUES ($1, $2, now() + $3)
            ON CONFLICT (name) DO UPDATE SET holder = excluded.holder, expires_at = excluded.expires_at
            WHERE cluster_leases.holder = excluded.holder OR cluster_leases.expires_at < now()
            RETURNING holder
            """,
            JobsLease, state.InstanceId, timeout));
        batch.BatchCommands.Add(Command("SELECT version FROM config_versions WHERE id = 1"));

        int live;
        bool leads;
        long version;
        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            live = reader.GetInt32(0);
            await reader.NextResultAsync(cancellationToken);
            leads = await reader.ReadAsync(cancellationToken);
            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            version = reader.GetInt64(0);
        }

        // Valid for less than the lease, so this instance has stopped acting before anyone else may take over.
        state.Update(live, leads, sentAt, timeout - options.Value.SyncInterval);

        if (version != _configVersion)
        {
            await directory.ReloadAsync(cancellationToken);
            await ledger.ReloadBudgetsAsync(cancellationToken);
            _configVersion = version;
        }

        if (state.IsLeader)
        {
            await ledger.ReapAsync(timeout, cancellationToken);
            if (clock.GetUtcNow() - _lastPruned > PruneInterval)
            {
                await ledger.PruneAsync(cancellationToken);
                await using var command = database.CreateCommand("DELETE FROM admin_key_failures WHERE window_started_at < now() - interval '1 day'");
                await command.ExecuteNonQueryAsync(cancellationToken);
                _lastPruned = clock.GetUtcNow();
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        state.StepDown();
        try
        {
            // Handing over at once instead of after the timeout. Unsettled reservations are charged by the next leader.
            await using var batch = database.CreateBatch();
            batch.BatchCommands.Add(Command("DELETE FROM cluster_leases WHERE name = $1 AND holder = $2", JobsLease, state.InstanceId));
            batch.BatchCommands.Add(Command("DELETE FROM gateway_instances WHERE id = $1", state.InstanceId));
            await batch.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException or ObjectDisposedException)
        {
            logger.LogWarning("Could not sign off from the other instances; they take over after {Timeout}", options.Value.InstanceTimeout);
        }
    }

    private static NpgsqlBatchCommand Command(string sql, params object[] values)
    {
        var command = new NpgsqlBatchCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }
}
