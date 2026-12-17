using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly.Api;

#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// Independent, memory-only transport keys. Static identities authenticate discovery only; the newest one is advertised,
/// and the source can replace them while running (<see cref="MollyKeyStore"/> rotates them periodically).
/// </summary>
internal sealed class MollyTransportKeyRing : IDisposable
{
    internal static readonly TimeSpan RotationInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan KeyValidity = TimeSpan.FromMinutes(30);

    internal static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan RotationThreshold = KeyValidity - RotationInterval;
    private static readonly TimeSpan RetirementThreshold = -TimeSpan.FromMinutes(1);

    /// <summary>The info the key encrypting a discovery bundle is derived from its digest with.</summary>
    internal static ReadOnlySpan<byte> DiscoveryBundleInfo => "MihuBot.Molly.DiscoveryBundle.v1"u8;

    private readonly TimeProvider _time;
    private readonly Func<IReadOnlyList<byte[]>> _identitySource;
    private readonly ITimer _maintenanceTimer;
    private readonly Lock _maintenanceLock = new();
    private KeySnapshot? _snapshot;

    public MollyTransportKeyRing(IEnumerable<byte[]> identityPrivateKeys, TimeProvider time)
        : this(Fixed(identityPrivateKeys), time)
    { }

    private static Func<IReadOnlyList<byte[]>> Fixed(IEnumerable<byte[]> privateKeys)
    {
        byte[][] keys = privateKeys.ToArray();
        return () => keys;
    }

    /// <param name="identitySource">
    /// The static identities' private keys, oldest first. Polled on every maintenance pass; a different list instance
    /// replaces the identities.
    /// </param>
    public MollyTransportKeyRing(Func<IReadOnlyList<byte[]>> identitySource, TimeProvider time)
    {
        _time = time;
        _identitySource = identitySource;

        IReadOnlyList<byte[]> source = identitySource();
        Identity[] identities = ImportIdentities(source);

        TransportKey current = TransportKey.Generate(time);
        _snapshot = new KeySnapshot(source, identities, new() { [current.KeyId] = current }, current, CreateDescriptor(current, identities[^1]));
        _maintenanceTimer = time.CreateTimer(_ => UpdateSnapshot(), null, MaintenanceInterval, MaintenanceInterval);
    }

    private static Identity[] ImportIdentities(IReadOnlyList<byte[]> privateKeys)
    {
        Identity[] identities = privateKeys.Select(key => new Identity(TransportKey.Import(key))).ToArray();
        ArgumentOutOfRangeException.ThrowIfZero(identities.Length);
        return identities;
    }

    /// <param name="discoveryKeyId">The discovery bundle the client has pinned, if known. Only a different one is included.</param>
    public MollyTransportKeyResponse GetCurrentKey(MollyPublicKeyId? discoveryKeyId = null) => Describe(ReadSnapshot(), discoveryKeyId);

    /// <inheritdoc cref="GetCurrentKey"/>
    public MollyTransportKeyResponse? GetKeyUpdate(MollyPublicKeyId recipientKeyId, MollyPublicKeyId? discoveryKeyId)
    {
        KeySnapshot snapshot = ReadSnapshot();
        if (recipientKeyId == snapshot.Current.KeyId)
        {
            // The key is current, but a client pinning an older identity still learns the newest one.
            return discoveryKeyId is { } pinned && pinned != snapshot.Identities[^1].Key.KeyId ? snapshot.Descriptor : null;
        }

        foreach (Identity identity in snapshot.Identities)
        {
            if (recipientKeyId == identity.Key.KeyId)
            {
                return null;
            }
        }

        return Describe(snapshot, discoveryKeyId);
    }

    private static MollyTransportKeyResponse Describe(KeySnapshot snapshot, MollyPublicKeyId? discoveryKeyId) =>
        discoveryKeyId == snapshot.Identities[^1].Key.KeyId ? snapshot.KeyOnlyDescriptor : snapshot.Descriptor;

    /// <summary>
    /// The retained identity bundle whose key ID is <paramref name="keyId"/>, encrypted under a key derived from its
    /// SHA-512 digest, so only holders of the digest (a setup code) can read it.
    /// </summary>
    public byte[]? GetEncryptedDiscoveryBundle(MollyPublicKeyId keyId)
    {
        foreach (Identity identity in ReadSnapshot().Identities)
        {
            if (keyId == identity.Key.KeyId)
            {
                return identity.EncryptedBundle;
            }
        }

        return null;
    }

    private static MollyTransportKeyResponse CreateDescriptor(TransportKey current, Identity identity)
    {
        return new MollyTransportKeyResponse
        {
            PublicKey = Convert.ToBase64String(current.PublicKey),
            ExpiresAt = current.ExpiresAt,
            DiscoveryBundle = Convert.ToBase64String(identity.Key.PublicKey),
        };
    }

    /// <param name="createdAt">When the key was generated; <see cref="DateTimeOffset.MinValue"/> for identity keys.</param>
    /// <param name="key">The resolved key, so later steps of the exchange keep working after it retires.</param>
    internal bool TryDecapsulate(MollyPublicKeyId recipientKeyId, ReadOnlySpan<byte> ciphertext, Span<byte> sharedSecret, out bool bootstrap, out DateTimeOffset createdAt, [NotNullWhen(true)] out TransportKey? key)
    {
        key = TryGetKey(recipientKeyId, out bootstrap);
        createdAt = key?.CreatedAt ?? default;

        if (key is null || !key.TryDecapsulate(ciphertext, sharedSecret))
        {
            key = null;
            return false;
        }

        return true;
    }

