using System.Net;
using System.Security.Cryptography;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Http;
using LlmMeter.Gateway.Vertex;

namespace LlmMeter.Tests.Vertex;

public class GoogleTokensTests
{
    /// <summary>Runs Google's own library with an invented service account and a fake token endpoint.</summary>
    [Theory]
    [InlineData(3600, 1)]
    [InlineData(1, 2)]
    public async Task Tokens_are_reused_until_they_expire(int lifetimeSeconds, int expectedFetches)
    {
        var endpoint = new FakeTokenEndpoint(lifetimeSeconds);
        using var key = RSA.Create(2048);
        var account = new ServiceAccountCredential(new ServiceAccountCredential.Initializer("test@example.invalid", "https://token.example.invalid")
        {
            Key = key, HttpClientFactory = new FakeFactory(endpoint),
        });
        var source = new GoogleCredentialTokenSource(_ => Task.FromResult(GoogleCredential.FromServiceAccountCredential(account)));

        var first = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        var second = await source.GetTokenAsync(TestContext.Current.CancellationToken);

        Assert.Equal("token-1", first);
        Assert.Equal($"token-{expectedFetches}", second);
    }

    [Fact]
    public async Task A_failed_lookup_is_tried_again()
    {
        var attempts = 0;
        var source = new GoogleCredentialTokenSource(_ => ++attempts == 1
            ? throw new InvalidOperationException("No credentials.")
            : Task.FromResult(GoogleCredential.FromAccessToken("later")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetTokenAsync(TestContext.Current.CancellationToken));
        Assert.Equal("later", await source.GetTokenAsync(TestContext.Current.CancellationToken));
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
    }

    private sealed class FakeTokenEndpoint(int lifetimeSeconds) : HttpMessageHandler
    {
        private int _fetches;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("token.example.invalid", request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"access_token":"token-{{++_fetches}}","expires_in":{{lifetimeSeconds}},"token_type":"Bearer"}"""),
            });
        }
    }
}
