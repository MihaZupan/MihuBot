using Microsoft.Extensions.Logging;
using MihuBot.Configuration;
using MihuBot.ContractRegistry.Extraction;
using MihuBot.Storage;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// Manages local attachment storage for selected subsets of contracts using
/// MihuBot's existing <see cref="StorageService"/> container (<c>/s/contract-registry/...</c>)
/// and persists attachment state in <see cref="ContractRegistryStore"/> (PostgreSQL <c>cr_attachments</c>).
/// </summary>
public sealed class ContractRegistryAttachmentService : BackgroundService
{
    public const string StorageContainerName = "contract-registry";
    private const long DefaultMaxAttachmentBytes = 50L * 1024 * 1024;
    private const int BacklogBatchSize = 50;
    private const int RecentAttachmentTimingLimit = 10;
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ContainerRetention = TimeSpan.FromDays(36500);
    private static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(5);

    private readonly ContractRegistryStore _store;
    private readonly ContractRegistryRetentionStore _retentionStore;
    private readonly ContractRegistryOfficialClient _officialClient;
    private readonly StorageService _storage;
    private readonly ServiceConfiguration _serviceConfiguration;
    private readonly AttachmentTextExtractionPipeline? _extractionPipeline;
    private readonly ILogger<ContractRegistryAttachmentService> _logger;
    private readonly Logger _botLogger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _extractCompareLock = new(2, 2);
    private readonly Queue<ContractAttachmentTiming> _recentAttachmentTimings = new(RecentAttachmentTimingLimit);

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

