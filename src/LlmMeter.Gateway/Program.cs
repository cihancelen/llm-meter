using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Usage;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContextFactory<MeterDbContext>(options => options
    .UseNpgsql(builder.Configuration.GetConnectionString("Postgres"))
    .UseSnakeCaseNamingConvention());

builder.Services.AddSingleton<UsageRecorder>();
builder.Services.AddHostedService(services => services.GetRequiredService<UsageRecorder>());

var app = builder.Build();

await using (var db = await app.Services.GetRequiredService<IDbContextFactory<MeterDbContext>>().CreateDbContextAsync())
{
    await db.Database.MigrateAsync();
}

app.MapGet("/healthz", () => "ok");

app.Run();
