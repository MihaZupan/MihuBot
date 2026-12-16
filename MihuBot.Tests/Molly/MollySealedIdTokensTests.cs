using System.Security.Cryptography;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly;

namespace MihuBot.Tests.Molly;

public sealed class MollySealedIdTokensTests
{
    private readonly MollySealedIdTokens _tokens = MollyTestKeys.CreateIdTokens();

    [Fact]
    public void ProtectedIds_RoundTripWithTheirIssueTime()
    {
        Guid id = Guid.NewGuid();
        DateTime issuedAt = DateTime.UtcNow;

        Assert.True(_tokens.TryUnprotect(_tokens.Protect(id, issuedAt), out Guid unprotected, out DateTime unprotectedIssuedAt));
        Assert.Equal(id, unprotected);
        Assert.Equal(issuedAt.Ticks, unprotectedIssuedAt.Ticks);
    }

    [Fact]
    public void TokensWithoutATimestamp_AreRejected()
    {
        // The format before tokens carried their issue time: just the encrypted id.
        using var aead = new XAesGcm(DeriveTokenKey());
        string token = Convert.ToBase64String(aead.Encrypt(Guid.NewGuid().ToByteArray()));

        Assert.False(_tokens.TryUnprotect(token, out _, out _));
    }


    private static byte[] DeriveTokenKey() => HKDF.DeriveKey(HashAlgorithmName.SHA512, MollyTestKeys.DatabaseKeyBytes, 32, salt: [], info: "MihuBot.Molly.MollyIdProtector.v1"u8.ToArray());