    public ContractRegistryAttachmentService(ContractRegistryStore store, ContractRegistryRetentionStore retentionStore, ContractRegistryOfficialClient officialClient, StorageService storage, ServiceConfiguration serviceConfiguration, ILogger<ContractRegistryAttachmentService> logger, Logger botLogger, AttachmentTextExtractionPipeline? extractionPipeline = null)
    {
        _store = store;
        _retentionStore = retentionStore;
        _officialClient = officialClient;
        _storage = storage;
        _serviceConfiguration = serviceConfiguration;
        _extractionPipeline = extractionPipeline;
        _logger = logger;
        _botLogger = botLogger;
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

    internal ContractAttachmentTiming[] GetRecentAttachmentTimings()
    {
        lock (_recentAttachmentTimings)
        {
            ContractAttachmentTiming[] snapshot = _recentAttachmentTimings.ToArray();
            Array.Reverse(snapshot);
            return snapshot;
        }
    }

    public Task<Dictionary<long, int>> GetLocalAttachmentCountsAsync(IReadOnlyList<long> contractIds, CancellationToken cancellationToken) =>
        _store.GetLocalAttachmentCountsAsync(contractIds, cancellationToken);

    public async Task RunRetentionSyncOnceAsync(int maxDownloadsPerPass, CancellationToken cancellationToken)
    {
        if (!await _syncLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        _isSyncRunning = true;
        _lastSyncError = null;
        _syncProgress = "Queuing due download retries...";

        try
        {
            await _store.EnqueueDueAttachmentRetriesAsync(cancellationToken);

            List<RetentionRule> rules = [.. _retentionStore.GetRules().Where(r => r.Enabled && r.DownloadAttachments && r.HasAnyCriteria)];
            int downloaded = 0;
            int attempted = 0;

            while (attempted < maxDownloadsPerPass && !_serviceConfiguration.PauseContractRegistryAttachmentSync)
            {
                _syncProgress = $"Loading queued contracts ({attempted}/{maxDownloadsPerPass} attempted)...";
                List<CrBacklogEntry> backlog = await _store.GetBacklogAsync(ContractBacklogQueue.Attachments, BacklogBatchSize, cancellationToken);

                if (backlog.Count == 0)
                {
                    break;
                }

                IReadOnlyList<ContractSyncItem> items = await _store.GetContractsForSyncAsync([.. backlog.Select(b => b.ContractId)], cancellationToken);
                Dictionary<long, ContractSyncItem> itemsById = items.ToDictionary(i => i.Summary.Id);
                var processed = new List<CrBacklogEntry>(backlog.Count);
                DateTimeOffset now = DateTimeOffset.UtcNow;

                foreach (CrBacklogEntry entry in backlog)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (attempted >= maxDownloadsPerPass || _serviceConfiguration.PauseContractRegistryAttachmentSync)
                    {
                        break;
                    }

                    if (itemsById.TryGetValue(entry.ContractId, out ContractSyncItem? item) &&
                        rules.Where(r => RetentionRuleMatcher.Matches(r, item.Summary, item.Parties)).Max(r => r.MaxAttachmentSizeBytes ?? (long?)DefaultMaxAttachmentBytes) is long maxBytes)
                    {
                        // Files removed upstream can't be downloaded anymore; any copy archived before then is kept.
                        foreach (ContractSyncAttachment attachment in item.Attachments.Where(a => !a.RemovedUpstream))
                        {
                            if (!AttachmentRetryPolicy.IsEligible(attachment.Status, attachment.NextAttemptAt, attachment.LocalSizeBytes, maxBytes, entry.Force, now))
                            {
                                continue;
                            }

                            attempted++;
                            _syncProgress = $"Archiving '{attachment.Source.FileName}' ({attempted}/{maxDownloadsPerPass})...";
                            LocalAttachmentRecord rec = await DownloadAndStoreAttachmentAsync(attachment.Source, maxBytes, cancellationToken);

                            if (rec.Status == LocalAttachmentStatus.Downloaded)
                            {
                                downloaded++;
                            }
                        }
                    }

                    processed.Add(entry);
                }

                await _store.CompleteBacklogAsync(ContractBacklogQueue.Attachments, processed, cancellationToken);
            }

            _syncProgress = $"Completed pass: {downloaded} downloaded ({attempted} attempted).";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _lastSyncError = ex.GetFullMessage();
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

        // Copies that can't be downloaded again (removed or deleted upstream) are never pruned.
        IReadOnlyList<LocalAttachmentRecord> downloaded = await _store.GetRedownloadableArchivedAttachmentsAsync(cancellationToken);

        if (downloaded.Count == 0)
        {
            return 0;
        }

        long[] distinctContractIds = downloaded.Select(x => x.ContractId).Distinct().ToArray();
        IReadOnlyDictionary<long, ContractSummary> summaries = await _store.GetSummariesByIdsAsync(distinctContractIds, cancellationToken);
        IReadOnlyDictionary<long, IReadOnlyList<ContractParty>> partiesByContract = await _store.GetPartiesByContractIdsAsync(distinctContractIds, cancellationToken);

        List<LocalAttachmentRecord> toRemove = [];

        foreach (LocalAttachmentRecord item in downloaded)
        {
            partiesByContract.TryGetValue(item.ContractId, out IReadOnlyList<ContractParty>? parties);
            bool stillMatched = summaries.TryGetValue(item.ContractId, out ContractSummary? summary) &&
                rules.Any(r => RetentionRuleMatcher.Matches(r, summary, parties));

            if (!stillMatched)
            {
                toRemove.Add(item);
            }
        }

        if (toRemove.Count == 0)
        {
            return 0;
        }

        IReadOnlyList<string> clearedStoragePaths = await _store.ClearLocalAttachmentStatesAsync(toRemove, cancellationToken);
        await DeleteBlobsAsync(clearedStoragePaths, cancellationToken);

        return clearedStoragePaths.Count;
    }

    private async Task DeleteBlobsAsync(IEnumerable<string> storagePaths, CancellationToken cancellationToken)
    {
        foreach (string storagePath in storagePaths)
        {
            await _storage.DeleteAsync(StorageContainerName, storagePath, cancellationToken);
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

    // Every download gets its own blob owned by a single attachment row, so stale blobs can be deleted
    // without reference counting and without racing a concurrent re-download of the same attachment.
    public static string BuildStoragePath(string fileName)
    {
        ReadOnlySpan<char> ext = Path.GetExtension(fileName.AsSpan()).TrimStart('.');
        // Restrict to non-active extensions so untrusted upstream attachments (e.g. .html, .svg, .xml)
        // can never execute script when served from /s/contract-registry/.
        string safeExt = s_safeInlineExtensions.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(ext, out string? canonical)
            ? canonical
            : "bin";
        return $"{Guid.NewGuid():N}.{safeExt}";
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

    private async Task<(string? Text, string? ExtractedBy)> TryExtractTextAsync(string filePath, string fileName, CancellationToken cancellationToken)
    {
        if (_extractionPipeline is null)
        {
            return (null, null);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ExtractionTimeout);

        try
        {
            AttachmentExtractionResult extracted = await _extractionPipeline.ExtractBestAsync(filePath, fileName, timeoutCts.Token);

            // PostgreSQL text columns reject NUL characters, which PDF/plain-text extraction can produce.
            return extracted.Success && !string.IsNullOrWhiteSpace(extracted.Text)
                ? (extracted.Text.Replace("\0", string.Empty, StringComparison.Ordinal), extracted.ExtractorName)
                : (null, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("ContractRegistry text extraction of '{FileName}' timed out after {Timeout}", fileName, ExtractionTimeout);
            return (null, null);
        }
    }

    private async Task<LocalAttachmentRecord> DownloadAndStoreAttachmentAsync(ContractAttachmentSource source, long maxBytes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source.UpstreamUrl))
        {
            var missing = new LocalAttachmentRecord(source.ContractId, source.AttachmentIndex, source.FileName, LocalAttachmentStatus.MissingUpstream, null, null, null, null, null, "No upstream URL in metadata.");
            await _store.SaveLocalAttachmentStateAsync(missing, source, cancellationToken);
            return missing;
        }

        using TempFile tempFile = new("tmp");
        long started = Stopwatch.GetTimestamp();
        double? downloadMs = null;
        double? uploadMs = null;
        double? extractionMs = null;
        LocalAttachmentStatus? status = null;

        try
        {
            DownloadedAttachmentResult download = await _officialClient.DownloadAttachmentAsync(source.UpstreamUrl, source.HashAlgorithm, source.HashValue, tempFile.Path, maxBytes, cancellationToken);
            downloadMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            if (download.Status == LocalAttachmentStatus.Downloaded)
            {
                await EnsureContainerReadyAsync(cancellationToken);

                // Upload before extracting text, so a file that trips up an extractor is still archived.
                string storagePath = BuildStoragePath(source.FileName);
                long uploadStarted = Stopwatch.GetTimestamp();

                await using (FileStream fs = new(tempFile.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
                {
                    await _storage.UploadAsync(StorageContainerName, storagePath, fs, cancellationToken);
                }

                uploadMs = Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;

                bool saved = false;
                LocalAttachmentRecord rec;

                try
                {
                    long extractionStarted = Stopwatch.GetTimestamp();
                    (string? extractedText, string? extractedBy) = await TryExtractTextAsync(tempFile.Path, source.FileName, cancellationToken);
                    extractionMs = Stopwatch.GetElapsedTime(extractionStarted).TotalMilliseconds;

                    rec = new LocalAttachmentRecord(
                        source.ContractId,
                        source.AttachmentIndex,
                        source.FileName,
                        LocalAttachmentStatus.Downloaded,
                        storagePath,
                        GetPublicStorageUrl(storagePath),
                        download.SizeBytes,
                        download.ContentType,
                        DateTimeOffset.UtcNow,
                        null,
                        extractedText,
                        extractedBy);

                    saved = await _store.SaveLocalAttachmentStateAsync(rec, source, cancellationToken);
                }
                finally
                {
                    if (!saved)
                    {
                        // The upstream file was replaced or removed while downloading (or the save failed); don't keep orphaned bytes.
                        await _storage.DeleteAsync(StorageContainerName, storagePath, CancellationToken.None);
                    }
                }

                if (!saved)
                {
                    status = LocalAttachmentStatus.NotArchived;
                    return rec with { Status = LocalAttachmentStatus.NotArchived, StoragePath = null, LocalUrl = null, LastError = "Upstream attachment changed during download." };
                }

                status = rec.Status;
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
                    download.Error);

                await _store.SaveLocalAttachmentStateAsync(failed, source, cancellationToken);
                status = failed.Status;
                return failed;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            status = LocalAttachmentStatus.Failed;
            var failed = new LocalAttachmentRecord(source.ContractId, source.AttachmentIndex, source.FileName, LocalAttachmentStatus.Failed, null, null, null, null, null, ex.GetFullMessage());
            await _store.SaveLocalAttachmentStateAsync(failed, source, cancellationToken);
            return failed;
        }
        finally
        {
            double totalMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var timing = new ContractAttachmentTiming(source.ContractId, source.AttachmentIndex, source.FileName, DateTimeOffset.UtcNow, status, downloadMs, uploadMs, extractionMs, totalMs);

            lock (_recentAttachmentTimings)
            {
                if (_recentAttachmentTimings.Count == RecentAttachmentTimingLimit)
                {
                    _recentAttachmentTimings.Dequeue();
                }

                _recentAttachmentTimings.Enqueue(timing);
            }

            _botLogger.DebugLog($"Contract registry attachment {source.ContractId}/{source.AttachmentIndex} processing: status {status?.ToString() ?? "incomplete"}, total {totalMs:F1} ms; stages (ms): download={FormatTiming(downloadMs)}, upload={FormatTiming(uploadMs)}, extraction={FormatTiming(extractionMs)}");
        }

        static string FormatTiming(double? elapsedMs) => elapsedMs is double value ? $"{value:F1}" : "n/a";
    }
}

public sealed record LocalAttachmentRecord(long ContractId, int AttachmentIndex, string FileName, LocalAttachmentStatus Status, string? StoragePath, string? LocalUrl, long? SizeBytes, string? ContentType, DateTimeOffset? DownloadedAtUtc, string? LastError, string? ExtractedText = null, string? ExtractedBy = null);
