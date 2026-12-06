#nullable enable

namespace MihuBot.ContractRegistry;

public sealed class ContractRegistryRetentionStore
{
    private readonly SynchronizedLocalJsonStore<List<RetentionRule>> _store = new(Path.Combine(Constants.StateDirectory, "ContractRegistryRetentionRules.json"));

    public IReadOnlyList<RetentionRule> GetRules() =>
        _store.Query(list => list.Select(Clone).ToList());

    public async Task SaveRuleAsync(RetentionRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (string.IsNullOrWhiteSpace(rule.Id))
        {
            rule.Id = Guid.NewGuid().ToString("N")[..12];
        }

        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            throw new ArgumentException("Rule name is required.", nameof(rule));
        }

        RetentionRule normalized = Normalize(rule);

        List<RetentionRule> list = await _store.EnterAsync();

        try
        {
            int idx = list.FindIndex(r => string.Equals(r.Id, normalized.Id, StringComparison.Ordinal));

            if (idx >= 0)
            {
                list[idx] = normalized;
            }
            else
            {
                list.Add(normalized);
            }
        }
        finally
        {
            _store.Exit();
        }
    }

    public async Task DeleteRuleAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        List<RetentionRule> list = await _store.EnterAsync();

        try
        {
            list.RemoveAll(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        }
        finally
        {
            _store.Exit();
        }
    }

    public async Task SetRuleEnabledAsync(string id, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        List<RetentionRule> list = await _store.EnterAsync();

        try
        {
            RetentionRule? existing = list.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));

            existing?.Enabled = enabled;
        }
        finally
        {
            _store.Exit();
        }
    }

    public async Task AddPresetAsync(string presetId)
    {
        RetentionRule? preset = RetentionRuleMatcher.GetBuiltInPresets()
            .FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.Ordinal));

        if (preset is null)
        {
            return;
        }

        await SaveRuleAsync(Clone(preset));
    }

    private static RetentionRule Normalize(RetentionRule r) => new()
    {
        Id = r.Id.Trim(),
        Name = r.Name.Trim(),
        Enabled = r.Enabled,
        PublisherIcos = CleanArray(r.PublisherIcos, normalizeIco: true),
        PartyIcos = CleanArray(r.PartyIcos, normalizeIco: true),
        PublisherNameContains = CleanArray(r.PublisherNameContains, normalizeIco: false),
        PartyNameContains = CleanArray(r.PartyNameContains, normalizeIco: false),
        SubjectContains = CleanArray(r.SubjectContains, normalizeIco: false),
        MinValueCzk = r.MinValueCzk,
        PublishedAfter = r.PublishedAfter,
        DownloadAttachments = r.DownloadAttachments,
        SyncEmbeddings = r.SyncEmbeddings,
        MaxAttachmentSizeBytes = r.MaxAttachmentSizeBytes is > 0 ? r.MaxAttachmentSizeBytes : 50 * 1024 * 1024,
    };

    private static string[] CleanArray(string[]? values, bool normalizeIco)
    {
        if (values is null || values.Length == 0)
        {
            return [];
        }

        return values
            .Select(v => normalizeIco ? TextNormalization.NormalizeIco(v) : v?.Trim() ?? string.Empty)
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static RetentionRule Clone(RetentionRule r) => new()
    {
        Id = r.Id,
        Name = r.Name,
        Enabled = r.Enabled,
        PublisherIcos = [.. r.PublisherIcos],
        PartyIcos = [.. r.PartyIcos],
        PublisherNameContains = [.. r.PublisherNameContains],
        PartyNameContains = [.. r.PartyNameContains],
        SubjectContains = [.. r.SubjectContains],
        MinValueCzk = r.MinValueCzk,
        PublishedAfter = r.PublishedAfter,
        DownloadAttachments = r.DownloadAttachments,
        SyncEmbeddings = r.SyncEmbeddings,
        MaxAttachmentSizeBytes = r.MaxAttachmentSizeBytes,
    };
}
