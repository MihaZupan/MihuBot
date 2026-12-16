using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

#nullable enable

namespace MihuBot.Helpers.Crypto;

/// <summary>
/// <c>XChaCha20-Poly1305(AES-256-GCM(message))</c> with an outer HMAC-SHA512, as <c>salt (32) || ciphertext || mac (64)</c>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="DeriveFrom"/> expands the secret with <see cref="CombinedHkdf"/> (SHA-512 and SHA3-512) into a key per layer
/// and a MAC key. Each message gets a random salt, from which HKDF-SHA512 (AES-256-GCM) and HKDF-SHA3-512 (XChaCha20)
/// derive one-time keys and nonces, so nonces never repeat.
/// </para>
/// <para>
/// The MAC covers the associated data, salt and ciphertext, and is checked before decrypting. Both layers also
/// authenticate the associated data, so the plaintext stays confidential and unforgeable as long as either layer holds.
/// All primitives are constant-time.
/// </para>
/// <para>
/// <see cref="Encrypt"/> and <see cref="TryDecrypt"/> are thread-safe, but must not race with <see cref="Dispose"/>.
/// </para>
/// </remarks>
public sealed class CascadeAead : IDisposable
{
    internal const int MinimumKeySizeInBytes = 32;
    internal const int SaltSizeInBytes = 32;

    /// <summary>The size of the AES-256-GCM and Poly1305 tags.</summary>
    internal const int TagSizeInBytes = 16;

    /// <summary>The outer HMAC-SHA512 tag.</summary>
    internal const int MacSizeInBytes = HMACSHA512.HashSizeInBytes;

    internal const int LayerKeySizeInBytes = 32;

    private const int AesGcmNonceSizeInBytes = 12;
    internal const int XChaChaNonceSizeInBytes = 24;

    /// <summary>The size of each layer's KDF key in the combined key.</summary>
    private const int LayerKdfKeySizeInBytes = 64;

    private const int MacKeySizeInBytes = 64;

    /// <summary>
    /// The combined key: the AES-256-GCM layer's KDF key, the XChaCha20 layer's KDF key, then the key of <see cref="ComputeMac"/>.
    /// </summary>
    internal const int CombinedKeySizeInBytes = (2 * LayerKdfKeySizeInBytes) + MacKeySizeInBytes;

    private const int XChaChaKdfKeyOffset = LayerKdfKeySizeInBytes;
    private const int MacKeyOffset = 2 * LayerKdfKeySizeInBytes;

    internal static ReadOnlySpan<byte> SplitKdfInfo => "MihuBot.CascadeAead.v1.Split"u8;

    private static ReadOnlySpan<byte> LayerKdfInfo => "MihuBot.CascadeAead.v1"u8;

    private readonly byte[] _key;

    private volatile bool _disposed;

    private CascadeAead(byte[] combinedKey)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(combinedKey.Length, CombinedKeySizeInBytes, nameof(combinedKey));

