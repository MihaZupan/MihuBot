using Grpc.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.VectorData;
using MihuBot.Configuration;
using MihuBot.Helpers.AI;
using Qdrant.Client;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// Optional background service that generates embeddings for contracts matching enabled retention rules
/// (where SyncEmbeddings is true) and stores them in Qdrant for semantic and hybrid search.
/// Reuses <see cref="VectorSearchHelper"/> for collection setup, chunked/cached embeddings, and vector search.
/// </summary>
public sealed class ContractRegistryEmbeddingService : BackgroundService
{
    private const int BatchSize = 64;
    private const int AttachmentBatchSize = 16;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(2);

    private readonly ContractRegistryStore _store;
    private readonly ContractRegistryRetentionStore _retentionStore;
    private readonly IConfigurationService _configuration;
    private readonly ServiceConfiguration _serviceConfiguration;
    private readonly ILogger<ContractRegistryEmbeddingService> _logger;
    private readonly HybridCache? _cache;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator;
    private readonly QdrantClient? _qdrantClient;
    private readonly VectorStore? _vectorStore;
    private readonly Dictionary<string, long?> _ruleCursors = [];

    public bool IsAvailable => _embeddingGenerator is not null && _qdrantClient is not null && _vectorStore is not null;

    public string CollectionName => _configuration.TryGet(null, "ContractRegistry.SearchCollection", out string name) && !string.IsNullOrWhiteSpace(name)
        ? name
        : "MihuBotContractRegistry";

