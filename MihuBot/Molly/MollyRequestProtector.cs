using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.IO.Hashing;
using System.Numerics.Tensors;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly.Api;

#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// Molly transport: <c>recipient key ID XOR tag (16) || <see cref="MollyHybridKem"/> ciphertext (1600) ||
/// salt (32) || ciphertext || mac (64)</c>, sealed with <see cref="CascadeAead"/>; the recipient key ID is masked with the MAC's last 16 bytes.
/// Static identity keys, pinned by digest, are used exclusively for discovery; application requests require a rotating, memory-only key.
/// </summary>
/// <remarks>
/// <para>
/// This authenticates the server, not the client: anyone knowing its public key can seal a request.
/// Independently generated rotating keys protect old application traffic after their deletion,
/// even if the static identity key is subsequently compromised. See README.md for the wire contract.
/// </para>
/// <para>
/// Because anyone holding the public key can seal, requests carry a timestamp and a random nonce.
/// The timestamp has to be within an adaptive tolerance of the server's clock, and the
/// last <see cref="TrackedNonceCount"/> nonces are remembered and rejected, so a captured blob can't
/// simply be replayed. Response replay needs no separate guard: each request derives a unique session
/// key, so a response only ever decrypts for the exact request it answers.
/// </para>
/// </remarks>
public sealed class MollyRequestProtector : IDisposable
{
    /// <summary>The first 16 bytes of SHA-512 of the recipient's <see cref="MollyHybridKem"/> public key bundle.</summary>
    public const int RecipientKeyIdLength = 16;

    /// <summary>The length of each of the request and response keys.</summary>
    public const int SessionKeyLength = 64;

    public const int HeaderLength = RecipientKeyIdLength + MollyHybridKem.CiphertextLength;

    /// <summary>Domain separation for the HKDF step, so this key derivation is bound to this protocol.</summary>
    private static ReadOnlySpan<byte> HkdfInfoLabel => "MihuBot.Molly.MollyRequestProtector.v3"u8;

    internal static ReadOnlySpan<byte> RequestAeadInfo => "MihuBot.Molly.MollyRequestProtector.v3.Request"u8;

    internal static ReadOnlySpan<byte> ResponseAeadInfo => "MihuBot.Molly.MollyRequestProtector.v3.Response"u8;

    /// <summary>Initial maximum clock skew, tightened when the replay cache turns over faster.</summary>
    public static readonly TimeSpan TimestampTolerance = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan MinimumTimestampTolerance = TimeSpan.FromSeconds(5);

    /// <summary>The request nonce, as raw bytes before base64 encoding.</summary>
    public const int RequestNonceLength = 16;

    /// <summary>Bucketed padding rounds larger plaintexts up to multiples of this (16 KiB).</summary>
    public const int PaddingBucketLength = 16 * 1024;

    /// <summary>Data up to this long is always padded to at least this long.</summary>
    public const int SmallPaddedDataLength = 1024;

    /// <summary>Every message gets between zero and this many random padding bytes on top of its size class.</summary>
    public const int MaxRandomPaddingLength = 512;

    /// <summary>How many recently seen nonces are remembered for replay detection.</summary>
    public const int TrackedNonceCount = 100_000;

    /// <summary>Length of <see cref="RequestNonceLength"/> bytes once base64 encoded.</summary>
    private const int EncodedNonceLength = (RequestNonceLength + 2) / 3 * 4;

