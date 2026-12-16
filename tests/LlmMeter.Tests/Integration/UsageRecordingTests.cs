using System.Net;
using LlmMeter.Gateway.Data;
using LlmMeter.Gateway.Usage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace LlmMeter.Tests.Integration;

public sealed class UsageRecordingTests(TestEnvironment environment)
{
    [Fact]
    public async Task Graceful_shutdown_writes_everything_including_streams_still_running()
    {
        var gateway = environment.StartGateway(configure: b => b.UseSetting("Proxy:ShutdownDrain", "00:00:01"));
        var app = await gateway.CreateAppAsync();
        using var endless = await gateway.SendAsync(new LlmRequest(LlmRequest.Messages, app.Key, Stream: true) { Mock = { ["Scenario"] = "stall" } });
        await Task.WhenAll(Enumerable.Range(0, 100).Select(async _ =>
        {
            using var response = await gateway.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key));
            await response.Content.ReadAsByteArrayAsync();
        }));

        // No waiting here: whatever is still queued has to be written by the shutdown itself.
        await gateway.DisposeAsync();

        var records = await gateway.QueryAsync(q => q);
        Assert.Equal(100, records.Count(r => r.Outcome == RequestOutcome.Completed));
        var interrupted = Assert.Single(records, r => r.Outcome == RequestOutcome.UpstreamInterrupted);
        Assert.Equal(UsageStatus.Estimated, interrupted.UsageStatus);
        Assert.Contains("gateway shut down", interrupted.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_slow_answer_that_is_not_streamed_finishes_during_shutdown_and_is_priced()
    {
        var gateway = environment.StartGateway();
        var app = await gateway.CreateAppAsync();
        // The factory's own clients are disposed with it, so this one stands in for a product.
        using var product = new HttpClient { BaseAddress = gateway.Client.BaseAddress };
        var request = new LlmRequest(LlmRequest.Chat, app.Key) { Mock = { ["Delay-Ms"] = "3000", ["Usage"] = "input=10;output=10" } };
        var slow = product.SendAsync(request.ToMessage());
        await Task.Delay(500);

        var shutdown = gateway.DisposeAsync().AsTask();
        using var response = await slow;
        var body = await response.Content.ReadAsStringAsync();
        await shutdown;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"usage\"", body, StringComparison.Ordinal);
        var record = Assert.Single(await gateway.QueryAsync(q => q));
        Assert.Equal((RequestOutcome.Completed, UsageStatus.Reported), (record.Outcome, record.UsageStatus));
    }

    [Theory]
    [InlineData(null, 325)] // Five minutes of drain, then time for the usage records.
    [InlineData("00:00:10", 35)]
    public async Task The_host_waits_longer_than_the_drain(string? drain, int expectedSeconds)
    {
        await using var gateway = environment.StartGateway(configure: b =>
        {
            if (drain is not null)
            {
                b.UseSetting("Proxy:ShutdownDrain", drain);
            }
        });

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), gateway.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
    }

    [Fact]
    public async Task A_blocked_database_does_not_hold_up_responses()
    {
        await using var gateway = environment.StartGateway();
        var app = await gateway.CreateAppAsync();
        await using var db = await gateway.Services.GetRequiredService<IDbContextFactory<MeterDbContext>>().CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE usage_records IN ACCESS EXCLUSIVE MODE");

        for (var i = 0; i < 20; i++)
        {
            using var response = await gateway.SendAsync(new LlmRequest(LlmRequest.Chat, app.Key)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await transaction.RollbackAsync();
        Assert.Equal(20, (await gateway.WaitForRecordsAsync(q => q, 20)).Count);
    }
}
