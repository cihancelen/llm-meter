using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace LlmMeter.Gateway.Proxy;

/// <summary>
/// The few facts the gateway needs from a request body, read in one pass without building a DOM or
/// keeping any of the content.
/// </summary>
public sealed class RequestInspection
{
    private const int BlobThreshold = 2_000;
    private const int TokensPerBlob = 1_500;
    private const string IncludeUsageProperty = "\"include_usage\":true";

    private readonly ReadOnlyMemory<byte> _body;
    private int _rootStart;
    private int? _streamOptionsStart;
    private bool _streamOptionsEmpty;
    private bool _streamOptionsPresent;
    private bool _includeUsagePresent;
    private long _textBytes;
    private int _blobs;
    private bool _insideInput;
    private long _inputTokenIds;

    private RequestInspection(ReadOnlyMemory<byte> body) => _body = body;

    public string? Model { get; private set; }

    public bool Stream { get; private set; }

    /// <summary>OpenAI background mode: the HTTP response ends long before the billed work does.</summary>
    public bool Background { get; private set; }

    public long? MaxOutputTokens { get; private set; }

    /// <summary>Perplexity's <c>web_search_options.search_context_size</c>, which decides its request fee.</summary>
    public string? SearchContextSize { get; private set; }

    /// <summary>Perplexity's Agent API: the effort level, which chooses the model, steps and tools itself.</summary>
    public string? Effort { get; private set; }

    /// <summary>Perplexity's Agent API: a saved configuration whose model and tools the gateway cannot see.</summary>
    public bool HasProfile { get; private set; }

    /// <summary>A fallback chain of models (Perplexity's <c>models</c>). Only the one that answers is billed.</summary>
    public IReadOnlyList<string> Models { get; private set; } = [];

    public int? MaxSteps { get; private set; }

    public string? ServiceTier { get; private set; }

    /// <summary>The <c>type</c> of each entry in <c>tools</c>.</summary>
    public IReadOnlyList<string> Tools { get; private set; } = [];

    /// <summary>The <c>search_type</c> set on a <c>web_search</c> tool, which decides the search fee on Perplexity.</summary>
    public string? SearchType { get; private set; }

    /// <returns>Null if the body is not a JSON object in UTF-8.</returns>
    public static RequestInspection? Read(ReadOnlyMemory<byte> body)
    {
        if (!Utf8.IsValid(body.Span))
        {
            return null;
        }

        var inspection = new RequestInspection(body) { _textBytes = body.Length };
        try
        {
            return inspection.Scan() ? inspection : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// A rough input size, used to reserve budget and when the provider never reports usage. Embedded
    /// files count as a flat amount, because base64 length says little about their token cost. Embeddings
    /// accept text that is already tokenized; there, every number is exactly one token.
    /// </summary>
    public long EstimateInputTokens(double bytesPerToken) => 
        (long)Math.Ceiling(_textBytes / bytesPerToken) + ((long)_blobs * TokensPerBlob) + _inputTokenIds;

    /// <summary>
    /// Returns the body with <c>stream_options.include_usage</c> switched on. Bytes are inserted rather
    /// than the JSON re-serialised, so everything the client wrote reaches the provider unchanged. A
    /// client that set the option itself, even to false, keeps its choice.
    /// </summary>
    public ReadOnlyMemory<byte> WithStreamUsage(out bool injected)
    {
        injected = Stream && !_includeUsagePresent && (!_streamOptionsPresent || _streamOptionsStart is not null);
        if (!injected)
        {
            return _body;
        }

        // The root object has at least "stream" in it, so a comma after the insertion is always right there.
        var (position, text) = _streamOptionsStart is { } start
            ? (start, _streamOptionsEmpty ? IncludeUsageProperty : IncludeUsageProperty + ",")
            : (_rootStart, $"\"stream_options\":{{{IncludeUsageProperty}}},");

        return (byte[])[.. _body.Span[..position], .. Encoding.UTF8.GetBytes(text), .. _body.Span[position..]];
    }

    private bool Scan()
    {
        var reader = new Utf8JsonReader(_body.Span);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return false;
        }

        _rootStart = (int)reader.BytesConsumed;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
            {
                ReadRootProperty(ref reader);
            }
            else if (reader.TokenType == JsonTokenType.String)
            {
                CountBlob(reader.ValueSpan);
            }
            else if (_insideInput && reader.TokenType == JsonTokenType.Number)
            {
                _textBytes -= reader.ValueSpan.Length + 1; // With its comma.
                _inputTokenIds++;
            }
        }

        return true;
    }

