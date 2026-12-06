using Microsoft.Extensions.Logging;
using MihuBot.Configuration;
using MihuBot.ContractRegistry.Extraction;
using MihuBot.Storage;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// Manages local, deduplicated attachment storage for selected subsets of contracts using
/// MihuBot's existing <see cref="StorageService"/> container (<c>/s/contract-registry/...</c>)
/// and persists attachment state in <see cref="ContractRegistryStore"/> (PostgreSQL <c>cr_attachments</c>).
/// </summary>
public sealed class ContractRegistryAttachmentService : BackgroundService
{
    public const string StorageContainerName = "contract-registry";
    private const long DefaultMaxAttachmentBytes = 50L * 1024 * 1024;
    private static readonly TimeSpan ContainerRetention = TimeSpan.FromDays(36500);
    private static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(30);

    private readonly ContractRegistryStore _store;
    private readonly ContractRegistryRetentionStore _retentionStore;
    private readonly ContractRegistryOfficialClient _officialClient;
    private readonly StorageService _storage;
    private readonly ServiceConfiguration _serviceConfiguration;
    private readonly AttachmentTextExtractionPipeline? _extractionPipeline;
    private readonly ILogger<ContractRegistryAttachmentService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _blobGcLock = new(1, 1);
    private readonly SemaphoreSlim _extractCompareLock = new(2, 2);
    private readonly Dictionary<string, long?> _ruleCursors = [];

