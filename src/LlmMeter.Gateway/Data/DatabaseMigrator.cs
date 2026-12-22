using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace LlmMeter.Gateway.Data;

/// <summary>
/// Creates the database if needed and applies migrations, safely when several gateways start at the same moment.
/// </summary>
/// <remarks>
/// EF Core's own lock is taken only after it has read which migrations are missing, so two instances starting together
/// can both try to apply the same one and one of them fails. A session-level advisory lock around the whole step makes
/// them take turns: the second finds nothing left to do. If the holder dies, Postgres ends its session and releases the
/// lock, and the transaction of the migration it was applying is rolled back.
/// </remarks>
public static class DatabaseMigrator
{
    // An arbitrary constant that only LLM Meter uses for this purpose ("llmmeter" in ASCII).
    private const long MigrationLockKey = 0x6c6c_6d6d_6574_6572;

    public static async Task MigrateAsync(MeterDbContext db, string connectionString, CancellationToken cancellationToken)
    {
        await EnsureDatabaseExistsAsync(connectionString, cancellationToken);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection))
        {
            command.Parameters.AddWithValue("key", MigrationLockKey);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        try
        {
            // On a new database EF Core reads the history table before creating it, and logs that failed query as an
            // error although it then goes on as intended. Creating the table first avoids the misleading line.
            await db.GetService<IHistoryRepository>().CreateIfNotExistsAsync(cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
            unlock.Parameters.AddWithValue("key", MigrationLockKey);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Done here rather than by EF Core, which first tries to connect to the missing database and logs that attempt as
    /// an error, although it then creates the database as intended.
    /// </summary>
    private static async Task EnsureDatabaseExistsAsync(string connectionString, CancellationToken cancellationToken)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        try
        {
            await using var probe = new NpgsqlConnection(connectionString);
            await probe.OpenAsync(cancellationToken);
            return;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidCatalogName && target.Database is not null)
        {
            // Missing: create it below.
        }

        var maintenance = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", Pooling = false };
        await using var connection = new NpgsqlConnection(maintenance.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Identifiers cannot be parameters. Quoting makes any name safe, and the name comes from the configuration.
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{target.Database!.Replace("\"", "\"\"", StringComparison.Ordinal)}\"", connection);
        try
        {
            await create.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.DuplicateDatabase or PostgresErrorCodes.UniqueViolation)
        {
            // Another instance created it a moment ago.
        }
    }
}
