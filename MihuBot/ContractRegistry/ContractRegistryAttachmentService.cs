using System.Collections.Concurrent;
using System.Threading.Channels;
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
    private static readonly TimeSpan ContainerRetention = TimeSpan.FromDays(36500);

    private readonly ContractRegistryStore _store;
    private readonly ContractRegistryRetentionStore _retentionStore;
    private readonly ContractRegistryOfficialClient _officialClient;
    private readonly StorageService _storage;
    private readonly ServiceConfiguration _serviceConfiguration;
    private readonly AttachmentTextExtractionPipeline? _extractionPipeline;
    private readonly ILogger<ContractRegistryAttachmentService> _logger;
    private readonly Logger _botLogger;
    private readonly SemaphoreSlim _extractCompareLock = new(2, 2);

    private static readonly HashSet<string> s_safeInlineExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "odt", "ods", "rtf",
        "txt", "csv", "json", "png", "jpg", "jpeg", "gif", "webp", "zip", "7z"
    };

    private volatile bool _containerReady;

    // Attachment download and processing pipeline.
    private const int BacklogBatchSize = 50;
    private const int ProcessingWorkers = 8;
    private const int MaxQueuedDownloads = 16;
    private const int RecentAttachmentTimingLimit = 10;
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(10);

    private readonly Channel<QueuedAttachment> _processingQueue = Channel.CreateBounded<QueuedAttachment>(new BoundedChannelOptions(MaxQueuedDownloads) { SingleWriter = true });
    private readonly Queue<ContractAttachmentTiming> _recentAttachmentTimings = new(RecentAttachmentTimingLimit);

    // Entries are only removed from the backlog once all of their attachments are processed.
    // The download loop skips these contracts so they aren't downloaded again in the meantime.
    private readonly ConcurrentDictionary<long, PendingBacklogEntry> _pendingEntries = new();

    private volatile bool _isDownloading;
    private volatile string? _syncProgress;
    private volatile string? _lastSyncError;
    private int _queuedOrProcessing;
    private long? _lastRetryTimestamp;
    private int _archivedSinceStartup;

    public bool IsSyncRunning => _isDownloading || Volatile.Read(ref _queuedOrProcessing) > 0;
    public string? SyncProgress => _syncProgress is null ? null : $"{_syncProgress} ({Volatile.Read(ref _archivedSinceStartup):N0} archived since startup, {Volatile.Read(ref _queuedOrProcessing)} queued or processing)";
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

        // Attachments are downloaded one at a time by this loop, while uploads and text extraction
        // (which can take minutes for scanned documents) are handled by parallel workers.
        Task[] workers = [.. Enumerable.Range(0, ProcessingWorkers).Select(_ => Task.Run(() => ProcessQueueAsync(stoppingToken), CancellationToken.None))];

        try
        {
            using var timer = new PeriodicTimer(SyncInterval);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (!_serviceConfiguration.PauseContractRegistryAttachmentSync)
                {
                    await DownloadBacklogAsync(stoppingToken);
                }
                else
                {
                    _syncProgress = "Paused";
                }
            }
        }
        finally
        {
            _processingQueue.Writer.TryComplete();
            await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            while (_processingQueue.Reader.TryRead(out QueuedAttachment? leftover))
            {
                leftover.Dispose();
            }
        }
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

    /// <summary>Downloads attachments for queued contracts, newest first, until the backlog is exhausted or the sync is paused.</summary>
    private async Task DownloadBacklogAsync(CancellationToken cancellationToken)
    {
        _isDownloading = true;

        try
        {
            while (!_serviceConfiguration.PauseContractRegistryAttachmentSync)
            {
                if (_lastRetryTimestamp is not long lastRetry || Stopwatch.GetElapsedTime(lastRetry) >= RetryInterval)
                {
                    await RetryFailedAsync(cancellationToken);
                }

                List<RetentionRule> rules = [.. _retentionStore.GetRules().Where(r => r.Enabled && r.DownloadAttachments && r.HasAnyCriteria)];

                _syncProgress = "Loading queued contracts";
                List<CrBacklogEntry> backlog = await _store.GetBacklogAsync(ContractBacklogQueue.Attachments, BacklogBatchSize + _pendingEntries.Count, cancellationToken);
                backlog.RemoveAll(e => _pendingEntries.ContainsKey(e.ContractId));

                if (backlog.Count == 0)
                {
                    break;
                }

                IReadOnlyList<ContractSyncItem> items = await _store.GetContractsForSyncAsync([.. backlog.Select(b => b.ContractId)], cancellationToken);
                Dictionary<long, ContractSyncItem> itemsById = items.ToDictionary(i => i.Summary.Id);
                DateTimeOffset now = DateTimeOffset.UtcNow;

                foreach (CrBacklogEntry entry in backlog)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (_serviceConfiguration.PauseContractRegistryAttachmentSync)
                    {
                        break;
                    }

                    var pending = new PendingBacklogEntry(entry);
                    _pendingEntries[entry.ContractId] = pending;
                    bool success = false;

                    try
                    {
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

                                _syncProgress = $"Downloading '{attachment.Source.FileName}'";

                                if (await DownloadAttachmentAsync(attachment.Source, maxBytes, pending, cancellationToken) is { } queued)
                                {
                                    await EnqueueAsync(queued, cancellationToken);
                                }
                            }
                        }

                        success = true;
                    }
                    finally
                    {
                        await ReleaseAsync(pending, success, cancellationToken);
                    }
                }
            }

            _syncProgress = _serviceConfiguration.PauseContractRegistryAttachmentSync ? "Paused" : "Waiting for new work";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _syncProgress = "Sync failed";
            ReportError(ex, "ContractRegistry attachment sync failed");
        }
        finally
        {
            _isDownloading = false;
        }
    }

    private async Task RetryFailedAsync(CancellationToken cancellationToken)
    {
        // Failed entries are skipped until the next retry, so they aren't retried in a tight loop.
        foreach (KeyValuePair<long, PendingBacklogEntry> pending in _pendingEntries)
        {
            if (pending.Value.Failed && Volatile.Read(ref pending.Value.Remaining) == 0)
            {
                _pendingEntries.TryRemove(pending);
            }
        }

        _syncProgress = "Queuing due download retries";
        await _store.EnqueueDueAttachmentRetriesAsync(cancellationToken);

        _lastRetryTimestamp = Stopwatch.GetTimestamp();
    }

    private async Task EnqueueAsync(QueuedAttachment queued, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref queued.Owner.Remaining);
        Interlocked.Increment(ref _queuedOrProcessing);

        if (_processingQueue.Writer.TryWrite(queued))
        {
            return;
        }

        try
        {
            _syncProgress = "Waiting for processing capacity";
            await _processingQueue.Writer.WriteAsync(queued, cancellationToken);
        }
        catch
        {
            // The download loop still holds its own reference, so this can't release the entry.
            Interlocked.Decrement(ref queued.Owner.Remaining);
            Interlocked.Decrement(ref _queuedOrProcessing);
            queued.Dispose();
            throw;
        }
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        await foreach (QueuedAttachment queued in _processingQueue.Reader.ReadAllAsync(cancellationToken))
        {
            bool success = false;

            try
            {
                LocalAttachmentRecord rec = await ProcessDownloadedAttachmentAsync(queued, cancellationToken);

                if (rec.Status == LocalAttachmentStatus.Downloaded)
                {
                    Interlocked.Increment(ref _archivedSinceStartup);
                }

                success = true;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                ReportError(ex, "ContractRegistry attachment processing failed");
            }
            finally
            {
                queued.Dispose();
                Interlocked.Decrement(ref _queuedOrProcessing);
            }

            await ReleaseAsync(queued.Owner, success, cancellationToken);
        }
    }

    /// <summary>Releases a reference to the entry, completing it in the backlog once all of its attachments were processed successfully.</summary>
    private async Task ReleaseAsync(PendingBacklogEntry pending, bool success, CancellationToken cancellationToken)
    {
        if (!success)
        {
            // Keep the entry in the backlog so that it's retried later.
            pending.Failed = true;
        }

        if (Interlocked.Decrement(ref pending.Remaining) != 0 || pending.Failed)
        {
            return;
        }

        try
        {
            await _store.CompleteBacklogAsync(ContractBacklogQueue.Attachments, [pending.Entry], cancellationToken);
            _pendingEntries.TryRemove(new KeyValuePair<long, PendingBacklogEntry>(pending.Entry.ContractId, pending));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            pending.Failed = true;
            ReportError(ex, "ContractRegistry attachment backlog completion failed");
        }
    }

    private void ReportError(Exception ex, string message)
    {
        _lastSyncError = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC: {ex.GetFullMessage()}";
        _logger.LogWarning(ex, message);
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

    private async Task<QueuedAttachment?> DownloadAttachmentAsync(ContractAttachmentSource source, long maxBytes, PendingBacklogEntry owner, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source.UpstreamUrl))
        {
            var missing = new LocalAttachmentRecord(source.ContractId, source.AttachmentIndex, source.FileName, LocalAttachmentStatus.MissingUpstream, null, null, null, null, null, "No upstream URL in metadata.");
            await _store.SaveLocalAttachmentStateAsync(missing, source, cancellationToken);
            return null;
        }

        TempFile? tempFile = new("tmp");
        long started = Stopwatch.GetTimestamp();
        double? downloadMs = null;
        LocalAttachmentStatus? status = null;

        try
        {
            DownloadedAttachmentResult download = await _officialClient.DownloadAttachmentAsync(source.UpstreamUrl, source.HashAlgorithm, source.HashValue, tempFile.Path, maxBytes, cancellationToken);
            downloadMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            if (download.Status == LocalAttachmentStatus.Downloaded)
            {
                var queued = new QueuedAttachment(source, owner, tempFile, download, started, Stopwatch.GetTimestamp(), downloadMs.Value);
                tempFile = null;
                return queued;
            }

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
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            status = LocalAttachmentStatus.Failed;
            var failed = new LocalAttachmentRecord(source.ContractId, source.AttachmentIndex, source.FileName, LocalAttachmentStatus.Failed, null, null, null, null, null, ex.GetFullMessage());
            await _store.SaveLocalAttachmentStateAsync(failed, source, cancellationToken);
            return null;
        }
        finally
        {
            if (tempFile is not null)
            {
                tempFile.Dispose();
                RecordTiming(source, started, status, downloadMs, queuedMs: null, uploadMs: null, extractionMs: null);
            }
        }
    }

    private async Task<LocalAttachmentRecord> ProcessDownloadedAttachmentAsync(QueuedAttachment queued, CancellationToken cancellationToken)
    {
        ContractAttachmentSource source = queued.Source;
        DownloadedAttachmentResult download = queued.Download;
        double queuedMs = Stopwatch.GetElapsedTime(queued.QueuedTimestamp).TotalMilliseconds;
        double? uploadMs = null;
        double? extractionMs = null;
        LocalAttachmentStatus? status = null;
        string? localUrl = null;

        try
        {
            await EnsureContainerReadyAsync(cancellationToken);

            // Upload before extracting text, so a file that trips up an extractor is still archived.
            string storagePath = BuildStoragePath(source.FileName);
            long uploadStarted = Stopwatch.GetTimestamp();

            await using (FileStream fs = new(queued.TempFile.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
            {
                await _storage.UploadAsync(StorageContainerName, storagePath, fs, cancellationToken);
            }

            uploadMs = Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;

            bool saved = false;
            LocalAttachmentRecord rec;

            try
            {
                long extractionStarted = Stopwatch.GetTimestamp();
                (string? extractedText, string? extractedBy) = await TryExtractTextAsync(queued.TempFile.Path, source.FileName, cancellationToken);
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
            localUrl = rec.LocalUrl;
            return rec;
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
            RecordTiming(source, queued.StartedTimestamp, status, queued.DownloadMs, queuedMs, uploadMs, extractionMs, localUrl);
        }
    }

    private void RecordTiming(ContractAttachmentSource source, long started, LocalAttachmentStatus? status, double? downloadMs, double? queuedMs, double? uploadMs, double? extractionMs, string? localUrl = null)
    {
        double totalMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var timing = new ContractAttachmentTiming(source.ContractId, source.AttachmentIndex, source.FileName, DateTimeOffset.UtcNow, status, downloadMs, uploadMs, extractionMs, totalMs, localUrl);

        lock (_recentAttachmentTimings)
        {
            if (_recentAttachmentTimings.Count == RecentAttachmentTimingLimit)
            {
                _recentAttachmentTimings.Dequeue();
            }

            _recentAttachmentTimings.Enqueue(timing);
        }

        _botLogger.DebugLog($"Contract registry attachment {source.ContractId}/{source.AttachmentIndex} processing: status {status?.ToString() ?? "incomplete"}, total {totalMs:F1} ms; stages (ms): download={FormatTiming(downloadMs)}, queued={FormatTiming(queuedMs)}, upload={FormatTiming(uploadMs)}, extraction={FormatTiming(extractionMs)}");

        static string FormatTiming(double? elapsedMs) => elapsedMs is double value ? $"{value:F1}" : "n/a";
    }

    /// <summary>A backlog entry whose attachments are still being processed.</summary>
    private sealed class PendingBacklogEntry(CrBacklogEntry entry)
    {
        public CrBacklogEntry Entry { get; } = entry;

        // Starts at 1 so the entry can't complete before all of its attachments have been queued.
        public int Remaining = 1;

        public volatile bool Failed;
    }

    private sealed record QueuedAttachment(ContractAttachmentSource Source, PendingBacklogEntry Owner, TempFile TempFile, DownloadedAttachmentResult Download, long StartedTimestamp, long QueuedTimestamp, double DownloadMs) : IDisposable
    {
        public void Dispose() => TempFile.Dispose();
    }
}

public sealed record LocalAttachmentRecord(long ContractId, int AttachmentIndex, string FileName, LocalAttachmentStatus Status, string? StoragePath, string? LocalUrl, long? SizeBytes, string? ContentType, DateTimeOffset? DownloadedAtUtc, string? LastError, string? ExtractedText = null, string? ExtractedBy = null);
