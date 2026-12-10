using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using MihuBot.ContractRegistry.Extraction;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// Main facade for the Czech Contract Registry dashboard and API.
/// Coordinates local PostgreSQL metadata search, optional Qdrant semantic/hybrid search,
/// retention rules, and local-only attachment serving.
/// </summary>
public sealed class ContractRegistryService : BackgroundService
{
    private const string SearchCacheTag = $"{nameof(ContractRegistryService)}/Search";

    private static readonly HybridCacheEntryOptions s_searchCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(5),
        LocalCacheExpiration = TimeSpan.FromMinutes(5),
    };

    private static readonly JsonSerializerOptions s_searchLogJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly TimeSpan StatsRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StatsIdleRefreshInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan StatsViewerTimeout = TimeSpan.FromMinutes(1);

    private readonly ContractRegistryStore _store;
    private readonly ContractRegistryRetentionStore _retentionStore;
    private readonly ContractRegistryAttachmentService _attachmentService;
    private readonly ContractRegistrySyncService _syncService;
    private readonly ContractRegistryEmbeddingService _embeddingService;
    private readonly HybridCache _cache;
    private readonly ILogger<ContractRegistryService> _logger;
    private readonly SemaphoreSlim _backfillLock = new(1, 1);
    private volatile string? _backfillProgress;
    private volatile ContractRegistryStatus? _statsSnapshot;
    private long _lastStatusRequestTicks;

    // Searches and entity summaries over the full registry are expensive (keyword searches also get a large work_mem), so only a few
    // run at once; the rest wait.
    private readonly SemaphoreSlim _searchLimiter = new(4, 4);

    public bool SemanticAvailable => _embeddingService.IsAvailable;

    public ContractRegistryService(ContractRegistryStore store, ContractRegistryRetentionStore retentionStore, ContractRegistryAttachmentService attachmentService, ContractRegistrySyncService syncService, ContractRegistryEmbeddingService embeddingService, HybridCache cache, ILogger<ContractRegistryService> logger)
    {
        _store = store;
        _retentionStore = retentionStore;
        _attachmentService = attachmentService;
        _syncService = syncService;
        _embeddingService = embeddingService;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Returns the latest database/Qdrant stats snapshot combined with live in-memory progress, or null before the first snapshot.
    /// Calling this marks the stats as being viewed, which keeps them refreshed more often.
    /// </summary>
    public ContractRegistryStatus? GetStatus()
    {
        Volatile.Write(ref _lastStatusRequestTicks, Environment.TickCount64);

        if (_statsSnapshot is not { } stats)
        {
            return null;
        }

        return stats with
        {
            IsMetadataSyncRunning = _syncService.IsRunning,
            MetadataSyncProgress = _syncService.Progress,
            LastMetadataSyncError = _syncService.LastError,
            IsAttachmentSyncRunning = _attachmentService.IsSyncRunning,
            AttachmentSyncProgress = _attachmentService.SyncProgress,
            LastAttachmentSyncError = _attachmentService.LastSyncError,
            RecentAttachmentTimings = _attachmentService.GetRecentAttachmentTimings(),
            RuleBackfillProgress = _backfillProgress,
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        long? lastRefreshTicks = null;

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                long now = Environment.TickCount64;
                long lastRequest = Volatile.Read(ref _lastStatusRequestTicks);

                // The stats queries aren't cheap, so only refresh them frequently while someone is looking at them.
                bool beingViewed = lastRequest != 0 && now - lastRequest <= (long)StatsViewerTimeout.TotalMilliseconds;
                TimeSpan interval = beingViewed ? StatsRefreshInterval : StatsIdleRefreshInterval;

                if (lastRefreshTicks is long last && now - last < (long)interval.TotalMilliseconds)
                {
                    continue;
                }

                lastRefreshTicks = now;

                try
                {
                    _statsSnapshot = await BuildStatsSnapshotAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Failed to refresh contract registry status");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task<ContractRegistryStatus> BuildStatsSnapshotAsync(CancellationToken cancellationToken)
    {
        ContractRegistryStoreStats stats = await _store.GetStoreStatsAsync(cancellationToken);
        (int archivedCount, long archivedBytes) = await _attachmentService.GetArchiveStatsAsync(cancellationToken);
        long? totalVectors = await _embeddingService.GetVectorCountAsync(cancellationToken);

        return new ContractRegistryStatus
        {
            TotalRecords = stats.TotalRecords,
            DeletedUpstreamRecords = stats.DeletedUpstreamRecords,
            EmbeddedRecords = stats.EmbeddedRecords,
            // Avoid summing the attachment table. Qdrant's point count and the Postgres metadata count can differ while indexing.
            AttachmentContentVectors = totalVectors is long total ? Math.Max(0, total - stats.EmbeddedRecords) : null,
            EmbeddingBacklog = stats.EmbeddingBacklog,
            AttachmentBacklog = stats.AttachmentBacklog,
            ArchivedAttachmentCount = archivedCount,
            ArchivedAttachmentBytes = archivedBytes,
            LastIndexFetchedUtc = stats.LastIndexFetchedUtc,
            SemanticAvailable = _embeddingService.IsAvailable,
        };
    }

    public async Task<ContractSearchResponse> SearchAsync(ContractSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        _logger.LogInformation("ContractRegistry search: {Request}", JsonSerializer.Serialize(request, s_searchLogJsonOptions));

        // Keyword searches over the full registry can take seconds; reuse recent results for reloads and back navigation.
        return await _cache.GetOrCreateAsync(
            $"{nameof(ContractRegistryService)}/{nameof(SearchAsync)}/{JsonSerializer.Serialize(request).GetUtf8Sha3_512HashBase64Url()}",
            cancellationToken => RunLimitedAsync(cancellationToken => SearchCoreAsync(request, cancellationToken), cancellationToken),
            s_searchCacheOptions,
            [SearchCacheTag],
            cancellationToken);
    }

    /// <summary>Debugging aid: returns the PostgreSQL query plans for the keyword part of a search instead of its results. Never cached.</summary>
    public Task<ContractSearchResponse> ExplainSearchAsync(ContractSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        _logger.LogInformation("ContractRegistry search explain: {Request}", JsonSerializer.Serialize(request, s_searchLogJsonOptions));

        RetentionRule? filterRule = !string.IsNullOrWhiteSpace(request.RuleId)
            ? _retentionStore.GetRules().FirstOrDefault(r => string.Equals(r.Id, request.RuleId, StringComparison.Ordinal))
            : null;

        return _store.ExplainSearchAsync(CloneAsFtsRequest(request), filterRule, cancellationToken);
    }

    private async Task<ContractSearchResponse> SearchCoreAsync(ContractSearchRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<RetentionRule> allRules = _retentionStore.GetRules();
        RetentionRule? filterRule = !string.IsNullOrWhiteSpace(request.RuleId)
            ? allRules.FirstOrDefault(r => string.Equals(r.Id, request.RuleId, StringComparison.Ordinal))
            : null;

        bool canUseSemantic = _embeddingService.IsAvailable && !string.IsNullOrWhiteSpace(request.Query);

        if (request.SearchMode == ContractSearchMode.Semantic && canUseSemantic)
        {
            return await RunSemanticSearchAsync(request, filterRule, allRules, cancellationToken);
        }

        if (request.SearchMode == ContractSearchMode.Hybrid && canUseSemantic)
        {
            return await RunHybridSearchAsync(request, filterRule, allRules, cancellationToken);
        }

        ContractSearchResponse ftsResponse = await _store.SearchAsync(request, filterRule, cancellationToken);
        IReadOnlyList<ContractSummary> enriched = await EnrichSummariesAsync(ftsResponse.Entries, allRules, cancellationToken);

        string? notice = ftsResponse.Notice;

        if (request.SearchMode != ContractSearchMode.Fts && !canUseSemantic && !string.IsNullOrWhiteSpace(request.Query))
        {
            notice = "Semantic vector search requires Qdrant and Azure OpenAI embeddings; fell back to full-text search.";
        }

        return ftsResponse with
        {
            Entries = enriched,
            SemanticAvailable = _embeddingService.IsAvailable,
            Notice = notice,
        };
    }

    public async Task<ContractDetail?> GetContractAsync(long id, CancellationToken cancellationToken)
    {
        ContractDetail? detail = await _store.GetContractAsync(id, cancellationToken);

        if (detail is null)
        {
            return null;
        }

        IReadOnlyList<RetentionRule> allRules = _retentionStore.GetRules();
        int localCount = detail.Attachments.Count(a => a.LocalStatus == LocalAttachmentStatus.Downloaded && a.LocalUrl is not null);

        string[] matchedRules = RetentionRuleMatcher.GetMatchingRuleNames(allRules, detail.Summary, detail.Parties);

        return detail with
        {
            Summary = detail.Summary with
            {
                LocalAttachmentCount = localCount,
                MatchedRules = matchedRules,
            },
        };
    }

    public async Task<LocalAttachmentRecord?> GetArchivedAttachmentAsync(long contractId, int attachmentIndex, CancellationToken cancellationToken)
    {
        Dictionary<int, LocalAttachmentRecord> attachments = await _store.GetLocalAttachmentsForContractAsync(contractId, cancellationToken);
        return attachments.GetValueOrDefault(attachmentIndex) is { LocalUrl: not null } attachment ? attachment : null;
    }

    public async Task<ContractEntitySummary?> GetEntitySummaryAsync(string ico, bool asPublisher, CancellationToken cancellationToken)
    {
        ico = TextNormalization.NormalizeIco(ico);

        if (ico.Length == 0)
        {
            return null;
        }

        return await _cache.GetOrCreateAsync(
            $"{nameof(ContractRegistryService)}/{nameof(GetEntitySummaryAsync)}/{ico}/{asPublisher}",
            cancellationToken => RunLimitedAsync(cancellationToken => _store.GetEntitySummaryAsync(ico, asPublisher, cancellationToken), cancellationToken),
            s_searchCacheOptions,
            cancellationToken: cancellationToken);
    }

    private async ValueTask<T> RunLimitedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        await _searchLimiter.WaitAsync(cancellationToken);

        try
        {
            return await work(cancellationToken);
        }
        finally
        {
            _searchLimiter.Release();
        }
    }

    public Task<IReadOnlyList<AttachmentExtractionResult>> CompareAttachmentExtractorsAsync(long contractId, int attachmentIndex, CancellationToken cancellationToken) =>
        _attachmentService.CompareExtractorsAsync(contractId, attachmentIndex, cancellationToken);

    public IReadOnlyList<RetentionRule> GetRetentionRules() => _retentionStore.GetRules();

    private RetentionRule? FindRule(string id) =>
        _retentionStore.GetRules().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));

    // Rules affect both the rule filter and the matched-rule badges on results, so cached searches are dropped when they change.
    // Rule changes also queue the affected contracts, so the workers apply the new rules to previously imported contracts too.
    public async Task SaveRetentionRuleAsync(RetentionRule rule)
    {
        RetentionRule? previous = string.IsNullOrWhiteSpace(rule.Id) ? null : FindRule(rule.Id);

        await _retentionStore.SaveRuleAsync(rule);
        await _cache.RemoveByTagAsync(SearchCacheTag);

        // Contracts that only matched the old criteria need to be re-evaluated so their embeddings get removed.
        if (previous is { Enabled: true, SyncEmbeddings: true })
        {
            QueueRuleBackfill(previous, embeddings: true, attachments: false, force: false);
        }

        if (FindRule(rule.Id) is { Enabled: true } saved)
        {
            QueueRuleBackfill(saved, saved.SyncEmbeddings, saved.DownloadAttachments, force: false);
        }
    }

    public async Task DeleteRetentionRuleAsync(string id)
    {
        RetentionRule? previous = FindRule(id);

        await _retentionStore.DeleteRuleAsync(id);
        await _cache.RemoveByTagAsync(SearchCacheTag);

        if (previous is { Enabled: true, SyncEmbeddings: true })
        {
            QueueRuleBackfill(previous, embeddings: true, attachments: false, force: false);
        }
    }

    public async Task SetRetentionRuleEnabledAsync(string id, bool enabled)
    {
        await _retentionStore.SetRuleEnabledAsync(id, enabled);
        await _cache.RemoveByTagAsync(SearchCacheTag);

        if (FindRule(id) is { } rule)
        {
            QueueRuleBackfill(rule, rule.SyncEmbeddings, enabled && rule.DownloadAttachments, force: false);
        }
    }

    /// <summary>
    /// Re-applies a rule to all existing contracts. With <paramref name="force"/>, up-to-date embeddings are regenerated
    /// and permanently failed or skipped downloads are retried.
    /// </summary>
    public bool ResyncRetentionRule(string id, bool force)
    {
        if (FindRule(id) is not { Enabled: true } rule)
        {
            return false;
        }

        QueueRuleBackfill(rule, rule.SyncEmbeddings, rule.DownloadAttachments, force);
        return true;
    }

    private void QueueRuleBackfill(RetentionRule rule, bool embeddings, bool attachments, bool force)
    {
        if (!embeddings && !attachments)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await _backfillLock.WaitAsync();

            try
            {
                _backfillProgress = $"Queuing contracts matching rule '{rule.Name}'...";
                int count = await _store.EnqueueRuleMatchesAsync(rule, embeddings, attachments, force, CancellationToken.None);
                _backfillProgress = $"Queued {count:N0} contracts matching rule '{rule.Name}'.";
            }
            catch (Exception ex)
            {
                _backfillProgress = $"Queuing contracts for rule '{rule.Name}' failed: {ex.GetFullMessage()}";
                _logger.LogWarning(ex, "ContractRegistry backfill for rule {RuleName} failed", rule.Name);
            }
            finally
            {
                _backfillLock.Release();
            }
        });
    }

    public Task<bool> TriggerMetadataSyncAsync(CancellationToken cancellationToken) => _syncService.TriggerManualSyncAsync(cancellationToken);


    public Task<int> PruneUnmatchedAttachmentsAsync(CancellationToken cancellationToken) => _attachmentService.PruneUnmatchedAttachmentsAsync(cancellationToken);

    private async Task<ContractSearchResponse> RunSemanticSearchAsync(ContractSearchRequest request, RetentionRule? filterRule, IReadOnlyList<RetentionRule> allRules, CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();
        int pageSize = Math.Clamp(request.PageSize, 1, 100);
        int topK = Math.Min(200, Math.Max(pageSize * 3, 60));

        IReadOnlyList<(long ContractId, double Score)> vectorHits = await _embeddingService.SearchSemanticAsync(request.Query!, topK, cancellationToken);

        if (vectorHits.Count == 0)
        {
            return new ContractSearchResponse
            {
                Entries = [],
                HasMore = false,
                ElapsedMs = sw.ElapsedMilliseconds,
                SearchModeUsed = ContractSearchMode.Semantic,
                SemanticAvailable = true,
                Notice = "No semantic vectors matched yet. Ensure retention rules with 'Sync embeddings' are enabled.",
            };
        }

        long[] hitIds = vectorHits.Select(h => h.ContractId).Distinct().ToArray();
        IReadOnlyDictionary<long, ContractSummary> summaries = await _store.GetSummariesByIdsAsync(hitIds, cancellationToken);
        IReadOnlyDictionary<long, IReadOnlyList<ContractParty>> partiesByContract = await _store.GetPartiesByContractIdsAsync(hitIds, cancellationToken);
        Dictionary<long, int>? localCounts = request.AttachmentFilter == ContractAttachmentFilter.ArchivedLocally
            ? await _store.GetLocalAttachmentCountsAsync(hitIds, cancellationToken)
            : null;
        List<ContractSummary> filtered = [];

        foreach ((long cid, _) in vectorHits)
        {
            if (!summaries.TryGetValue(cid, out ContractSummary? s))
            {
                continue;
            }

            partiesByContract.TryGetValue(cid, out IReadOnlyList<ContractParty>? parties);

            if (!MatchesStructuredFilters(s, request, filterRule, localCounts, parties))
            {
                continue;
            }

            filtered.Add(s);
        }

        int offset = (Math.Max(1, request.Page) - 1) * pageSize;
        List<ContractSummary> pageItems = filtered.Skip(offset).Take(pageSize + 1).ToList();
        bool hasMore = pageItems.Count > pageSize;

        if (hasMore)
        {
            pageItems.RemoveAt(pageSize);
        }

        IReadOnlyList<ContractSummary> enriched = await EnrichSummariesAsync(pageItems, allRules, cancellationToken);

        return new ContractSearchResponse
        {
            Entries = enriched,
            HasMore = hasMore,
            ElapsedMs = sw.ElapsedMilliseconds,
            SearchModeUsed = ContractSearchMode.Semantic,
            SemanticAvailable = true,
        };
    }

    private async Task<ContractSearchResponse> RunHybridSearchAsync(ContractSearchRequest request, RetentionRule? filterRule, IReadOnlyList<RetentionRule> allRules, CancellationToken cancellationToken)
    {
        // Fuse a fixed window of keyword and vector candidates so ranking is stable across pages,
        // then continue with plain keyword results once the fused window is exhausted.
        const int FusionWindow = 100;
        const double RrfK = 60.0;

        Stopwatch sw = Stopwatch.StartNew();
        int page = Math.Max(1, request.Page);
        int pageSize = Math.Clamp(request.PageSize, 1, 100);
        int offset = (page - 1) * pageSize;

        ContractSearchRequest ftsWindowRequest = CloneAsFtsRequest(request);
        ftsWindowRequest.Page = 1;
        ftsWindowRequest.PageSize = FusionWindow;

        Task<ContractSearchResponse> ftsTask = _store.SearchAsync(ftsWindowRequest, filterRule, cancellationToken);
        Task<IReadOnlyList<(long ContractId, double Score)>> vectorTask = _embeddingService.SearchSemanticAsync(request.Query!, FusionWindow, cancellationToken);

        await Task.WhenAll(ftsTask, vectorTask);

        ContractSearchResponse fts = ftsTask.Result;
        IReadOnlyList<(long ContractId, double Score)> vectorHits = vectorTask.Result;

        var scores = new Dictionary<long, double>();
        var byId = new Dictionary<long, ContractSummary>();

        for (int i = 0; i < fts.Entries.Count; i++)
        {
            ContractSummary entry = fts.Entries[i];
            byId[entry.Id] = entry;
            scores[entry.Id] = 1.0 / (RrfK + i + 1);
        }

        long[] missingVectorIds = vectorHits.Select(h => h.ContractId).Where(id => !byId.ContainsKey(id)).Distinct().ToArray();

        if (missingVectorIds.Length > 0)
        {
            IReadOnlyDictionary<long, ContractSummary> extra = await _store.GetSummariesByIdsAsync(missingVectorIds, cancellationToken);
            IReadOnlyDictionary<long, IReadOnlyList<ContractParty>> partiesByContract = await _store.GetPartiesByContractIdsAsync(missingVectorIds, cancellationToken);
            Dictionary<long, int>? localCounts = request.AttachmentFilter == ContractAttachmentFilter.ArchivedLocally
                ? await _store.GetLocalAttachmentCountsAsync(missingVectorIds, cancellationToken)
                : null;

            foreach (KeyValuePair<long, ContractSummary> kv in extra)
            {
                partiesByContract.TryGetValue(kv.Key, out IReadOnlyList<ContractParty>? parties);

                if (MatchesStructuredFilters(kv.Value, request, filterRule, localCounts, parties))
                {
                    byId[kv.Key] = kv.Value;
                }
            }
        }

        for (int i = 0; i < vectorHits.Count; i++)
        {
            long cid = vectorHits[i].ContractId;

            if (!byId.ContainsKey(cid))
            {
                continue;
            }

            scores.TryGetValue(cid, out double current);
            scores[cid] = current + (1.0 / (RrfK + i + 1));
        }

        List<ContractSummary> fused = scores
            .OrderByDescending(kv => kv.Value)
            .Select(kv => byId[kv.Key])
            .ToList();

        List<ContractSummary> pageItems = fused.Skip(offset).Take(pageSize).ToList();
        bool hasMore = fused.Count > offset + pageSize || fts.HasMore;

        if (pageItems.Count < pageSize && fts.HasMore)
        {
            // Past the fused window, continue with the remaining keyword matches. The vector-only hits already shown are excluded in the
            // database: they can only rank after the keyword window, so the keyword results then continue right after it without gaps.
            ContractSearchRequest continuation = CloneAsFtsRequest(request);
            continuation.PageSize = pageSize - pageItems.Count;
            continuation.Offset = fts.Entries.Count + Math.Max(0, offset - fused.Count);
            continuation.ExcludeIds = [.. byId.Keys.Except(fts.Entries.Select(e => e.Id))];

            ContractSearchResponse rest = await _store.SearchAsync(continuation, filterRule, cancellationToken);
            pageItems.AddRange(rest.Entries);
            hasMore = rest.HasMore;
        }

        IReadOnlyList<ContractSummary> enriched = await EnrichSummariesAsync(pageItems, allRules, cancellationToken);

        return new ContractSearchResponse
        {
            Entries = enriched,
            HasMore = hasMore,
            ElapsedMs = sw.ElapsedMilliseconds,
            SearchModeUsed = ContractSearchMode.Hybrid,
            SemanticAvailable = true,
            Notice = fts.Notice,
        };
    }

    private static ContractSearchRequest CloneAsFtsRequest(ContractSearchRequest request) => new()
    {
        Query = request.Query,
        SearchMode = ContractSearchMode.Fts,
        Publisher = request.Publisher,
        PublisherIco = request.PublisherIco,
        Party = request.Party,
        PartyIco = request.PartyIco,
        PublishedFrom = request.PublishedFrom,
        PublishedTo = request.PublishedTo,
        MinValueCzk = request.MinValueCzk,
        MaxValueCzk = request.MaxValueCzk,
        ContractId = request.ContractId,
        VersionId = request.VersionId,
        Reference = request.Reference,
        VersionFilter = request.VersionFilter,
        UpstreamFilter = request.UpstreamFilter,
        AttachmentFilter = request.AttachmentFilter,
        RuleId = request.RuleId,
        SortBy = request.SortBy,
        Page = request.Page,
        PageSize = request.PageSize,
    };

    private async Task<IReadOnlyList<ContractSummary>> EnrichSummariesAsync(IReadOnlyList<ContractSummary> entries, IReadOnlyList<RetentionRule> allRules, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return entries;
        }

        long[] ids = entries.Select(e => e.Id).ToArray();
        Dictionary<long, int> localCounts = await _attachmentService.GetLocalAttachmentCountsAsync(ids, cancellationToken);
        bool needParties = allRules.Any(r => r.Enabled && (r.PartyIcos.Length > 0 || r.PartyNameContains.Length > 0));
        IReadOnlyDictionary<long, IReadOnlyList<ContractParty>>? partiesByContract = needParties
            ? await _store.GetPartiesByContractIdsAsync(ids, cancellationToken)
            : null;
        var result = new List<ContractSummary>(entries.Count);

        foreach (ContractSummary entry in entries)
        {
            localCounts.TryGetValue(entry.Id, out int localCount);
            IReadOnlyList<ContractParty>? parties = null;
            partiesByContract?.TryGetValue(entry.Id, out parties);
            string[] matchedRules = RetentionRuleMatcher.GetMatchingRuleNames(allRules, entry, parties);

            result.Add(entry with
            {
                LocalAttachmentCount = localCount,
                MatchedRules = matchedRules,
            });
        }

        return result;
    }

    private static bool MatchesStructuredFilters(ContractSummary s, ContractSearchRequest request, RetentionRule? filterRule, Dictionary<long, int>? localCounts, IReadOnlyList<ContractParty>? parties)
    {
        string pubIco = TextNormalization.NormalizeIco(request.PublisherIco);

        if (pubIco.Length > 0 && !string.Equals(s.PublisherIco, pubIco, StringComparison.Ordinal))
        {
            return false;
        }

        // Name filters match words like the keyword search filters on the publisher/party fields do.
        if (!string.IsNullOrWhiteSpace(request.Publisher) && !TextNormalization.MatchesAllTerms(s.Publisher, request.Publisher))
        {
            return false;
        }

        string partyIco = TextNormalization.NormalizeIco(request.PartyIco);

        if (partyIco.Length > 0 && (parties is null || !parties.Any(p => string.Equals(p.Ico, partyIco, StringComparison.Ordinal))))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.Party) && !TextNormalization.MatchesAllTerms(string.Join(' ', parties?.Select(p => p.Name) ?? []), request.Party))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.ContractId) && !string.Equals(s.ContractId, request.ContractId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.VersionId) && !string.Equals(s.VersionId, request.VersionId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.Reference) && (string.IsNullOrEmpty(s.Reference) || !s.Reference.Contains(request.Reference.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (request.PublishedFrom.HasValue || request.PublishedTo.HasValue)
        {
            if (string.IsNullOrEmpty(s.Published) ||
                s.Published.Length < 10 ||
                !DateOnly.TryParseExact(s.Published.AsSpan(0, 10), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateOnly pubDate))
            {
                return false;
            }

            if (request.PublishedFrom.HasValue && pubDate < request.PublishedFrom.Value)
            {
                return false;
            }

            if (request.PublishedTo.HasValue && pubDate > request.PublishedTo.Value)
            {
                return false;
            }
        }

        if (request.VersionFilter == ContractVersionFilter.Current && s.Active != true)
        {
            return false;
        }

        if (request.VersionFilter == ContractVersionFilter.Historical && s.Active != false)
        {
            return false;
        }

        if (request.VersionFilter == ContractVersionFilter.Unknown && s.Active is not null)
        {
            return false;
        }

        if (request.UpstreamFilter == ContractUpstreamFilter.Present && s.DeletedUpstreamAt is not null)
        {
            return false;
        }

        if (request.UpstreamFilter == ContractUpstreamFilter.DeletedUpstream && s.DeletedUpstreamAt is null)
        {
            return false;
        }

        if (request.AttachmentFilter == ContractAttachmentFilter.HasAny && s.AttachmentCount == 0)
        {
            return false;
        }

        if (request.AttachmentFilter == ContractAttachmentFilter.None && s.AttachmentCount > 0)
        {
            return false;
        }

        if (request.AttachmentFilter == ContractAttachmentFilter.ArchivedLocally && (localCounts is null || !localCounts.TryGetValue(s.Id, out int c) || c == 0))
        {
            return false;
        }

        if (request.MinValueCzk.HasValue)
        {
            decimal? val = s.ValueWithVatCzk ?? s.ValueWithoutVatCzk;

            if (!val.HasValue || val.Value < request.MinValueCzk.Value)
            {
                return false;
            }
        }

        if (request.MaxValueCzk.HasValue)
        {
            decimal? val = s.ValueWithVatCzk ?? s.ValueWithoutVatCzk;

            if (!val.HasValue || val.Value > request.MaxValueCzk.Value)
            {
                return false;
            }
        }

        if (filterRule is not null && !RetentionRuleMatcher.Matches(filterRule, s, parties))
        {
            return false;
        }

        return true;
    }
}
