using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly;
using MihuBot.Molly.Attestation;
using Newtonsoft.Json.Linq;

namespace MihuBot.Tests.Molly;

public sealed class MollyKeyStoreTests
{
    [Fact]
    public void FirstStart_GeneratesKeys_WhichLaterStartsLoad()
    {
        using var temp = new TempDirectory();
        string directory = Path.Combine(temp.Path, "keys");
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));

        var store = new MollyKeyStore(directory, NullLogger.Instance, time);
        IReadOnlyList<byte[]> identities = store.GetTransportIdentities();
        Assert.Equal(MollyHybridKem.PrivateKeyLength, Assert.Single(identities).Length);
        Assert.Equal(MollyKeyStore.DatabaseKeyLength, store.DatabaseKeys.Current.Length);
        Assert.Same(identities, store.GetTransportIdentities());

        var restarted = new MollyKeyStore(directory, NullLogger.Instance, time);
        Assert.Equal(identities, restarted.GetTransportIdentities());
        Assert.Equal(store.DatabaseKeys.Current, restarted.DatabaseKeys.Current);
        Assert.Equal([MollyKeyStore.FileName], Directory.GetFiles(directory).Select(Path.GetFileName));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        }
    }

    [Fact]
    public void AttestationApps_AreLoadedFromTheFile()
    {
        using var directory = new TempDirectory();
        Assert.Empty(new MollyKeyStore(directory.Path, NullLogger.Instance, TimeProvider.System).AttestationApps.Apps);

        string path = Path.Combine(directory.Path, MollyKeyStore.FileName);
        JObject keys = JObject.Parse(File.ReadAllText(path));
        keys["AttestationApps"] = new JArray(MollyTestPki.AppsConfiguration);
        File.WriteAllText(path, keys.ToString());

        MollyAttestationApp app = Assert.Single(new MollyKeyStore(directory.Path, NullLogger.Instance, TimeProvider.System).AttestationApps.Apps);
        Assert.Equal(MollyTestPki.App.PackageName, app.PackageName);
        Assert.Equal(MollyTestPki.App.SignatureDigest, app.SignatureDigest);

        keys["AttestationApps"] = new JArray("im.molly2.app:1234");
        File.WriteAllText(path, keys.ToString());
        Assert.Throws<FormatException>(() => new MollyKeyStore(directory.Path, NullLogger.Instance, TimeProvider.System));
    }

    [Fact]
    public void TransportIdentities_RotateEveryThirtyDays_KeepingTheLatestTwo()
    {
        using var directory = new TempDirectory();
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        var store = new MollyKeyStore(directory.Path, NullLogger.Instance, time);
        byte[] first = Assert.Single(store.GetTransportIdentities());

        time.Advance(MollyKeyStore.IdentityRotationInterval - TimeSpan.FromSeconds(1));
        Assert.Equal([first], store.GetTransportIdentities());

        time.Advance(TimeSpan.FromSeconds(1));
        IReadOnlyList<byte[]> rotated = store.GetTransportIdentities();
        Assert.Equal(2, rotated.Count);
        Assert.Equal(first, rotated[0]);
        Assert.Same(rotated, store.GetTransportIdentities());

        time.Advance(MollyKeyStore.IdentityRotationInterval);
        IReadOnlyList<byte[]> again = store.GetTransportIdentities();
        Assert.Equal([rotated[1], again[1]], again);
        Assert.NotEqual(rotated[1], again[1]);

        Assert.Equal(again, new MollyKeyStore(directory.Path, NullLogger.Instance, time).GetTransportIdentities());
    }

    [Fact]
    public void TransportIdentities_CanBeRotatedOnDemand()
    {
        using var directory = new TempDirectory();
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        var store = new MollyKeyStore(directory.Path, NullLogger.Instance, time);
        byte[] first = Assert.Single(store.GetTransportIdentities());

        // Back to back: nothing is dropped, as the replaced identities are kept for their retention.
        time.Advance(TimeSpan.FromDays(1));
        store.RotateTransportIdentity();
        time.Advance(TimeSpan.FromDays(1));
        store.RotateTransportIdentity();
        IReadOnlyList<byte[]> rotated = store.GetTransportIdentities();
        Assert.Equal(3, rotated.Count);
        Assert.Equal(first, rotated[0]);
        Assert.Equal(time.GetUtcNow(), store.NewestTransportIdentityCreatedAt);
        Assert.Equal(rotated, new MollyKeyStore(directory.Path, NullLogger.Instance, time).GetTransportIdentities());

        // Each is dropped once its successor is as old as the retention.
        time.Advance(MollyKeyStore.IdentityRetention - TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
        Assert.Same(rotated, store.GetTransportIdentities());

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([rotated[1], rotated[2]], store.GetTransportIdentities());

        // The newest is now due for its automatic rotation, too.
        time.Advance(TimeSpan.FromDays(1));
        IReadOnlyList<byte[]> latest = store.GetTransportIdentities();
        Assert.Equal(2, latest.Count);
        Assert.Equal(rotated[2], latest[0]);
    }

    [Fact]
    public void Protector_FollowsIdentityRotations_AndServesEncryptedDiscoveryBundles()
    {
        using var directory = new TempDirectory();
        // Separate clocks, so the store can skip ahead without the ring generating a rotating key every 30 seconds.
        var storeTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new MollyKeyStore(directory.Path, NullLogger.Instance, storeTime);
        using var server = new MollyRequestProtector(store.GetTransportIdentities, time);
        byte[] first = Convert.FromBase64String(server.GetTransportKey().DiscoveryBundle!);
        var firstId = new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(first));
        Assert.Equal(first, DecryptDiscoveryBundle(server.GetEncryptedDiscoveryBundle(firstId), first));
        Assert.Null(server.GetEncryptedDiscoveryBundle(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(server.GetTransportKey().PublicKey)))));

        storeTime.Advance(MollyKeyStore.IdentityRotationInterval);
        time.Advance(TimeSpan.FromSeconds(10));
        byte[] second = Convert.FromBase64String(server.GetTransportKey().DiscoveryBundle!);
        Assert.NotEqual(first, second);
        Assert.NotNull(server.GetEncryptedDiscoveryBundle(firstId));

        using (var oldClient = new MollyTestEnvelope(first))
        {
            Assert.True(server.TryDecryptRequest(oldClient.EncryptRequest("transport-key", timestamp: time.GetUtcNow().ToUnixTimeSeconds()), out _, out _, out _));
        }

        storeTime.Advance(MollyKeyStore.IdentityRotationInterval);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(server.GetEncryptedDiscoveryBundle(firstId));
        Assert.Equal(second, DecryptDiscoveryBundle(server.GetEncryptedDiscoveryBundle(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(second))), second));

        using var expiredClient = new MollyTestEnvelope(first);
        Assert.False(server.TryDecryptRequest(expiredClient.EncryptRequest("transport-key", timestamp: time.GetUtcNow().ToUnixTimeSeconds()), out _, out _, out _));
    }

    private static byte[]? DecryptDiscoveryBundle(byte[]? encrypted, byte[] pinnedBundle)
    {
        Assert.NotNull(encrypted);
        using CascadeAead aead = CascadeAead.DeriveFrom(SHA512.HashData(pinnedBundle), salt: default, "MihuBot.Molly.DiscoveryBundle.v1"u8);
        return aead.TryDecrypt(encrypted, out byte[]? bundle) ? bundle : null;
    }
}

