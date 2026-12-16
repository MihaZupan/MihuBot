using System.Text.Json;
using System.Text.Json.Serialization;

#nullable enable

namespace MihuBot.Molly.Api;

/// <summary>
/// The JSON data of every Molly API call, after decryption and padding removal.
/// The endpoint is a single URL, so the operation is part of the payload instead of the path.
/// </summary>
public sealed class MollyApiRequest
{
    /// <summary>Which operation to run, see <see cref="MollyApiActions"/>.</summary>
    [JsonPropertyName("action")]
    public string? Action { get; set; }

    /// <summary>Unix seconds. Allowed clock skew starts at 30 seconds and may tighten to 5 seconds under load.</summary>
    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }

    /// <summary>Base64 of 16 random bytes, rejected if reused (server-side replay protection).</summary>
    [JsonPropertyName("nonce")]
    public string? Nonce { get; set; }

    /// <summary>
    /// The session proof of actions only an unlocked app may take (README.md, "Session proofs"); omitted otherwise.
    /// </summary>
    [JsonPropertyName("proof")]
    public string? Proof { get; set; }

    /// <summary>
    /// Base64 of the recipient key ID of the discovery bundle the client has pinned, so key updates only carry the newest
    /// bundle when it differs. Only in application requests; discovery is sealed to the pinned bundle itself.
    /// </summary>
    [JsonPropertyName("discoveryKeyId")]
    public string? DiscoveryKeyId { get; set; }

    /// <summary>The action specific payload. <see cref="JsonValueKind.Undefined"/> when omitted.</summary>
    [JsonPropertyName("data")]
    public JsonElement Data { get; set; }
}
