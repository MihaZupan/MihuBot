using Grpc.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.VectorData;
using MihuBot.Configuration;
using MihuBot.Helpers.AI;
using Qdrant.Client;
using Qdrant.Client.Grpc;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// Optional background service that generates embeddings for contracts queued in the <c>cr_backlog</c> table that match
/// enabled retention rules (where SyncEmbeddings is true) and stores them in Qdrant for semantic and hybrid search.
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
            try
            {
                // Drain the backlog, then wait for more work to be queued.
                while (!_serviceConfiguration.PauseContractRegistryEmbeddings && !_serviceConfiguration.PauseSemanticIngestion && await EmbedBatchAsync(stoppingToken))
                {
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "ContractRegistry embedding batch failed");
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

    /// <summary>
    /// Total number of vectors in the Qdrant collection (contract metadata plus attachment content chunks),
    /// or null if Qdrant couldn't be reached.
    /// </summary>
    public async Task<long?> GetVectorCountAsync(CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            return 0;
        }

        try
        {
            // A stalled Qdrant shouldn't hold back the rest of the registry stats.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            CollectionInfo info = await _qdrantClient!.GetCollectionInfoAsync(CollectionName, timeoutCts.Token);
            return (long)info.PointsCount;
        }
        catch (Exception ex) when (IsMissingCollection(ex))
        {
            return 0;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to get the ContractRegistry vector count");
            return null;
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

    /// <summary>Processes one batch of queued contracts and pending attachment content. Returns false once there was nothing to do.</summary>
    private async Task<bool> EmbedBatchAsync(CancellationToken cancellationToken)
    {
        List<CrBacklogEntry> backlog = await _store.GetBacklogAsync(ContractBacklogQueue.Embeddings, BatchSize, cancellationToken);
        IReadOnlyList<AttachmentContentEmbeddingCandidate> attachmentCandidates = await _store.FindAttachmentsForContentEmbeddingAsync(AttachmentBatchSize, cancellationToken);

        if (backlog.Count == 0 && attachmentCandidates.Count == 0)
        {
            return false;
        }

        VectorStoreCollection<Guid, ContractRegistrySemanticRecord> collection = await VectorSearchHelper.EnsureCollectionAsync<ContractRegistrySemanticRecord>(
            _qdrantClient!,
            _vectorStore!,
            CollectionName,
            cancellationToken);

        if (backlog.Count > 0)
        {
            int tokens = await EmbedContractsAsync(collection, backlog, cancellationToken);
            await ThrottleAsync(tokens, cancellationToken);
        }

        if (attachmentCandidates.Count > 0)
        {
            // Attachment content is only embedded for contracts matching an embedding rule; for the rest, existing chunks are removed.
            IReadOnlyList<ContractSyncItem> contracts = await _store.GetContractsForSyncAsync([.. attachmentCandidates.Select(c => c.ContractId).Distinct()], cancellationToken);
            List<RetentionRule> rules = GetEmbeddingRules();
            HashSet<long> embeddable = [.. contracts.Where(c => MatchesAnyRule(rules, c)).Select(c => c.Summary.Id)];

            foreach (AttachmentContentEmbeddingCandidate candidate in attachmentCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int tokens = await EmbedAttachmentContentAsync(collection, candidate, embeddable.Contains(candidate.ContractId), cancellationToken);
                await ThrottleAsync(tokens, cancellationToken);
            }
        }

        return true;
    }

    /// <summary>Embeds queued contracts matching an embedding rule and removes the embeddings of ones that no longer match any.</summary>
    private async Task<int> EmbedContractsAsync(VectorStoreCollection<Guid, ContractRegistrySemanticRecord> collection, List<CrBacklogEntry> backlog, CancellationToken cancellationToken)
    {
        List<RetentionRule> rules = GetEmbeddingRules();
        Dictionary<long, bool> forced = backlog.ToDictionary(b => b.ContractId, b => b.Force);
        IReadOnlyList<ContractSyncItem> items = await _store.GetContractsForSyncAsync([.. forced.Keys], cancellationToken);

        var toEmbed = new List<(long ContractId, string ContentHash, string Text)>();
        var toRemove = new List<long>();
        var matching = new List<long>();
        var nonMatching = new List<long>();

        foreach (ContractSyncItem item in items)
        {
            long contractId = item.Summary.Id;

            if (!MatchesAnyRule(rules, item))
            {
                nonMatching.Add(contractId);

                if (item.EmbeddedContentHash is not null)
                {
                    toRemove.Add(contractId);
                }

                continue;
            }

            matching.Add(contractId);

            if (!forced[contractId] && string.Equals(item.EmbeddedContentHash, item.ContentHash, StringComparison.Ordinal))
            {
                continue;
            }

            string text = ContractMetadataParser.BuildEmbeddingText(item.Summary, item.Parties, [.. item.Attachments.Where(a => !a.RemovedUpstream).Select(a => a.Source.FileName)], item.Details);

            if (!string.IsNullOrWhiteSpace(text))
            {
                toEmbed.Add((contractId, item.ContentHash, text));
            }
        }

        int tokens = 0;

        if (toEmbed.Count > 0)
        {
            (List<Embedding<float>> embeddings, tokens) = await VectorSearchHelper.GenerateEmbeddingsChunkedAsync(
                _embeddingGenerator!,
                [.. toEmbed.Select(e => e.Text)],
                chunkSize: 100,
                cancellationToken: cancellationToken);

            ContractRegistrySemanticRecord[] records = [.. toEmbed.Zip(embeddings, (e, embedding) => new ContractRegistrySemanticRecord
            {
                Id = ContractRegistrySemanticRecord.CreateDeterministicId(e.ContractId),
                ContractId = e.ContractId,
                Vector = embedding.Vector,
            })];

            await collection.UpsertAsync(records, cancellationToken);
            await _store.MarkEmbeddedAsync([.. toEmbed.Take(records.Length).Select(e => (e.ContractId, e.ContentHash))], cancellationToken);
        }

        if (toRemove.Count > 0)
        {
            await collection.DeleteAsync(toRemove.Select(ContractRegistrySemanticRecord.CreateDeterministicId), cancellationToken);
            await _store.RemoveEmbeddingsAsync([.. toRemove], cancellationToken);
        }

        await _store.QueueAttachmentContentEmbeddingAsync([.. matching], [.. nonMatching], cancellationToken);
        await _store.CompleteBacklogAsync(ContractBacklogQueue.Embeddings, backlog, cancellationToken);
        return tokens;
    }

    private List<RetentionRule> GetEmbeddingRules() => [.. _retentionStore.GetRules().Where(r => r.Enabled && r.SyncEmbeddings && r.HasAnyCriteria)];

    private static bool MatchesAnyRule(List<RetentionRule> rules, ContractSyncItem item) => rules.Any(r => RetentionRuleMatcher.Matches(r, item.Summary, item.Parties));

    private async Task<int> EmbedAttachmentContentAsync(VectorStoreCollection<Guid, ContractRegistrySemanticRecord> collection, AttachmentContentEmbeddingCandidate candidate, bool embed, CancellationToken cancellationToken)
    {
        List<string> chunks = embed ? ContractMetadataParser.BuildAttachmentEmbeddingChunks(candidate.ContractSubject, candidate.FileName, candidate.ExtractedText) : [];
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

        // Remove chunks left over from a previous (longer) version of the text, or all chunks once the text is gone, no longer meaningful or shouldn't be embedded.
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
