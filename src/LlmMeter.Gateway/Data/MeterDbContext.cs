using System.Text.Json;
using System.Text.Json.Serialization;
using LlmMeter.Gateway.Alerts;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using Microsoft.EntityFrameworkCore;

namespace LlmMeter.Gateway.Data;

public sealed class MeterDbContext(DbContextOptions<MeterDbContext> options) : DbContext(options)
{
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public DbSet<ClientApp> Apps => Set<ClientApp>();

    public DbSet<Budget> Budgets => Set<Budget>();

    public DbSet<UsageRecord> UsageRecords => Set<UsageRecord>();

    public DbSet<BudgetAlert> BudgetAlerts => Set<BudgetAlert>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<Provider>().HaveConversion<string>().HaveMaxLength(16);
        configurationBuilder.Properties<RequestOutcome>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<UsageStatus>().HaveConversion<string>().HaveMaxLength(16);
        configurationBuilder.Properties<PricingStatus>().HaveConversion<string>().HaveMaxLength(16);
        configurationBuilder.Properties<BudgetScope>().HaveConversion<string>().HaveMaxLength(16);
        configurationBuilder.Properties<BudgetPeriod>().HaveConversion<string>().HaveMaxLength(16);

        // A single token can cost 0.0000001 USD, and discounts and multipliers divide that further.
        configurationBuilder.Properties<decimal>().HavePrecision(20, 12);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ClientApp>(app =>
        {
            app.Property(a => a.Name).HasMaxLength(80);
            app.Property(a => a.KeyPrefix).HasMaxLength(16);
            app.HasIndex(a => a.Name).IsUnique();
            app.HasIndex(a => a.KeyHash).IsUnique();
        });

        modelBuilder.Entity<Budget>(budget =>
        {
            budget.Property(b => b.Subject).HasMaxLength(Attribution.MaxLength);
            budget.HasOne<ClientApp>().WithMany().HasForeignKey(b => b.AppId);

            // Nulls count as equal here, so there can be only one "each user" budget per period.
            budget.HasIndex(b => new { b.AppId, b.Scope, b.Subject, b.Period }).IsUnique().AreNullsDistinct(false);
        });

        modelBuilder.Entity<BudgetAlert>(alert =>
        {
            alert.Property(a => a.Id).ValueGeneratedNever();
            alert.Property(a => a.Subject).HasMaxLength(Attribution.MaxLength);
            alert.HasOne<Budget>().WithMany().HasForeignKey(a => a.BudgetId).OnDelete(DeleteBehavior.Cascade);
            alert.HasIndex(a => new { a.BudgetId, a.Subject, a.PeriodStart, a.ThresholdPercent }).IsUnique();
        });

        modelBuilder.Entity<UsageRecord>(record =>
        {
            record.Property(r => r.Id).ValueGeneratedNever();
            record.Property(r => r.UserId).HasMaxLength(Attribution.MaxLength);
            record.Property(r => r.Feature).HasMaxLength(Attribution.MaxLength);
            record.Property(r => r.Endpoint).HasMaxLength(32);
            record.Property(r => r.RequestedModel).HasMaxLength(UsageRecorder.MaxModelLength);
            record.Property(r => r.ServedModel).HasMaxLength(UsageRecorder.MaxModelLength);
            record.Property(r => r.PriceSnapshot).HasColumnType("jsonb").HasConversion(
                value => JsonSerializer.Serialize(value, SnapshotJson),
                json => JsonSerializer.Deserialize<PriceSnapshot>(json, SnapshotJson));
            
            // Apps are revoked, not deleted. The database refuses to let a delete take spend history along.
            record.HasOne<ClientApp>().WithMany().HasForeignKey(r => r.AppId).OnDelete(DeleteBehavior.Restrict);
            record.HasIndex(r => r.StartedAt);
            record.HasIndex(r => new { r.AppId, r.StartedAt });
        });
    }
}
