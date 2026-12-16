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
}
