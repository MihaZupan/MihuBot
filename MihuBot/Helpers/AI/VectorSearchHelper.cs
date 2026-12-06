using System.Linq.Expressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using Microsoft.ML.Tokenizers;
using MihuBot.DB.GitHub;
using Qdrant.Client;
using Qdrant.Client.Grpc;

#nullable enable

namespace MihuBot.Helpers.AI;

/// <summary>
/// Shared Qdrant collection setup, chunked/cached embedding generation, vector search,
/// and score combination logic reused by GitHub search and Contract Registry search.
/// </summary>
public static class VectorSearchHelper
{
    public const string DefaultEmbeddingModel = GitHubDbContext.Defaults.EmbeddingModel;
    public const int DefaultEmbeddingDimensions = GitHubDbContext.Defaults.EmbeddingDimensions;

    public static Tokenizer EmbeddingTokenizer { get; } = TiktokenTokenizer.CreateForModel(DefaultEmbeddingModel);

    public static async Task<VectorStoreCollection<Guid, TRecord>> EnsureCollectionAsync<TRecord>(QdrantClient qdrantClient, VectorStore vectorStore, string collectionName, CancellationToken cancellationToken) where TRecord : class
    {
        VectorStoreCollection<Guid, TRecord> collection = vectorStore.GetCollection<Guid, TRecord>(collectionName);

        if (!await collection.CollectionExistsAsync(cancellationToken))
        {
            await qdrantClient.CreateCollectionAsync(
                collectionName,
                vectorsConfig: new VectorParams
                {
                    Size = DefaultEmbeddingDimensions,
                    Distance = Distance.Cosine,
                    Memory = Memory.Cold,
                },
                quantizationConfig: new QuantizationConfig
                {
                    Scalar = new ScalarQuantization
                    {
                        Type = QuantizationType.Int8,
                    }
                },
                cancellationToken: cancellationToken);
        }

        return collection;
    }

    public static async Task<(List<Embedding<float>> Embeddings, int Tokens)> GenerateEmbeddingsChunkedAsync(IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator, IReadOnlyList<string> texts, int chunkSize = 100, CancellationToken cancellationToken = default)
    {
        int tokens = 0;

        foreach (string text in texts)
        {
            tokens += EmbeddingTokenizer.CountTokens(text);
        }

        List<Embedding<float>> embeddings = new(texts.Count);

        foreach (string[] chunk in texts.Chunk(chunkSize))
        {
            embeddings.AddRange(await embeddingGenerator.GenerateAsync(chunk, cancellationToken: cancellationToken));
        }

        return (embeddings, tokens);
    }

    public static ValueTask<float[]> GetQueryEmbeddingCachedAsync(HybridCache cache, IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator, string query, CancellationToken cancellationToken)
    {
        string normalized = query.Trim();
        string cacheKey = $"{nameof(VectorSearchHelper)}/QueryEmbedding/{normalized.GetUtf8Sha3_512HashBase64Url()}";

        return cache.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                ReadOnlyMemory<float> vector = await embeddingGenerator.GenerateVectorAsync(normalized, cancellationToken: ct);
                return vector.ToArray();
            },
            new HybridCacheEntryOptions { Expiration = TimeSpan.FromHours(1) },
            [nameof(VectorSearchHelper)],
            cancellationToken);
    }

    public static async Task<List<(TRecord Record, double Score)>> SearchVectorCollectionAsync<TRecord>(VectorStore vectorStore, string collectionName, ReadOnlyMemory<float> queryEmbedding, int topK, Expression<Func<TRecord, bool>>? filter = null, double minScore = 0.15, CancellationToken cancellationToken = default) where TRecord : class
    {
        VectorStoreCollection<Guid, TRecord> collection = vectorStore.GetCollection<Guid, TRecord>(collectionName);

        var options = new VectorSearchOptions<TRecord>
        {
            Filter = filter,
            IncludeVectors = false,
        };

        var results = new List<(TRecord Record, double Score)>();

        await foreach (VectorSearchResult<TRecord> item in collection.SearchAsync(queryEmbedding, topK, options, cancellationToken: cancellationToken))
        {
            if (item.Record is not null && item.Score.HasValue && item.Score.Value > minScore)
            {
                results.Add((item.Record, item.Score.Value));
            }
        }

        return results;
    }

    public static double EstimateCombinedScores(ReadOnlySpan<double> scores)
    {
        ArgumentOutOfRangeException.ThrowIfZero(scores.Length);

        double max = scores[0];

        for (int i = 1; i < scores.Length; i++)
        {
            if (scores[i] > max)
            {
                max = scores[i];
            }
        }

        double threshold = Math.Max(max * 0.75, 0.35);
        int overThreshold = 0;

        foreach (double s in scores)
        {
            if (s >= threshold)
            {
                overThreshold++;
            }
        }

        return BoostScore(max, Math.Pow(1.01, Math.Min(overThreshold, 10)));

        static double BoostScore(double score, double factor)
        {
            double offset = 1 - score;
            offset *= 1 / factor;
            return Math.Clamp(1 - offset, 0, 1);
        }
    }
}
