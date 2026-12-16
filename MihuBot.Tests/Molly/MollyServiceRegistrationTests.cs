using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MihuBot.Configuration;
using MihuBot.Molly;
using MihuBot.Molly.Api;
using MihuBot.Molly.Attestation;
using MihuBot.Molly.Sharing;

namespace MihuBot.Tests.Molly;

public sealed class MollyServiceRegistrationTests
{
    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    [Fact]
    public void AddMollyServices_RegistersEverythingTheEndpointsNeed()
    {
        using var directory = new TempDirectory();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Configuration(
            ("Molly:Enabled", "true"),
            ("Molly:KeyDirectory", directory.Path)));
        services.AddMollyServices();

        using ServiceProvider provider = services.BuildServiceProvider();
        var isService = provider.GetRequiredService<IServiceProviderIsService>();

        Assert.NotNull(provider.GetService<MollyRateLimiter>());
        Assert.NotNull(provider.GetService<MollyRequestProtector>());
        Assert.Same(provider.GetRequiredService<MollyKeyStore>().DatabaseKeys, provider.GetService<MollyDatabaseKeys>());
        Assert.True(File.Exists(Path.Combine(directory.Path, MollyKeyStore.FileName)));

        // These also need a database and loggers, so only their registration is checked.
        Assert.True(isService.IsService(typeof(MollyService)));
        Assert.True(isService.IsService(typeof(MollyShareService)));
        Assert.True(isService.IsService(typeof(MollyAttestationService)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfiguredDiscoveryKeys_AllAuthenticateDiscovery_AndAdvertiseTheLastKey(bool reverseOrder)
    {
        byte[][] privateKeys = [MollyTestKeys.TransportPrivateKeyBytes, MollyTestKeys.OtherTransportPrivateKeyBytes];
        byte[][] publicKeys = [MollyTestKeys.TransportPublicKeyBytes, MollyTestKeys.OtherTransportPublicKeyBytes];

        if (reverseOrder)
        {
            Array.Reverse(privateKeys);
            Array.Reverse(publicKeys);
        }

        using var server = new MollyRequestProtector(() => privateKeys);

        foreach (byte[] publicKey in publicKeys)
        {
            using var bootstrap = new MollyTestEnvelope(publicKey);
            Assert.True(server.TryDecryptRequest(bootstrap.EncryptRequest("transport-key"), out _, out byte[]? responseKey, out MollyExchangeContext? exchange));
            byte[] response = server.EncryptResponse(new MollyApiResponse { Status = "ok", Data = server.GetTransportKey() }, responseKey, exchange);
            CryptographicOperations.ZeroMemory(responseKey);
            var data = bootstrap.DecryptResponse(response).GetProperty("data");
            Assert.Equal(Convert.ToBase64String(publicKeys[^1]), data.GetProperty("discoveryBundle").GetString());
            Assert.Equal(server.GetTransportKey().PublicKey, data.GetProperty("publicKey").GetString());
            Assert.DoesNotContain(Convert.FromBase64String(data.GetProperty("publicKey").GetString()!), publicKeys);
            Assert.False(server.TryDecryptRequest(bootstrap.EncryptRequest("ping"), out _, out _, out _));
            Assert.False(server.TryDecryptRequest(bootstrap.EncryptRequest("transport-key", "{}"), out _, out _, out _));

            using var client = new MollyTestEnvelope(Convert.FromBase64String(data.GetProperty("publicKey").GetString()!));
            Assert.True(server.TryDecryptRequest(client.EncryptRequest("ping"), out _, out responseKey, out _));
            CryptographicOperations.ZeroMemory(responseKey);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(MollyHybridKem.PrivateKeyLength + 1)]
    public void DiscoveryKeys_RejectAnyInvalidEntry(int invalidKeyLength)
    {
        byte[][] privateKeys = [MollyTestKeys.TransportPrivateKeyBytes, new byte[invalidKeyLength]];

        Assert.Throws<ArgumentOutOfRangeException>(() => new MollyRequestProtector(() => privateKeys));
    }

    [Fact]
    public void RemovingADiscoveryKey_RejectsItsClients_AndRetainsTheLatestPin()
    {
        byte[][] both = [MollyTestKeys.TransportPrivateKeyBytes, MollyTestKeys.OtherTransportPrivateKeyBytes];
        byte[][] latest = [MollyTestKeys.OtherTransportPrivateKeyBytes];
        using var original = new MollyRequestProtector(() => both);
        byte[] latestPublicKey = Convert.FromBase64String(original.GetTransportKey().DiscoveryBundle!);
        using var restarted = new MollyRequestProtector(() => latest);
        using var oldClient = new MollyTestEnvelope();
        using var updatedClient = new MollyTestEnvelope(latestPublicKey);

        Assert.False(restarted.TryDecryptRequest(oldClient.EncryptRequest("transport-key"), out _, out _, out _));
        Assert.True(restarted.TryDecryptRequest(updatedClient.EncryptRequest("transport-key"), out _, out byte[]? responseKey, out _));
        CryptographicOperations.ZeroMemory(responseKey);
    }

    [Theory]
    [InlineData("Molly:AlertEmailConnectionString")]
    [InlineData("Molly:AlertEmailFrom")]
    public void TheEmailFeature_IsDisabled_WhenAKeyIsMissing(string missingKey)
    {
        (string, string)[] values = [.. new[]
        {
            ("Molly:AlertEmailConnectionString", "connection-string"),
            ("Molly:AlertEmailFrom", "molly@example.com"),
        }.Where(v => v.Item1 != missingKey)];

        Assert.False(Configuration(values).IsConfigured(OptionalFeatures.MollyAlertEmail));
    }

    [Fact]
    public void TheFeature_IsEnabled_ByItsFlag()
    {
        Assert.True(Configuration(("Molly:Enabled", "true")).IsConfigured(OptionalFeatures.Molly));
    }

    [Fact]
    public void TheFeature_IsDisabled_WhenNothingIsConfigured()
    {
        Assert.False(Configuration().IsConfigured(OptionalFeatures.Molly));
    }

    [Theory]
    [InlineData("Molly:DatabaseKey")]
    [InlineData("Molly:KeyDirectory")]
    public void TheFeature_IsDisabled_WithoutItsFlag(string configuredKey)
    {
        // Legacy keys and the key directory alone don't enable it.
        Assert.False(Configuration((configuredKey, "value")).IsConfigured(OptionalFeatures.Molly));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("false")]
    [InlineData("False")]
    public void TheFeature_IsDisabled_WhenTheFlagIsBlankOrFalse(string value)
    {
        Assert.False(Configuration(("Molly:Enabled", value)).IsConfigured(OptionalFeatures.Molly));
    }
}
