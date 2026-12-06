using Microsoft.Extensions.VectorData;
using MihuBot.DB.GitHub;

#nullable enable

namespace MihuBot.ContractRegistry;

public sealed class ContractRegistrySemanticRecord
{
    [VectorStoreKey]
    public Guid Id { get; set; }

    [VectorStoreData(IsIndexed = true)]
    public long ContractId { get; set; }

    [VectorStoreVector(GitHubDbContext.Defaults.EmbeddingDimensions, DistanceFunction = DistanceFunction.CosineSimilarity)]
    public ReadOnlyMemory<float> Vector { get; set; }

    public static Guid CreateDeterministicId(long contractId)
    {
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        // Fixed namespace prefix "CRRG" + 8-byte contract ID
        bytes[0] = (byte)'C';
        bytes[1] = (byte)'R';
        bytes[2] = (byte)'R';
        bytes[3] = (byte)'G';
        BitConverter.TryWriteBytes(bytes[8..], contractId);
        return new Guid(bytes);
    }

    public static Guid CreateDeterministicId(long contractId, int attachmentIndex, int chunkIndex)
    {
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        // Fixed namespace prefix "CRA" + 1-byte chunk index + 4-byte attachment index + 8-byte contract ID
        bytes[0] = (byte)'C';
        bytes[1] = (byte)'R';
        bytes[2] = (byte)'A';
        bytes[3] = checked((byte)chunkIndex);
        BitConverter.TryWriteBytes(bytes[4..8], attachmentIndex);
        BitConverter.TryWriteBytes(bytes[8..], contractId);
        return new Guid(bytes);
    }
}
