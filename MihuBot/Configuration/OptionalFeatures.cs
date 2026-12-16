namespace MihuBot.Configuration;

/// <summary>
/// An integration that is only enabled when all of its configuration keys are present (and not <c>false</c>).
/// </summary>
/// <param name="Keys">
/// Keys in <see cref="IConfiguration"/>, or in <see cref="IConfigurationService"/> when <see cref="RuntimeConfiguration"/> is set.
/// </param>
public sealed record OptionalFeature(string Description, params string[] Keys)
{
    public bool RuntimeConfiguration { get; init; }
    public bool RequiresPersonalAzure { get; init; }
}

public static class OptionalFeatures
{
    /// <summary>Not optional, but validated the same way on startup.</summary>
    public static readonly OptionalFeature Discord = new("The Discord bot itself", $"Discord:AuthToken{Constants.DevSuffix}");

    public static readonly OptionalFeature DiscordOAuth = new("Signing in with Discord", $"Discord:ClientSecret{Constants.DevSuffix}");

    public static readonly OptionalFeature Telemetry = new("OpenTelemetry traces and metrics", "Telemetry:Endpoint");

    public static readonly OptionalFeature AzureOpenAI = new("Personal AI embeddings", "AzureOpenAI:Key") { RequiresPersonalAzure = true };
    public static readonly OptionalFeature AzureOpenAI2 = new("Personal AI deployments 2", "AzureOpenAI:Key2") { RequiresPersonalAzure = true };
    public static readonly OptionalFeature AzureOpenAI3 = new("Personal AI deployments 3", "AzureOpenAI:Key3") { RequiresPersonalAzure = true };

    public static readonly OptionalFeature AzureStorage = new("Archiving Discord attachments to blob storage", "AzureStorage:ConnectionString") { RequiresPersonalAzure = true };
    public static readonly OptionalFeature AzureStorageRuntimeUtils = new("Fuzzing coverage reports and jitdiff extra assemblies", "AzureStorage:ConnectionString-RuntimeUtils") { RequiresPersonalAzure = true };
    public static readonly OptionalFeature GitHub = new("GitHub API access (runtime-utils jobs, data ingestion, self-update)", "GitHub:Token");
    public static readonly OptionalFeature GitHubOAuth = new("Signing in with GitHub", $"GitHub:ClientId{Constants.DevSuffix}", $"GitHub:ClientSecret{Constants.DevSuffix}");
    public static readonly OptionalFeature GitHubDatabase = new("GitHub data database (ingestion, search, triage, duplicate detection)", "GitHub-PostgreSQL:ConnectionString");
    public static readonly OptionalFeature ContractRegistryDatabase = new("Czech Contract Registry PostgreSQL database (metadata sync, search, subset archival)", "ContractRegistry-PostgreSQL:ConnectionString");
    public static readonly OptionalFeature Hetzner = new("Hetzner runner VMs (jobs fall back to Azure VMs)", "Hetzner:ApiKey");
    public static readonly OptionalFeature Jellyfin = new("Jellyfin integration (!pirate)", "Jellyfin:Host", "Jellyfin:ApiKey");
    public static readonly OptionalFeature GoogleMaps = new("Map images for Telegram location updates", "GoogleMaps:ApiKey");
    public static readonly OptionalFeature Minecraft = new("Minecraft RCON (!mc, minecraft-remote page)", "Minecraft:Host", "Minecraft:RconPassword");

    /// <summary>
    /// The database key from before <see cref="MihuBot.Molly.MollyKeyStore"/>, imported once when the store is created:
    /// mixed into stored key hashes and used to derive the at-rest encryption keys for entry fields and id tokens
    /// (<see cref="MihuBot.Molly.MollySealedIdTokens"/>). Not part of <see cref="Molly"/>. Base64 encoded key material.
    /// </summary>
    public const string MollyDatabaseKeyName = "Molly:DatabaseKey";

    /// <summary>Enables Molly. Its keys are kept in <see cref="MollyKeyDirectoryName"/>, not configuration.</summary>
    public const string MollyEnabledName = "Molly:Enabled";

    /// <summary>
    /// The directory of the server-managed Molly keys (<see cref="MihuBot.Molly.MollyKeyStore"/>): the static transport
    /// identities, which setup codes pin and which authenticate discovery of rotating, memory-only keys, and the database
    /// key. Not part of <see cref="Molly"/>; defaults to <c>State/MollyKeys</c>.
    /// </summary>
    public const string MollyKeyDirectoryName = "Molly:KeyDirectory";

    public static readonly OptionalFeature Molly = new("Molly remote lockout support (api/Molly, molly page)", MollyEnabledName);

