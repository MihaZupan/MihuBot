using System.Security.Cryptography;
using MihuBot.Helpers.Crypto;

namespace MihuBot.Tests.Helpers;

public sealed class CombinedHkdfTests
{
    [Theory]
    [InlineData(32, 64)]
    [InlineData(45, 130)]
    public void DeriveKey_XorsHkdfSha512WithHkdfSha3512(int inputLength, int outputLength)
    {
        byte[] ikm = RandomNumberGenerator.GetBytes(inputLength);
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] info = "info"u8.ToArray();

        byte[] sha512 = HKDF.DeriveKey(HashAlgorithmName.SHA512, ikm, outputLength, salt, info);
        byte[] sha3 = HKDF.DeriveKey(HashAlgorithmName.SHA3_512, ikm, outputLength, salt, info);

        Assert.Equal(sha512.Zip(sha3, (a, b) => (byte)(a ^ b)).ToArray(), CombinedHkdf.DeriveKey(ikm, outputLength, salt, info));
    }

    [Fact]
    public void DeriveKey_RejectsShortInputAndInvalidLengths()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CombinedHkdf.DeriveKey(new byte[CombinedHkdf.MinimumInputKeyMaterialSizeInBytes - 1], 64, default, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => CombinedHkdf.DeriveKey(new byte[32], 0, default, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => CombinedHkdf.DeriveKey(new byte[32], -1, default, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => CombinedHkdf.DeriveKey(new byte[32], CombinedHkdf.MaximumOutputSizeInBytes + 1, default, default));
    }

    [Fact]
    public void DeriveKey_RejectsOutputOverlappingTheInputs()
    {
        byte[] buffer = RandomNumberGenerator.GetBytes(160);

        Assert.Throws<ArgumentException>(() => CombinedHkdf.DeriveKey(buffer.AsSpan(0, 64), buffer.AsSpan(63, 64), default, default));
        Assert.Throws<ArgumentException>(() => CombinedHkdf.DeriveKey(buffer.AsSpan(0, 64), buffer.AsSpan(64, 64), buffer.AsSpan(100, 16), default));
        Assert.Throws<ArgumentException>(() => CombinedHkdf.DeriveKey(buffer.AsSpan(0, 64), buffer.AsSpan(64, 64), default, buffer.AsSpan(127, 8)));

        byte[] expected = CombinedHkdf.DeriveKey(buffer.AsSpan(0, 64), 64, buffer.AsSpan(128, 16), buffer.AsSpan(144, 16));
        CombinedHkdf.DeriveKey(buffer.AsSpan(0, 64), buffer.AsSpan(64, 64), buffer.AsSpan(128, 16), buffer.AsSpan(144, 16));
        Assert.Equal(expected, buffer.AsSpan(64, 64).ToArray());
    }
}
