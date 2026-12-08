using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using MihuBot.Helpers.Crypto;

#nullable enable

namespace MihuBot.Storage;

/// <summary>
/// Storage SAS tokens: <c>base64url(nonce || encrypted (expiration ticks || flags) || tag)</c>, sealed with XAES-256-GCM
/// under a key derived from the container's SAS key.
/// </summary>
/// <remarks>
/// The scope the token grants access to (a container name, or the full request path of a single file) is bound as
/// associated data, so it doesn't have to be repeated in the token, but a token for one scope can't be used for another.
/// </remarks>
public sealed class StorageSasToken : IDisposable
{
    public const string QueryParameterName = "s";

    private const byte WriteAccessFlag = 1;

    private const int PayloadLength = sizeof(long) + sizeof(byte);
    private const int TokenLength = XAesGcm.NonceSizeInBytes + PayloadLength + XAesGcm.TagSizeInBytes;

    private static ReadOnlySpan<byte> KeyDerivationInfo => "MihuBot.Storage.Sas.v1"u8;

    private static readonly int s_encodedTokenLength = Base64Url.GetEncodedLength(TokenLength);

    private readonly XAesGcm _aead;

    public StorageSasToken(string sasKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(sasKey);

        Span<byte> key = stackalloc byte[XAesGcm.KeySizeInBytes];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(sasKey), key, salt: default, KeyDerivationInfo);

        _aead = new XAesGcm(key);
        CryptographicOperations.ZeroMemory(key);
    }

    public string Protect(string scope, DateTime expiration, bool writeAccess)
    {
        Span<byte> payload = stackalloc byte[PayloadLength];
        BinaryPrimitives.WriteInt64LittleEndian(payload, expiration.ToUniversalTime().Ticks);
        payload[sizeof(long)] = writeAccess ? WriteAccessFlag : (byte)0;

        return Base64Url.EncodeToString(_aead.Encrypt(payload, Encoding.UTF8.GetBytes(scope)));
    }

    /// <summary>Fails for tokens issued for a different scope or key, tampered tokens, and malformed input.</summary>
    /// <remarks>Doesn't check the expiration.</remarks>
    public bool TryUnprotect(string? token, string scope, out DateTime expiration, out bool writeAccess)
    {
        expiration = default;
        writeAccess = false;

        if (token is null || token.Length != s_encodedTokenLength)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[TokenLength];

        if (Base64Url.DecodeFromChars(token, bytes, out int consumed, out int written) != OperationStatus.Done ||
            consumed != token.Length ||
            written != TokenLength)
        {
            return false;
        }

        if (!_aead.TryDecrypt(bytes, out byte[]? payload, Encoding.UTF8.GetBytes(scope)))
        {
            return false;
        }

        long ticks = BinaryPrimitives.ReadInt64LittleEndian(payload);
        byte flags = payload[sizeof(long)];

        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks || (flags & ~WriteAccessFlag) != 0)
        {
            return false;
        }

        expiration = new DateTime(ticks, DateTimeKind.Utc);
        writeAccess = (flags & WriteAccessFlag) != 0;
        return true;
    }

    public void Dispose() => _aead.Dispose();
}