    /// <summary>
    /// The Molly app builds allowed to enroll with Android key attestation from before <see cref="MihuBot.Molly.MollyKeyStore"/>,
    /// imported once while the store has none: comma-separated <c>package:sha256hex</c> entries (SHA-256 of the app signing
    /// certificate). Without any, every well-formed app identity can enroll, and is then pinned. Not part of <see cref="Molly"/>.
    /// </summary>
    public const string MollyAttestationAppsName = "Molly:AttestationApps";

    /// <summary>Azure Communication Services connection string used to send Molly alert emails.</summary>
    public const string MollyAlertEmailConnectionStringName = "Molly:AlertEmailConnectionString";

    /// <summary>The verified sender address the alert emails are sent from.</summary>
    public const string MollyAlertEmailFromName = "Molly:AlertEmailFrom";

    /// <summary>
    /// Who the alert emails go to - a comma-separated list. Runtime configuration
    /// (<see cref="IConfigurationService"/>), so recipients can be changed without a redeploy.
    /// Unset means no emails are sent.
    /// </summary>
    public const string MollyAlertEmailToName = "Molly.AlertEmailTo";

    public static readonly OptionalFeature MollyAlertEmail = new(
        $"Molly alert emails, in addition to the Discord notification (recipients come from the runtime '{MollyAlertEmailToName}')",
        MollyAlertEmailConnectionStringName, MollyAlertEmailFromName) { RequiresPersonalAzure = true };

    public static readonly OptionalFeature OpenWeather = new("Weather and location lookups (!weather)", "OpenWeather:ApiKey");
    public static readonly OptionalFeature QBittorrent = new("Torrent downloads (!pirate)", "QBittorrent:Host", "QBittorrent:Username", "QBittorrent:Password");
    public static readonly OptionalFeature Qdrant = new("Vector search and semantic ingestion", "Qdrant:Host");
    public static readonly OptionalFeature Spotify = new("Spotify tracks and playlists (!play)", "Spotify:ClientId", "Spotify:ClientSecret");
    public static readonly OptionalFeature Telegram = new("Telegram relay bot", "TelegramBot:ApiKey");
    public static readonly OptionalFeature Tenor = new("Tenor gifs (!emote)", "Tenor:ApiKey");
    public static readonly OptionalFeature Youtube = new("YouTube data API (search and playlists)", "Youtube:ApiKey");
    public static readonly OptionalFeature YoutubeArchive = new("YouTube archival API", "YoutubeArchive:Directory");

    public static readonly OptionalFeature[] All =
    [
        AzureOpenAI,
        AzureOpenAI2,
        AzureOpenAI3,
        AzureStorage,
        AzureStorageRuntimeUtils,
        ContractRegistryDatabase,
        DiscordOAuth,
        GitHub,
        GitHubDatabase,
        GitHubOAuth,
        GoogleMaps,
        Hetzner,
        Jellyfin,
        Minecraft,
        Molly,
        MollyAlertEmail,
        OpenWeather,
        QBittorrent,
        Qdrant,
        Spotify,
        Telegram,
        Telemetry,
        Tenor,
        Youtube,
        YoutubeArchive,
    ];

    public static bool IsPersonalAzureEnabled(this IConfiguration configuration) =>
        ProgramState.AzureEnabled && configuration.GetValue("Azure:PersonalEnabled", true);

    public static bool IsKeyVaultEnabled(this IConfiguration configuration) =>
        configuration.IsPersonalAzureEnabled() && configuration.GetValue("Azure:KeyVaultEnabled", true);

    public static bool IsOpenAIConfigured(this IConfiguration configuration) =>
        configuration.IsConfigured(AzureOpenAI) || configuration.IsConfigured(AzureOpenAI3);

    public static bool IsOpenAIEmbeddingConfigured(this IConfiguration configuration) =>
        configuration.IsConfigured(AzureOpenAI);

    public static bool IsConfigured(this IConfiguration configuration, OptionalFeature feature) =>
        (!feature.RequiresPersonalAzure || configuration.IsPersonalAzureEnabled()) &&
        feature.Keys.All(key => IsSet(configuration[key]));

    public static bool IsConfigured(this IConfigurationService configuration, OptionalFeature feature) =>
        feature.Keys.All(key => configuration.TryGet(null, key, out string value) && IsSet(value));

    /// <summary>Whether a feature key has a value, which turns its feature on. Flags like <see cref="MollyEnabledName"/> can also be <c>false</c>.</summary>
    private static bool IsSet(string value) =>
        !string.IsNullOrWhiteSpace(value) && !(bool.TryParse(value, out bool enabled) && !enabled);

    public static OptionalFeature[] GetMissingFeatures(IConfiguration configuration, IConfigurationService configurationService) =>
        [.. All.Where(feature => feature.RuntimeConfiguration
            ? !configurationService.IsConfigured(feature)
            : !configuration.IsConfigured(feature))];
}
