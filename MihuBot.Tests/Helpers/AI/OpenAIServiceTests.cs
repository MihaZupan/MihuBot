using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using MihuBot.Configuration;
using MihuBot.Helpers.AI;
using MihuBot.Tests.Configuration;

namespace MihuBot.Tests.Helpers.AI;

public sealed class OpenAIServiceTests
{
    private const string Personal1 = "mihubotai8467177614.openai.azure.com";
    private const string Personal2 = "mihaz-m30zd4gd-eastus.openai.azure.com";
    private const string Personal3 = "mizup-mud33obs-swedencentral.openai.azure.com";

    [Theory]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6.2-sol")]
    [InlineData("gpt-6.2-astra")]
    [InlineData("GPT-6.2-SOL")]
    public void GetChat_RoutesSupportedDeploymentsToSwedenCentral(string deployment)
    {
        OpenAIService service = CreateService("Key3");

        AssertChat(service.GetChat(deployment), deployment, Personal3);
        AssertResponsesChat(service.GetResponsesChat(deployment), deployment, Personal3);
    }

    [Fact]
    public void GetChat_ContextCanSelectGpt62Sol()
    {
        var configuration = new TestConfigurationService();
        configuration.Set(42, "ChatGPT.Deployment", "gpt-6.2-sol");
        OpenAIService service = CreateService(configuration, "Key3");

        AssertChat(service.GetChat(42ul), "gpt-6.2-sol", Personal3);
        AssertResponsesChat(service.GetResponsesChat(42ul), "gpt-6.2-sol", Personal3);
        Assert.Equal(1_050_000, Assert.Single(OpenAIService.AllModels, m => m.Name == "gpt-6.2-sol").ContextSize);
    }

    [Theory]
    [InlineData("gpt-5.6-luna")]
    [InlineData("gpt-5.6-terra")]
    [InlineData("gpt-5.6-sol")]
    [InlineData("gpt-6-sol")]
    [InlineData("gpt-6-astra")]
    [InlineData("gpt-6.1-sol")]
    public void RetiredModelsAreNotListedOrRoutable(string deployment)
    {
        OpenAIService service = CreateService("Key2", "Key3");

        Assert.DoesNotContain(OpenAIService.AllModels, model => model.Name == deployment);
        Assert.Throws<InvalidOperationException>(() => service.GetChat(deployment));
        Assert.Throws<InvalidOperationException>(() => service.GetResponsesChat(deployment));
    }

    [Theory]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6.2-sol")]
    public void GetChat_MissingDeploymentFailsInsteadOfUsingWrongEndpoint(string deployment)
    {
        OpenAIService service = CreateService();

        var error = Assert.Throws<InvalidOperationException>(() => service.GetChat(deployment));

        Assert.Contains(deployment, error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => service.GetResponsesChat(deployment));
    }

    [Fact]
    public void GetChat_UnknownDeploymentFailsExplicitly()
    {
        OpenAIService service = CreateService("Key3");

        Assert.Throws<InvalidOperationException>(() => service.GetChat("unknown"));
        Assert.Throws<InvalidOperationException>(() => service.GetResponsesChat("unknown"));
    }

    [Fact]
    public void GetChat_ContextUsesDefaultModel()
    {
        var configuration = new TestConfigurationService();
        OpenAIService service = CreateService(configuration, "Key3");

        AssertChat(service.GetChat(42ul), OpenAIService.DefaultModel, Personal3);
        AssertResponsesChat(service.GetResponsesChat(42ul), OpenAIService.DefaultModel, Personal3);
    }

    [Fact]
    public void GetChat_ContextHonorsDeploymentAndIgnoresOldRoutingSettings()
    {
        var configuration = new TestConfigurationService();
        configuration.Set(42, "ChatGPT.Deployment", "gpt-6.2-sol");
        configuration.Set(42, "ChatGPT.Secondary", "true");
        configuration.Set(42, "ChatGPT.Tertiary", "true");
        configuration.Set(42, "ChatGPT.Work", "true");
        OpenAIService service = CreateService(configuration, "Key3", "WorkKey1");

        AssertChat(service.GetChat(42ul), "gpt-6.2-sol", Personal3);
        AssertResponsesChat(service.GetResponsesChat(42ul), "gpt-6.2-sol", Personal3);
    }

    [Theory]
    [InlineData("text-embedding-3-small")]
    [InlineData("text-embedding-3-large")]
    public void GetEmbeddingGenerator_RoutesToPersonalEmbeddingsEndpoint(string deployment)
    {
        OpenAIService service = CreateService("Key3", "WorkKey1");
        using var generator = service.GetEmbeddingGenerator(deployment);
        Assert.False(Assert.IsType<OpenTelemetryEmbeddingGenerator<string, Embedding<float>>>(generator).EnableSensitiveData);
        var metadata = generator.GetService<EmbeddingGeneratorMetadata>();

        Assert.NotNull(metadata);
        Assert.Equal(Personal1, metadata.ProviderUri?.Host);
        Assert.Equal("/openai/v1/", metadata.ProviderUri?.AbsolutePath);
        Assert.Equal(deployment, metadata.DefaultModelId);
    }

