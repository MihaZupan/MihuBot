#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// The database key (<see cref="MollyKeyStore"/>).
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
}