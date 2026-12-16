using System.Numerics.Tensors;
using System.Security.Cryptography;

#nullable enable

namespace MihuBot.Helpers.Crypto;

/// <summary>
/// HKDF (RFC 5869) over two structurally unrelated hashes:
/// <c>HKDF-SHA512(ikm, salt, info) XOR HKDF-SHA3-512(ikm, salt, info)</c>, so the output is pseudorandom as long as
/// either HMAC is a PRF.
/// </summary>
/// <remarks>
/// Both hashes see the whole input rather than separate halves: splitting would let an attacker search the two halves
/// independently (meet in the middle), capping the strength at that of the stronger half instead of the whole input.
/// </remarks>
public static class CombinedHkdf
{
    internal const int MinimumInputKeyMaterialSizeInBytes = 32;

    /// <summary>Caps the output size, so that the intermediate buffer fits on the stack.</summary>
    internal const int MaximumOutputSizeInBytes = 1024;

    /// <exception cref="ArgumentException"><paramref name="output"/> overlaps the input key material, salt or info.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform doesn't support SHA3-512.</exception>
    public static void DeriveKey(ReadOnlySpan<byte> inputKeyMaterial, Span<byte> output, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> info)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputKeyMaterial.Length, MinimumInputKeyMaterialSizeInBytes, nameof(inputKeyMaterial));
        ArgumentOutOfRangeException.ThrowIfZero(output.Length, nameof(output));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(output.Length, MaximumOutputSizeInBytes, nameof(output));

        // The second pass reads the inputs after the first one wrote 'output'.
        if (output.Overlaps(inputKeyMaterial) || output.Overlaps(salt) || output.Overlaps(info))
        {
            throw new ArgumentException("The output must not overlap the input key material, salt or info.", nameof(output));
        }

        if (!SHA3_512.IsSupported)
        {
            throw new PlatformNotSupportedException("SHA3-512 is not supported on this platform.");
        }

        Span<byte> sha3Output = stackalloc byte[output.Length];

        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA512, inputKeyMaterial, output, salt, info);
            HKDF.DeriveKey(HashAlgorithmName.SHA3_512, inputKeyMaterial, sha3Output, salt, info);

            TensorPrimitives.Xor(output, sha3Output, output);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(output);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sha3Output);
        }
    }

    /// <inheritdoc cref="DeriveKey(ReadOnlySpan{byte}, Span{byte}, ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>
    public static byte[] DeriveKey(ReadOnlySpan<byte> inputKeyMaterial, int outputLength, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> info)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputKeyMaterial.Length, MinimumInputKeyMaterialSizeInBytes, nameof(inputKeyMaterial));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(outputLength, MaximumOutputSizeInBytes);

        byte[] output = new byte[outputLength];
        DeriveKey(inputKeyMaterial, output, salt, info);
        return output;
    }
}
