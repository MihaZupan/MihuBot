using MihuBot.Storage;

namespace MihuBot.Tests;

public sealed class StorageSasTokenTests
{
    private const string SasKey = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKL";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTripsExpirationAndWriteAccess(bool writeAccess)
    {
        using var sas = new StorageSasToken(SasKey);
        DateTime expiration = new(2030, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc);

        string token = sas.Protect("/s/container/file.txt", expiration, writeAccess);

        Assert.True(sas.TryUnprotect(token, "/s/container/file.txt", out DateTime actualExpiration, out bool actualWriteAccess));
        Assert.Equal(expiration, actualExpiration);
        Assert.Equal(writeAccess, actualWriteAccess);
    }

    [Fact]
    public void RejectsOtherScopesKeysAndTampering()
    {
        using var sas = new StorageSasToken(SasKey);
        string token = sas.Protect("container", DateTime.UtcNow.AddHours(1), writeAccess: true);

        Assert.False(sas.TryUnprotect(token, "container2", out _, out _));
        Assert.False(sas.TryUnprotect(token, "/s/container/file.txt", out _, out _));

        using var otherKey = new StorageSasToken(SasKey + "x");
        Assert.False(otherKey.TryUnprotect(token, "container", out _, out _));

        char[] tampered = token.ToCharArray();
        tampered[30] = tampered[30] == 'A' ? 'B' : 'A';
        Assert.False(sas.TryUnprotect(new string(tampered), "container", out _, out _));

        Assert.False(sas.TryUnprotect(token[..^1], "container", out _, out _));
        Assert.False(sas.TryUnprotect(null, "container", out _, out _));
        Assert.True(sas.TryUnprotect(token, "container", out _, out _));
    }
}