    internal TransportKey? TryGetKey(MollyPublicKeyId recipientKeyId, out bool bootstrap)
    {
        KeySnapshot snapshot = ReadSnapshot();
        foreach (Identity identity in snapshot.Identities)
        {
            if (recipientKeyId == identity.Key.KeyId)
            {
                bootstrap = true;
                return identity.Key;
            }
        }

        bootstrap = false;

        return snapshot.Keys.GetValueOrDefault(recipientKeyId);
    }

    private KeySnapshot ReadSnapshot() =>
        Volatile.Read(ref _snapshot) ?? throw new ObjectDisposedException(nameof(MollyTransportKeyRing));

    private void UpdateSnapshot()
    {
        lock (_maintenanceLock)
        {
            if (_snapshot is not { } snapshot)
            {
                return;
            }

            DateTimeOffset now = _time.GetUtcNow();

            TimeSpan RemainingValidity(TransportKey key) => DateTimeOffset.FromUnixTimeSeconds(key.ExpiresAt) - now;

            Dictionary<MollyPublicKeyId, TransportKey> retained = snapshot.Keys
                .Where(pair => RemainingValidity(pair.Value) > RetirementThreshold)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            TransportKey current = snapshot.Current;
            MollyTransportKeyResponse descriptor = snapshot.Descriptor;

            IReadOnlyList<byte[]> source = _identitySource();
            Identity[] identities = snapshot.Identities;

            if (!ReferenceEquals(source, snapshot.IdentitySource))
            {
                identities = ImportIdentities(source);
                descriptor = CreateDescriptor(current, identities[^1]);
            }

            if (retained.Count == 0 || RemainingValidity(current) <= RotationThreshold)
            {
                current = TransportKey.Generate(_time);
                retained.Add(current.KeyId, current);
                descriptor = CreateDescriptor(current, identities[^1]);
            }

            Volatile.Write(ref _snapshot, new KeySnapshot(source, identities, retained, current, descriptor));
        }
    }

    public void Dispose()
    {
        lock (_maintenanceLock)
        {
            if (Interlocked.Exchange(ref _snapshot, null) is null)
            {
                return;
            }

            _maintenanceTimer.Dispose();
        }
    }

    private sealed record KeySnapshot(IReadOnlyList<byte[]> IdentitySource, Identity[] Identities, Dictionary<MollyPublicKeyId, TransportKey> Keys, TransportKey Current, MollyTransportKeyResponse Descriptor)
    {
        /// <summary><see cref="Descriptor"/> without the discovery bundle, for clients that already pin it.</summary>
        public MollyTransportKeyResponse KeyOnlyDescriptor { get; } = new() { PublicKey = Descriptor.PublicKey, ExpiresAt = Descriptor.ExpiresAt };
    }

    private sealed class Identity(TransportKey key)
    {
        public TransportKey Key { get; } = key;

        public byte[] EncryptedBundle { get; } = EncryptBundle(key);

        private static byte[] EncryptBundle(TransportKey key)
        {
            using CascadeAead aead = CascadeAead.DeriveFrom(key.Digest, salt: default, DiscoveryBundleInfo);
            return aead.Encrypt(key.PublicKey);
        }
    }

    internal sealed class TransportKey
    {
        private readonly byte[] _privateKey;

        /// <summary>The <see cref="MollyHybridKem"/> public key bundle.</summary>
        public readonly byte[] PublicKey;

        /// <summary>SHA-512 of <see cref="PublicKey"/>, which setup codes pin for identities.</summary>
        public readonly byte[] Digest;

        public readonly MollyPublicKeyId KeyId;
        public readonly DateTimeOffset CreatedAt;
        public readonly long ExpiresAt;

        public static TransportKey Import(ReadOnlySpan<byte> privateKey)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(privateKey.Length, MollyHybridKem.PrivateKeyLength);
            return new TransportKey(privateKey.ToArray(), createdAt: DateTimeOffset.MinValue, expiresAt: DateTimeOffset.MaxValue);
        }

        public static TransportKey Generate(TimeProvider time)
        {
            DateTimeOffset now = time.GetUtcNow();
            return new(MollyHybridKem.GeneratePrivateKey(), now, now + KeyValidity);
        }

        private TransportKey(byte[] privateKey, DateTimeOffset createdAt, DateTimeOffset expiresAt)
        {
            _privateKey = privateKey;
            PublicKey = MollyHybridKem.GetPublicKey(_privateKey);
            Digest = SHA512.HashData(PublicKey);
            KeyId = new MollyPublicKeyId(Digest.AsSpan(0, MollyRequestProtector.RecipientKeyIdLength));
            CreatedAt = createdAt;
            ExpiresAt = expiresAt.ToUnixTimeSeconds();
        }

        public bool TryDecapsulate(ReadOnlySpan<byte> ciphertext, Span<byte> sharedSecret) =>
            MollyHybridKem.TryDecapsulate(_privateKey, ciphertext, sharedSecret);

        /// <summary>Raw X25519 between this key's X25519 part and <paramref name="publicKey"/>.</summary>
        public void DeriveX25519Agreement(ReadOnlySpan<byte> publicKey, Span<byte> shared)
        {
            using var key = X25519DiffieHellman.ImportPrivateKey(_privateKey.AsSpan(0, MollyHybridKem.X25519KeyLength));
            key.DeriveRawSecretAgreement(publicKey, shared);
        }
    }
}