        _key = combinedKey;
    }

    /// <summary>
    /// Derives the cascade's keys from <paramref name="inputKeyMaterial"/>, which is never used as a key directly:
    /// <c><see cref="CombinedHkdf"/>(IKM = inputKeyMaterial, salt, info = "MihuBot.CascadeAead.v1.Split" || info)</c>.
    /// </summary>
    /// <param name="inputKeyMaterial">The secret, at least <see cref="MinimumKeySizeInBytes"/> bytes.</param>
    /// <param name="salt">
    /// HKDF's extract salt. Leave empty for uniformly random input; a non-secret random value both sides know only helps
    /// when <paramref name="inputKeyMaterial"/> isn't uniform, like a raw Diffie-Hellman output.
    /// </param>
    /// <param name="info">Context binding the keys to one purpose, so a secret with several uses gives each independent keys.</param>
    /// <exception cref="PlatformNotSupportedException">The platform doesn't support SHA3-512.</exception>
    public static CascadeAead DeriveFrom(ReadOnlySpan<byte> inputKeyMaterial, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> info)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputKeyMaterial.Length, MinimumKeySizeInBytes, nameof(inputKeyMaterial));

        return new CascadeAead(CombinedHkdf.DeriveKey(inputKeyMaterial, CombinedKeySizeInBytes, salt, [.. SplitKdfInfo, .. info]));
    }

    /// <summary>
    /// A cascade whose layer KDF and MAC keys are all fresh random bytes rather than derived from a secret, so they never exist
    /// outside this instance. For data only this instance needs to read back.
    /// </summary>
    public static CascadeAead CreateRandom() => new(RandomNumberGenerator.GetBytes(CombinedKeySizeInBytes));

    /// <summary>Bytes an <see cref="Encrypt"/> message adds on top of the plaintext: the salt, the AES-256-GCM and Poly1305 tags and the MAC.</summary>
    public const int OverheadInBytes = SaltSizeInBytes + (2 * TagSizeInBytes) + MacSizeInBytes;

    /// <summary>Encrypts into a self-contained <c>salt || ciphertext || mac</c> message, with a fresh random salt.</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        byte[] message = new byte[checked(OverheadInBytes + plaintext.Length)];
        RandomNumberGenerator.Fill(message.AsSpan(0, SaltSizeInBytes));

        EncryptCore(plaintext, associatedData, message);
        return message;
    }

    /// <summary>
    /// <see cref="Encrypt(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> with a caller-chosen salt, only for
    /// deterministic test vectors: reusing a salt under the same key reuses every layer's key and nonce.
    /// </summary>
    internal byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> saltForTesting)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotEqual(saltForTesting.Length, SaltSizeInBytes, nameof(saltForTesting));

        byte[] message = new byte[checked(OverheadInBytes + plaintext.Length)];
        saltForTesting.CopyTo(message);

        EncryptCore(plaintext, associatedData, message);
        return message;
    }

    /// <summary>Fills in the ciphertext and MAC of <paramref name="message"/>, which already starts with the salt.</summary>
    private void EncryptCore(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData, byte[] message)
    {
        ReadOnlySpan<byte> salt = message.AsSpan(0, SaltSizeInBytes);
        Span<byte> body = message.AsSpan(SaltSizeInBytes, message.Length - SaltSizeInBytes - MacSizeInBytes);

        // Both layers encrypt within the body: AES-256-GCM's output (ciphertext and tag) fills all but the last 16 bytes,
        // and XChaCha20-Poly1305 encrypts that in place, adding its tag at the end.
        Span<byte> inner = body.Slice(0, body.Length - TagSizeInBytes);

        Span<byte> aesGcm = stackalloc byte[LayerKeySizeInBytes + AesGcmNonceSizeInBytes];
        Span<byte> xChaCha = stackalloc byte[LayerKeySizeInBytes + XChaChaNonceSizeInBytes];

        try
        {
            DeriveAesGcmKeyAndNonce(_key, salt, aesGcm);
            DeriveXChaChaKeyAndNonce(_key, salt, xChaCha);

            using (var aead = new AesGcm(aesGcm[..LayerKeySizeInBytes], TagSizeInBytes))
            {
                aead.Encrypt(aesGcm[LayerKeySizeInBytes..], plaintext, inner[..plaintext.Length], inner[plaintext.Length..], associatedData);
            }

            // ChaCha20-Poly1305 encryption reads each input byte before writing the output byte at the same position,
            // so it can encrypt in place.
            XChaCha20Poly1305 xChaChaAead = CreateXChaCha20Poly1305(forEncryption: true, xChaCha, associatedData);
            int written = xChaChaAead.ProcessBytes(inner, body);
            written += xChaChaAead.DoFinal(body[written..]);
            Debug.Assert(written == body.Length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesGcm);
            CryptographicOperations.ZeroMemory(xChaCha);
        }

        ComputeMac(_key, associatedData, message.AsSpan(0, message.Length - MacSizeInBytes), message.AsSpan(message.Length - MacSizeInBytes));
    }

    /// <summary>
    /// Decrypts a message produced by <see cref="Encrypt"/>. Fails - rather than throwing - for anything too short,
    /// and for a message whose MAC, Poly1305 or AES-256-GCM tag doesn't authenticate. The MAC is checked before decrypting anything.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The instance has been disposed.</exception>
    public bool TryDecrypt(ReadOnlySpan<byte> message, [NotNullWhen(true)] out byte[]? plaintext, ReadOnlySpan<byte> associatedData = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        plaintext = null;

        if (message.Length < OverheadInBytes)
        {
            return false;
        }

        Span<byte> expectedMac = stackalloc byte[MacSizeInBytes];
        ComputeMac(_key, associatedData, message.Slice(0, message.Length - MacSizeInBytes), expectedMac);

        if (!CryptographicOperations.FixedTimeEquals(expectedMac, message.Slice(message.Length - MacSizeInBytes)))
        {
            return false;
        }

        ReadOnlySpan<byte> salt = message.Slice(0, SaltSizeInBytes);
        ReadOnlySpan<byte> body = message.Slice(SaltSizeInBytes, message.Length - SaltSizeInBytes - MacSizeInBytes);

        // XChaCha20-Poly1305 decrypts into a scratch buffer, and AES-256-GCM decrypts that into the result.
        byte[] scratch = ArrayPool<byte>.Shared.Rent(body.Length - TagSizeInBytes);
        Span<byte> inner = scratch.AsSpan(0, body.Length - TagSizeInBytes);
        byte[] result = new byte[inner.Length - TagSizeInBytes];

        Span<byte> aesGcm = stackalloc byte[LayerKeySizeInBytes + AesGcmNonceSizeInBytes];
        Span<byte> xChaCha = stackalloc byte[LayerKeySizeInBytes + XChaChaNonceSizeInBytes];

        try
        {
            DeriveXChaChaKeyAndNonce(_key, salt, xChaCha);

            XChaCha20Poly1305 xChaChaAead = CreateXChaCha20Poly1305(forEncryption: false, xChaCha, associatedData);
            int written = xChaChaAead.ProcessBytes(body, inner);
            written += xChaChaAead.DoFinal(inner[written..]);
            Debug.Assert(written == inner.Length);

            DeriveAesGcmKeyAndNonce(_key, salt, aesGcm);

            // On failure, AesGcm wipes the result.
            using var aead = new AesGcm(aesGcm[..LayerKeySizeInBytes], TagSizeInBytes);
            aead.Decrypt(aesGcm[LayerKeySizeInBytes..], inner[..result.Length], inner[result.Length..], result, associatedData);

            plaintext = result;
            return true;
        }
        catch (Exception ex) when (ex is InvalidCipherTextException or AuthenticationTagMismatchException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesGcm);
            CryptographicOperations.ZeroMemory(xChaCha);
            CryptographicOperations.ZeroMemory(inner);
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    /// <summary>
    /// <c>HMAC-SHA512(macKey, BE64(len(associatedData)) || associatedData || authenticated)</c>, where
    /// <paramref name="authenticated"/> is the message up to the MAC: the salt and the outer layer's output.
    /// </summary>
    internal static void ComputeMac(ReadOnlySpan<byte> combinedKey, ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> authenticated, Span<byte> mac)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(combinedKey.Length, CombinedKeySizeInBytes);
        ArgumentOutOfRangeException.ThrowIfNotEqual(mac.Length, MacSizeInBytes);

        Span<byte> associatedDataLength = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(associatedDataLength, (ulong)associatedData.Length);

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA512, combinedKey.Slice(MacKeyOffset));
        hmac.AppendData(associatedDataLength);
        hmac.AppendData(associatedData);
        hmac.AppendData(authenticated);

        if (!hmac.TryGetHashAndReset(mac, out int written) || written != MacSizeInBytes)
        {
            throw new CryptographicException("HMAC-SHA512 produced an unexpected length.");
        }
    }

    /// <summary>
    /// The AES-256-GCM layer's one-time key and 12-byte nonce:
    /// <c>HKDF-SHA512(IKM = AES-256-GCM layer key, salt = message salt, info = "MihuBot.CascadeAead.v1")</c>.
    /// </summary>
    private static void DeriveAesGcmKeyAndNonce(ReadOnlySpan<byte> combinedKey, ReadOnlySpan<byte> salt, Span<byte> keyAndNonce) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA512, combinedKey.Slice(0, LayerKdfKeySizeInBytes), keyAndNonce, salt, LayerKdfInfo);

    /// <summary>
    /// The XChaCha20 layer's one-time key and 24-byte nonce:
    /// <c>HKDF-SHA3-512(IKM = XChaCha20 layer key, salt = message salt, info = "MihuBot.CascadeAead.v1")</c>.
    /// </summary>
    internal static void DeriveXChaChaKeyAndNonce(ReadOnlySpan<byte> combinedKey, ReadOnlySpan<byte> salt, Span<byte> keyAndNonce) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA3_512, combinedKey.Slice(XChaChaKdfKeyOffset, LayerKdfKeySizeInBytes), keyAndNonce, salt, LayerKdfInfo);

    private static XChaCha20Poly1305 CreateXChaCha20Poly1305(bool forEncryption, ReadOnlySpan<byte> keyAndNonce, ReadOnlySpan<byte> associatedData)
    {
        var aead = new XChaCha20Poly1305();
        aead.Init(forEncryption, new AeadParameters(new KeyParameter(keyAndNonce[..LayerKeySizeInBytes]), TagSizeInBytes * 8, keyAndNonce[LayerKeySizeInBytes..].ToArray()));
        aead.ProcessAadBytes(associatedData);

        return aead;
    }

    public void Dispose()
    {
        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
    }
}
