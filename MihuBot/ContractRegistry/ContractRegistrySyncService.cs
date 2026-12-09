using Microsoft.Extensions.Logging;
using MihuBot.Configuration;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// Periodically syncs monthly metadata dumps from data.smlouvy.gov.cz into PostgreSQL,
/// preserving any entries deleted from the official source.
/// </summary>
public sealed class ContractRegistrySyncService : BackgroundService
{
    private static readonly TimeSpan SyncInterval = TimeSpan.FromHours(6);

    private readonly ContractRegistryStore _store;
    private readonly ContractRegistryRetentionStore _retentionStore;
    private readonly ContractRegistryOfficialClient _client;
    private readonly ServiceConfiguration _serviceConfiguration;
    private readonly ILogger<ContractRegistrySyncService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private volatile bool _isRunning;
    private volatile string? _progress;
    private volatile string? _lastError;

    public bool IsRunning => _isRunning;
    public string? Progress => _progress;
    public string? LastError => _lastError;

    public ContractRegistrySyncService(ContractRegistryStore store, ContractRegistryRetentionStore retentionStore, ContractRegistryOfficialClient client, ServiceConfiguration serviceConfiguration, ILogger<ContractRegistrySyncService> logger)
    {
        _store = store;
        _retentionStore = retentionStore;
        _client = client;
        _serviceConfiguration = serviceConfiguration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // Wait a short while after startup before starting automatic sync
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);

        using var timer = new PeriodicTimer(SyncInterval);

        do
        {
            if (!_serviceConfiguration.PauseContractRegistrySync)
            {
                await RunSyncOnceAsync(stoppingToken);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public Task<bool> TriggerManualSyncAsync(CancellationToken cancellationToken)
    {
        if (_isRunning)
        {
            return Task.FromResult(false);
        }

        _ = Task.Run(() => RunSyncOnceAsync(CancellationToken.None), CancellationToken.None);
        return Task.FromResult(true);
    }

    public async Task RunSyncOnceAsync(CancellationToken cancellationToken)
    {
        if (!await _syncLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        _isRunning = true;
        _lastError = null;
        _progress = "Fetching official index.xml...";

        try
        {
            List<RegistryMonthManifest> months = await _client.DownloadIndexAsync(cancellationToken);
            await _store.SaveCatalogAsync(DateTime.UtcNow, months, cancellationToken);

            IReadOnlyDictionary<int, string?> imported = await _store.GetImportedMonthHashesAsync(cancellationToken);

            List<RegistryMonthManifest> pending = months
                .Where(m => !imported.TryGetValue(m.Month, out string? hash) || !string.Equals(hash, m.ExpectedHash, StringComparison.Ordinal))
                .OrderByDescending(m => m.Month)
                .ToList();

            if (pending.Count == 0)
            {
                _progress = $"Up to date ({months.Count} months).";
            }

            int completed = 0;

            foreach (RegistryMonthManifest manifest in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_serviceConfiguration.PauseContractRegistrySync)
                {
                    _progress = $"Paused after {completed}/{pending.Count} months.";
                    break;
                }

                _progress = $"Downloading month {manifest.Month} ({completed + 1}/{pending.Count}, {manifest.ExpectedBytes / (1024 * 1024):N1} MB)...";
                using TempFile tempFile = new("xml");

                try
                {
                    await _client.DownloadAndVerifyDumpAsync(manifest, tempFile.Path, cancellationToken);

                    _progress = $"Importing month {manifest.Month} ({completed + 1}/{pending.Count}) with soft-delete preservation...";

                    IAsyncEnumerable<ParsedContractRecord> stream = ContractRegistryOfficialClient.StreamDumpRecordsAsync(tempFile.Path, manifest.Month, cancellationToken);
                    MonthSyncResult result = await _store.UpsertMonthWithSoftDeleteAsync(manifest.Month, manifest.ExpectedHash, stream, _retentionStore.GetRules(), cancellationToken);

                    completed++;
                    _progress = $"Synced month {manifest.Month}: +{result.Inserted} new, ~{result.Updated} updated, {result.SoftDeleted} preserved deleted ({completed}/{pending.Count}).";
                    _logger.LogInformation("ContractRegistry synced month {Month}: total={Total}, inserted={Inserted}, updated={Updated}, softDeleted={SoftDeleted}",
                        result.Month, result.TotalInDump, result.Inserted, result.Updated, result.SoftDeleted);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _lastError = $"Month {manifest.Month} failed: {ex.GetFullMessage()}";
                    _logger.LogWarning(ex, "ContractRegistry month {Month} sync failed", manifest.Month);
                }
            }

            int backfilled = await _store.BackfillDeletedContractSearchFieldsAsync(cancellationToken);

            if (backfilled > 0)
            {
                _logger.LogInformation("ContractRegistry filled the search fields of {Count} contracts deleted upstream", backfilled);
            }

            if (completed > 0 || backfilled > 0)
            {
                await VacuumAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _lastError = ex.GetFullMessage();
            _logger.LogError(ex, "ContractRegistry sync iteration failed");
        }
        finally
        {
            _isRunning = false;
            _syncLock.Release();

            // Importing monthly dumps allocates a lot; return that memory instead of holding on to it until the next sync.
            GC.Collect();
        }
    }

    // Large imports leave dead rows and unmerged full-text index entries behind, which slow down searches until cleaned up.
    private async Task VacuumAsync(CancellationToken cancellationToken)
    {
        string? previousProgress = _progress;
        _progress = "Vacuuming the database after import...";

        try
        {
            await _store.VacuumAsync(cancellationToken);
            _progress = previousProgress;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _progress = previousProgress;
            _logger.LogWarning(ex, "ContractRegistry post-sync vacuum failed");
        }
    }
}
