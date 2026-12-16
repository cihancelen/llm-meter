using System.Text.Json.Serialization;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Security;
using LlmMeter.Gateway.Usage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;

services.AddDbContextFactory<MeterDbContext>((provider, options) => options
    .UseNpgsql(provider.GetRequiredService<IConfiguration>().GetConnectionString("Postgres"))
    .UseSnakeCaseNamingConvention());

services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
services.AddProblemDetails();

services.AddSingleton(TimeProvider.System);
services.AddSingleton<AppDirectory>();
services.AddSingleton<BudgetLedger>();
services.AddSingleton<UsageRecorder>();
services.AddHostedService(provider => provider.GetRequiredService<UsageRecorder>());

services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, AdminKeyAuthentication>(AdminKeyAuthentication.SchemeName, null);
services.AddAuthorizationBuilder()
    .AddPolicy(AdminKeyAuthentication.SchemeName, policy => policy
        .AddAuthenticationSchemes(AdminKeyAuthentication.SchemeName)
        .RequireAuthenticatedUser());

var app = builder.Build();

AdminKeyAuthentication.EnsureConfigured(app.Configuration, app.Environment);
await LoadStateAsync(app.Services, app.Lifetime.ApplicationStopping);

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", () => "ok");

var admin = app.MapGroup("/api").RequireAuthorization(AdminKeyAuthentication.SchemeName);
admin.MapAppEndpoints();
admin.MapBudgetEndpoints();

app.Run();

// The proxy answers from memory, so everything it needs is loaded before the first request is accepted.
static async Task LoadStateAsync(IServiceProvider provider, CancellationToken cancellationToken)
{
    await using var scope = provider.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<MeterDbContext>();
    var ledger = provider.GetRequiredService<BudgetLedger>();

    await db.Database.MigrateAsync(cancellationToken);
    await provider.GetRequiredService<AppDirectory>().ReloadAsync(cancellationToken);
    await ledger.ReloadBudgetsAsync(db, cancellationToken);
    await ledger.LoadSpendAsync(db, provider.GetRequiredService<TimeProvider>().GetUtcNow(), cancellationToken);
}
