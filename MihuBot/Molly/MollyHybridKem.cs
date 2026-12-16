using System.Security.Cryptography;

#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// The transport's hybrid key agreement: X25519 and ML-KEM-1024 in parallel, so a request stays confidential while
/// either of them holds (see README.md, "Wire format").
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Public key bundle: <c>x25519 (32) || mlkemEncapsulationKey (1568)</c>.</item>
/// <item>Ciphertext: <c>x25519Ephemeral (32) || mlkemCiphertext (1568)</c>.</item>
/// <item>Shared secret: <c>X25519 (32) || ML-KEM (32)</c>.</item>
/// <item>Private key: <c>x25519 (32) || mlkemSeed (64)</c>.</item>
/// </list>
/// </remarks>
public static class MollyHybridKem
{
    public const int X25519KeyLength = 32;
    internal const int PublicKeyLength = X25519KeyLength + MLKemEncapsulationKeyLength;
    public const int CiphertextLength = X25519KeyLength + MLKemCiphertextLength;
    public const int SharedSecretLength = X25519KeyLength + MLKemSharedSecretLength;
    public const int PrivateKeyLength = X25519KeyLength + MLKemSeedLength;

    private const int MLKemEncapsulationKeyLength = 1568;
    private const int MLKemCiphertextLength = 1568;
    private const int MLKemSeedLength = 64;
    private const int MLKemSharedSecretLength = 32;

    private static MLKemAlgorithm MLKemAlgorithm => MLKemAlgorithm.MLKem1024;

    public static byte[] GeneratePrivateKey() => RandomNumberGenerator.GetBytes(PrivateKeyLength);

    /// <summary>The public key bundle of <paramref name="privateKey"/>. Throws if it isn't a valid private key.</summary>
    public static byte[] GetPublicKey(ReadOnlySpan<byte> privateKey)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(privateKey.Length, PrivateKeyLength);

        byte[] publicKey = new byte[PublicKeyLength];

        using (X25519DiffieHellman x25519 = X25519DiffieHellman.ImportPrivateKey(privateKey.Slice(0, X25519KeyLength)))
        {
            x25519.ExportPublicKey().CopyTo(publicKey, 0);
        }

        using (MLKem mlKem = MLKem.ImportPrivateSeed(MLKemAlgorithm, privateKey.Slice(X25519KeyLength)))
        {
            mlKem.ExportEncapsulationKey(publicKey.AsSpan(X25519KeyLength));
        }

        return publicKey;
    }

    /// <summary>
    /// Encapsulates to <paramref name="publicKey"/>, as the client does: a fresh X25519 ephemeral key and an ML-KEM
    /// encapsulation. Throws <see cref="CryptographicException"/> for an invalid public key.
    /// </summary>
    internal static void Encapsulate(ReadOnlySpan<byte> publicKey, Span<byte> ciphertext, Span<byte> sharedSecret)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(publicKey.Length, PublicKeyLength);
        ArgumentOutOfRangeException.ThrowIfNotEqual(ciphertext.Length, CiphertextLength);
        ArgumentOutOfRangeException.ThrowIfNotEqual(sharedSecret.Length, SharedSecretLength);

        using (X25519DiffieHellman x25519 = X25519DiffieHellman.GenerateKey())
        {
            x25519.ExportPublicKey().CopyTo(ciphertext);
            x25519.DeriveRawSecretAgreement(publicKey.Slice(0, X25519KeyLength), sharedSecret.Slice(0, X25519KeyLength));
        }

        using MLKem mlKem = MLKem.ImportEncapsulationKey(MLKemAlgorithm, publicKey.Slice(X25519KeyLength));
        mlKem.Encapsulate(ciphertext.Slice(X25519KeyLength), sharedSecret.Slice(X25519KeyLength));
    }

    /// <summary>Recovers the shared secret of <paramref name="ciphertext"/>.</summary>
    /// <returns>
    /// False for a rejected ciphertext: a wrong length or an X25519 key yielding an all-zero agreement, in which case
    /// <paramref name="sharedSecret"/> is cleared. ML-KEM rejects implicitly, by producing an unrelated secret.
    /// </returns>
    public static bool TryDecapsulate(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> ciphertext, Span<byte> sharedSecret)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(privateKey.Length, PrivateKeyLength);
        ArgumentOutOfRangeException.ThrowIfNotEqual(sharedSecret.Length, SharedSecretLength);

        if (ciphertext.Length != CiphertextLength)
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
            return false;
        }

        try
        {
            using (X25519DiffieHellman x25519 = X25519DiffieHellman.ImportPrivateKey(privateKey.Slice(0, X25519KeyLength)))
            {
                x25519.DeriveRawSecretAgreement(ciphertext.Slice(0, X25519KeyLength), sharedSecret.Slice(0, X25519KeyLength));
            }

            if (CryptographicOperations.FixedTimeEquals(sharedSecret.Slice(0, X25519KeyLength), 0))
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
                return false;
            }

            using MLKem mlKem = MLKem.ImportPrivateSeed(MLKemAlgorithm, privateKey.Slice(X25519KeyLength));
            mlKem.Decapsulate(ciphertext.Slice(X25519KeyLength), sharedSecret.Slice(X25519KeyLength));
            return true;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
            return false;
        }
    }
}
