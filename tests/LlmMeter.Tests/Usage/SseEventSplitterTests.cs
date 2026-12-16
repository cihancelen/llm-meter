using System.Text;
using LlmMeter.Gateway.Usage;

namespace LlmMeter.Tests.Usage;

public class SseEventSplitterTests
{
    private static List<string> Split(params IEnumerable<byte[]> chunks)
    {
        var events = new List<string>();
        var splitter = new SseEventSplitter(data => events.Add(Encoding.UTF8.GetString(data.Span)));
        foreach (var chunk in chunks)
        {
            splitter.Push(chunk);
        }

        splitter.Complete();
        return events;
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void Finds_the_same_events_wherever_the_stream_is_cut(string newLine)
    {
        // The two-byte "ş" and the emoji make sure cuts inside a character are covered too.
        var stream = Encoding.UTF8.GetBytes(
            "event: a\ndata: {\"t\":\"işte 🚀\"}\n\n: comment\n\ndata: one\ndata:two\n\ndata: [DONE]\n\n".ReplaceLineEndings(newLine));
        string[] expected = ["{\"t\":\"işte 🚀\"}", "one\ntwo", "[DONE]"];

        for (var cut = 0; cut <= stream.Length; cut++)
        {
            Assert.Equal(expected, Split(stream[..cut], stream[cut..]));
        }

        Assert.Equal(expected, Split(stream.Select(b => new[] { b })));
    }

    [Fact]
    public void Reads_a_last_event_that_is_missing_its_blank_line() =>
        Assert.Equal(["tail"], Split("data: tail"u8.ToArray()));

    [Fact]
    public void Gives_up_on_an_event_that_is_too_large_instead_of_growing_forever()
    {
        var splitter = new SseEventSplitter(_ => Assert.Fail("Nothing should be dispatched."), maxEventBytes: 16);

        splitter.Push("data: 0123456789abcdef\n\n"u8);

        Assert.True(splitter.Overflowed);
    }
}
