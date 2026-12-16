namespace LlmMeter.Gateway.Apps;

/// <summary>One of the owner's products. Each has its own gateway key.</summary>
public sealed class ClientApp
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public required string Name { get; set; }

    public required byte[] KeyHash { get; set; }

    /// <summary>The first characters of the key, so the owner can tell keys apart.</summary>
    public required string KeyPrefix { get; set; }

    /// <summary>
    /// OpenAI chat streams only contain usage when asked. If true, the gateway asks on the client's
    /// behalf, and the client sees one extra chunk with an empty "choices" array.
    /// </summary>
    public bool InjectStreamUsage { get; set; } = true;

    /// <summary>Synthetic traffic. The dashboard labels it so it is never mistaken for real spend.</summary>
    public bool IsDemo { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? RevokedAt { get; set; }
}
