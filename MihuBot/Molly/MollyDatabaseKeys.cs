using MihuBot.Configuration;

#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// The database key (<see cref="MollyKeyStore"/>). Everything is written in the current formats; data from before the cascade
/// (XAES-256-GCM fields, key hashes keyed with the database key itself) is still read, and moves to the current formats as it's used. File shares aren't migrated.
/// </summary>
public sealed class MollyDatabaseKeys
{
    public const int MinKeyLength = 32;

    public byte[] Current { get; }

    public MollyDatabaseKeys(byte[] current)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(current.Length, MinKeyLength, nameof(current));

        Current = current;
    }

    /// <summary>Imports the key configured before <see cref="MollyKeyStore"/>. Trusted, so a malformed value can just throw on startup.</summary>
    public static MollyDatabaseKeys FromConfiguration(IConfiguration configuration) =>
        new(Convert.FromBase64String(configuration[OptionalFeatures.MollyDatabaseKeyName]!));
}