using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LlmMeter.Tests.Integration;

public sealed class MigrationTests(TestEnvironment environment)
{
    [Fact]
    public async Task Upgrading_carries_this_months_spend_into_the_shared_counters()
    {
        var database = $"test_{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<MeterDbContext>().UseNpgsql(environment.ConnectionString(database)).UseSnakeCaseNamingConvention().Options;
        await using var db = new MeterDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("BudgetAlerts");

        var app = Guid.NewGuid();
        var today = DateTimeOffset.UtcNow;
        var lastMonth = today.AddMonths(-1);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO apps (id, name, key_hash, key_prefix, inject_stream_usage, is_demo, created_at) VALUES ({app}, 'old', '\x00', 'k', true, false, {today});
            INSERT INTO usage_records (id, app_id, user_id, feature, provider, endpoint, requested_model, streamed, started_at, duration_ms, status_code,
                outcome, usage_status, pricing_status, budget_charge_usd)
            VALUES
                ({Guid.NewGuid()}, {app}, 'ada', 'chat', 'OpenAI', 'chat.completions', 'm', false, {today}, 1, 200, 'Completed', 'Reported', 'Priced', 0.25),
                ({Guid.NewGuid()}, {app}, NULL, 'chat', 'OpenAI', 'chat.completions', 'm', false, {today}, 1, 200, 'Completed', 'Reported', 'Priced', 0.5),
                ({Guid.NewGuid()}, {app}, 'ada', 'chat', 'OpenAI', 'chat.completions', 'm', false, {lastMonth}, 1, 200, 'Completed', 'Reported', 'Priced', 9);
            """);

        await migrator.MigrateAsync();

        var counters = await db.SpendCounters.Where(c => c.AppId == app && c.Period == BudgetPeriod.Monthly)
            .ToDictionaryAsync(c => (c.Scope, c.Subject), c => c.SpentUsd);
        Assert.Equal(0.75m, counters[(BudgetScope.App, "")]);
        Assert.Equal(0.75m, counters[(BudgetScope.Feature, "chat")]);
        Assert.Equal(0.25m, counters[(BudgetScope.User, "ada")]);
        Assert.Equal(0.5m, counters[(BudgetScope.User, "")]);
        await environment.DropDatabaseAsync(database);
    }
}
