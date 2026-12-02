using Microsoft.Extensions.Configuration;
using MihuBot.Configuration;
using MihuBot.Helpers.AI;

namespace MihuBot.Tests.Configuration;

public sealed class OptionalFeaturesTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void PersonalAzureSettingGatesAzureServicesButNotOtherIntegrations(string? setting, bool enabled)
    {
        var keys = OptionalFeatures.All
            .SelectMany(feature => feature.Keys)
            .Distinct()
            .ToDictionary(key => key, _ => (string?)"test-value");
        keys["Azure:PersonalEnabled"] = setting;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(keys).Build();

        Assert.Equal(enabled, configuration.IsPersonalAzureEnabled());

        foreach (OptionalFeature feature in new[]
        {
            OptionalFeatures.AzureOpenAI, OptionalFeatures.AzureOpenAI2, OptionalFeatures.AzureOpenAI3,
            OptionalFeatures.AzureStorage, OptionalFeatures.AzureStorageRuntimeUtils, OptionalFeatures.MollyAlertEmail,
        })
        {
            Assert.Equal(enabled, configuration.IsConfigured(feature));
        }

        Assert.True(configuration.IsConfigured(OptionalFeatures.GitHubDatabase));
        Assert.True(configuration.IsConfigured(OptionalFeatures.Hetzner));
        Assert.Equal(enabled, configuration.IsOpenAIConfigured());
        Assert.Equal(enabled, configuration.IsOpenAIEmbeddingConfigured());
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("true", "false", false)]
    [InlineData("false", "true", false)]
    public void KeyVaultSettingOnlyDisablesKeyVault(string? personalSetting, string? keyVaultSetting, bool keyVaultEnabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Azure:PersonalEnabled"] = personalSetting,
            ["Azure:KeyVaultEnabled"] = keyVaultSetting,
            ["AzureStorage:ConnectionString"] = "test-value",
        }).Build();

        Assert.Equal(keyVaultEnabled, configuration.IsKeyVaultEnabled());
        Assert.Equal(personalSetting != "false", configuration.IsConfigured(OptionalFeatures.AzureStorage));
    }

    [Fact]
    public void DisabledPersonalCredentialsCannotEnableAI()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Azure:PersonalEnabled"] = "false",
            ["AzureOpenAI:Key"] = "test-key",
        }).Build();

        Assert.False(configuration.IsOpenAIConfigured());
        Assert.False(configuration.IsOpenAIEmbeddingConfigured());
        Assert.Throws<InvalidOperationException>(() => new OpenAIService(configuration, new TestConfigurationService(), null!));
    }

    [Fact]
    public void PersonalChatEndpointDoesNotEnableEmbeddingDependentServices()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:Key3"] = "test-key",
        }).Build();

        Assert.True(configuration.IsOpenAIConfigured());
        Assert.False(configuration.IsOpenAIEmbeddingConfigured());
    }

    [Fact]
    public void PersonalEndpointWithoutDeploymentsDoesNotEnableOpenAI()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:Key2"] = "test-key",
        }).Build();

        Assert.True(configuration.IsConfigured(OptionalFeatures.AzureOpenAI2));
        Assert.False(configuration.IsOpenAIConfigured());
        Assert.False(configuration.IsOpenAIEmbeddingConfigured());
    }

    [Fact]
    public void RetiredEndpointKeysDoNotEnableOpenAI()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureOpenAI:WorkKey1"] = "test-key",
            ["AzureOpenAI:WorkKey2"] = "test-key",
        }).Build();

        Assert.False(configuration.IsOpenAIConfigured());
        Assert.False(configuration.IsOpenAIEmbeddingConfigured());
        Assert.Throws<InvalidOperationException>(() => new OpenAIService(configuration, new TestConfigurationService(), null!));
    }
}