    private static readonly long NonceCacheSeed = BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(sizeof(long)));

    /// <summary>
    /// Responses are only ever parsed as JSON, never embedded in HTML. The default encoder escapes characters such as
    /// <c>+</c> as <c>\u002B</c>, so a base64 payload's length would depend on its bytes: by several hundred bytes for
    /// a <c>share-fetch</c>. Padding hides that while it stays inside one size class, but a response near a 1 KiB or
    /// 16 KiB boundary would then cross it depending on content. Relaxed escaping makes every response's size class a
    /// function of its structure only.
    /// </summary>
    private static readonly JsonSerializerOptions s_responseJsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly MollyTransportKeyRing _keys;

    private readonly TimeProvider _timeProvider;
    private readonly int _trackedNonceCount;

    /// <summary>Insertion ordered so the oldest nonce can be evicted once the window is full.</summary>
    private readonly Queue<(string Nonce, long StoredAt)> _nonceOrder;
    private readonly HashSet<string> _nonces;
    private readonly Lock _nonceLock = new();
    private TimeSpan _timestampTolerance = TimestampTolerance;

    public MollyRequestProtector(MollyKeyStore keyStore)
        : this(keyStore.GetTransportIdentities)
    { }

    /// <summary>
    /// Exists so tests can supply key material, a clock, and a smaller replay window directly.
    /// </summary>
    /// <param name="privateKey">The server's <see cref="MollyHybridKem"/> identity private key.</param>
    public MollyRequestProtector(ReadOnlySpan<byte> privateKey, TimeProvider? timeProvider = null, int trackedNonceCount = TrackedNonceCount)
        : this(Fixed(privateKey.ToArray()), timeProvider, trackedNonceCount)
    { }

    private static Func<IReadOnlyList<byte[]>> Fixed(byte[] privateKey)
    {
        byte[][] keys = [privateKey];
        return () => keys;
    }

    /// <param name="identitySource">The static identities' private keys, oldest first (<see cref="MollyTransportKeyRing"/>).</param>
    internal MollyRequestProtector(Func<IReadOnlyList<byte[]>> identitySource, TimeProvider? timeProvider = null, int trackedNonceCount = TrackedNonceCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(trackedNonceCount, 1);

        _timeProvider = timeProvider ?? TimeProvider.System;
        _trackedNonceCount = trackedNonceCount;

        _nonceOrder = new Queue<(string Nonce, long StoredAt)>(trackedNonceCount);
        // Add must detect duplicates before eviction, without growing the set.
        _nonces = new HashSet<string>(checked(trackedNonceCount + 1), StringComparer.Ordinal);

        _keys = new MollyTransportKeyRing(identitySource, _timeProvider);
    }

    /// <summary>The current descriptor, including the newest discovery bundle.</summary>
    public MollyTransportKeyResponse GetTransportKey() => _keys.GetCurrentKey();

    /// <summary>The current descriptor for <paramref name="exchange"/>, with the newest discovery bundle only if the client doesn't pin it.</summary>
    public MollyTransportKeyResponse GetTransportKey(MollyExchangeContext exchange) => _keys.GetCurrentKey(exchange.DiscoveryKeyId);

    /// <summary>
    /// The retained discovery bundle with key ID <paramref name="keyId"/>, encrypted under a key derived from its digest
    /// (see README.md, "Discovery"). Null if there's no such identity.
    /// </summary>
    public byte[]? GetEncryptedDiscoveryBundle(MollyPublicKeyId keyId) => _keys.GetEncryptedDiscoveryBundle(keyId);

    /// <summary>
    /// Opens a sealed request and checks that it is fresh and hasn't been seen before. On success,
    /// <paramref name="responseKey"/> holds the <see cref="SessionKeyLength"/>-byte key for encrypting the response.
    /// A rejected request consumes nothing, so a client whose clock is off can retry after correcting it.
    /// </summary>
    /// <remarks>The nonce is only remembered once the request is accepted.</remarks>
    /// <param name="exchange">
    /// The authenticated, unmasked transport header, which attestation proofs are bound to and whose recipient key ID
    /// <see cref="EncryptResponse"/> uses for response key updates.
    /// </param>
    public bool TryDecryptRequest(ReadOnlySpan<byte> body, [NotNullWhen(true)] out MollyApiRequest? request, [NotNullWhen(true)] out byte[]? responseKey, [NotNullWhen(true)] out MollyExchangeContext? exchange)
    {
        request = null;
        responseKey = null;
        exchange = null;

        if (body.Length < HeaderLength + CascadeAead.OverheadInBytes + sizeof(ushort))
        {
            return false;
        }

        byte[] header = body.Slice(0, HeaderLength).ToArray();
        TensorPrimitives.Xor(header.AsSpan(0, RecipientKeyIdLength), body.Slice(body.Length - RecipientKeyIdLength), header.AsSpan(0, RecipientKeyIdLength));

        if (!TryDeriveSessionKeys(header, out byte[]? requestKey, out byte[]? derivedResponseKey, out bool bootstrap, out DateTimeOffset keyCreatedAt, out MollyTransportKeyRing.TransportKey? transportKey))
        {
            // An unknown key or a low-order X25519 key (all-zero agreement) -
            // the header is attacker-controlled, so this is just a bad request.
            return false;
        }

        using (CascadeAead aead = CascadeAead.DeriveFrom(requestKey, salt: default, RequestAeadInfo))
        {
            CryptographicOperations.ZeroMemory(requestKey);

            if (!aead.TryDecrypt(body.Slice(HeaderLength), out byte[]? plaintext))
            {
                // Not sealed to our key, tampered with, or a bad encapsulation.
                return false;
            }

            if (!BinaryPrimitives.TryReadUInt16BigEndian(plaintext, out ushort paddingLength) ||
                paddingLength > plaintext.Length - sizeof(ushort))
            {
                return false;
            }

            try
            {
                request = JsonSerializer.Deserialize<MollyApiRequest>(plaintext.AsSpan(sizeof(ushort) + paddingLength));
            }
            catch (JsonException)
            {
                // Decrypted, but not a request at all.
                return false;
            }

            CryptographicOperations.ZeroMemory(plaintext);
        }

        if (request is null ||
            string.IsNullOrEmpty(request.Action) ||
            bootstrap != string.Equals(request.Action, MollyApiActions.TransportKey, StringComparison.Ordinal) ||
            (bootstrap && request.Data.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) ||
            !TryGetDiscoveryKeyId(request.DiscoveryKeyId, bootstrap, out MollyPublicKeyId? discoveryKeyId) ||
            !TryGetNonceCacheKey(request.Nonce, out string? nonce) ||
            !TryConsumeNonce(nonce, request.Timestamp))
        {
            request = null;
            return false;
        }

        responseKey = derivedResponseKey;
        TimeSpan keyAge = bootstrap ? TimeSpan.MaxValue : _timeProvider.GetUtcNow() - keyCreatedAt;
        exchange = new MollyExchangeContext(header, Convert.FromBase64String(request.Nonce!), request.Timestamp, keyAge)
        {
            Action = request.Action,
            SessionProof = request.Proof,
            TransportKey = bootstrap ? null : transportKey,
            DiscoveryKeyId = bootstrap ? new MollyPublicKeyId(header.AsSpan(0, RecipientKeyIdLength)) : discoveryKeyId,
        };
        return true;
    }

    /// <summary>The envelope's <c>discoveryKeyId</c>: strict base64 of a key ID, required in application requests and refused in discovery.</summary>
    private static bool TryGetDiscoveryKeyId(string? encoded, bool bootstrap, out MollyPublicKeyId? keyId)
    {
        keyId = null;

        if (encoded is null)
        {
            return bootstrap;
        }

        if (bootstrap || !Base64Helpers.TryDecodeBase64(encoded, RecipientKeyIdLength, out byte[] decoded))
        {
            return false;
        }

        keyId = new MollyPublicKeyId(decoded);
        return true;
    }

    /// <summary>
    /// Encrypts a response under the per-request <paramref name="responseKey"/> from
    /// <see cref="TryDecryptRequest"/>. That key is unique to the request, so the response only
    /// decrypts for the client that made it - no nonce echo is needed to bind them.
    /// </summary>
    /// <param name="bucketed">
    /// Whether data longer than <see cref="SmallPaddedDataLength"/> is first padded so the whole plaintext is a multiple
    /// of <see cref="PaddingBucketLength"/> (see Sharing/README.md, "Padding"). Either way, up to
    /// <see cref="MaxRandomPaddingLength"/> random bytes are added on top.
    /// </param>
    public byte[] EncryptResponse(MollyApiResponse response, ReadOnlySpan<byte> responseKey, MollyExchangeContext exchange, bool bucketed = false)
    {
        response.TransportKey = _keys.GetKeyUpdate(exchange.RecipientKeyId, exchange.DiscoveryKeyId);

        byte[] data = JsonSerializer.SerializeToUtf8Bytes(response, s_responseJsonOptions);

        int paddingLength =
            data.Length <= SmallPaddedDataLength ? SmallPaddedDataLength - data.Length :
            bucketed ? (PaddingBucketLength - ((sizeof(ushort) + data.Length) % PaddingBucketLength)) % PaddingBucketLength :
            0;

        paddingLength += RandomNumberGenerator.GetInt32(MaxRandomPaddingLength + 1);

        byte[] plaintext = new byte[checked(sizeof(ushort) + paddingLength + data.Length)];
        BinaryPrimitives.WriteUInt16BigEndian(plaintext, (ushort)paddingLength);
        RandomNumberGenerator.Fill(plaintext.AsSpan(sizeof(ushort), paddingLength));
        data.CopyTo(plaintext, sizeof(ushort) + paddingLength);
        CryptographicOperations.ZeroMemory(data);

        using CascadeAead aead = CascadeAead.DeriveFrom(responseKey, salt: default, ResponseAeadInfo);
        byte[] encrypted = aead.Encrypt(plaintext);
        CryptographicOperations.ZeroMemory(plaintext);
        return encrypted;
    }

    /// <summary>
    /// <c>X25519(transport private key's X25519 part, identity public key)</c> for the rotating key the exchange was sealed
    /// to, authenticating file sharing requests. Uses the key resolved when the request was decrypted, so an
    /// accepted exchange still completes if the key retires meanwhile. Discovery keys, unknown keys, and
    /// low-order identity keys (an all-zero agreement) are rejected.
    /// </summary>
    internal bool TryDeriveShareAgreement(MollyExchangeContext exchange, ReadOnlySpan<byte> identityPublicKey, Span<byte> shared)
    {
        if (identityPublicKey.Length != X25519DiffieHellman.PublicKeySizeInBytes ||
            shared.Length != X25519DiffieHellman.SecretAgreementSizeInBytes)
        {
            return false;
        }

        MollyPublicKeyId recipientKeyId = exchange.RecipientKeyId;
        MollyTransportKeyRing.TransportKey? key = exchange.TransportKey;

        if (key is null)
        {
            // Exchanges that weren't decrypted here (tests) are resolved now.
            key = _keys.TryGetKey(recipientKeyId, out bool bootstrap);

            if (bootstrap)
            {
                return false;
            }
        }

        if (key is null || key.KeyId != recipientKeyId)
        {
            return false;
        }

        try
        {
            key.DeriveX25519Agreement(identityPublicKey, shared);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(shared);
            return false;
        }

        if (CryptographicOperations.FixedTimeEquals(shared, 0))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// <see cref="MollyHybridKem"/> decapsulation followed by <see cref="CombinedHkdf"/> (the unmasked header as salt) to
    /// separate request and response keys, bound to the whole header. Direction separation prevents reflecting a request
    /// ciphertext as a response.
    /// </summary>
    /// <returns>
    /// False if the key is unknown or the encapsulation is rejected (<see cref="MollyHybridKem.TryDecapsulate"/>). The
    /// header is attacker-controlled, so this has to be a graceful rejection rather than an unhandled exception.
    /// </returns>
    private bool TryDeriveSessionKeys(ReadOnlySpan<byte> header, [NotNullWhen(true)] out byte[]? requestKey, [NotNullWhen(true)] out byte[]? responseKey, out bool bootstrap, out DateTimeOffset keyCreatedAt, out MollyTransportKeyRing.TransportKey? transportKey)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(header.Length, HeaderLength);

        requestKey = null;
        responseKey = null;
        bootstrap = false;
        keyCreatedAt = default;
        transportKey = null;
        Span<byte> shared = stackalloc byte[MollyHybridKem.SharedSecretLength];
        Span<byte> keys = stackalloc byte[2 * SessionKeyLength];

        try
        {
            if (!_keys.TryDecapsulate(new MollyPublicKeyId(header.Slice(0, RecipientKeyIdLength)), header.Slice(RecipientKeyIdLength), shared, out bootstrap, out keyCreatedAt, out transportKey))
            {
                return false;
            }

            CombinedHkdf.DeriveKey(shared, keys, salt: header, HkdfInfoLabel);
            requestKey = keys.Slice(0, SessionKeyLength).ToArray();
            responseKey = keys.Slice(SessionKeyLength).ToArray();
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            CryptographicOperations.ZeroMemory(keys);
        }
    }

    public void Dispose() => _keys.Dispose();

    /// <summary>
    /// Derives a process-seeded cache key from the decoded nonce, so alternate base64 spellings
    /// cannot bypass replay detection and clients cannot directly choose the stored strings.
    /// </summary>
    private static bool TryGetNonceCacheKey(string? value, [NotNullWhen(true)] out string? nonce)
    {
        nonce = null;

        Span<byte> bytes = stackalloc byte[RequestNonceLength];

        if (value is null ||
            value.Length != EncodedNonceLength ||
            !Convert.TryFromBase64Chars(value, bytes, out int written) ||
            written != RequestNonceLength)
        {
            return false;
        }

        Span<byte> hash = stackalloc byte[16];
        XxHash128.Hash(bytes, hash, NonceCacheSeed);
        nonce = Base64Url.EncodeToString(hash);
        return true;
    }

    /// <summary>Checks freshness and records the nonce, rejecting duplicates without changing the cache.</summary>
    private bool TryConsumeNonce(string nonce, long timestamp)
    {
        lock (_nonceLock)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();

            // Guard against values so far out that constructing the DateTimeOffset would throw.
            if (timestamp < DateTimeOffset.UnixEpoch.ToUnixTimeSeconds() ||
                timestamp > now.AddYears(100).ToUnixTimeSeconds())
            {
                return false;
            }

            TimeSpan difference = DateTimeOffset.FromUnixTimeSeconds(timestamp) - now;

            if (difference.Duration() > _timestampTolerance || !_nonces.Add(nonce))
            {
                return false;
            }

            long storedAt = _timeProvider.GetTimestamp();

            if (_nonceOrder.Count == _trackedNonceCount)
            {
                (string? evictedNonce, long evictedAt) = _nonceOrder.Dequeue();
                _nonces.Remove(evictedNonce);

                TimeSpan age = _timeProvider.GetElapsedTime(evictedAt, storedAt);
                if (age < _timestampTolerance)
                {
                    _timestampTolerance = age < MinimumTimestampTolerance ? MinimumTimestampTolerance : age;
                }
            }

            _nonceOrder.Enqueue((nonce, storedAt));

            return true;
        }
    }
}