    private static readonly HashSet<string> s_safeInlineExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "odt", "ods", "rtf",
        "txt", "csv", "json", "png", "jpg", "jpeg", "gif", "webp", "zip", "7z"
    };

    private volatile bool _containerReady;
    private volatile bool _isSyncRunning;
    private volatile string? _syncProgress;
    private volatile string? _lastSyncError;

    public bool IsSyncRunning => _isSyncRunning;
    public string? SyncProgress => _syncProgress;
    public string? LastSyncError => _lastSyncError;

    public ContractRegistryAttachmentService(ContractRegistryStore store, ContractRegistryRetentionStore retentionStore, ContractRegistryOfficialClient officialClient, StorageService storage, ServiceConfiguration serviceConfiguration, ILogger<ContractRegistryAttachmentService> logger, AttachmentTextExtractionPipeline? extractionPipeline = null)
    {
        _store = store;
        _retentionStore = retentionStore;
        _officialClient = officialClient;
        _storage = storage;
        _serviceConfiguration = serviceConfiguration;
        _extractionPipeline = extractionPipeline;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        await DatabaseSetupHelper.MigrationsCompleted.WaitAsync(stoppingToken);
        await EnsureContainerReadyAsync(stoppingToken);

        await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);

        using var timer = new PeriodicTimer(SyncInterval);

        do
        {
            if (!_serviceConfiguration.PauseContractRegistryAttachmentSync)
            {
                await RunRetentionSyncOnceAsync(maxDownloadsPerPass: 200, stoppingToken);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public bool TriggerManualAttachmentSync()
    {
        if (_isSyncRunning)
        {
            return false;
        }

        _ = Task.Run(() => RunRetentionSyncOnceAsync(maxDownloadsPerPass: 200, CancellationToken.None), CancellationToken.None);
        return true;
    }

    public Task<(int Count, long TotalBytes)> GetArchiveStatsAsync(CancellationToken cancellationToken) =>
        _store.GetArchivedAttachmentStatsAsync(cancellationToken);

    public Task<Dictionary<long, int>> GetLocalAttachmentCountsAsync(IReadOnlyList<long> contractIds, CancellationToken cancellationToken) =>
        _store.GetLocalAttachmentCountsAsync(contractIds, cancellationToken);

    public async Task<LocalAttachmentRecord> ArchiveAttachmentOnDemandAsync(long contractId, int attachmentIndex, CancellationToken cancellationToken)
    {
        ContractAttachmentSource? source = await _store.GetAttachmentSourceAsync(contractId, attachmentIndex, cancellationToken);

        if (source is null)
        {
            throw new FileNotFoundException($"Attachment {attachmentIndex} not found for contract {contractId}.");
        }

        return await DownloadAndStoreAttachmentAsync(source, DefaultMaxAttachmentBytes, pinned: true, cancellationToken);
    }

    public async Task RunRetentionSyncOnceAsync(int maxDownloadsPerPass, CancellationToken cancellationToken)
    {
        if (!await _syncLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        _isSyncRunning = true;
        _lastSyncError = null;
        _syncProgress = "Scanning retention rules...";

        try
        {
            IReadOnlyList<RetentionRule> rules = _retentionStore.GetRules()
                .Where(r => r.Enabled && r.DownloadAttachments && r.HasAnyCriteria)
                .ToList();

            if (rules.Count == 0)
            {
                _syncProgress = "No active attachment retention rules.";
                return;
            }

            int downloaded = 0;
            int attempted = 0;

            foreach (RetentionRule rule in rules)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (attempted >= maxDownloadsPerPass || _serviceConfiguration.PauseContractRegistryAttachmentSync)
                {
                    break;
                }

                _syncProgress = $"Finding attachments for rule '{rule.Name}'...";
                _ruleCursors.TryGetValue(rule.Id, out long? cursor);
                RuleCandidatePage<ContractAttachmentSource> candidates = await _store.FindAttachmentsForRuleAsync(rule, maxDownloadsPerPass - attempted, cursor, cancellationToken);
                _ruleCursors[rule.Id] = candidates.NextBeforeContractId;
                long maxBytes = rule.MaxAttachmentSizeBytes ?? DefaultMaxAttachmentBytes;

                foreach (ContractAttachmentSource candidate in candidates.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (attempted >= maxDownloadsPerPass || _serviceConfiguration.PauseContractRegistryAttachmentSync)
                    {
                        break;
                    }

                    if (await _store.IsAttachmentAttemptedAsync(candidate.ContractId, candidate.AttachmentIndex, cancellationToken))
                    {
                        continue;
                    }

                    attempted++;
                    _syncProgress = $"Archiving '{candidate.FileName}' ({attempted}/{maxDownloadsPerPass}, rule '{rule.Name}')...";
                    LocalAttachmentRecord rec = await DownloadAndStoreAttachmentAsync(candidate, maxBytes, pinned: false, cancellationToken);

                    if (rec.Status == LocalAttachmentStatus.Downloaded)
                    {
                        downloaded++;
                    }
                }
            }

            _syncProgress = $"Completed pass: {downloaded} downloaded ({attempted} checked).";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _lastSyncError = ex.Message;
            _logger.LogWarning(ex, "ContractRegistry attachment sync failed");
        }
        finally
        {
            _isSyncRunning = false;
            _syncLock.Release();
        }
    }

    public async Task<int> PruneUnmatchedAttachmentsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<RetentionRule> rules = _retentionStore.GetRules()
            .Where(r => r.Enabled && r.DownloadAttachments && r.HasAnyCriteria)
            .ToList();

        IReadOnlyList<LocalAttachmentRecord> nonPinned = await _store.GetNonPinnedDownloadedAttachmentsAsync(cancellationToken);

        if (nonPinned.Count == 0)
        {
            return 0;
        }

        long[] distinctContractIds = nonPinned.Select(x => x.ContractId).Distinct().ToArray();
        IReadOnlyDictionary<long, ContractSummary> summaries = await _store.GetSummariesByIdsAsync(distinctContractIds, cancellationToken);
        IReadOnlyDictionary<long, IReadOnlyList<ContractParty>> partiesByContract = await _store.GetPartiesByContractIdsAsync(distinctContractIds, cancellationToken);

        List<(long ContractId, int AttachmentIndex)> toRemove = [];

        foreach (LocalAttachmentRecord item in nonPinned)
        {
            partiesByContract.TryGetValue(item.ContractId, out IReadOnlyList<ContractParty>? parties);
            bool stillMatched = summaries.TryGetValue(item.ContractId, out ContractSummary? summary) &&
                rules.Any(r => RetentionRuleMatcher.Matches(r, summary, parties));

            if (!stillMatched)
            {
                toRemove.Add((item.ContractId, item.AttachmentIndex));
            }
        }

        if (toRemove.Count == 0)
        {
            return 0;
        }

        await _blobGcLock.WaitAsync(cancellationToken);

        try
        {
            IReadOnlyList<string> unreferencedStoragePaths = await _store.ClearLocalAttachmentStatesAsync(toRemove, cancellationToken);

            foreach (string storagePath in unreferencedStoragePaths)
            {
                await _storage.DeleteAsync(StorageContainerName, storagePath, cancellationToken);
            }
        }
        finally
        {
            _blobGcLock.Release();
        }

        return toRemove.Count;
    }

    /// <summary>Deletes blobs that are no longer referenced by any attachment row (e.g. after an upstream file was replaced or removed).</summary>
    public async Task DeleteUnreferencedBlobsAsync(IReadOnlyCollection<string> storagePaths, CancellationToken cancellationToken)
    {
        if (storagePaths.Count == 0)
        {
            return;
        }

        await _blobGcLock.WaitAsync(cancellationToken);

        try
        {
            IReadOnlySet<string> referenced = await _store.GetReferencedStoragePathsAsync(storagePaths, cancellationToken);

            foreach (string storagePath in storagePaths)
            {
                if (!referenced.Contains(storagePath))
                {
                    await _storage.DeleteAsync(StorageContainerName, storagePath, cancellationToken);
                }
            }
        }
        finally
        {
            _blobGcLock.Release();
        }
    }

    public async Task<IReadOnlyList<AttachmentExtractionResult>> CompareExtractorsAsync(long contractId, int attachmentIndex, CancellationToken cancellationToken)
    {
        if (_extractionPipeline is null)
        {
            return [];
        }

        Dictionary<int, LocalAttachmentRecord> locals = await _store.GetLocalAttachmentsForContractAsync(contractId, cancellationToken);

        if (!locals.TryGetValue(attachmentIndex, out LocalAttachmentRecord? rec) ||
            string.IsNullOrEmpty(rec.StoragePath) ||
            !_storage.TryGetLocalFilePath(StorageContainerName, rec.StoragePath, out string? localPath))
        {
            return [];
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));

        await _extractCompareLock.WaitAsync(timeoutCts.Token);

        try
        {
            return await _extractionPipeline.CompareAllExtractorsAsync(localPath, rec.FileName, timeoutCts.Token);
        }
        finally
        {
            _extractCompareLock.Release();
        }
    }

    public static string BuildStoragePath(string sha512Hex, string fileName)
    {
        ReadOnlySpan<char> ext = Path.GetExtension(fileName.AsSpan()).TrimStart('.');
        // Restrict to non-active extensions so untrusted upstream attachments (e.g. .html, .svg, .xml)
        // can never execute script when served from /s/contract-registry/.
        string safeExt = s_safeInlineExtensions.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(ext, out string? canonical)
            ? canonical
            : "bin";
        return $"{sha512Hex}.{safeExt}";
    }

    public static string GetPublicStorageUrl(string storagePath) => $"/s/{StorageContainerName}/{storagePath}";

    private async Task EnsureContainerReadyAsync(CancellationToken cancellationToken)
    {
        if (_containerReady)
        {
            return;
        }

        await _storage.EnsureContainerAsync(StorageContainerName, "MihuBot", isPublic: true, ContainerRetention, cancellationToken);
        _containerReady = true;
    }

    private async Task<LocalAttachmentRecord> DownloadAndStoreAttachmentAsync(ContractAttachmentSource source, long maxBytes, bool pinned, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source.UpstreamUrl))
        {
            var missing = new LocalAttachmentRecord(source.ContractId, source.AttachmentIndex, source.FileName, LocalAttachmentStatus.MissingUpstream, null, null, null, null, null, pinned, "No upstream URL in metadata.");
            await _store.SaveLocalAttachmentStateAsync(missing, source, cancellationToken);
            return missing;
        }

        using TempFile tempFile = new("tmp");

        try
        {
            DownloadedAttachmentResult download = await _officialClient.DownloadAttachmentAsync(source.UpstreamUrl, tempFile.Path, maxBytes, cancellationToken);

            if (download.Status == LocalAttachmentStatus.Downloaded && !string.IsNullOrEmpty(download.Sha512Hex))
            {
                await EnsureContainerReadyAsync(cancellationToken);

                string storagePath = BuildStoragePath(download.Sha512Hex, source.FileName);

                string? extractedText = null;
                string? extractedBy = null;

                if (_extractionPipeline is not null)
                {
                    AttachmentExtractionResult extracted = await _extractionPipeline.ExtractBestAsync(tempFile.Path, source.FileName, cancellationToken);

                    if (extracted.Success && !string.IsNullOrWhiteSpace(extracted.Text))
                    {
                        // PostgreSQL text columns reject NUL characters, which PDF/plain-text extraction can produce.
                        extractedText = extracted.Text.Replace("\0", string.Empty, StringComparison.Ordinal);
                        extractedBy = extracted.ExtractorName;
                    }
                }

                var rec = new LocalAttachmentRecord(
                    source.ContractId,
                    source.AttachmentIndex,
                    source.FileName,
                    LocalAttachmentStatus.Downloaded,
                    storagePath,
                    GetPublicStorageUrl(storagePath),
                    download.SizeBytes,
                    download.ContentType,
                    DateTimeOffset.UtcNow,
                    pinned,
                    null,
                    extractedText,
                    extractedBy);

                await _blobGcLock.WaitAsync(cancellationToken);

                try
                {
                    bool uploaded = false;

                    if (!await _storage.ExistsAsync(StorageContainerName, storagePath, cancellationToken))
                    {
                        await using FileStream fs = new(tempFile.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                        await _storage.UploadAsync(StorageContainerName, storagePath, fs, cancellationToken);
                        uploaded = true;
                    }

                    if (!await _store.SaveLocalAttachmentStateAsync(rec, source, cancellationToken))
                    {
                        // The upstream file was replaced or removed while downloading; don't attach these bytes to the new metadata.
                        if (uploaded)
                        {
                            await _storage.DeleteAsync(StorageContainerName, storagePath, cancellationToken);
                        }

                        return rec with { Status = LocalAttachmentStatus.NotArchived, StoragePath = null, LocalUrl = null, LastError = "Upstream attachment changed during download." };
                    }
                }
                finally
                {
                    _blobGcLock.Release();
                }

                return rec;
            }
            else
            {
                var failed = new LocalAttachmentRecord(
                    source.ContractId,
                    source.AttachmentIndex,
                    source.FileName,
                    download.Status,
                    null,
                    null,
                    download.SizeBytes > 0 ? download.SizeBytes : null,
                    download.ContentType,
                    null,
                    pinned,
                    download.Error);

                await _store.SaveLocalAttachmentStateAsync(failed, source, cancellationToken);
                return failed;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var failed = new LocalAttachmentRecord(source.ContractId, source.AttachmentIndex, source.FileName, LocalAttachmentStatus.Failed, null, null, null, null, null, pinned, ex.Message);
            await _store.SaveLocalAttachmentStateAsync(failed, source, cancellationToken);
            return failed;
        }
    }
}

public sealed record LocalAttachmentRecord(long ContractId, int AttachmentIndex, string FileName, LocalAttachmentStatus Status, string? StoragePath, string? LocalUrl, long? SizeBytes, string? ContentType, DateTimeOffset? DownloadedAtUtc, bool Pinned, string? LastError, string? ExtractedText = null, string? ExtractedBy = null);