    public ContractRegistryEmbeddingService(ContractRegistryStore store, ContractRegistryRetentionStore retentionStore, IConfigurationService configuration, ServiceConfiguration serviceConfiguration, ILogger<ContractRegistryEmbeddingService> logger, HybridCache? cache = null, OpenAIService? openAi = null, QdrantClient? qdrantClient = null, VectorStore? vectorStore = null)
    {
        _store = store;
        _retentionStore = retentionStore;
        _configuration = configuration;
        _serviceConfiguration = serviceConfiguration;
        _logger = logger;
        _cache = cache;
        _qdrantClient = qdrantClient;
        _vectorStore = vectorStore;

        if (openAi is not null)
        {
            try
            {
                _embeddingGenerator = openAi.GetEmbeddingGenerator(VectorSearchHelper.DefaultEmbeddingModel);
            }
            catch
            {
                _embeddingGenerator = null;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsAvailable || !OperatingSystem.IsLinux())
        {
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);

        using var timer = new PeriodicTimer(PollInterval);

        do
        {
            if (!_serviceConfiguration.PauseContractRegistryEmbeddings && !_serviceConfiguration.PauseSemanticIngestion)
            {
                try
                {
                    await EmbedBatchAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "ContractRegistry embedding batch failed");
                }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<IReadOnlyList<(long ContractId, double Score)>> SearchSemanticAsync(string query, int topK, CancellationToken cancellationToken)
    {
        if (!IsAvailable || _serviceConfiguration.DisableVectorSearch || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        ReadOnlyMemory<float> queryEmbedding = _cache is not null
            ? await VectorSearchHelper.GetQueryEmbeddingCachedAsync(_cache, _embeddingGenerator!, query, cancellationToken)
            : await _embeddingGenerator!.GenerateVectorAsync(query.Trim(), cancellationToken: cancellationToken);

        try
        {
            // A contract can have one metadata vector plus many attachment-content chunks; over-fetch and combine per contract.
            List<(ContractRegistrySemanticRecord Record, double Score)> hits = await VectorSearchHelper.SearchVectorCollectionAsync<ContractRegistrySemanticRecord>(
                _vectorStore!,
                CollectionName,
                queryEmbedding,
                Math.Min(topK * 3, 1_000),
                minScore: 0.15,
                cancellationToken: cancellationToken);

            return hits
                .GroupBy(h => h.Record.ContractId)
                .Select(g => (ContractId: g.Key, Score: VectorSearchHelper.EstimateCombinedScores([.. g.Select(h => h.Score)])))
                .OrderByDescending(h => h.Score)
                .Take(topK)
                .ToList();
        }
        catch (Exception ex) when (IsMissingCollection(ex))
        {
            // The collection is only created once the first embeddings are written; until then the index is simply empty.
            return [];
        }
    }

    private static bool IsMissingCollection(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is RpcException { StatusCode: StatusCode.NotFound })
            {
                return true;
            }
        }

        return false;
    }

    private async Task EmbedBatchAsync(CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            return;
        }

        IReadOnlyList<RetentionRule> rules = _retentionStore.GetRules()
            .Where(r => r.Enabled && r.SyncEmbeddings && r.HasAnyCriteria)
            .ToList();

        IReadOnlyList<AttachmentContentEmbeddingCandidate> attachmentCandidates = await _store.FindAttachmentsForContentEmbeddingAsync(AttachmentBatchSize, cancellationToken);

        if (rules.Count == 0 && attachmentCandidates.Count == 0)
        {
            return;
        }

        VectorStoreCollection<Guid, ContractRegistrySemanticRecord> collection = await VectorSearchHelper.EnsureCollectionAsync<ContractRegistrySemanticRecord>(
            _qdrantClient!,
            _vectorStore!,
            CollectionName,
            cancellationToken);

        foreach (RetentionRule rule in rules)
        {
            cancellationToken.ThrowIfCancellationRequested();

            _ruleCursors.TryGetValue(rule.Id, out long? cursor);
            RuleCandidatePage<ContractEmbeddingCandidate> page = await _store.FindContractsForEmbeddingAsync(rule, BatchSize, cursor, cancellationToken);
            _ruleCursors[rule.Id] = page.NextBeforeContractId;
            IReadOnlyList<ContractEmbeddingCandidate> candidates = page.Items;

            if (candidates.Count == 0)
            {
                continue;
            }

            (List<Embedding<float>> embeddings, int tokens) = await VectorSearchHelper.GenerateEmbeddingsChunkedAsync(
                _embeddingGenerator!,
                candidates.Select(c => c.EmbeddingText).ToArray(),
                chunkSize: 100,
                cancellationToken: cancellationToken);

            var records = new List<ContractRegistrySemanticRecord>(candidates.Count);
            var marked = new List<(long ContractId, string ContentHash)>(candidates.Count);

            for (int i = 0; i < candidates.Count && i < embeddings.Count; i++)
            {
                ContractEmbeddingCandidate candidate = candidates[i];
                records.Add(new ContractRegistrySemanticRecord
                {
                    Id = ContractRegistrySemanticRecord.CreateDeterministicId(candidate.ContractId),
                    ContractId = candidate.ContractId,
                    Vector = embeddings[i].Vector,
                });
                marked.Add((candidate.ContractId, candidate.ContentHash));
            }

            if (records.Count > 0)
            {
                await collection.UpsertAsync(records, cancellationToken);
                await _store.MarkEmbeddedAsync(marked, cancellationToken);
            }

            await ThrottleAsync(tokens, cancellationToken);
        }

        foreach (AttachmentContentEmbeddingCandidate candidate in attachmentCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int tokens = await EmbedAttachmentContentAsync(collection, candidate, cancellationToken);
            await ThrottleAsync(tokens, cancellationToken);
        }
    }

    private async Task<int> EmbedAttachmentContentAsync(VectorStoreCollection<Guid, ContractRegistrySemanticRecord> collection, AttachmentContentEmbeddingCandidate candidate, CancellationToken cancellationToken)
    {
        List<string> chunks = ContractMetadataParser.BuildAttachmentEmbeddingChunks(candidate.ContractSubject, candidate.FileName, candidate.ExtractedText);
        int tokens = 0;

        if (chunks.Count > 0)
        {
            (List<Embedding<float>> embeddings, tokens) = await VectorSearchHelper.GenerateEmbeddingsChunkedAsync(_embeddingGenerator!, chunks, chunkSize: 100, cancellationToken: cancellationToken);

            var records = new List<ContractRegistrySemanticRecord>(embeddings.Count);

            for (int i = 0; i < embeddings.Count; i++)
            {
                records.Add(new ContractRegistrySemanticRecord
                {
                    Id = ContractRegistrySemanticRecord.CreateDeterministicId(candidate.ContractId, candidate.AttachmentIndex, i),
                    ContractId = candidate.ContractId,
                    Vector = embeddings[i].Vector,
                });
            }

            await collection.UpsertAsync(records, cancellationToken);
        }

        // Remove chunks left over from a previous (longer) version of the text, or all chunks once the text is gone or no longer meaningful.
        if (candidate.PreviousChunkCount > chunks.Count)
        {
            Guid[] stale = [.. Enumerable.Range(chunks.Count, candidate.PreviousChunkCount - chunks.Count)
                .Select(i => ContractRegistrySemanticRecord.CreateDeterministicId(candidate.ContractId, candidate.AttachmentIndex, i))];

            await collection.DeleteAsync(stale, cancellationToken);
        }

        await _store.MarkAttachmentContentEmbeddedAsync(candidate, chunks.Count, cancellationToken);
        return tokens;
    }

    private static async Task ThrottleAsync(int tokens, CancellationToken cancellationToken)
    {
        if (tokens > 1_000)
        {
            const int TokenLimitPerMinute = 750_000;
            await Task.Delay(TimeSpan.FromMinutes((double)tokens / TokenLimitPerMinute), cancellationToken);
        }
    }
}
