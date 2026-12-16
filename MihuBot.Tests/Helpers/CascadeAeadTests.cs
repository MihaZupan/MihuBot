using System.Security.Cryptography;
using MihuBot.Helpers.Crypto;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace MihuBot.Tests.Helpers;

public sealed class CascadeAeadTests
{
    private static readonly byte[] s_plaintext = "Cascading AEAD layers"u8.ToArray();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(1000)]
    [InlineData(5000)]
    public void RoundTrips(int plaintextLength)
    {
        using var aead = NewAead();

        byte[] plaintext = RandomNumberGenerator.GetBytes(plaintextLength);

        byte[] message = aead.Encrypt(plaintext, "context"u8);

        Assert.Equal(plaintextLength + CascadeAead.OverheadInBytes, message.Length);

        Assert.True(aead.TryDecrypt(message, out byte[]? decrypted, "context"u8));
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public void Encrypt_UsesAFreshSaltEachTime()
    {
        using var aead = NewAead();

        Assert.NotEqual(aead.Encrypt(s_plaintext), aead.Encrypt(s_plaintext));
    }

    [Fact]
    public void TryDecrypt_RejectsTamperedMessages()
    {
        using var aead = NewAead();

        byte[] message = aead.Encrypt(s_plaintext);

        for (int i = 0; i < message.Length; i++)
        {
            byte[] tampered = (byte[])message.Clone();
            tampered[i] ^= 0x01;

            Assert.False(aead.TryDecrypt(tampered, out _));
        }
    }

    [Fact]
    public void TryDecrypt_RejectsTamperingWithTheInnerLayer()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(CascadeAead.MinimumKeySizeInBytes);
        using var aead = CascadeAead.DeriveFrom(secret, salt: default, info: default);

        byte[] message = aead.Encrypt(s_plaintext, "aad"u8);
        byte[] salt = message[..CascadeAead.SaltSizeInBytes];

        // Rewrapping an unmodified XChaCha20-Poly1305 payload (and recomputing the MAC) reproduces an accepted message.
        // So the only failure in the tampered case is AES-256-GCM's tag.
        byte[] inner = XChaCha20Poly1305Layer(secret, salt, forEncryption: false, message[CascadeAead.SaltSizeInBytes..^CascadeAead.MacSizeInBytes]);
        Assert.True(aead.TryDecrypt(Rewrap(secret, salt, inner), out byte[]? decrypted, "aad"u8));
        Assert.Equal(s_plaintext, decrypted);

        inner[0] ^= 0x01;
        Assert.False(aead.TryDecrypt(Rewrap(secret, salt, inner), out _, "aad"u8));
    }

    private static byte[] Rewrap(byte[] secret, byte[] salt, byte[] inner)
    {
        byte[] authenticated = [.. salt, .. XChaCha20Poly1305Layer(secret, salt, forEncryption: true, inner)];
        byte[] mac = new byte[CascadeAead.MacSizeInBytes];
        CascadeAead.ComputeMac(CombinedKey(secret), "aad"u8, authenticated, mac);

        return [.. authenticated, .. mac];
    }

    private static byte[] XChaCha20Poly1305Layer(byte[] secret, byte[] salt, bool forEncryption, byte[] input)
    {
        byte[] material = new byte[CascadeAead.LayerKeySizeInBytes + CascadeAead.XChaChaNonceSizeInBytes];
        CascadeAead.DeriveXChaChaKeyAndNonce(CombinedKey(secret), salt, material);

        var cipher = new XChaCha20Poly1305();
        cipher.Init(forEncryption, new AeadParameters(new KeyParameter(material, 0, CascadeAead.LayerKeySizeInBytes), CascadeAead.TagSizeInBytes * 8, material[CascadeAead.LayerKeySizeInBytes..], "aad"u8.ToArray()));

        byte[] output = new byte[cipher.GetOutputSize(input.Length)];
        int written = cipher.ProcessBytes(input, 0, input.Length, output, 0);
        written += cipher.DoFinal(output, written);

        Assert.Equal(output.Length, written);
        return output;
    }
    [Fact]
    public void TheMac_CoversTheAssociatedDataSaltAndCiphertext_AndIsCheckedFirst()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(CascadeAead.MinimumKeySizeInBytes);
        using var aead = CascadeAead.DeriveFrom(secret, salt: default, info: default);

        byte[] message = aead.Encrypt(s_plaintext, "aad"u8);

        byte[] mac = new byte[CascadeAead.MacSizeInBytes];
        CascadeAead.ComputeMac(CombinedKey(secret), "aad"u8, message.AsSpan(0, message.Length - mac.Length), mac);
        Assert.Equal(mac, message[^CascadeAead.MacSizeInBytes..]);

        // The associated data is length-prefixed, so moving bytes between it and the message changes the MAC.
        CascadeAead.ComputeMac(CombinedKey(secret), "aad"u8.ToArray()[..2], [.. "d"u8, .. message.AsSpan(0, message.Length - mac.Length)], mac);
        Assert.NotEqual(mac, message[^CascadeAead.MacSizeInBytes..]);
    }

    [Fact]
    public void UseAfterDispose_Throws()
    {
        var aead = NewAead();
        byte[] message = aead.Encrypt(s_plaintext);

        aead.Dispose();

        Assert.Throws<ObjectDisposedException>(() => aead.Encrypt(s_plaintext));
        Assert.Throws<ObjectDisposedException>(() => aead.TryDecrypt(message, out _));
    }

    [Fact]
    public void TryDecrypt_RejectsTheWrongAssociatedDataOrKey()
    {
        using var aead = NewAead();

        byte[] message = aead.Encrypt(s_plaintext, "expected"u8);

        Assert.False(aead.TryDecrypt(message, out _, "attacker"u8));

        using var otherKey = NewAead();
        Assert.False(otherKey.TryDecrypt(message, out _, "expected"u8));
    }

    [Fact]
    public void TryDecrypt_RejectsMessagesTooShortForTheOverhead()
    {
        using var aead = NewAead();

        Assert.False(aead.TryDecrypt(new byte[CascadeAead.OverheadInBytes - 1], out _));
    }

    [Fact]
    public void KeysShorterThanTheMinimum_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CascadeAead.DeriveFrom(new byte[CascadeAead.MinimumKeySizeInBytes - 1], salt: default, info: default));
    }

    [Fact]
    public void LongerSharedSecrets_RoundTripAndAreDistinguished()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(100);

        using var aead = CascadeAead.DeriveFrom(secret, salt: default, info: default);

        byte[] message = aead.Encrypt(s_plaintext);

        Assert.True(aead.TryDecrypt(message, out byte[]? decrypted));
        Assert.Equal(s_plaintext, decrypted);

        // Every byte of the secret matters, not just a fixed-size prefix.
        secret[^1] ^= 0x01;

        using var other = CascadeAead.DeriveFrom(secret, salt: default, info: default);
        Assert.False(other.TryDecrypt(message, out _));
    }

    [Fact]
    public void DerivedKeys_DependOnTheSaltAndInfo()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(64);

        using var aead = CascadeAead.DeriveFrom(secret, salt: default, info: "a"u8);
        byte[] message = aead.Encrypt(s_plaintext);

        using var otherInfo = CascadeAead.DeriveFrom(secret, salt: default, info: "b"u8);
        Assert.False(otherInfo.TryDecrypt(message, out _));

        using var otherSalt = CascadeAead.DeriveFrom(secret, salt: "salt"u8, info: "a"u8);
        Assert.False(otherSalt.TryDecrypt(message, out _));
    }

    [Fact]
    public void RandomInstances_RoundTripAndAreIndependent()
    {
        using var aead = CascadeAead.CreateRandom();
        byte[] message = aead.Encrypt(s_plaintext, "aad"u8);

        Assert.True(aead.TryDecrypt(message, out byte[]? decrypted, "aad"u8));
        Assert.Equal(s_plaintext, decrypted);

        using var other = CascadeAead.CreateRandom();
        Assert.False(other.TryDecrypt(message, out _, "aad"u8));
    }

    /// <summary>The combined key <see cref="CascadeAead.DeriveFrom"/> derives with an empty salt and info.</summary>
    private static byte[] CombinedKey(byte[] secret) => CombinedHkdf.DeriveKey(secret, CascadeAead.CombinedKeySizeInBytes, salt: default, CascadeAead.SplitKdfInfo);

    private static CascadeAead NewAead() => CascadeAead.DeriveFrom(RandomNumberGenerator.GetBytes(CascadeAead.MinimumKeySizeInBytes), salt: default, info: default);
}
