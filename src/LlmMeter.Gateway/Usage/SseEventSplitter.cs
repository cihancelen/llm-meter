using System.Buffers;

namespace LlmMeter.Gateway.Usage;

/// <summary>
/// Finds the data of each server-sent event in a stream of arbitrary byte chunks. The network does
/// not respect event boundaries: a chunk may end inside a line, a "\r\n" pair or a UTF-8 character,
/// so everything here works on bytes and carries unfinished input over to the next call.
/// </summary>
/// <remarks>
/// .NET ships <c>System.Net.ServerSentEvents.SseParser</c>, but it pulls from a Stream it owns. The proxy loop
/// owns the stream here and pushes a copy of each chunk after the client already has it.
/// </remarks>
public sealed class SseEventSplitter(Action<ReadOnlyMemory<byte>> onData, int maxEventBytes = 32 * 1024 * 1024)
{
    private readonly ArrayBufferWriter<byte> _line = new();
    private readonly ArrayBufferWriter<byte> _data = new();
    private bool _hasData;
    private bool _previousWasCarriageReturn;

    /// <summary>True once an event was too large to buffer. Metering stops; proxying is unaffected.</summary>
    public bool Overflowed { get; private set; }

    public void Push(ReadOnlySpan<byte> chunk)
    {
        while (!chunk.IsEmpty && !Overflowed)
        {
            if (_previousWasCarriageReturn)
            {
                _previousWasCarriageReturn = false;
                if (chunk[0] == '\n')
                {
                    chunk = chunk[1..];
                    continue;
                }
            }

            var lineEnd = chunk.IndexOfAny((byte)'\r', (byte)'\n');
            if (lineEnd < 0)
            {
                Append(_line, chunk);
                return;
            }

            Append(_line, chunk[..lineEnd]);
            _previousWasCarriageReturn = chunk[lineEnd] == '\r';
            EndLine();
            chunk = chunk[(lineEnd + 1)..];
        }
    }

    /// <summary>
    /// Call at end of stream. The SSE spec drops an event that has no closing blank line, but a final
    /// usage event is worth reading even if the upstream forgot the last newline.
    /// </summary>
    public void Complete()
    {
        if (Overflowed)
        {
            return;
        }

        EndLine();
        Dispatch();
    }

    private void EndLine()
    {
        var line = _line.WrittenSpan;
        if (line.IsEmpty)
        {
            Dispatch();
            return;
        }

        if (line.StartsWith("data:"u8))
        {
            var value = line["data:"u8.Length..];
            if (value.StartsWith(" "u8))
            {
                value = value[1..];
            }

            if (_hasData)
            {
                _data.Write("\n"u8);
            }

            Append(_data, value);
            _hasData = true;
        }

        _line.ResetWrittenCount();
    }

    private void Dispatch()
    {
        if (_hasData)
        {
            onData(_data.WrittenMemory);
        }

        _data.ResetWrittenCount();
        _hasData = false;
    }

    private void Append(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> bytes)
    {
        if (buffer.WrittenCount + bytes.Length > maxEventBytes)
        {
            Overflowed = true;
            return;
        }

        buffer.Write(bytes);
    }
}
