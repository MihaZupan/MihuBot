using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly;
using MihuBot.Molly.Api;

namespace MihuBot.Tests.Molly;

public sealed class MollyKeyRotationTests
{
    [Fact]
    public void PublicKeyId_OwnsItsBytes_AndComparesTheEntireIdentifier()
    {
        byte[] bytes = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var id = new MollyPublicKeyId(bytes);
        var keys = new Dictionary<MollyPublicKeyId, string> { [id] = "key" };
        var equal = new MollyPublicKeyId(bytes);
        bytes.AsSpan().Clear();
        Assert.True(id == equal);
        Assert.True(id.Equals((object)equal));
        Assert.Equal("key", keys[equal]);

        for (int i = 0; i < 16; i++)
        {
            byte[] different = Enumerable.Range(0, 16).Select(j => (byte)j).ToArray();
            different[i] ^= 0x80;
            var other = new MollyPublicKeyId(different);
            Assert.True(id != other);
            Assert.False(id.Equals((object)other));
            Assert.False(keys.ContainsKey(other));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Header_ContainsTagMaskedRecipientSha512PrefixAndKeyEncapsulations(bool bootstrap)
    {
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes);
        byte[] recipientPublicKey = bootstrap
            ? MollyTestKeys.TransportPublicKeyBytes
            : Convert.FromBase64String(server.GetTransportKey().PublicKey);
        using var client = new MollyTestEnvelope(recipientPublicKey);
        string plaintext = MollyTestEnvelope.RequestJson(bootstrap ? "transport-key" : "ping");
        byte[] body = client.Encrypt(plaintext);

        Assert.Equal(16, MollyRequestProtector.RecipientKeyIdLength);
        Assert.Equal(16 + 32 + 1568, MollyRequestProtector.HeaderLength);
        Assert.Equal(MollyRequestProtector.HeaderLength + CascadeAead.OverheadInBytes + 2 + Encoding.UTF8.GetByteCount(plaintext), body.Length);
        byte[] recipientKeyId = SHA512.HashData(recipientPublicKey).AsSpan(0, 16).ToArray();
        for (int i = 0; i < recipientKeyId.Length; i++)
        {
            Assert.Equal((byte)(recipientKeyId[i] ^ body[body.Length - recipientKeyId.Length + i]), body[i]);
        }
        byte[] nextBody = client.Encrypt(plaintext);
        Assert.NotEqual(body.AsSpan(0, 16).ToArray(), nextBody.AsSpan(0, 16).ToArray());
        Assert.Equal(-1, body.AsSpan(0, MollyRequestProtector.HeaderLength).IndexOf(recipientPublicKey.AsSpan(0, 32)));
        byte[] originalBody = body.ToArray();
        Assert.True(server.TryDecryptRequest(body, out _, out byte[]? keys, out _));
        Assert.Equal(originalBody, body);
        CryptographicOperations.ZeroMemory(keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeyLookup_RequiresExactlyTheFirstSixteenSha512Bytes(bool bootstrap)
    {
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], TimeProvider.System);
        byte[] publicKey = bootstrap
            ? MollyTestKeys.TransportPublicKeyBytes
            : Convert.FromBase64String(keys.GetCurrentKey().PublicKey);
        byte[] hash = SHA512.HashData(publicKey);

        MollyTransportKeyRing.TransportKey? key = keys.TryGetKey(new MollyPublicKeyId(hash.AsSpan(0, 16)), out bool isBootstrap);
        Assert.NotNull(key);
        Assert.Equal(bootstrap, isBootstrap);
        Assert.Equal(publicKey, key.PublicKey);
        Assert.Equal(new MollyPublicKeyId(hash.AsSpan(0, 16)), key.KeyId);

        foreach (int length in new[] { 0, 15, 17, 32, 64 })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new MollyPublicKeyId(hash.AsSpan(0, length)));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => new MollyPublicKeyId(publicKey));
        hash[15] ^= 1;
        Assert.Null(keys.TryGetKey(new MollyPublicKeyId(hash.AsSpan(0, 16)), out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(MollyHybridKem.PrivateKeyLength - 1)]
    [InlineData(MollyHybridKem.PrivateKeyLength + 1)]
    public void Import_RejectsInvalidPrivateKeyLengths(int length)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MollyTransportKeyRing.TransportKey.Import(new byte[length]));
    }

    [Fact]
    public void GenerateCreatesIndependentKeys_AndImportPreservesTheSuppliedIdentity()
    {
        var first = MollyTransportKeyRing.TransportKey.Generate(TimeProvider.System);
        var second = MollyTransportKeyRing.TransportKey.Generate(TimeProvider.System);
        var imported = MollyTransportKeyRing.TransportKey.Import(MollyTestKeys.TransportPrivateKeyBytes);
        Assert.Equal(MollyHybridKem.PublicKeyLength, first.PublicKey.Length);
        Assert.NotEqual(first.PublicKey, second.PublicKey);
        Assert.Equal(MollyTestKeys.TransportPublicKeyBytes, imported.PublicKey);
    }

    [Fact]
    public void Import_OwnsACopyOfThePrivateKey()
    {
        byte[] privateKey = MollyTestKeys.TransportPrivateKeyBytes;
        var key = MollyTransportKeyRing.TransportKey.Import(privateKey);
        privateKey.AsSpan().Clear();
        (byte[] ciphertext, byte[] expected) = Encapsulate(MollyTestKeys.TransportPublicKeyBytes);
        byte[] actual = new byte[MollyHybridKem.SharedSecretLength];
        Assert.True(key.TryDecapsulate(ciphertext, actual));
        Assert.Equal(expected, actual);
        CryptographicOperations.ZeroMemory(expected);
        CryptographicOperations.ZeroMemory(actual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoredKey_SupportsConcurrentDerivationsWithDifferentPeers(bool imported)
    {
        var material = imported
            ? MollyTransportKeyRing.TransportKey.Import(MollyTestKeys.TransportPrivateKeyBytes)
            : MollyTransportKeyRing.TransportKey.Generate(TimeProvider.System);
        Parallel.For(0, 32, _ =>
        {
            (byte[] ciphertext, byte[] expected) = Encapsulate(material.PublicKey);
            byte[] actual = new byte[MollyHybridKem.SharedSecretLength];
            for (int i = 0; i < 2; i++)
            {
                Assert.True(material.TryDecapsulate(ciphertext, actual));
                Assert.Equal(expected, actual);
            }

            CryptographicOperations.ZeroMemory(expected);
            CryptographicOperations.ZeroMemory(actual);
        });
    }

    [Fact]
    public void KeyRotatesAtThirtySeconds_AdvertisesThirtyMinutes_AndIsRetiredAtThirtyOneMinutes()
    {
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        MollyTransportKeyResponse first = server.GetTransportKey();
        using var firstClient = new MollyTestEnvelope(first);

        Assert.NotEqual(MollyTestKeys.TransportPublicKeyBytes, Convert.FromBase64String(first.PublicKey));
        Assert.Equal(time.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds(), first.ExpiresAt);

        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(first.PublicKey, server.GetTransportKey().PublicKey);
        time.Advance(TimeSpan.FromSeconds(1));
        MollyTransportKeyResponse second = server.GetTransportKey();
        Assert.NotEqual(first.PublicKey, second.PublicKey);
        Assert.Equal(first.ExpiresAt + 30, second.ExpiresAt);
        using var secondClient = new MollyTestEnvelope(second);
        AssertAccepted(server, firstClient, time);
        AssertAccepted(server, secondClient, time);

        time.Advance(TimeSpan.FromMinutes(29) + TimeSpan.FromSeconds(30));
        Assert.Equal(first.ExpiresAt, time.GetUtcNow().ToUnixTimeSeconds());
        AssertAccepted(server, firstClient, time);
        AssertAccepted(server, secondClient, time);

        time.Advance(TimeSpan.FromSeconds(59));
        AssertAccepted(server, firstClient, time);
        AssertAccepted(server, secondClient, time);

        time.Advance(TimeSpan.FromSeconds(1));
        AssertRejected(server, firstClient, time);
        AssertAccepted(server, secondClient, time);
    }

    [Theory]
    [InlineData(0, 0, "ok")]
    [InlineData(30, 0, "invalid")]
    [InlineData(0, 30, "ok")]
    [InlineData(0, 31 * 60, "ok")]
    public void Responses_AdvertiseTheLatestKey_OnlyWhenTheRequestUsedAnOlderKey(int secondsBeforeDecryption, int secondsAfterDecryption, string status)
    {
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        MollyTransportKeyResponse first = server.GetTransportKey();
        using var client = new MollyTestEnvelope(first);
        time.Advance(TimeSpan.FromSeconds(secondsBeforeDecryption));
        byte[] body = client.EncryptRequest("ping", timestamp: time.GetUtcNow().ToUnixTimeSeconds());
        Assert.True(server.TryDecryptRequest(body, out _, out byte[]? responseKey, out MollyExchangeContext? exchange));
        time.Advance(TimeSpan.FromSeconds(secondsAfterDecryption));
        var response = new MollyApiResponse { Status = status, Data = "application result" };
        byte[] encrypted = server.EncryptResponse(response, responseKey, exchange);
        CryptographicOperations.ZeroMemory(responseKey);
        JsonElement envelope = client.DecryptResponse(encrypted);

        Assert.Equal(status, envelope.GetProperty("status").GetString());
        Assert.Equal("application result", envelope.GetProperty("data").GetString());
        bool rotated = secondsBeforeDecryption + secondsAfterDecryption != 0;
        Assert.Equal(rotated, envelope.TryGetProperty("transportKey", out JsonElement update));

        if (rotated)
        {
            MollyTransportKeyResponse advertised = update.Deserialize<MollyTransportKeyResponse>()!;
            MollyTransportKeyResponse current = server.GetTransportKey();
            Assert.NotEqual(first.PublicKey, advertised.PublicKey);
            Assert.Equal(current.PublicKey, advertised.PublicKey);
            Assert.Equal(current.ExpiresAt, advertised.ExpiresAt);

            // The client already pins the server's only identity.
            Assert.Null(advertised.DiscoveryBundle);

            using var updatedClient = new MollyTestEnvelope(advertised);
            byte[] updatedBody = updatedClient.EncryptRequest("ping", timestamp: time.GetUtcNow().ToUnixTimeSeconds());
            Assert.True(server.TryDecryptRequest(updatedBody, out _, out responseKey, out exchange));
            byte[] updatedResponse = server.EncryptResponse(response, responseKey, exchange);
            CryptographicOperations.ZeroMemory(responseKey);
            Assert.False(updatedClient.DecryptResponse(updatedResponse).TryGetProperty("transportKey", out _));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestsToTheCurrentKey_OnlyGetAnUpdate_WhenTheirPinIsStale(bool stalePin)
    {
        byte[][] identities = [MollyTestKeys.TransportPrivateKeyBytes, MollyTestKeys.OtherTransportPrivateKeyBytes];
        using var server = new MollyRequestProtector(() => identities);
        MollyTransportKeyResponse current = server.GetTransportKey();
        using var client = new MollyTestEnvelope(current);

        byte[] pinnedBundle = stalePin ? MollyTestKeys.TransportPublicKeyBytes : MollyTestKeys.OtherTransportPublicKeyBytes;
        string json = MollyTestEnvelope.RequestJson("ping", discoveryKeyId: MollyTestEnvelope.DiscoveryKeyIdOf(pinnedBundle));

        Assert.True(server.TryDecryptRequest(client.Encrypt(json), out _, out byte[]? responseKey, out MollyExchangeContext? exchange));
        JsonElement response = client.DecryptResponse(server.EncryptResponse(new MollyApiResponse { Status = "ok" }, responseKey, exchange));

        Assert.Equal(stalePin, response.TryGetProperty("transportKey", out JsonElement update));

        if (stalePin)
        {
            Assert.Equal(current.PublicKey, update.GetProperty("publicKey").GetString());
            Assert.Equal(Convert.ToBase64String(MollyTestKeys.OtherTransportPublicKeyBytes), update.GetProperty("discoveryBundle").GetString());
        }
    }

    [Theory]
    [InlineData("previous", true)]
    [InlineData("newest", false)]
    public void KeyUpdates_OnlyCarryTheDiscoveryBundle_WhenTheClientDoesntPinTheNewest(string pinned, bool includesBundle)
    {
        var time = new ManualTimeProvider();
        byte[][] identities = [MollyTestKeys.TransportPrivateKeyBytes, MollyTestKeys.OtherTransportPrivateKeyBytes];
        using var server = new MollyRequestProtector(() => identities, time);
        using var client = new MollyTestEnvelope(server.GetTransportKey());
        time.Advance(MollyTransportKeyRing.RotationInterval);

        byte[] pinnedBundle = pinned == "newest" ? MollyTestKeys.OtherTransportPublicKeyBytes : MollyTestKeys.TransportPublicKeyBytes;
        string json = MollyTestEnvelope.RequestJson("ping", timestamp: time.GetUtcNow().ToUnixTimeSeconds(), discoveryKeyId: MollyTestEnvelope.DiscoveryKeyIdOf(pinnedBundle));

        Assert.True(server.TryDecryptRequest(client.Encrypt(json), out _, out byte[]? responseKey, out MollyExchangeContext? exchange));
        JsonElement update = client.DecryptResponse(server.EncryptResponse(new MollyApiResponse { Status = "ok" }, responseKey, exchange)).GetProperty("transportKey");

        Assert.Equal(server.GetTransportKey().PublicKey, update.GetProperty("publicKey").GetString());
        Assert.Equal(includesBundle, update.TryGetProperty("discoveryBundle", out JsonElement bundle));

        if (includesBundle)
        {
            Assert.Equal(Convert.ToBase64String(MollyTestKeys.OtherTransportPublicKeyBytes), bundle.GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Discovery_OnlyReturnsTheDiscoveryBundle_WhenSealedToAnOlderIdentity(bool sealedToNewest)
    {
        byte[][] identities = [MollyTestKeys.TransportPrivateKeyBytes, MollyTestKeys.OtherTransportPrivateKeyBytes];
        using var server = new MollyRequestProtector(() => identities);
        using var client = new MollyTestEnvelope(sealedToNewest ? MollyTestKeys.OtherTransportPublicKeyBytes : MollyTestKeys.TransportPublicKeyBytes);

        Assert.True(server.TryDecryptRequest(client.EncryptRequest("transport-key"), out _, out _, out MollyExchangeContext? exchange));
        MollyTransportKeyResponse descriptor = server.GetTransportKey(exchange);

        Assert.Equal(server.GetTransportKey().PublicKey, descriptor.PublicKey);
        Assert.Equal(sealedToNewest ? null : Convert.ToBase64String(MollyTestKeys.OtherTransportPublicKeyBytes), descriptor.DiscoveryBundle);
    }

    [Theory]
    [InlineData("transport-key", "valid")]
    [InlineData("ping", "missing")]
    [InlineData("ping", "short")]
    [InlineData("ping", "whitespace")]
    public void DiscoveryKeyIds_AreRejected_WhenMissingOrMalformedOrInDiscovery(string action, string kind)
    {
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes);
        using var client = new MollyTestEnvelope(action == "ping" ? Convert.FromBase64String(server.GetTransportKey().PublicKey) : MollyTestKeys.TransportPublicKeyBytes);
        string keyId = MollyTestEnvelope.DiscoveryKeyIdOf(MollyTestKeys.TransportPublicKeyBytes);

        string? encoded = kind switch
        {
            "missing" => null,
            "short" => Convert.ToBase64String(new byte[MollyRequestProtector.RecipientKeyIdLength - 1]),
            "whitespace" => keyId.Insert(4, " ").Substring(0, keyId.Length),
            _ => keyId,
        };

        Assert.False(server.TryDecryptRequest(client.Encrypt(MollyTestEnvelope.RequestJson(action, discoveryKeyId: encoded)), out _, out _, out _));
    }

    [Fact]
    public void DelayedMaintenance_ReplacesExpiredKeys()
    {
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        using var oldClient = new MollyTestEnvelope(server.GetTransportKey());
        time.Advance(TimeSpan.FromMinutes(62));
        MollyTransportKeyResponse current = server.GetTransportKey();
        Assert.Equal(time.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds(), current.ExpiresAt);
        AssertRejected(server, oldClient, time);
        using var client = new MollyTestEnvelope(current);
        AssertAccepted(server, client, time);
    }

    [Fact]
    public void MaintenanceTimer_RotatesAndExpiresKeysWithoutAnyRequests()
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        MollyTransportKeyResponse first = keys.GetCurrentKey();
        time.Advance(TimeSpan.FromSeconds(30));
        MollyTransportKeyResponse second = keys.GetCurrentKey();
        Assert.NotEqual(first.PublicKey, second.PublicKey);
        AssertKeyAvailable(keys, first);
        AssertKeyAvailable(keys, second);

        time.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(30));
        Assert.Null(keys.TryGetKey(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(first.PublicKey))), out _));
        AssertKeyAvailable(keys, second);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Null(keys.TryGetKey(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(second.PublicKey))), out _));
        Assert.NotEqual(second.PublicKey, keys.GetCurrentKey().PublicKey);
    }

    [Fact]
    public void FrequentRotation_RetainsAllUnretiredKeys_AndRemovesExpiredKeys()
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        List<MollyTransportKeyResponse> descriptors = [keys.GetCurrentKey()];

        for (int i = 0; i < 180; i++)
        {
            time.Advance(TimeSpan.FromSeconds(30));
            MollyTransportKeyResponse current = keys.GetCurrentKey();
            Assert.NotEqual(descriptors[^1].PublicKey, current.PublicKey);
            Assert.Equal(time.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds(), current.ExpiresAt);
            descriptors.Add(current);
        }

        int retained = 0;

        foreach (MollyTransportKeyResponse descriptor in descriptors)
        {
            if (descriptor.ExpiresAt + 60 > time.GetUtcNow().ToUnixTimeSeconds())
            {
                AssertKeyAvailable(keys, descriptor);
                retained++;
            }
            else
            {
                var keyId = new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(descriptor.PublicKey)));
                Assert.Null(keys.TryGetKey(keyId, out _));
            }
        }

        Assert.Equal(62, retained);
    }

    [Fact]
    public void Descriptor_IsCachedUntilRotation_AndSharedByDiscoveryAndKeyUpdates()
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        MollyTransportKeyResponse first = keys.GetCurrentKey();
        var firstKeyId = new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(first.PublicKey)));
        Assert.Same(first, keys.GetCurrentKey());
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Same(first, keys.GetCurrentKey());

        time.Advance(TimeSpan.FromSeconds(20));
        MollyTransportKeyResponse second = keys.GetCurrentKey();
        Assert.NotSame(first, second);
        Assert.Same(second, keys.GetCurrentKey());
        Assert.Same(second, keys.GetKeyUpdate(firstKeyId, discoveryKeyId: null));

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Same(second, keys.GetCurrentKey());
        Assert.Same(second, keys.GetKeyUpdate(firstKeyId, discoveryKeyId: null));

        var identityId = new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(MollyTestKeys.TransportPublicKeyBytes));
        MollyTransportKeyResponse keyOnly = keys.GetCurrentKey(identityId);
        Assert.Null(keyOnly.DiscoveryBundle);
        Assert.Equal(second.PublicKey, keyOnly.PublicKey);
        Assert.Equal(second.ExpiresAt, keyOnly.ExpiresAt);
        Assert.Same(keyOnly, keys.GetKeyUpdate(firstKeyId, identityId));
    }

    [Fact]
    public void ApplicationKeyRotation_RetainsAllConfiguredDiscoveryKeys()
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing(new[] { MollyTestKeys.TransportPrivateKeyBytes, MollyTestKeys.OtherTransportPrivateKeyBytes }, time);
        MollyTransportKeyResponse first = keys.GetCurrentKey();
        time.Advance(TimeSpan.FromMinutes(32));
        MollyTransportKeyResponse current = keys.GetCurrentKey();

        Assert.NotEqual(first.PublicKey, current.PublicKey);
        Assert.Equal(Convert.ToBase64String(MollyTestKeys.OtherTransportPublicKeyBytes), current.DiscoveryBundle);

        foreach (byte[] publicKey in new[] { MollyTestKeys.TransportPublicKeyBytes, MollyTestKeys.OtherTransportPublicKeyBytes })
        {
            Assert.NotNull(keys.TryGetKey(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(publicKey)), out bool bootstrap));
            Assert.True(bootstrap);
        }
    }

    [Fact]
    public void ReadsUseThePublishedSnapshot_UntilMaintenanceRuns()
    {
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        MollyTransportKeyResponse first = server.GetTransportKey();
        using var client = new MollyTestEnvelope(first);
        time.Advance(TimeSpan.FromMinutes(32), runTimers: false);
        Assert.Equal(first.PublicKey, server.GetTransportKey().PublicKey);
        AssertAccepted(server, client, time);
        time.Advance(TimeSpan.Zero);
        Assert.NotEqual(first.PublicKey, server.GetTransportKey().PublicKey);
        AssertRejected(server, client, time);
    }

    [Fact]
    public void BackwardWallClockChange_RetainsKeyUntilItsUtcDeadline()
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        MollyTransportKeyResponse first = keys.GetCurrentKey();
        time.UtcNow -= TimeSpan.FromDays(1);
        time.Advance(TimeSpan.FromMinutes(32));
        AssertKeyAvailable(keys, first);
        Assert.Equal(first.PublicKey, keys.GetCurrentKey().PublicKey);

        time.UtcNow = DateTimeOffset.FromUnixTimeSeconds(first.ExpiresAt).AddSeconds(50);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(keys.TryGetKey(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(first.PublicKey))), out _));
        Assert.NotEqual(first.PublicKey, keys.GetCurrentKey().PublicKey);
    }

    [Fact]
    public void Exchanges_ReportTheAgeOfTheirTransportKey()
    {
        // Attested logins rely on this to bound how old their attestation can be.
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        using var client = new MollyTestEnvelope(server.GetTransportKey());
        time.Advance(TimeSpan.FromSeconds(150));

        Assert.True(server.TryDecryptRequest(client.EncryptRequest("ping", timestamp: time.GetUtcNow().ToUnixTimeSeconds()), out _, out byte[]? keys, out MollyExchangeContext? exchange));
        CryptographicOperations.ZeroMemory(keys);

        Assert.Equal(TimeSpan.FromSeconds(150), exchange.RecipientKeyAge);
    }

    [Fact]
    public void ForwardWallClockChange_ExpiresKeyOnNextMaintenanceTick()
    {
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        using var client = new MollyTestEnvelope(server.GetTransportKey());
        time.UtcNow += TimeSpan.FromDays(1);
        AssertAccepted(server, client, time);
        time.Advance(TimeSpan.FromSeconds(10));
        AssertRejected(server, client, time);
    }

    [Fact]
    public void KeyReads_DoNotConsultTheClock()
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        MollyTransportKeyResponse first = keys.GetCurrentKey();
        (byte[] rotatingCiphertext, _) = Encapsulate(Convert.FromBase64String(first.PublicKey));
        (byte[] identityCiphertext, _) = Encapsulate(MollyTestKeys.TransportPublicKeyBytes);
        byte[] shared = new byte[MollyHybridKem.SharedSecretLength];
        time.ThrowOnRead = true;

        Assert.Equal(first.PublicKey, keys.GetCurrentKey().PublicKey);
        Assert.True(keys.TryDecapsulate(KeyIdOf(first), rotatingCiphertext, shared, out bool bootstrap, out _, out _));
        Assert.False(bootstrap);
        Assert.True(keys.TryDecapsulate(KeyIdOf(MollyTestKeys.TransportPublicKeyBytes), identityCiphertext, shared, out bootstrap, out _, out _));
        Assert.True(bootstrap);
        Assert.False(keys.TryDecapsulate(KeyIdOf(MollyTestKeys.OtherTransportPublicKeyBytes), identityCiphertext, shared, out _, out _, out _));
        CryptographicOperations.ZeroMemory(shared);
    }

    [Fact]
    public async Task Readers_DoNotWaitForMaintenance()
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        MollyTransportKeyResponse first = keys.GetCurrentKey();
        (byte[] rotatingCiphertext, _) = Encapsulate(Convert.FromBase64String(first.PublicKey));
        (byte[] identityCiphertext, _) = Encapsulate(MollyTestKeys.TransportPublicKeyBytes);
        var enteredMaintenance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeMaintenance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.BeforeUtcNowRead = () =>
        {
            enteredMaintenance.TrySetResult();
            resumeMaintenance.Task.GetAwaiter().GetResult();
        };

        Task maintenance = Task.Run(() => time.Advance(TimeSpan.FromSeconds(30)));
        try
        {
            await enteredMaintenance.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Run(() =>
            {
                Assert.Equal(first.PublicKey, keys.GetCurrentKey().PublicKey);
                byte[] shared = new byte[MollyHybridKem.SharedSecretLength];
                Assert.True(keys.TryDecapsulate(KeyIdOf(first), rotatingCiphertext, shared, out _, out _, out _));
                Assert.True(keys.TryDecapsulate(KeyIdOf(MollyTestKeys.TransportPublicKeyBytes), identityCiphertext, shared, out _, out _, out _));
                CryptographicOperations.ZeroMemory(shared);
            }).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            resumeMaintenance.TrySetResult();
            await maintenance.WaitAsync(TimeSpan.FromSeconds(10));
            time.BeforeUtcNowRead = null;
        }

        Assert.NotEqual(first.PublicKey, keys.GetCurrentKey().PublicKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingReferences_RemainUsableAfterRetirementOrShutdown(bool bootstrap)
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        MollyTransportKeyResponse first = keys.GetCurrentKey();
        byte[] recipientPublicKey = bootstrap ? MollyTestKeys.TransportPublicKeyBytes : Convert.FromBase64String(first.PublicKey);
        var recipientKeyId = new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(recipientPublicKey));
        MollyTransportKeyRing.TransportKey? key = keys.TryGetKey(recipientKeyId, out bool isBootstrap);
        Assert.NotNull(key);
        Assert.Equal(bootstrap, isBootstrap);
        (byte[] ciphertext, byte[] expected) = Encapsulate(key.PublicKey);
        byte[] actual = new byte[MollyHybridKem.SharedSecretLength];

        if (bootstrap)
        {
            keys.Dispose();
        }
        else
        {
            time.Advance(TimeSpan.FromMinutes(32));
            Assert.Null(keys.TryGetKey(recipientKeyId, out _));
        }

        Assert.True(key.TryDecapsulate(ciphertext, actual));
        Assert.Equal(expected, actual);
        CryptographicOperations.ZeroMemory(expected);
        CryptographicOperations.ZeroMemory(actual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetirementBetweenLookupAndDerivation_DoesNotInvalidateReaders(bool bootstrap)
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        byte[] recipientPublicKey = bootstrap
            ? MollyTestKeys.TransportPublicKeyBytes
            : Convert.FromBase64String(keys.GetCurrentKey().PublicKey);
        var recipientKeyId = new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(recipientPublicKey));
        MollyTransportKeyRing.TransportKey? candidate = keys.TryGetKey(recipientKeyId, out _);
        Assert.NotNull(candidate);

        if (bootstrap)
        {
            keys.Dispose();
        }
        else
        {
            time.Advance(TimeSpan.FromMinutes(32));
        }

        (byte[] ciphertext, byte[] expected) = Encapsulate(recipientPublicKey);
        Parallel.For(0, 16, _ =>
        {
            byte[] shared = new byte[MollyHybridKem.SharedSecretLength];
            Assert.True(candidate.TryDecapsulate(ciphertext, shared));
            Assert.Equal(expected, shared);
            CryptographicOperations.ZeroMemory(shared);
        });
        CryptographicOperations.ZeroMemory(expected);

        if (!bootstrap)
        {
            Assert.False(keys.TryDecapsulate(recipientKeyId, ciphertext, new byte[MollyHybridKem.SharedSecretLength], out _, out _, out _));
            AssertKeyAvailable(keys, keys.GetCurrentKey());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreferencedKeys_CanBeCollectedAfterRetirementOrShutdown(bool shutdown)
    {
        var time = new ManualTimeProvider();
        using var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        WeakReference reference = CaptureCurrentKeyReference(keys);
        if (shutdown)
        {
            keys.Dispose();
        }
        else
        {
            time.Advance(TimeSpan.FromMinutes(32));
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(reference.IsAlive);
        GC.KeepAlive(keys);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CaptureCurrentKeyReference(MollyTransportKeyRing keys)
    {
        MollyTransportKeyRing.TransportKey? key = keys.TryGetKey(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(keys.GetCurrentKey().PublicKey))), out _);
        Assert.NotNull(key);
        return new WeakReference(key);
    }

    [Fact]
    public void Restart_DoesNotRecoverPreviousTransportKeysFromTheIdentity()
    {
        var time = new ManualTimeProvider();
        MollyTransportKeyResponse previous;
        using (var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time))
        {
            previous = server.GetTransportKey();
        }

        using var restarted = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        using var oldClient = new MollyTestEnvelope(previous);
        AssertRejected(restarted, oldClient, time);
        Assert.NotEqual(previous.PublicKey, restarted.GetTransportKey().PublicKey);
        using var newClient = new MollyTestEnvelope(restarted.GetTransportKey());
        AssertAccepted(restarted, newClient, time);
    }

    [Fact]
    public void ConcurrentDiscovery_PublishesOnlyOneKeyPerRotation()
    {
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        MollyTransportKeyResponse first = server.GetTransportKey();
        time.Advance(TimeSpan.FromSeconds(30));
        string[] publicKeys = new string[32];
        Parallel.For(0, publicKeys.Length, i =>
        {
            MollyTransportKeyResponse key = server.GetTransportKey();
            publicKeys[i] = key.PublicKey;
            using var client = new MollyTestEnvelope(key);
            AssertAccepted(server, client, time);
        });
        Assert.Single(publicKeys.Distinct());
        Assert.DoesNotContain(first.PublicKey, publicKeys);
    }

    [Theory]
    [InlineData("login", null)]
    [InlineData("ping", null)]
    [InlineData("alert", null)]
    [InlineData("associate", null)]
    [InlineData("unknown", null)]
    [InlineData("transport-key", "{}")]
    public void StaticKey_CannotCarryApplicationRequestsOrData(string action, string? data)
    {
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes);
        using var bootstrap = new MollyTestEnvelope();
        Assert.False(server.TryDecryptRequest(bootstrap.Encrypt(MollyTestEnvelope.RequestJson(action, data, discoveryKeyId: null)), out _, out _, out _));
    }

    [Fact]
    public void Bootstrap_ReturnsOnlyPublicKeyMetadata_AndIsFreshAndReplayProtected()
    {
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        using var bootstrap = new MollyTestEnvelope();
        byte[] body = bootstrap.EncryptRequest("transport-key", timestamp: time.GetUtcNow().ToUnixTimeSeconds());
        Assert.True(server.TryDecryptRequest(body, out MollyApiRequest? request, out byte[]? sessionKey, out MollyExchangeContext? exchange));
        Assert.Equal("transport-key", request.Action);
        byte[] response = server.EncryptResponse(new MollyApiResponse { Status = "ok", Data = server.GetTransportKey() }, sessionKey, exchange);
        CryptographicOperations.ZeroMemory(sessionKey);
        JsonElement envelope = bootstrap.DecryptResponse(response);
        Assert.False(envelope.TryGetProperty("transportKey", out _));
        JsonElement data = envelope.GetProperty("data");
        Assert.Equal(new[] { "discoveryBundle", "expiresAt", "publicKey" },
            data.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Convert.ToBase64String(MollyTestKeys.TransportPublicKeyBytes), data.GetProperty("discoveryBundle").GetString());
        Assert.False(server.TryDecryptRequest(body, out _, out _, out _));
        Assert.False(server.TryDecryptRequest(bootstrap.EncryptRequest("transport-key",
            timestamp: time.GetUtcNow().AddMinutes(-1).ToUnixTimeSeconds()), out _, out _, out _));
    }

    [Fact]
    public void RotatingKey_CannotBeUsedForBootstrap()
    {
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes);
        using var client = new MollyTestEnvelope(server.GetTransportKey());
        Assert.False(server.TryDecryptRequest(client.EncryptRequest("transport-key"), out _, out _, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(47)]
    [InlineData(48)]
    [InlineData(100)]
    [InlineData(180)]
    [InlineData(181)]
    [InlineData(1748)]
    public void ModifiedHeader_IsRejected(int offset)
    {
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes);
        using var client = new MollyTestEnvelope(server.GetTransportKey());
        byte[] body = client.EncryptRequest("ping");
        body[offset] ^= 0x80;
        Assert.False(server.TryDecryptRequest(body, out _, out _, out _));
    }

    [Fact]
    public void SubstitutionWithAnotherValidRecipientKey_IsRejected()
    {
        var time = new ManualTimeProvider();
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, time);
        using var oldClient = new MollyTestEnvelope(server.GetTransportKey());
        time.Advance(TimeSpan.FromSeconds(30));
        MollyTransportKeyResponse next = server.GetTransportKey();
        byte[] body = oldClient.EncryptRequest("ping", timestamp: time.GetUtcNow().ToUnixTimeSeconds());
        MollyTestEnvelope.MaskRequestBody(body);
        MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(next.PublicKey)).CopyTo(body, 0);
        MollyTestEnvelope.MaskRequestBody(body);
        Assert.False(server.TryDecryptRequest(body, out _, out _, out _));
    }

    [Fact]
    public void EnvelopeWithoutItsKeyHeader_IsRejected()
    {
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes);
        using var client = new MollyTestEnvelope(server.GetTransportKey());
        byte[] body = client.EncryptRequest("ping");
        Assert.False(server.TryDecryptRequest(body.AsSpan(16), out _, out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResponseKeys_AreSeparatedFromRequestsAndOtherExchanges(bool bootstrap)
    {
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes);
        using var client = bootstrap ? new MollyTestEnvelope() : new MollyTestEnvelope(server.GetTransportKey());
        string action = bootstrap ? "transport-key" : "ping";
        byte[] body = client.EncryptRequest(action);
        Assert.True(server.TryDecryptRequest(body, out _, out byte[]? responseKey, out MollyExchangeContext? exchange));
        Assert.Equal(MollyRequestProtector.SessionKeyLength, responseKey.Length);
        byte[] response = server.EncryptResponse(new MollyApiResponse { Status = "ok" }, responseKey, exchange);
        using var responseCipher = CascadeAead.DeriveFrom(responseKey, salt: default, MollyRequestProtector.ResponseAeadInfo);
        MollyTestEnvelope.MaskRequestBody(body);
        Assert.False(responseCipher.TryDecrypt(body.AsSpan(MollyRequestProtector.HeaderLength), out _));
        Assert.Equal("ok", client.DecryptResponse(response).GetProperty("status").GetString());
        CryptographicOperations.ZeroMemory(responseKey);

        Assert.True(server.TryDecryptRequest(client.EncryptRequest(action), out _, out byte[]? nextKeys, out _));
        Assert.Equal(MollyRequestProtector.SessionKeyLength, nextKeys.Length);
        using var nextResponseCipher = CascadeAead.DeriveFrom(nextKeys, salt: default, MollyRequestProtector.ResponseAeadInfo);
        Assert.False(nextResponseCipher.TryDecrypt(response, out _));
        CryptographicOperations.ZeroMemory(nextKeys);
    }

    [Fact]
    public void CompromisedIdentity_CannotDecryptRecordedApplicationTraffic()
    {
        using var server = new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes);
        MollyTransportKeyResponse descriptor = server.GetTransportKey();
        using var client = new MollyTestEnvelope(descriptor);
        byte[] body = client.EncryptRequest("ping");
        Assert.True(server.TryDecryptRequest(body, out _, out byte[]? sessionKeys, out MollyExchangeContext? exchange));
        byte[] response = server.EncryptResponse(new MollyApiResponse { Status = "ok" }, sessionKeys, exchange);
        CryptographicOperations.ZeroMemory(sessionKeys);

        var stolenIdentity = MollyTransportKeyRing.TransportKey.Import(MollyTestKeys.TransportPrivateKeyBytes);
        byte[] shared = new byte[MollyHybridKem.SharedSecretLength];
        byte[] unmaskedBody = body.ToArray();
        MollyTestEnvelope.MaskRequestBody(unmaskedBody);
        _ = stolenIdentity.TryDecapsulate(unmaskedBody.AsSpan(16, MollyHybridKem.CiphertextLength), shared);
        byte[] guessedKeys = CombinedHkdf.DeriveKey(shared, 2 * MollyRequestProtector.SessionKeyLength, salt: unmaskedBody.AsSpan(0, MollyRequestProtector.HeaderLength), "MihuBot.Molly.MollyRequestProtector.v3"u8);
        using var requestCipher = CascadeAead.DeriveFrom(guessedKeys.AsSpan(0, MollyRequestProtector.SessionKeyLength), salt: default, MollyRequestProtector.RequestAeadInfo);
        using var responseCipher = CascadeAead.DeriveFrom(guessedKeys.AsSpan(MollyRequestProtector.SessionKeyLength), salt: default, MollyRequestProtector.ResponseAeadInfo);
        Assert.False(requestCipher.TryDecrypt(unmaskedBody.AsSpan(MollyRequestProtector.HeaderLength), out _));
        Assert.False(responseCipher.TryDecrypt(response, out _));
        CryptographicOperations.ZeroMemory(shared);
        CryptographicOperations.ZeroMemory(guessedKeys);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public void Dispose_StopsMaintenanceAndPreventsFurtherLookup(int minutes)
    {
        var time = new ManualTimeProvider();
        var keys = new MollyTransportKeyRing([MollyTestKeys.TransportPrivateKeyBytes], time);
        MollyTransportKeyResponse current = keys.GetCurrentKey();
        time.Advance(TimeSpan.FromMinutes(minutes));
        keys.Dispose();
        keys.Dispose();
        Assert.Throws<ObjectDisposedException>(() => keys.GetCurrentKey());
        Assert.Throws<ObjectDisposedException>(() => keys.TryGetKey(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(current.PublicKey))), out _));
        time.ThrowOnRead = true;
        time.Advance(TimeSpan.FromHours(2));
    }

    private static (byte[] Ciphertext, byte[] SharedSecret) Encapsulate(byte[] publicKey)
    {
        byte[] ciphertext = new byte[MollyHybridKem.CiphertextLength];
        byte[] sharedSecret = new byte[MollyHybridKem.SharedSecretLength];
        MollyHybridKem.Encapsulate(publicKey, ciphertext, sharedSecret);
        return (ciphertext, sharedSecret);
    }

    private static MollyPublicKeyId KeyIdOf(byte[] publicKey) => new(MollyTestEnvelope.GetRecipientKeyId(publicKey));

    private static MollyPublicKeyId KeyIdOf(MollyTransportKeyResponse descriptor) => KeyIdOf(Convert.FromBase64String(descriptor.PublicKey));

    private static void AssertKeyAvailable(MollyTransportKeyRing keys, MollyTransportKeyResponse descriptor)
    {
        MollyTransportKeyRing.TransportKey? material = keys.TryGetKey(new MollyPublicKeyId(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(descriptor.PublicKey))), out bool bootstrap);
        Assert.NotNull(material);
        Assert.False(bootstrap);
    }

    private static void AssertAccepted(MollyRequestProtector server, MollyTestEnvelope client, TimeProvider time)
    {
        Assert.True(server.TryDecryptRequest(client.EncryptRequest("ping", timestamp: time.GetUtcNow().ToUnixTimeSeconds()), out _, out byte[]? keys, out _));
        CryptographicOperations.ZeroMemory(keys);
    }

    private static void AssertRejected(MollyRequestProtector server, MollyTestEnvelope client, TimeProvider time)
    {
        Assert.False(server.TryDecryptRequest(client.EncryptRequest("ping", timestamp: time.GetUtcNow().ToUnixTimeSeconds()), out MollyApiRequest? request, out byte[]? keys, out MollyExchangeContext? exchange));
        Assert.Null(request);
        Assert.Null(keys);
        Assert.Null(exchange);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _timestamp;
        public bool ThrowOnRead { get; set; }
        public Action? BeforeUtcNowRead { get; set; }
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        public override DateTimeOffset GetUtcNow()
        {
            Assert.False(ThrowOnRead);
            BeforeUtcNowRead?.Invoke();
            return UtcNow;
        }

        public override long GetTimestamp()
        {
            Assert.False(ThrowOnRead);
            return _timestamp;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan duration, bool runTimers = true)
        {
            UtcNow += duration;
            _timestamp += duration.Ticks;
            if (runTimers)
            {
                foreach (ManualTimer timer in _timers.ToArray())
                {
                    timer.FireIfDue();
                }
            }
        }

        private sealed class ManualTimer(ManualTimeProvider time, TimerCallback callback, object? state) : ITimer
        {
            private long _due = long.MaxValue;
            private long _period;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(TimeSpan.FromSeconds(10), period);
                if (_disposed)
                {
                    return false;
                }

                _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : time._timestamp + dueTime.Ticks;
                _period = period.Ticks;
                return true;
            }

            public void FireIfDue()
            {
                if (!_disposed && _due <= time._timestamp)
                {
                    _due += ((time._timestamp - _due) / _period + 1) * _period;
                    callback(state);
                }
            }

            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
