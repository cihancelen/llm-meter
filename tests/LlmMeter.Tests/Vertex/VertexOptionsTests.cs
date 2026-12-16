using LlmMeter.Gateway.Vertex;

namespace LlmMeter.Tests.Vertex;

public class VertexOptionsTests
{
    [Theory]
    [InlineData("global", "https://aiplatform.googleapis.com/")]
    [InlineData("eu", "https://aiplatform.eu.rep.googleapis.com/")]
    [InlineData("europe-west1", "https://europe-west1-aiplatform.googleapis.com/")]
    public void The_location_decides_the_host(string location, string expected)
    {
        var options = new VertexOptions { Project = "my-project", Location = location };
        options.Validate();

        Assert.Equal(expected, options.Endpoint.AbsoluteUri);
    }

    [Theory]
    [InlineData("my-project", "evil.example/#", null, null)]
    [InlineData("my/project", "global", null, null)]
    [InlineData("my-project", "global", "http://aiplatform.googleapis.com", null)] // A token over plain HTTP.
    [InlineData("my-project", "global", "https://aiplatform.googleapis.com", "mock-token")]
    [InlineData("my-project", "global", "https://googleapis.com.example", null)] // Real credentials for another host.
    [InlineData("my-project", "global", "http://localhost:5143/google", null)]
    public void Settings_that_could_leak_a_token_stop_the_gateway(string project, string location, string? baseUrl, string? mockToken)
    {
        var options = new VertexOptions { Project = project, Location = location, BaseUrl = baseUrl is null ? null : new Uri(baseUrl), MockAccessToken = mockToken };

        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void Nothing_is_checked_while_gemini_is_off() => new VertexOptions { BaseUrl = new Uri("http://localhost") }.Validate();
}