public sealed class MollyHybridKemTests
{
    [Fact]
    public void Encapsulation_RoundTrips()
    {
        byte[] privateKey = MollyHybridKem.GeneratePrivateKey();
        byte[] publicKey = MollyHybridKem.GetPublicKey(privateKey);
        byte[] ciphertext = new byte[MollyHybridKem.CiphertextLength];
        byte[] expected = new byte[MollyHybridKem.SharedSecretLength];
        byte[] actual = new byte[MollyHybridKem.SharedSecretLength];

        MollyHybridKem.Encapsulate(publicKey, ciphertext, expected);
        Assert.True(MollyHybridKem.TryDecapsulate(privateKey, ciphertext, actual));
        Assert.Equal(expected, actual);

        // ML-KEM rejects implicitly: a modified ciphertext still decapsulates, but to an unrelated secret.
        ciphertext[^1] ^= 1;
        Assert.True(MollyHybridKem.TryDecapsulate(privateKey, ciphertext, actual));
        Assert.Equal(expected.AsSpan(0, 32).ToArray(), actual.AsSpan(0, 32).ToArray());
        Assert.NotEqual(expected.AsSpan(32).ToArray(), actual.AsSpan(32).ToArray());
    }

    [Theory]
    [InlineData("low-order-x25519")]
    [InlineData("length")]
    public void Decapsulation_RejectsInvalidCiphertexts(string failure)
    {
        byte[] privateKey = MollyHybridKem.GeneratePrivateKey();
        byte[] publicKey = MollyHybridKem.GetPublicKey(privateKey);
        byte[] ciphertext = new byte[MollyHybridKem.CiphertextLength];
        byte[] sharedSecret = new byte[MollyHybridKem.SharedSecretLength];
        MollyHybridKem.Encapsulate(publicKey, ciphertext, sharedSecret);

        switch (failure)
        {
            case "low-order-x25519":
                ciphertext.AsSpan(0, 32).Clear();
                break;

            default:
                ciphertext = ciphertext[..^1];
                break;
        }

        byte[] output = new byte[MollyHybridKem.SharedSecretLength];
        output.AsSpan().Fill(0xAA);
        Assert.False(MollyHybridKem.TryDecapsulate(privateKey, ciphertext, output));
        Assert.Equal(new byte[MollyHybridKem.SharedSecretLength], output);
    }
}

/// <summary>A temporary directory, deleted with everything in it on disposal.</summary>
internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("MihuBotTests_").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException) { }
    }
}