    [Theory]
    [InlineData("gpt-image-2.5-flare")]
    [InlineData("gpt-image-2.5-sunburst")]
    public void GetImage_RoutesToSwedenCentral(string deployment)
    {
        var configuration = new TestConfigurationService();
        configuration.Set(42, "ChatGPT.ImageDeployment", deployment);
        OpenAIService service = CreateService(configuration, "Key3");

        var client = service.GetImage(42ul);

        Assert.NotNull(client);
#pragma warning disable OPENAI001
        Assert.Equal(Personal3, client.Endpoint.Host);
        Assert.Equal("/openai/v1/", client.Endpoint.AbsolutePath);
        Assert.Equal(deployment, client.Model);
#pragma warning restore OPENAI001
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("dall-e-3")]
    [InlineData("gpt-image-2.5-flare")]
    [InlineData("gpt-image-2.5-sunburst")]
    public void GetImage_UnavailableDeploymentReturnsNull(string? deployment)
    {
        var configuration = new TestConfigurationService();

        if (deployment is not null)
        {
            configuration.Set(42, "ChatGPT.ImageDeployment", deployment);
        }

        OpenAIService service = CreateService(configuration);

        Assert.Null(service.GetImage(42ul));
    }

    [Fact]
    public void GetTranscriptionClient_UsesThePersonalTranscriptionDeployment()
    {
        OpenAIService service = CreateService("Key3");
        OpenAI.Audio.AudioClient client = service.GetTranscriptionClient();

#pragma warning disable OPENAI001
        Assert.Equal(OpenAIService.TranscriptionModel, client.Model);
        Assert.Equal(Personal3, client.Endpoint.Host);
        Assert.Equal("/openai/v1/", client.Endpoint.AbsolutePath);
#pragma warning restore OPENAI001
    }

    [Fact]
    public void GetTranscriptionClient_DoesNotRouteVoiceToEmbeddingsEndpoint()
    {
        OpenAIService service = CreateService();

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => service.GetTranscriptionClient());
        Assert.Contains(OpenAIService.TranscriptionModel, error.Message, StringComparison.Ordinal);
    }

    private static void AssertChat(IChatClient client, string deployment, string host)
    {
        using (client)
        {
            Assert.False(Assert.IsType<OpenTelemetryChatClient>(client).EnableSensitiveData);
            var metadata = client.GetService<ChatClientMetadata>();

            Assert.NotNull(metadata);
            Assert.Equal(host, metadata.ProviderUri?.Host);
            Assert.Equal("/openai/v1/", metadata.ProviderUri?.AbsolutePath);
            Assert.Equal(deployment, metadata.DefaultModelId);
            Assert.IsType<OpenAI.Chat.ChatClient>(client.GetService<OpenAI.Chat.ChatClient>());
        }
    }

    private static void AssertResponsesChat(IChatClient client, string deployment, string host)
    {
        using (client)
        {
            Assert.False(Assert.IsType<OpenTelemetryChatClient>(client).EnableSensitiveData);
            var metadata = client.GetService<ChatClientMetadata>();

            Assert.NotNull(metadata);
            Assert.Equal(host, metadata.ProviderUri?.Host);
            Assert.Equal("/openai/v1/", metadata.ProviderUri?.AbsolutePath);
            Assert.Equal(deployment, metadata.DefaultModelId);
#pragma warning disable OPENAI001
            Assert.IsAssignableFrom<OpenAI.Responses.ResponsesClient>(client.GetService<OpenAI.Responses.ResponsesClient>());
#pragma warning restore OPENAI001
            Assert.Null(client.GetService<OpenAI.Chat.ChatClient>());
        }
    }

    private static OpenAIService CreateService(params string[] optionalKeys) =>
        CreateService(new TestConfigurationService(), optionalKeys);

    private static OpenAIService CreateService(TestConfigurationService runtimeConfiguration, params string[] optionalKeys)
    {
        var keys = new Dictionary<string, string?> { ["AzureOpenAI:Key"] = "test-key" };

        foreach (string key in optionalKeys)
        {
            keys[$"AzureOpenAI:{key}"] = "test-key";
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(keys).Build();

        return CreateService(configuration, runtimeConfiguration);
    }

    private static OpenAIService CreateService(IConfiguration configuration, TestConfigurationService runtimeConfiguration)
    {
        // Routing only inspects SDK metadata, never calls the logger or starts its background services.
        var logger = (Logger)RuntimeHelpers.GetUninitializedObject(typeof(Logger));

        return new OpenAIService(configuration, runtimeConfiguration, logger);
    }
}
