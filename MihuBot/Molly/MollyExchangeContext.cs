#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// The transport header and envelope of the exchange a request arrived in, as authenticated by
/// <see cref="MollyRequestProtector"/>. Proofs are bound to it, so they can't be replayed
/// inside a different exchange (one whose response an attacker can decrypt).
/// </summary>
/// <param name="Header">
/// The unmasked transport header: <c>recipientKeyId (16) || <see cref="MollyHybridKem"/> ciphertext</c>, which proofs bind
/// in full. Its key encapsulations are fresh per request, and the server decapsulated them to accept it.
/// </param>
/// <param name="RequestNonce">The decoded 16-byte request nonce from the JSON envelope, which the transport only accepts once.</param>
/// <param name="RequestTimestamp">
/// The JSON envelope's <c>timestamp</c> (Unix seconds), which the transport only accepts while fresh. Proofs bind it along with
/// <see cref="RequestNonce"/>, so a nonce only remembered for a limited time can't be reused with an old proof later.
/// </param>
/// <param name="RecipientKeyAge">
/// How long ago the server generated the transport key the request was sealed to, when it was decrypted.
/// Transport keys are unpredictable before they're published, so this bounds how old the attestation can be.
/// </param>
public sealed record MollyExchangeContext(byte[] Header, byte[] RequestNonce, long RequestTimestamp, TimeSpan RecipientKeyAge)
{
    /// <summary>The unmasked recipient key ID at the start of <see cref="Header"/>.</summary>
    public MollyPublicKeyId RecipientKeyId => new(Header.AsSpan(0, MollyRequestProtector.RecipientKeyIdLength));

    /// <summary>The envelope's <c>action</c>, which session proofs are bound to.</summary>
    public string Action { get; init; } = "";

    /// <summary>
    /// The envelope's <c>proof</c>: that the request comes from the unlocked app holding the session it names
    /// (<see cref="MollySessionProof"/>). Only checked for the actions that require it.
    /// </summary>
    public string? SessionProof { get; init; }

    /// <summary>
    /// The discovery bundle the client has pinned: the recipient of discovery exchanges, the envelope's <c>discoveryKeyId</c>
    /// otherwise. Always set for decrypted requests; if null, key updates carry the newest bundle.
    /// </summary>
    public MollyPublicKeyId? DiscoveryKeyId { get; init; }

    /// <summary>
    /// The rotating (never discovery) key the request was decrypted with, so later steps of the exchange
    /// don't depend on it still being retained. Null for discovery exchanges and contexts built elsewhere.
    /// </summary>
    internal MollyTransportKeyRing.TransportKey? TransportKey { get; init; }
}
