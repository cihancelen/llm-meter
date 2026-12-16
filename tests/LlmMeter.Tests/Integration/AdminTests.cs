using LlmMeter.Gateway.Security;
using System.Net;
using System.Net.Http.Json;
using LlmMeter.Gateway.Apps;

namespace LlmMeter.Tests.Integration;

public sealed class AdminTests(TestEnvironment environment)
{
    [Fact]
    public async Task Only_one_of_many_simultaneous_apps_gets_the_name()
    {
        await using var gateway = environment.StartGateway();

        // Several rounds, because the first requests are spread out by connections that are still being opened.
        for (var round = 0; round < 10; round++)
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
                gateway.Admin.PostAsJsonAsync("/api/apps", new CreateAppRequest($"Storyloom {round}"))));

            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Equal(11, responses.Count(r => r.StatusCode == HttpStatusCode.BadRequest));
        }
    }

    [Fact]
    public async Task Guessing_the_admin_key_locks_the_address_out_even_for_the_right_key()
    {
        await using var gateway = environment.StartGateway();
        using var guesser = gateway.CreateClient();

        for (var i = 0; i < AdminKeyThrottle.MaxFailedAttempts; i++)
        {
            using var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/meta") { Headers = { { "Authorization", $"Bearer wrong-key-{i:00}-guessing" } } };
            Assert.Equal(HttpStatusCode.Unauthorized, (await guesser.SendAsync(wrong)).StatusCode);
        }

        using var locked = await gateway.Admin.GetAsync("/api/meta");

        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Equal(AdminKeyThrottle.Window, locked.Headers.RetryAfter!.Delta);
    }
}
