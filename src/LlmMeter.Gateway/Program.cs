using System.Text.Json.Serialization;
using LlmMeter.Gateway.Alerts;
using LlmMeter.Gateway.Apps;
using LlmMeter.Gateway.Budgets;
using LlmMeter.Gateway.Cluster;
using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Demo;
using LlmMeter.Gateway.Pricing;
using LlmMeter.Gateway.Proxy;
using LlmMeter.Gateway.Reports;
using LlmMeter.Gateway.Security;
using LlmMeter.Gateway.Usage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;

// One pool for EF Core and for the few hot queries written in SQL.
services.AddSingleton(provider => NpgsqlDataSource.Create(provider.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")!));
services.AddDbContextFactory<MeterDbContext>((provider, options) => options
    .UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>())
    .UseSnakeCaseNamingConvention());

services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
services.AddProblemDetails();

services.AddSingleton(TimeProvider.System);
services.AddSingleton(PriceBook.Load(Path.Combine(AppContext.BaseDirectory, "Pricing", "pricing.json")));
services.AddSingleton<OneWriteAtATime>();
services.AddSingleton<AppDirectory>();
services.AddSingleton<BudgetLedger>();

services.AddOptions<ClusterOptions>().Bind(builder.Configuration.GetSection(ClusterOptions.Section)).PostConfigure(options => options.Validate()).ValidateOnStart();
services.AddSingleton<ClusterState>();
services.AddSingleton<ClusterService>();

// Hosted services stop in reverse order: the usage records are written before this instance signs off.
services.AddHostedService(provider => provider.GetRequiredService<ClusterService>());
services.AddSingleton<UsageRecorder>();
services.AddHostedService(provider => provider.GetRequiredService<UsageRecorder>());

services.AddOptions<PricingOptions>().Bind(builder.Configuration.GetSection(PricingOptions.Section));
services.AddOptions<AlertOptions>().Bind(builder.Configuration.GetSection(AlertOptions.Section))
    .PostConfigure<IHostEnvironment>((options, environment) => options.Validate(environment.IsDevelopment())).ValidateOnStart();
services.AddHttpClient(BudgetAlertService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers(); // They would print the webhook URL, which can contain a secret token.
services.AddSingleton<BudgetAlertService>();
services.AddHostedService(provider => provider.GetRequiredService<BudgetAlertService>());

services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("postgres", timeout: TimeSpan.FromSeconds(3));
services.AddProxy(builder.Configuration);

// Long enough for running responses to drain (ProxyOptions.ShutdownDrain) and the usage queue to be written after that.
services.AddOptions<HostOptions>().Configure<IOptions<ProxyOptions>>((host, proxy) =>
    host.ShutdownTimeout = proxy.Value.ShutdownDrain + ProxyOptions.RecordFlushAllowance);

services.AddSingleton<AdminKeyThrottle>();
services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, GatewayKeyAuthentication>(GatewayKeyAuthentication.SchemeName, null)
    .AddScheme<AuthenticationSchemeOptions, AdminKeyAuthentication>(AdminKeyAuthentication.SchemeName, null);
services.AddAuthorizationBuilder()
    .AddPolicy(GatewayKeyAuthentication.SchemeName, policy => policy
        .AddAuthenticationSchemes(GatewayKeyAuthentication.SchemeName)
        .RequireAuthenticatedUser())
    .AddPolicy(AdminKeyAuthentication.SchemeName, policy => policy
        .AddAuthenticationSchemes(AdminKeyAuthentication.SchemeName)
        .RequireAuthenticatedUser());

var app = builder.Build();

AdminKeyAuthentication.EnsureConfigured(app.Configuration, app.Environment);
if (app.Services.GetRequiredService<IOptions<ProxyOptions>>().Value.RejectUnpricedModels == false)
{
    app.Logger.LogWarning("Models without a price are allowed. Their cost is missing from every total and from budgets. Set Proxy:RejectUnpricedModels to true to refuse them.");
}

var pricingOptions = app.Services.GetRequiredService<IOptions<PricingOptions>>().Value;
var today = DateOnly.FromDateTime(app.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
foreach (var (provider, checkedOn) in PriceFreshness.Stale(app.Services.GetRequiredService<PriceBook>().File, today, pricingOptions.MaxAgeDays))
{
    app.Logger.LogWarning(
        "The {Provider} prices were last checked on {CheckedOn}, more than {Days} days ago. Compare Pricing/pricing.json with the provider's page or update LLM Meter.",
        provider, checkedOn, pricingOptions.MaxAgeDays);
}

await LoadStateAsync(app.Services, app.Lifetime.ApplicationStopping);

app.UseExceptionHandler();
app.UseStatusCodePages();

// The built dashboard. Its key is readable by any script on the page, so only the page's own scripts may run.
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = file => file.Context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; font-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'",
});

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// Liveness runs no checks: restarting the gateway would not bring a missing database back.
app.MapHealthChecks("/healthz", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/readyz");

app.MapProxy();

var admin = app.MapGroup("/api").RequireAuthorization(AdminKeyAuthentication.SchemeName).AddEndpointFilter(app.Services.GetRequiredService<OneWriteAtATime>());
admin.MapAppEndpoints();
admin.MapBudgetEndpoints();
admin.MapReportEndpoints();
if (app.Environment.IsDevelopment())
{
    admin.MapDemoHistory();
}

app.Run();

// Everything the proxy keeps in memory is loaded, and this instance has reported to the others, before the first request.
static async Task LoadStateAsync(IServiceProvider provider, CancellationToken cancellationToken)
{
    await using var scope = provider.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<MeterDbContext>();

    await DatabaseMigrator.MigrateAsync(db, provider.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")!, cancellationToken);
    await provider.GetRequiredService<ClusterService>().TickAsync(cancellationToken);
}
