using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Usage;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace LlmMeter.Gateway.Demo;

public sealed record DemoCall(
    DateTimeOffset StartedAt, string User, string Feature, Provider Provider, string Model,
    long InputTokens, long CachedInputTokens, long OutputTokens, int DurationMs);

/// <summary>
/// Accepts invented past requests so the dashboard has something to show. Mapped in development only,
/// and only for apps that were created as demo apps and are labelled as such everywhere.
/// </summary>
public static class DemoHistoryEndpoint
{
    public static void MapDemoHistory(this IEndpointRouteBuilder admin) => admin.MapPost("/demo/{appId:guid}/history", ImportAsync);

    private static async Task<Results<Ok<int>, NotFound>> ImportAsync(
        Guid appId, IReadOnlyList<DemoCall> calls, MeterDbContext db, PriceBook prices, CancellationToken cancellationToken)
    {
        if (await db.Apps.FindAsync([appId], cancellationToken) is not { IsDemo: true })
        {
            return TypedResults.NotFound();
        }

        var spend = new List<SpendDelta>(calls.Count);
        foreach (var call in calls)
        {
            var tokens = new TokenCounts(Input: call.InputTokens, CachedInput: call.CachedInputTokens, Output: call.OutputTokens);
            var usage = new ProviderUsage([new ModelCall(call.Model, tokens)]);
            if (call.Provider == Provider.Perplexity)
            {
                // Agent API runs at the "low" effort level search a few times.
                usage = usage with { IsRunTotal = true, Effort = "low", ToolCalls = new Dictionary<string, ToolUse> { [AgentEffort.SearchTool] = new(1 + (call.OutputTokens % 3)) } };
            }

            var quote = prices.Quote(call.Provider, usage, call.StartedAt);
            db.UsageRecords.Add(new UsageRecord
            {
                Id = Guid.CreateVersion7(call.StartedAt),
                AppId = appId,
                UserId = call.User,
                Feature = call.Feature,
                Provider = call.Provider,
                Endpoint = call.Provider switch
                {
                    Provider.Anthropic => "messages",
                    Provider.Google => "generateContent",
                    Provider.Perplexity => "agent",
                    _ when call.Model.StartsWith("text-embedding-", StringComparison.Ordinal) => "embeddings",
                    _ => "chat.completions",
                },
                RequestedModel = call.Model,
                ServedModel = call.Model,
                Streamed = call.Provider != Provider.Perplexity, // As the demo traffic sends them.
                StartedAt = call.StartedAt,
                DurationMs = call.DurationMs,
                StatusCode = StatusCodes.Status200OK,
                Outcome = RequestOutcome.Completed,
                UsageStatus = UsageStatus.Reported,
                InputTokens = tokens.Input,
                CachedInputTokens = tokens.CachedInput,
                CacheWriteTokens = 0,
                OutputTokens = tokens.Output,
                ReasoningTokens = 0,
                PricingStatus = quote.Status,
                CostUsd = quote.CostUsd,
                BudgetChargeUsd = quote.CostUsd ?? 0m,
                PriceSnapshot = quote.Snapshot,
                Note = "Invented demo record, never sent to a provider.",
            });
            spend.Add(SpendDelta.For(new SpendOwner(appId, call.User, call.Feature), call.StartedAt, quote.CostUsd ?? 0m));
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await BudgetLedger.AddSpendAsync(
            (NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction(), spend, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(calls.Count);
    }
}
