using LlmMeter.Gateway.Alerts;

namespace LlmMeter.Tests.Alerts;

public class AlertOptionsTests
{
    [Theory]
    [InlineData("https://hooks.example.com/abc", false, true)]
    [InlineData("http://hooks.example.com/abc", false, false)] // The body names users and spend; it is not sent in the clear.
    [InlineData("http://localhost:9000/hook", true, true)]
    [InlineData("file:///etc/passwd", true, false)]
    public void Only_https_webhooks_are_accepted_outside_development(string url, bool development, bool accepted)
    {
        var options = new AlertOptions { WebhookUrl = new Uri(url) };

        var exception = Record.Exception(() => options.Validate(development));

        Assert.Equal(accepted, exception is null);
    }

    [Fact]
    public void Thresholds_default_to_80_and_100_percent()
    {
        var options = new AlertOptions();

        options.Validate(isDevelopment: false);

        Assert.Equal([80, 100], options.Thresholds);
        Assert.False(options.IsEnabled);
    }
}