    private void ReadRootProperty(ref Utf8JsonReader reader)
    {
        _insideInput = reader.ValueTextEquals("input"u8);
        if (reader.ValueTextEquals("model"u8))
        {
            reader.Read();
            Model = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        }
        else if (reader.ValueTextEquals("stream"u8))
        {
            reader.Read();
            Stream = reader.TokenType == JsonTokenType.True;
        }
        else if (reader.ValueTextEquals("background"u8))
        {
            reader.Read();
            Background = reader.TokenType == JsonTokenType.True;
        }
        else if (reader.ValueTextEquals("max_tokens"u8)
            || reader.ValueTextEquals("max_completion_tokens"u8)
            || reader.ValueTextEquals("max_output_tokens"u8))
        {
            reader.Read();
            MaxOutputTokens = reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var max) ? max : MaxOutputTokens;
        }
        else if (reader.ValueTextEquals("generationConfig"u8) || reader.ValueTextEquals("generation_config"u8))
        {
            ReadGenerationConfig(ref reader);
        }
        else if (reader.ValueTextEquals("stream_options"u8))
        {
            ReadStreamOptions(ref reader);
        }
        else if (reader.ValueTextEquals("web_search_options"u8))
        {
            ReadWebSearchOptions(ref reader);
        }
        else if (reader.ValueTextEquals("effort"u8))
        {
            Effort = ReadShortString(ref reader);
        }
        else if (reader.ValueTextEquals("service_tier"u8))
        {
            ServiceTier = ReadShortString(ref reader);
        }
        else if (reader.ValueTextEquals("profile"u8))
        {
            reader.Read();
            HasProfile = reader.TokenType is not JsonTokenType.Null;
            reader.Skip();
        }
        else if (reader.ValueTextEquals("max_steps"u8))
        {
            reader.Read();
            MaxSteps = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var steps) && steps >= 0 ? steps : MaxSteps;
        }
        else if (reader.ValueTextEquals("models"u8))
        {
            Models = ReadStrings(ref reader);
        }
        else if (reader.ValueTextEquals("tools"u8))
        {
            ReadTools(ref reader);
        }
    }

    private static string? ReadShortString(ref Utf8JsonReader reader)
    {
        reader.Read();
        return reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 64 ? reader.GetString() : null;
    }

    private static List<string> ReadStrings(ref Utf8JsonReader reader)
    {
        var values = new List<string>();
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return values;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 128)
            {
                values.Add(reader.GetString()!);
            }

            reader.Skip();
        }

        return values;
    }

    private void ReadTools(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return;
        }

        var tools = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            string? type = null, searchType = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isType = reader.ValueTextEquals("type"u8);
                var isSearchType = reader.ValueTextEquals("search_type"u8);
                reader.Read();
                if (reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 64)
                {
                    type = isType ? reader.GetString() : type;
                    searchType = isSearchType ? reader.GetString() : searchType;
                }

                reader.Skip();
            }

            if (type is not null)
            {
                tools.Add(type);
                SearchType = type == "web_search" && searchType is not null ? searchType : SearchType;
            }
        }

        Tools = tools;
    }

    private void ReadWebSearchOptions(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return;
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isSize = reader.ValueTextEquals("search_context_size"u8);
            reader.Read();
            if (isSize && reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 16)
            {
                SearchContextSize = reader.GetString();
            }

            reader.Skip();
        }
    }

    private void ReadGenerationConfig(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return;
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isMax = reader.ValueTextEquals("maxOutputTokens"u8) || reader.ValueTextEquals("max_output_tokens"u8);
            reader.Read();
            MaxOutputTokens = isMax && reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var max) ? max : MaxOutputTokens;
            reader.Skip();
        }
    }

    private void ReadStreamOptions(ref Utf8JsonReader reader)
    {
        reader.Read();
        _streamOptionsPresent = true;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return;
        }

        _streamOptionsStart = (int)reader.BytesConsumed;
        _streamOptionsEmpty = true;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            _streamOptionsEmpty = false;
            _includeUsagePresent |= reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("include_usage"u8);
            reader.Skip();
        }
    }

    private void CountBlob(ReadOnlySpan<byte> value)
    {
        // Long text has spaces or non-ASCII characters near its start. Base64 and data URLs do not.
        if (value.Length > BlobThreshold && value[..256].IndexOfAnyExceptInRange((byte)'!', (byte)'~') < 0)
        {
            _textBytes -= value.Length;
            _blobs++;
        }
    }
}
