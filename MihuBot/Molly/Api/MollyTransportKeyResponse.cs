using System.Text.Json.Serialization;

#nullable enable

namespace MihuBot.Molly.Api;

public sealed class MollyTransportKeyResponse
{
    /// <summary>Standard base64 of the rotating key's <see cref="MollyHybridKem"/> public key bundle.</summary>
    [JsonPropertyName("publicKey")]
    public required string PublicKey { get; init; }

    [JsonPropertyName("expiresAt")]
    public required long ExpiresAt { get; init; }

    /// <summary>
    /// Standard base64 of the newest identity's bundle. Clients store it and pin its SHA-512 digest, so they follow
    /// discovery key rotations. Omitted when the client already pins it.
    /// </summary>
    [JsonPropertyName("discoveryBundle")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiscoveryBundle { get; init; }
}
