namespace MihuBot.Configuration;

public sealed class ServiceConfiguration(IConfigurationService configuration)
{
    private readonly IConfigurationService _configuration = configuration;

    public bool LoggerTrace
    {
        get => Get(nameof(LoggerTrace));
        set => Set(nameof(LoggerTrace), value);
    }

    public bool PauseGitHubPolling
    {
        get => Get(nameof(PauseGitHubPolling));
        set => Set(nameof(PauseGitHubPolling), value);
    }

    public bool PauseSemanticIngestion
    {
        get => Get(nameof(PauseSemanticIngestion));
        set => Set(nameof(PauseSemanticIngestion), value);
    }

    public bool DisableVectorSearch
    {
        get => Get(nameof(DisableVectorSearch));
        set => Set(nameof(DisableVectorSearch), value);
    }

    public bool DisableFullTextSearch
    {
        get => Get(nameof(DisableFullTextSearch));
        set => Set(nameof(DisableFullTextSearch), value);
    }

    public bool PauseAutoTriage
    {
        get => Get(nameof(PauseAutoTriage));
        set => Set(nameof(PauseAutoTriage), value);
    }

    public bool PauseGitHubNotificationPolling
    {
        get => Get(nameof(PauseGitHubNotificationPolling));
        set => Set(nameof(PauseGitHubNotificationPolling), value);
    }

    public bool PauseGitHubNCLMentionPolling
    {
        get => Get(nameof(PauseGitHubNCLMentionPolling));
        set => Set(nameof(PauseGitHubNCLMentionPolling), value);
    }

    public bool PauseAutoDuplicateDetection
    {
        get => Get(nameof(PauseAutoDuplicateDetection));
        set => Set(nameof(PauseAutoDuplicateDetection), value);
    }

    public bool PauseAutoLabelPrediction
    {
        get => Get(nameof(PauseAutoLabelPrediction));
        set => Set(nameof(PauseAutoLabelPrediction), value);
    }

    public bool PauseSelfUpdate
    {
        get => Get(nameof(PauseSelfUpdate));
        set => Set(nameof(PauseSelfUpdate), value);
    }

    public bool DisableRuntimeUtilsApiSubmissions
    {
        get => Get(nameof(DisableRuntimeUtilsApiSubmissions));
        set => Set(nameof(DisableRuntimeUtilsApiSubmissions), value);
    }

    /// <summary>Stops sampling Helix queue delays. Helix jobs then always use the default queue.</summary>
    public bool DisableHelixAvailabilityChecks
    {
        get => Get(nameof(DisableHelixAvailabilityChecks));
        set => Set(nameof(DisableHelixAvailabilityChecks), value);
    }

    public bool DisableCoreRootGenerationJobs
    {
        get => Get(nameof(DisableCoreRootGenerationJobs));
        set => Set(nameof(DisableCoreRootGenerationJobs), value);
    }

    /// <summary>Stops Molly devices from requesting registration tokens. The Molly dashboard can still issue them.</summary>
    public bool DisableMollyDeviceRegistrationTokens
    {
        get => Get(nameof(DisableMollyDeviceRegistrationTokens));
        set => Set(nameof(DisableMollyDeviceRegistrationTokens), value);
    }

    public bool PauseContractRegistrySync
    {
        get => Get(nameof(PauseContractRegistrySync));
        set => Set(nameof(PauseContractRegistrySync), value);
    }

    public bool PauseContractRegistryAttachmentSync
    {
        get => Get(nameof(PauseContractRegistryAttachmentSync));
        set => Set(nameof(PauseContractRegistryAttachmentSync), value);
    }

    public bool PauseContractRegistryEmbeddings
    {
        get => Get(nameof(PauseContractRegistryEmbeddings));
        set => Set(nameof(PauseContractRegistryEmbeddings), value);
    }

    private bool Get(string name) => _configuration.GetOrDefault(null, name, false);

    private void Set(string name, bool value) => _configuration.Set(null, name, value.ToString());
}
