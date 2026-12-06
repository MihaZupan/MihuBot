using System.ClientModel;
using OpenAI;
using OpenAI.Images;
using MihuBot.Configuration;
using Microsoft.Extensions.AI;
using MihuBot.RuntimeUtils;

#nullable enable

namespace MihuBot.Helpers.AI;

public sealed record ModelInfo(
    string Name,
    int ContextSize,
    decimal InputUsdPerMillionTokens,
    decimal CachedInputUsdPerMillionTokens,
    decimal OutputUsdPerMillionTokens,
    int? LongContextThreshold = null);

public sealed class OpenAIService
{
    public const string DefaultModel = "gpt-6-luna";
    public const string TranscriptionModel = "gpt-transcribe";

    // Standard USD rates, https://developers.openai.com/api/docs/pricing (2026-09-29).
    // Estimates, not Azure region/deployment-specific billing rates. Above LongContextThreshold,
    // input/cache rates double and output rates increase by 50% for the full request.
    public static readonly ModelInfo[] AllModels =
    [
        new("gpt-6-luna", 1_050_000, 0.10m, 0.01m, 0.50m, LongContextThreshold: 272_000),
        new("gpt-6.2-sol", 1_050_000, 2m, 0.10m, 10m, LongContextThreshold: 272_000),
        new("gpt-6.2-astra", 1_050_000, 8m, 0.40m, 40m, LongContextThreshold: 272_000),
    ];

    private readonly Logger _logger;

    private readonly Dictionary<string, OpenAIClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly IConfigurationService _configurationService;

    public OpenAIService(IConfiguration configuration, IConfigurationService configurationService, Logger logger)
    {
        _configurationService = configurationService;
        _logger = logger;

        if (!configuration.IsOpenAIConfigured())
        {
            throw new InvalidOperationException("No enabled Azure OpenAI endpoints are configured.");
        }

        AddClient(OptionalFeatures.AzureOpenAI, "mihubotai8467177614", ["text-embedding-3-small", "text-embedding-3-large"]);
        AddClient(OptionalFeatures.AzureOpenAI2, "mihaz-m30zd4gd-eastus", []);
        AddClient(OptionalFeatures.AzureOpenAI3, "mizup-mud33obs-swedencentral",
            [DefaultModel, "gpt-6.2-sol", "gpt-6.2-astra", TranscriptionModel, "gpt-image-2.5-flare", "gpt-image-2.5-sunburst"]);

        void AddClient(OptionalFeature feature, string resourceName, string[] deployments)
        {
            if (deployments.Length > 0 && configuration.IsConfigured(feature))
            {
                // The v1 API exposes newer reasoning levels without a dated Azure API version.
                var client = new OpenAIClient(
                    new ApiKeyCredential(configuration[feature.Keys[0]]!),
                    new OpenAIClientOptions
                    {
                        Endpoint = new Uri($"https://{resourceName}.openai.azure.com/openai/v1/"),
                        ClientLoggingOptions = new() { EnableMessageContentLogging = false },
                    });

                foreach (string deployment in deployments)
                {
                    _clients.Add(deployment, client);
                }
            }
        }
    }

    private OpenAIClient GetClient(string deployment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deployment);

        return _clients.TryGetValue(deployment, out OpenAIClient? client)
            ? client
            : throw new InvalidOperationException($"No configured Azure OpenAI endpoint hosts deployment '{deployment}'.");
    }

    public IEmbeddingGenerator<string, Embedding<float>> GetEmbeddingGenerator(string deployment)
    {
        OpenAIClient client = GetClient(deployment);
        return client.GetEmbeddingClient(deployment).AsIEmbeddingGenerator()
            .AsBuilder()
            .UseOpenTelemetry(sourceName: MihuBotAIActivitySource.Instance.Name)
            .Build();
    }

    public IChatClient GetChat(ulong? context)
    {
        _configurationService.TryGet(context, "ChatGPT.Deployment", out string? deployment);

        return GetChat(deployment ?? DefaultModel);
    }

    public IChatClient GetChat(string deployment)
    {
        OpenAIClient client = GetClient(deployment);
        IChatClient chatClient = client.GetChatClient(deployment).AsIChatClient();

        chatClient = new LoggingChatClient(chatClient, _logger, _configurationService);

        return chatClient.AsBuilder()
            .UseOpenTelemetry(sourceName: MihuBotAIActivitySource.Instance.Name)
            .Build();
    }

    // Audio must bypass LoggingChatClient, which serializes request payloads.
    public OpenAI.Audio.AudioClient GetTranscriptionClient() =>
        GetClient(TranscriptionModel).GetAudioClient(TranscriptionModel);

    public IChatClient GetResponsesChat(ulong? context)
    {
        _configurationService.TryGet(context, "ChatGPT.Deployment", out string? deployment);

        return GetResponsesChat(deployment ?? DefaultModel);
    }

    public IChatClient GetResponsesChat(string deployment)
    {
        OpenAIClient client = GetClient(deployment);
        IChatClient chatClient = client.GetResponsesClient().AsIChatClient(deployment);

        return new LoggingChatClient(chatClient, _logger, _configurationService)
            .AsBuilder()
            .UseOpenTelemetry(sourceName: MihuBotAIActivitySource.Instance.Name)
            .Build();
    }

    public ImageClient? GetImage(ulong? context)
    {
        _configurationService.TryGet(context, "ChatGPT.ImageDeployment", out string? deployment);

        if (string.IsNullOrWhiteSpace(deployment))
        {
            return null;
        }

        return _clients.TryGetValue(deployment, out OpenAIClient? client) ? client.GetImageClient(deployment) : null;
    }

    public async Task<string> GetSimpleChatCompletionAsync(ulong? context, string prompt, CancellationToken cancellationToken = default)
    {
        using IChatClient chatClient = GetChat(context);

        ChatResponse chatResponse = await chatClient.GetResponseAsync(prompt, cancellationToken: cancellationToken);

        string response = chatResponse.Text;

        _logger.DebugLog($"ChatGPT response for '{prompt}' for {context}: '{response}'");

        return response;
    }
}
