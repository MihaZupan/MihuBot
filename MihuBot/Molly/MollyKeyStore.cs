using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using MihuBot.Configuration;
using MihuBot.Molly.Attestation;

#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// The server-managed Molly keys, kept in a single file (<see cref="FileName"/>) in the owner-only
/// <see cref="OptionalFeatures.MollyKeyDirectoryName"/>: the static transport identities, the database key and the
/// allowed attestation apps. Missing keys are generated on startup.
/// </summary>
/// <remarks>
/// Transport identities only authenticate discovery. A new one is generated every <see cref="IdentityRotationInterval"/>
/// (or on demand, <see cref="RotateTransportIdentity"/>), and a replaced one is kept for <see cref="IdentityRetention"/>
/// after its successor was generated, so devices follow along through the authenticated <c>discoveryBundle</c> updates.
/// </remarks>
public sealed class MollyKeyStore
{
    public const string FileName = "MollyKeys.json";

    public static readonly TimeSpan IdentityRotationInterval = TimeSpan.FromDays(30);

    /// <summary>
    /// How long a replaced identity stays usable after the one replacing it was generated, however many rotations happen
    /// meanwhile: devices that check in within this time learn the newest identity before the one they pin is dropped.
    /// </summary>
    public static readonly TimeSpan IdentityRetention = TimeSpan.FromDays(30);

    public const int DatabaseKeyLength = 64;

    private readonly SynchronizedLocalJsonStore<StoredKeys> _store;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private byte[][] _identities;

    public MollyDatabaseKeys DatabaseKeys { get; }

    public MollyAttestationApps AttestationApps { get; }

    public MollyKeyStore(IConfiguration configuration, ILogger<MollyKeyStore> logger)
        : this(configuration[OptionalFeatures.MollyKeyDirectoryName] is { Length: > 0 } directory ? directory : Path.Combine(Constants.StateDirectory, "MollyKeys"), logger, TimeProvider.System)
    { }

    internal MollyKeyStore(string directory, ILogger logger, TimeProvider time)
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
                keys.DatabaseKey = RandomNumberGenerator.GetBytes(DatabaseKeyLength);

                _logger.LogInformation("Created the Molly key store at {Path}", path);
            }

            if (keys.TransportIdentities.Length == 0)
            {
                keys.TransportIdentities = [NewIdentity()];
            }
        });

        StoredKeys stored = _store.DangerousGetValue();
        DatabaseKeys = new MollyDatabaseKeys(stored.DatabaseKey!);
        AttestationApps = MollyAttestationApps.Parse(stored.AttestationApps);
        _identities = ToIdentities(stored.TransportIdentities);
    }

    /// <summary>
    /// The transport identities' <see cref="MollyHybridKem"/> private keys, oldest first. First drops identities past their
    /// <see cref="IdentityRetention"/>, and generates a new one if the newest is due for rotation. Returns the same instance
    /// until the identities change.
    /// </summary>
    public IReadOnlyList<byte[]> GetTransportIdentities()
    {
        lock (_lock)
        {
            // Only modified under _lock.
            StoredIdentity[] current = _store.DangerousGetValue().TransportIdentities;
            DateTimeOffset now = _time.GetUtcNow();

            bool rotationDue = CreatedAt(current[^1]) + IdentityRotationInterval <= now;
            StoredIdentity[] retained = Retain(current, now);

            if (!rotationDue && retained.Length == current.Length)
            {
                return _identities;
            }

            try
            {
                WriteIdentities(current, rotationDue ? [.. retained, NewIdentity()] : retained);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep using the current identities; the next call retries.
                _logger.LogError(ex, "Failed to update the Molly transport identities");
            }

            return _identities;
        }
    }

    /// <summary>When the newest transport identity was generated.</summary>
    public DateTimeOffset NewestTransportIdentityCreatedAt
    {
        get
        {
            lock (_lock)
            {
                return CreatedAt(_store.DangerousGetValue().TransportIdentities[^1]);
            }
        }
    }

    /// <summary>
    /// Generates a new transport identity now. The replaced ones stay usable for <see cref="IdentityRetention"/>, like after an
    /// automatic rotation.
    /// </summary>
    public void RotateTransportIdentity()
    {
        lock (_lock)
        {
            StoredIdentity[] current = _store.DangerousGetValue().TransportIdentities;
            WriteIdentities(current, [.. Retain(current, _time.GetUtcNow()), NewIdentity()]);
        }
    }

    /// <summary>The newest identity, and those replaced less than <see cref="IdentityRetention"/> ago.</summary>
    private static StoredIdentity[] Retain(StoredIdentity[] identities, DateTimeOffset now) =>
        identities.Where((_, i) => i == identities.Length - 1 || CreatedAt(identities[i + 1]) + IdentityRetention > now).ToArray();

    private static DateTimeOffset CreatedAt(StoredIdentity identity) => DateTimeOffset.FromUnixTimeSeconds(identity.CreatedAt);

    /// <summary>Called under <see cref="_lock"/>. Restores <paramref name="current"/> in memory if the write fails.</summary>
    private void WriteIdentities(StoredIdentity[] current, StoredIdentity[] updated)
    {
        try
        {
            _store.Modify(keys => keys.TransportIdentities = updated);
        }
        catch
        {
            // Restoring them doesn't write, as they match the file.
            _store.Modify(keys => keys.TransportIdentities = current);
            throw;
        }

        _logger.LogInformation("Updated the Molly transport identities: {Generated} generated, {Dropped} dropped",
            updated.Except(current).Count(), current.Except(updated).Count());
        _identities = ToIdentities(updated);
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
