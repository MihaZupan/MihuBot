using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly;
using MihuBot.Molly.Api;

namespace MihuBot.Tests.Molly;

/// <summary>
/// The client half of the Molly transport: seals request bodies to the server's <see cref="MollyHybridKem"/> public key
/// bundle and reads the encrypted responses back. Mirrors <see cref="MollyRequestProtector"/>'s KEM + HKDF
/// derivation exactly, so an accidental change to either side fails the tests.
/// </summary>
public sealed class MollyTestEnvelope : IDisposable
{
    private const int RecipientKeyIdLength = 16;
    private const int HeaderLength = RecipientKeyIdLength + 32 + 1568;

    private static ReadOnlySpan<byte> HkdfInfoLabel => "MihuBot.Molly.MollyRequestProtector.v3"u8;

    private static ReadOnlySpan<byte> RequestAeadInfo => "MihuBot.Molly.MollyRequestProtector.v3.Request"u8;

    private static ReadOnlySpan<byte> ResponseAeadInfo => "MihuBot.Molly.MollyRequestProtector.v3.Response"u8;

    private readonly byte[] _serverPublicKey;

    /// <summary>The key derived for the most recent request, reused to open its response.</summary>
    private byte[] _responseKey = [];

    /// <summary>Set by <see cref="PrepareExchange"/> for the next request: its unmasked header and shared secret.</summary>
    private (byte[] Header, byte[] SharedSecret)? _nextExchange;

    /// <summary>Set by <see cref="PrepareExchange"/> for the next request built by <see cref="EncryptRequest"/>.</summary>
    private string? _nextNonce;
    private long? _nextTimestamp;

    /// <summary>The envelope <c>proof</c> of the next request built by <see cref="EncryptRequest"/>, if any.</summary>
    public string? NextProof { get; set; }

    public MollyTestEnvelope(byte[]? serverPublicKey = null)
    {
        _serverPublicKey = serverPublicKey ?? MollyTestKeys.TransportPublicKeyBytes;
    }

    public MollyTestEnvelope(MollyTransportKeyResponse key)
        : this(Convert.FromBase64String(key.PublicKey))
    { }

