using System.Collections.Concurrent;
using LlmMeter.MockUpstream;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LlmMeter.Tests.Integration;

public sealed class SecretLeakTests(TestEnvironment environment)
{
    private const string Prompt = "prompt-text-that-must-stay-private";
    private const string Completion = "This answer is synthetic";

    [Fact]
    public async Task Keys_and_content_never_reach_logs_or_the_database()
    {
        // Everything is logged at the most talkative level, including the framework's own categories.
        var logs = new CollectingLoggerProvider();
        await using var gateway = environment.StartGateway(configure: b => b.ConfigureLogging(logging =>
        {
            logging.AddProvider(logs);
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddFilter<CollectingLoggerProvider>(null, LogLevel.Trace);
        }));
        var app = await gateway.CreateAppAsync();

        foreach (var path in new[] { LlmRequest.Chat, LlmRequest.Responses, LlmRequest.Messages, LlmRequest.Zai, LlmRequest.GeminiStream })
        {
            foreach (var scenario in new[] { "ok", "error-500", "cut", "stream-error", "drop" })
            {
                using var response = await gateway.SendAsync(new LlmRequest(path, app.Key, Stream: true)
                {
                    Prompt = Prompt, Mock = { ["Scenario"] = scenario },
                });
                try
                {
                    await response.Content.ReadAsByteArrayAsync();
                }
                catch (HttpRequestException)
                {
                    // Expected for the scenarios that break the connection.
                }

                await gateway.WaitForRecordAsync(response);
            }
        }

        using var refused = await gateway.SendAsync(new LlmRequest(LlmRequest.Chat, "llmm_wrong-key-value"));
        var output = string.Join('\n', logs.Messages);

        Assert.Contains("chat/completions", output, StringComparison.Ordinal); // Proves that the logs were captured at all.
        string[] secrets = [MockRequest.ApiKey, app.Key, "llmm_wrong-key-value", GatewayHost.AdminKey, Prompt, Completion];
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, output, StringComparison.Ordinal));
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, DumpDatabase(gateway), StringComparison.Ordinal));
    }

    private static string DumpDatabase(GatewayHost gateway)
    {
        using var db = gateway.Services.GetRequiredService<IDbContextFactory<LlmMeter.Gateway.Data.MeterDbContext>>().CreateDbContext();
        string[] rows =
        [
            .. db.Database.SqlQuery<string>($"SELECT row_to_json(r)::text AS \"Value\" FROM usage_records r"),
            .. db.Database.SqlQuery<string>($"SELECT row_to_json(a)::text AS \"Value\" FROM apps a"),
        ];
        Assert.NotEmpty(rows);
        return string.Join('\n', rows);
    }

    private sealed class CollectingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(Messages);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                messages.Enqueue(formatter(state, exception) + exception);
        }
    }
}
