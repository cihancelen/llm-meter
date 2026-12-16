using LlmMeter.Gateway.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace LlmMeter.Gateway.Apps;

public sealed record AppResponse(
    Guid Id, string Name, string KeyPrefix, bool InjectStreamUsage, bool IsDemo, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);

/// <summary>The only response that ever contains a key in clear text.</summary>
public sealed record AppWithKeyResponse(AppResponse App, string Key);

public sealed record CreateAppRequest(string? Name, bool IsDemo = false, bool InjectStreamUsage = true);

public sealed record UpdateAppRequest(string? Name, bool InjectStreamUsage);

public static class AppEndpoints
{
    private const int MaxNameLength = 80;

    public static void MapAppEndpoints(this IEndpointRouteBuilder admin)
    {
        var apps = admin.MapGroup("/apps");
        apps.MapGet("/", ListAsync);
        apps.MapPost("/", CreateAsync);
        apps.MapPut("/{id:guid}", UpdateAsync);
        apps.MapPost("/{id:guid}/rotate-key", RotateKeyAsync);
        apps.MapPost("/{id:guid}/revoke", RevokeAsync);
    }

    private static async Task<IReadOnlyList<AppResponse>> ListAsync(MeterDbContext db, CancellationToken cancellationToken)
    {
        var apps = await db.Apps.AsNoTracking().OrderBy(a => a.CreatedAt).ToListAsync(cancellationToken);
        return apps.ConvertAll(ToResponse);
    }

    private static async Task<Results<Ok<AppWithKeyResponse>, ValidationProblem>> CreateAsync(
        CreateAppRequest request, MeterDbContext db, AppDirectory directory, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await ValidateNameAsync(db, request.Name, exceptId: null, cancellationToken) is { } problem)
        {
            return problem;
        }

        var key = ApiKeys.Generate();
        var app = new ClientApp
        {
            Name = request.Name!.Trim(),
            KeyHash = ApiKeys.Hash(key),
            KeyPrefix = ApiKeys.VisiblePrefix(key),
            InjectStreamUsage = request.InjectStreamUsage,
            IsDemo = request.IsDemo,
            CreatedAt = clock.GetUtcNow(),
        };
        db.Apps.Add(app);
        await db.SaveChangesAsync(cancellationToken);
        await directory.ReloadAsync(cancellationToken);
        return TypedResults.Ok(new AppWithKeyResponse(ToResponse(app), key));
    }

    private static async Task<Results<Ok<AppResponse>, NotFound, ValidationProblem>> UpdateAsync(
        Guid id, UpdateAppRequest request, MeterDbContext db, AppDirectory directory, CancellationToken cancellationToken)
    {
        if (await db.Apps.FindAsync([id], cancellationToken) is not { } app)
        {
            return TypedResults.NotFound();
        }

        if (await ValidateNameAsync(db, request.Name, id, cancellationToken) is { } problem)
        {
            return problem;
        }

        app.Name = request.Name!.Trim();
        app.InjectStreamUsage = request.InjectStreamUsage;
        await db.SaveChangesAsync(cancellationToken);
        await directory.ReloadAsync(cancellationToken);
        return TypedResults.Ok(ToResponse(app));
    }

    private static async Task<Results<Ok<AppWithKeyResponse>, NotFound>> RotateKeyAsync(
        Guid id, MeterDbContext db, AppDirectory directory, CancellationToken cancellationToken)
    {
        if (await db.Apps.FindAsync([id], cancellationToken) is not { } app)
        {
            return TypedResults.NotFound();
        }

        var key = ApiKeys.Generate();
        (app.KeyHash, app.KeyPrefix, app.RevokedAt) = (ApiKeys.Hash(key), ApiKeys.VisiblePrefix(key), null);
        await db.SaveChangesAsync(cancellationToken);
        await directory.ReloadAsync(cancellationToken);
        return TypedResults.Ok(new AppWithKeyResponse(ToResponse(app), key));
    }

    private static async Task<Results<Ok<AppResponse>, NotFound>> RevokeAsync(
        Guid id, MeterDbContext db, AppDirectory directory, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await db.Apps.FindAsync([id], cancellationToken) is not { } app)
        {
            return TypedResults.NotFound();
        }

        app.RevokedAt ??= clock.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        await directory.ReloadAsync(cancellationToken);
        return TypedResults.Ok(ToResponse(app));
    }

    private static async Task<ValidationProblem?> ValidateNameAsync(
        MeterDbContext db, string? name, Guid? exceptId, CancellationToken cancellationToken)
    {
        name = name?.Trim();
        var error = name switch
        {
            null or "" => "Give the app a name.",
            { Length: > MaxNameLength } => $"Use at most {MaxNameLength} characters.",
            _ when await db.Apps.AnyAsync(a => a.Name == name && a.Id != exceptId, cancellationToken) => "Another app already has this name.",
            _ => null,
        };
        return error is null ? null : TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["name"] = [error] });
    }

    private static AppResponse ToResponse(ClientApp app) =>
        new(app.Id, app.Name, app.KeyPrefix, app.InjectStreamUsage, app.IsDemo, app.CreatedAt, app.RevokedAt);
}
