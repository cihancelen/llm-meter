using System.Text.Json;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Embeddings. A full batch of vectors can be tens of megabytes with the usage at the very end, so
/// this reader walks through the JSON as it passes by instead of collecting it first.
/// </summary>
/// <see href="https://developers.openai.com/api/reference/resources/embeddings/methods/create"/>
public sealed class EmbeddingsUsageReader : UsageReader
{
    // One base64 vector is about 16 KB. Anything far bigger is not an embeddings response.
    private const int MaxTokenBytes = 1024 * 1024;

    private JsonReaderState _state;
    private byte[] _unread = [];
    private string? _rootProperty;
    private string? _property;
    private long? _promptTokens;
    private bool _gaveUp;

    public override void PushBody(ReadOnlySpan<byte> chunk)
    {
        if (_gaveUp)
        {
            return;
        }

        // A JSON token can be split between two chunks, so what was not consumed is read again with the next one.
        byte[] data = [.. _unread, .. chunk];
        var reader = new Utf8JsonReader(data, isFinalBlock: false, _state);
        try
        {
            while (reader.Read())
            {
                Visit(ref reader);
            }
        }
        catch (JsonException)
        {
            _gaveUp = true;
            return;
        }

        _state = reader.CurrentState;
        _unread = data[(int)reader.BytesConsumed..];
        _gaveUp = _unread.Length > MaxTokenBytes;
    }

    public override void CompleteBody()
    {
        if (_promptTokens is { } tokens)
        {
            Reported = new ProviderUsage([new ModelCall(Model ?? "", new TokenCounts(Input: tokens))]);
        }
    }

    protected override void OnBody(JsonElement body)
    {
    }

    protected override void OnEvent(JsonElement data)
    {
    }

    private void Visit(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.PropertyName)
        {
            _property = reader.CurrentDepth <= 2 ? reader.GetString() : null;
            _rootProperty = reader.CurrentDepth == 1 ? _property : _rootProperty;
        }
        else if (reader is { TokenType: JsonTokenType.String, CurrentDepth: 1 } && _property == "model")
        {
            Model = reader.GetString();
        }
        else if (reader is { TokenType: JsonTokenType.Number, CurrentDepth: 2 }
            && (_rootProperty, _property) == ("usage", "prompt_tokens")
            && reader.TryGetInt64(out var tokens))
        {
            _promptTokens = tokens;
        }
    }
}
