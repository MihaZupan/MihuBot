using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using MihuBot.Configuration;
using MihuBot.Molly.Attestation;

#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// The server-managed Molly keys, kept in a single file (<see cref="FileName"/>) in the owner-only
/// <see cref="OptionalFeatures.MollyKeyDirectoryName"/>: the static transport identities, the database key and the
/// allowed attestation apps. Missing keys are generated on startup; a database key and attestation apps configured from
/// before the store existed (<see cref="OptionalFeatures.MollyDatabaseKeyName"/>,
/// <see cref="OptionalFeatures.MollyAttestationAppsName"/>) are imported once instead.
/// </summary>
/// <remarks>
/// Transport identities only authenticate discovery. A new one is generated every <see cref="IdentityRotationInterval"/>
/// and only the newest <see cref="RetainedIdentities"/> are kept, so devices follow along through the authenticated
/// <c>discoveryBundle</c> updates.
/// </remarks>
public sealed class MollyKeyStore
{
    public const string FileName = "MollyKeys.json";

    public static readonly TimeSpan IdentityRotationInterval = TimeSpan.FromDays(30);

    public const int RetainedIdentities = 2;

    public const int DatabaseKeyLength = 64;

    private readonly SynchronizedLocalJsonStore<StoredKeys> _store;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private byte[][] _identities;

    public MollyDatabaseKeys DatabaseKeys { get; }

    public MollyAttestationApps AttestationApps { get; }

    public MollyKeyStore(IConfiguration configuration, ILogger<MollyKeyStore> logger)
        : this(configuration[OptionalFeatures.MollyKeyDirectoryName] is { Length: > 0 } directory ? directory : Path.Combine(Constants.StateDirectory, "MollyKeys"), configuration, logger, TimeProvider.System)
    { }

    /// <param name="legacyConfiguration">Where to import a database key and attestation apps configured before the store existed from, if any.</param>
    internal MollyKeyStore(string directory, IConfiguration? legacyConfiguration, ILogger logger, TimeProvider time)
    {
        _logger = logger;
        _time = time;

        directory = Path.GetFullPath(directory);
        CreateDirectory(directory);

        string path = Path.Combine(directory, FileName);
        _store = new SynchronizedLocalJsonStore<StoredKeys>(path);

        if (_store.DangerousGetValue() is null)
        {
            throw new InvalidDataException($"{path} is empty.");
        }

        _store.Modify(keys =>
        {
            if (keys.DatabaseKey is null)
            {
                keys.DatabaseKey = legacyConfiguration?[OptionalFeatures.MollyDatabaseKeyName] is { Length: > 0 }
                    ? MollyDatabaseKeys.FromConfiguration(legacyConfiguration).Current
                    : RandomNumberGenerator.GetBytes(DatabaseKeyLength);

                _logger.LogInformation("Created the Molly key store at {Path}", path);
            }

            if (keys.TransportIdentities.Length == 0)
            {
                keys.TransportIdentities = [NewIdentity()];
            }

            if (keys.AttestationApps is null && legacyConfiguration?[OptionalFeatures.MollyAttestationAppsName] is { Length: > 0 } apps)
            {
                string[] entries = apps.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

                // Validated before anything is written.
                MollyAttestationApps.Parse(entries);
                keys.AttestationApps = entries;
            }
        });

        StoredKeys stored = _store.DangerousGetValue();
        DatabaseKeys = new MollyDatabaseKeys(stored.DatabaseKey!);
        AttestationApps = MollyAttestationApps.Parse(stored.AttestationApps);
        _identities = ToIdentities(stored.TransportIdentities);
    }

    /// <summary>
    /// The transport identities' <see cref="MollyHybridKem"/> private keys, oldest first. Generates a new identity first if
    /// the newest is due for rotation. Returns the same instance until the identities change.
    /// </summary>
    public IReadOnlyList<byte[]> GetTransportIdentities()
    {
        lock (_lock)
        {
            // Only modified under _lock.
            StoredIdentity[] current = _store.DangerousGetValue().TransportIdentities;

            if (DateTimeOffset.FromUnixTimeSeconds(current[^1].CreatedAt) + IdentityRotationInterval > _time.GetUtcNow())
            {
                return _identities;
            }

            StoredIdentity[] rotated = [.. current.TakeLast(RetainedIdentities - 1), NewIdentity()];

            try
            {
                _store.Modify(keys => keys.TransportIdentities = rotated);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep using the current identities; the next call retries. Restoring them doesn't write, as they match the file.
                _store.Modify(keys => keys.TransportIdentities = current);
                _logger.LogError(ex, "Failed to rotate the Molly transport identity");
                return _identities;
            }

            _logger.LogInformation("Rotated the Molly transport identity");
            _identities = ToIdentities(rotated);
            return _identities;
        }
    }

    private StoredIdentity NewIdentity() => new()
    {
        CreatedAt = _time.GetUtcNow().ToUnixTimeSeconds(),
        PrivateKey = MollyHybridKem.GeneratePrivateKey(),
    };

    private static byte[][] ToIdentities(StoredIdentity[] identities) => identities.Select(identity => identity.PrivateKey).ToArray();

    private static void CreateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private sealed class StoredKeys
    {
        public byte[]? DatabaseKey { get; set; }

        /// <summary>Oldest first.</summary>
        public StoredIdentity[] TransportIdentities { get; set; } = [];

        /// <summary><see cref="MollyAttestationApps.Parse"/> entries; null until configured.</summary>
        public string[]? AttestationApps { get; set; }
    }

    private sealed class StoredIdentity
    {
        /// <summary>Unix seconds.</summary>
        public long CreatedAt { get; set; }

        /// <summary>A <see cref="MollyHybridKem"/> private key.</summary>
        public byte[] PrivateKey { get; set; } = [];
    }
}