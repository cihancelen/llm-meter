using System.Text.Json;
using System.Text.RegularExpressions;

namespace LlmMeter.Gateway.Vertex;

public static partial class VertexRequest
{
    /// <summary>
    /// Finds a reference to another project's resource in a request body, such as a context cache or a
    /// search index ("projects/other/locations/..."). Google would open it with the gateway's credentials.
    /// </summary>
    /// <returns>The other project, or null. Prompt text is not searched: there it is only text.</returns>
    public static string? FindForeignProject(ReadOnlySpan<byte> body, string project)
    {
        var reader = new Utf8JsonReader(body);
        while (reader.Read())
        {
            if (reader is { TokenType: JsonTokenType.PropertyName, CurrentDepth: 1 } && IsPrompt(ref reader))
            {
                reader.Skip();
            }
            else if (reader.TokenType == JsonTokenType.String
                && ResourceName().Match(reader.GetString()!) is { Success: true } match
                && match.Groups["project"].Value != project)
            {
                return match.Groups["project"].Value;
            }
        }

        return null;
    }

    // Google accepts both spellings of every field name.
    private static bool IsPrompt(ref Utf8JsonReader reader) =>
        reader.ValueTextEquals("contents"u8) || reader.ValueTextEquals("systemInstruction"u8) || reader.ValueTextEquals("system_instruction"u8);

    [GeneratedRegex(@"^(//[a-z.-]+/)?projects/(?<project>[^/]+)")]
    private static partial Regex ResourceName();
}