    [Fact]
    public void Tokens_DoNotRevealTheId()
    {
        Guid id = Guid.NewGuid();
        string token = _tokens.Protect(id, DateTime.UtcNow);

        Assert.DoesNotContain(id.ToString(), token, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(id.ToString("N"), token, StringComparison.OrdinalIgnoreCase);

        // The raw bytes must not appear either.
        Assert.False(Convert.FromBase64String(token).AsSpan().IndexOf(id.ToByteArray()) >= 0);
    }

    [Fact]
    public void TheSameId_ProducesADifferentTokenEachTime()
    {
        Guid id = Guid.NewGuid();

        string first = _tokens.Protect(id, DateTime.UtcNow);
        string second = _tokens.Protect(id, DateTime.UtcNow);

        Assert.NotEqual(first, second);
        Assert.Equal(id, Unprotect(first));
        Assert.Equal(id, Unprotect(second));
    }

    [Fact]
    public void TokensFromAnotherServerKey_AreRejected()
    {
        // The key is derived from the server key, so tokens don't cross deployments with different keys.
        string token = MollyTestKeys.CreateIdTokens(MollyTestKeys.OtherDatabaseKeyBytes).Protect(Guid.NewGuid(), DateTime.UtcNow);

        Assert.False(_tokens.TryUnprotect(token, out _, out _));
    }

    [Fact]
    public void TokensSurviveARestart_WhenTheServerKeyIsTheSame()
    {
        // A new process with the same server key has to keep accepting already issued tokens,
        // so clients that aren't logged in can keep pinging across a restart.
        Guid id = Guid.NewGuid();
        string token = MollyTestKeys.CreateIdTokens().Protect(id, DateTime.UtcNow);

        Assert.True(_tokens.TryUnprotect(token, out Guid unprotected, out _));
        Assert.Equal(id, unprotected);
    }

    [Fact]
    public void TheKey_MustBeLongEnough()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MollyTestKeys.CreateIdTokens(new byte[31]));
    }

    [Fact]
    public void TamperedTokens_AreRejected()
    {
        string token = _tokens.Protect(Guid.NewGuid(), DateTime.UtcNow);
        byte[] bytes = Convert.FromBase64String(token);

        // Flipping any single bit has to invalidate the MAC.
        for (int i = 0; i < bytes.Length; i++)
        {
            byte[] tampered = (byte[])bytes.Clone();
            tampered[i] ^= 0x01;

            Assert.False(_tokens.TryUnprotect(Convert.ToBase64String(tampered), out _, out _), $"Byte {i} was not covered by the MAC.");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64!")]
    [InlineData("AAAA")]
    public void MalformedTokens_AreRejected(string? token)
    {
        Assert.False(_tokens.TryUnprotect(token, out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MalformedTokensAtExpectedLength_AreRejectedWithoutThrowing(bool urlSafe)
    {
        MollySealedIdTokens tokens = MollySealedIdTokens.CreateEphemeral(urlSafe);
        string valid = tokens.Protect(Guid.NewGuid(), DateTime.UtcNow);
        string[] malformed =
        [
            "!" + valid[1..],
            valid[..(valid.Length / 2)] + "\0" + valid[(valid.Length / 2 + 1)..],
            valid[..^1] + "\uD800",
            valid[..^1] + " ",
            valid[..^4] + "====",
            new string('A', valid.Length),
        ];

        foreach (string token in malformed)
        {
            Assert.False(tokens.TryUnprotect(token, out Guid id, out DateTime timestamp));
            Assert.Equal(Guid.Empty, id);
            Assert.Equal(DateTime.MinValue, timestamp);
        }
    }

    [Fact]
    public void Tokens_HaveTheExpectedLayout()
    {
        // 32 byte cascade salt + 16 byte encrypted Guid + 8 byte encrypted timestamp + 2 16 byte layer tags + 64 byte MAC.
        byte[] bytes = Convert.FromBase64String(_tokens.Protect(Guid.NewGuid(), DateTime.UtcNow));

        Assert.Equal(32 + 16 + 8 + (2 * 16) + 64, bytes.Length);
    }

    [Fact]
    public void Salts_AreNotReusedAcrossTokens()
    {
        HashSet<string> salts = [];

        for (int i = 0; i < 1000; i++)
        {
            byte[] bytes = Convert.FromBase64String(_tokens.Protect(Guid.NewGuid(), DateTime.UtcNow));

            Assert.True(salts.Add(Convert.ToHexString(bytes.AsSpan(0, CascadeAead.SaltSizeInBytes))));
        }
    }

    [Fact]
    public void TokensOfTheWrongLength_AreRejected()
    {
        foreach (int length in (int[])[1, 16, 32, 44, 56, 63, 65, 231, 233])
        {
            Assert.False(_tokens.TryUnprotect(Convert.ToBase64String(new byte[length]), out _, out _));
        }
    }

    [Fact]
    public void TruncatedOrPaddedTokens_AreRejected()
    {
        string token = _tokens.Protect(Guid.NewGuid(), DateTime.UtcNow);

        Assert.False(_tokens.TryUnprotect(token[..^4], out _, out _));
        Assert.False(_tokens.TryUnprotect(token + "AAAA", out _, out _));
        Assert.False(_tokens.TryUnprotect(" " + token, out _, out _));
    }

    [Fact]
    public void RandomTokens_AreRejected()
    {
        // The current token length, and that of tokens sealed with XAES-256-GCM before the cascade.
        for (int i = 0; i < 64; i++)
        {
            Assert.False(_tokens.TryUnprotect(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16 + sizeof(long) + CascadeAead.OverheadInBytes)), out _, out _));
            Assert.False(_tokens.TryUnprotect(Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)), out _, out _));
        }
    }

    [Fact]
    public void ManyIds_RoundTripIndependently()
    {
        Guid[] ids = [.. Enumerable.Range(0, 100).Select(_ => Guid.NewGuid())];
        string[] tokens = [.. ids.Select(id => _tokens.Protect(id, DateTime.UtcNow))];

        Assert.Equal(ids.Length, tokens.Distinct().Count());

        for (int i = 0; i < ids.Length; i++)
        {
            Assert.Equal(ids[i], Unprotect(tokens[i]));
        }
    }

    private Guid Unprotect(string token)
    {
        Assert.True(_tokens.TryUnprotect(token, out Guid id, out _));
        return id;
    }
}
