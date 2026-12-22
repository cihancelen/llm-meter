using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Usage;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace LlmMeter.Gateway.Budgets;

public sealed record CreateBudgetRequest(Guid AppId, BudgetScope Scope, string? Subject, BudgetPeriod Period, decimal LimitUsd);

public sealed record UpdateBudgetRequest(decimal LimitUsd);

/// <param name="TopSpenders">The subjects closest to the limit. One entry unless the budget is for "each" user or feature.</param>
/// <param name="SubjectsOverLimit">How many subjects are blocked right now.</param>
public sealed record BudgetStatusResponse(
    Guid Id, Guid AppId, BudgetScope Scope, string? Subject, BudgetPeriod Period, decimal LimitUsd,
    DateTimeOffset ResetsAt, int SubjectsOverLimit, IReadOnlyList<SubjectSpend> TopSpenders);

public static class BudgetEndpoints
{
    private const int TopSpenderCount = 5;

    public static void MapBudgetEndpoints(this IEndpointRouteBuilder admin)
    {
        var budgets = admin.MapGroup("/budgets");
        budgets.MapGet("/", ListAsync);
        budgets.MapPost("/", CreateAsync);
        budgets.MapPut("/{id:guid}", UpdateAsync);
        budgets.MapDelete("/{id:guid}", DeleteAsync);
    }

    private static async Task<IReadOnlyList<BudgetStatusResponse>> ListAsync(
        MeterDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var budgets = await db.Budgets.AsNoTracking().OrderBy(b => b.Id).ToListAsync(cancellationToken);
        var statuses = new List<BudgetStatusResponse>(budgets.Count);
        foreach (var budget in budgets)
        {
            statuses.Add(await ToStatusAsync(budget, db, clock, cancellationToken));
        }

        return statuses;
    }

    private static async Task<Results<Ok<BudgetStatusResponse>, ValidationProblem>> CreateAsync(
        CreateBudgetRequest request, MeterDbContext db, BudgetLedger ledger, TimeProvider clock, CancellationToken cancellationToken)
    {
        var subject = string.IsNullOrWhiteSpace(request.Subject) ? null : request.Subject.Trim();
        if (ValidateLimit(request.LimitUsd) is { } limitProblem)
        {
            return limitProblem;
        }

        if (subject?.Length > Attribution.MaxLength)
        {
            return Problem("subject", $"Use at most {Attribution.MaxLength} characters.");
        }

        if (subject is not null && request.Scope == BudgetScope.App)
        {
            return Problem("subject", "An app budget covers the whole app and takes no user or feature.");
        }

        if (!await db.Apps.AnyAsync(a => a.Id == request.AppId, cancellationToken))
        {
            return Problem("appId", "This app does not exist.");
        }

        if (await db.Budgets.AnyAsync(
            b => b.AppId == request.AppId && b.Scope == request.Scope && b.Subject == subject && b.Period == request.Period, cancellationToken))
        {
            return Problem("scope", "This budget already exists. Edit its limit instead.");
        }

        var budget = new Budget
        {
            AppId = request.AppId, Scope = request.Scope, Subject = subject, Period = request.Period, LimitUsd = request.LimitUsd,
        };
        db.Budgets.Add(budget);
        await db.SaveChangesAsync(cancellationToken);
        await ledger.ReloadBudgetsAsync(cancellationToken);
        return TypedResults.Ok(await ToStatusAsync(budget, db, clock, cancellationToken));
    }

    private static async Task<Results<Ok<BudgetStatusResponse>, NotFound, ValidationProblem>> UpdateAsync(
        Guid id, UpdateBudgetRequest request, MeterDbContext db, BudgetLedger ledger, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (ValidateLimit(request.LimitUsd) is { } problem)
        {
            return problem;
        }

        if (await db.Budgets.FindAsync([id], cancellationToken) is not { } budget)
        {
            return TypedResults.NotFound();
        }

        budget.LimitUsd = request.LimitUsd;
        await db.SaveChangesAsync(cancellationToken);
        await ledger.ReloadBudgetsAsync(cancellationToken);
        return TypedResults.Ok(await ToStatusAsync(budget, db, clock, cancellationToken));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteAsync(
        Guid id, MeterDbContext db, BudgetLedger ledger, CancellationToken cancellationToken)
    {
        if (await db.Budgets.Where(b => b.Id == id).ExecuteDeleteAsync(cancellationToken) == 0)
        {
            return TypedResults.NotFound();
        }

        await ledger.ReloadBudgetsAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    // Zero is allowed: it blocks the subject completely.
    private static ValidationProblem? ValidateLimit(decimal limit) =>
        limit is < 0 or > 1_000_000 ? Problem("limitUsd", "Choose a limit between 0 and 1,000,000 USD.") : null;

    private static ValidationProblem Problem(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private static async Task<BudgetStatusResponse> ToStatusAsync(Budget budget, MeterDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var spend = await BudgetLedger.SpendUnderAsync(db, budget, now, cancellationToken);
        return new BudgetStatusResponse(
            budget.Id, budget.AppId, budget.Scope, budget.Subject, budget.Period, budget.LimitUsd, budget.Period.ResetsAt(now),
            spend.Count(s => s.SpentUsd >= budget.LimitUsd), [.. spend.Take(TopSpenderCount)]);
    }
}