    public static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(MollyRequestProtector.RequestNonceLength));

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static byte[] GetRecipientKeyId(ReadOnlySpan<byte> publicKey) =>
        SHA512.HashData(publicKey).AsSpan(0, RecipientKeyIdLength).ToArray();

    public static void MaskRequestBody(Span<byte> body)
    {
        for (int i = 0; i < RecipientKeyIdLength; i++)
        {
            body[i] ^= body[body.Length - RecipientKeyIdLength + i];
        }
    }

    /// <summary>A <c>discoveryKeyId</c> no server identity has, so key updates always carry the discovery bundle.</summary>
    public const string UnknownDiscoveryKeyId = "AAAAAAAAAAAAAAAAAAAAAA==";

    /// <summary>Stands for the <c>discoveryKeyId</c> of <see cref="MollyTestKeys.TransportPublicKeyBytes"/>, the usual test identity.</summary>
    public const string TestIdentityDiscoveryKeyId = "test-identity";

    public static string DiscoveryKeyIdOf(byte[] pinnedBundle) => Convert.ToBase64String(GetRecipientKeyId(pinnedBundle));

    /// <summary>
    /// The plaintext request envelope, with <paramref name="data"/> spliced in as raw JSON. The default
    /// <paramref name="discoveryKeyId"/> pins the usual test identity and is left out of discovery requests; null always
    /// leaves it out.
    /// </summary>
    public static string RequestJson(string action, string? data = null, string? nonce = null, long? timestamp = null, string? proof = null, string? discoveryKeyId = TestIdentityDiscoveryKeyId)
    {
        if (discoveryKeyId == TestIdentityDiscoveryKeyId)
        {
            discoveryKeyId = action == MollyApiActions.TransportKey ? null : DiscoveryKeyIdOf(MollyTestKeys.TransportPublicKeyBytes);
        }

        return $$"""
            {"action":{{JsonSerializer.Serialize(action)}},"timestamp":{{timestamp ?? Now()}},"nonce":{{JsonSerializer.Serialize(nonce ?? NewNonce())}},{{(proof is null ? "" : $"\"proof\":{JsonSerializer.Serialize(proof)},")}}{{(discoveryKeyId is null ? "" : $"\"discoveryKeyId\":{JsonSerializer.Serialize(discoveryKeyId)},")}}"data":{{data ?? "null"}}}
            """;
    }

    public byte[] EncryptRequest(string action, string? data = null, string? nonce = null, long? timestamp = null, int paddingLength = 0)
    {
        nonce ??= _nextNonce;
        timestamp ??= _nextTimestamp;
        string? proof = NextProof;
        _nextNonce = null;
        _nextTimestamp = null;
        NextProof = null;
        return Encrypt(RequestJson(action, data, nonce, timestamp, proof), paddingLength);
    }

    public byte[] Encrypt(string data, int paddingLength = 0) => Encrypt(Encoding.UTF8.GetBytes(data), paddingLength);

    public byte[] Encrypt(ReadOnlySpan<byte> data, int paddingLength = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(paddingLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(paddingLength, ushort.MaxValue);

        byte[] plaintext = new byte[checked(2 + paddingLength + data.Length)];
        BinaryPrimitives.WriteUInt16BigEndian(plaintext, (ushort)paddingLength);
        RandomNumberGenerator.Fill(plaintext.AsSpan(2, paddingLength));
        data.CopyTo(plaintext.AsSpan(2 + paddingLength));
        return EncryptRawPlaintext(plaintext);
    }

    /// <summary>
    /// Encapsulates, and generates the request nonce and timestamp for the next request ahead of time and returns the
    /// exchange, so a proof can be bound to it before it's sealed - like the real client has to.
    /// </summary>
    public MollyExchangeContext PrepareExchange()
    {
        _nextExchange = Encapsulate();
        _nextNonce = NewNonce();
        _nextTimestamp = Now();
        // The age is only known to the server; the client doesn't sign it.
        return new MollyExchangeContext(_nextExchange.Value.Header, Convert.FromBase64String(_nextNonce), _nextTimestamp.Value, TimeSpan.Zero);
    }

    private (byte[] Header, byte[] SharedSecret) Encapsulate()
    {
        byte[] header = new byte[HeaderLength];
        byte[] sharedSecret = new byte[MollyHybridKem.SharedSecretLength];
        GetRecipientKeyId(_serverPublicKey).CopyTo(header, 0);
        MollyHybridKem.Encapsulate(_serverPublicKey, header.AsSpan(RecipientKeyIdLength), sharedSecret);
        return (header, sharedSecret);
    }

    /// <summary>Seals plaintext verbatim, including deliberately malformed padding frames.</summary>
    public byte[] EncryptRawPlaintext(ReadOnlySpan<byte> plaintext)
    {
        (byte[] header, byte[] sharedSecret) = _nextExchange ?? Encapsulate();
        _nextExchange = null;
        (byte[] requestKey, byte[] responseKey) = DeriveSessionKeys(sharedSecret, header);
        CryptographicOperations.ZeroMemory(_responseKey);
        _responseKey = responseKey;

        using var aead = CascadeAead.DeriveFrom(requestKey, salt: default, RequestAeadInfo);
        byte[] sealedMessage = aead.Encrypt(plaintext);

        byte[] body = new byte[header.Length + sealedMessage.Length];
        header.CopyTo(body, 0);
        sealedMessage.CopyTo(body, header.Length);
        MaskRequestBody(body);
        return body;
    }

    public JsonElement DecryptResponse(byte[] body)
    {
        using var aead = CascadeAead.DeriveFrom(_responseKey, salt: default, ResponseAeadInfo);
        Assert.True(aead.TryDecrypt(body, out byte[]? plaintext));

        try
        {
            Assert.True(plaintext.Length >= 2);
            int paddingLength = BinaryPrimitives.ReadUInt16BigEndian(plaintext);
            Assert.InRange(paddingLength, 0, plaintext.Length - 2);
            return JsonSerializer.Deserialize<JsonElement>(plaintext.AsSpan(2 + paddingLength));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static (byte[] RequestKey, byte[] ResponseKey) DeriveSessionKeys(byte[] shared, ReadOnlySpan<byte> header)
    {
        try
        {
            Span<byte> keys = stackalloc byte[2 * MollyRequestProtector.SessionKeyLength];
            CombinedHkdf.DeriveKey(shared, keys, salt: header, HkdfInfoLabel);
            return (keys.Slice(0, MollyRequestProtector.SessionKeyLength).ToArray(), keys.Slice(MollyRequestProtector.SessionKeyLength).ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_responseKey);
    }
}
