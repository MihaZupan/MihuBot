using System.Text.Json.Serialization;

#nullable enable

namespace MihuBot.ContractRegistry;

public enum ContractSearchMode
{
    Fts,
    Semantic,
    Hybrid
}

public enum ContractVersionFilter
{
    Any,
    Current,
    Historical,
    Unknown
}

public enum ContractUpstreamFilter
{
    Any,
    Present,
    DeletedUpstream
}

public enum ContractAttachmentFilter
{
    Any,
    HasAny,
    ArchivedLocally,
    None
}

public enum ContractSortOrder
{
    Newest,
    Relevance,
    HighestValue,
    Oldest
}

public enum LocalAttachmentStatus
{
    NotArchived,
    Downloaded,
    Failed,
    SkippedTooLarge,
    MissingUpstream,
    FailedPermanently
}

public static class AttachmentRetryPolicy
{
    private static readonly TimeSpan[] s_backoff = [TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromDays(1), TimeSpan.FromDays(3), TimeSpan.FromDays(7)];

    /// <summary>
    /// Computes the persisted state after a download attempt. Transient failures are retried with backoff
    /// and become <see cref="LocalAttachmentStatus.FailedPermanently"/> once the retry budget is exhausted.
    /// </summary>
    public static (LocalAttachmentStatus Status, int AttemptCount, DateTimeOffset? NextAttemptAt) Apply(LocalAttachmentStatus status, int previousAttemptCount, DateTimeOffset now)
    {
        if (status != LocalAttachmentStatus.Failed)
        {
            return (status, status == LocalAttachmentStatus.FailedPermanently ? previousAttemptCount + 1 : 0, null);
        }

        int attempts = previousAttemptCount + 1;

        return attempts > s_backoff.Length
            ? (LocalAttachmentStatus.FailedPermanently, attempts, null)
            : (LocalAttachmentStatus.Failed, attempts, now + s_backoff[attempts - 1]);
    }

    /// <summary>
    /// Whether an attachment of a contract matching a download rule should be (re)downloaded. Downloads that were too large
    /// are retried once the size cap allows them; <paramref name="force"/> also retries permanent failures.
    /// </summary>
    public static bool IsEligible(LocalAttachmentStatus status, DateTimeOffset? nextAttemptAt, long? knownSizeBytes, long maxBytes, bool force, DateTimeOffset now) => status switch
    {
        LocalAttachmentStatus.NotArchived => true,
        LocalAttachmentStatus.Failed => force || nextAttemptAt is null || nextAttemptAt <= now,
        LocalAttachmentStatus.SkippedTooLarge => force || knownSizeBytes <= maxBytes,
        LocalAttachmentStatus.MissingUpstream or LocalAttachmentStatus.FailedPermanently => force,
        _ => false,
    };
}

public sealed record ContractSummary
{
    public long Id { get; init; }
    public int Month { get; init; }
    public string? ContractId { get; init; }
    public string? VersionId { get; init; }
    public string? Published { get; init; }
    public string? Signed { get; init; }
    public bool? Active { get; init; }
    public string? Subject { get; init; }
    public string? Publisher { get; init; }
    public string? PublisherIco { get; init; }
    public string? Reference { get; init; }
    public string? LinkedContractId { get; init; }
    public decimal? ValueWithoutVatCzk { get; init; }
    public decimal? ValueWithVatCzk { get; init; }
    public string? ForeignCurrency { get; init; }
    public decimal? ForeignCurrencyValue { get; init; }
    public int AttachmentCount { get; init; }
    public int LocalAttachmentCount { get; init; }
    public DateTimeOffset? FirstSeenAt { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    public DateTimeOffset? DeletedUpstreamAt { get; init; }
    public string[] MatchedRules { get; init; } = [];
}

public sealed record ContractParty
{
    public string? Name { get; init; }
    public string? Ico { get; init; }
    public string? DataBox { get; init; }
    public string? Address { get; init; }
    public string? Department { get; init; }
    public string? IsRecipient { get; init; }
    public string? IsPayer { get; init; }

    /// <summary>The <c>identifikace</c> party type code: PO, PFO, OVM or FO.</summary>
    public string? Type { get; init; }
}

public sealed record ContractAttachmentInfo
{
    public int Index { get; init; }
    public string FileName { get; init; } = string.Empty;
    public LocalAttachmentStatus LocalStatus { get; init; }
    public string? LocalUrl { get; init; }
    public long? LocalSizeBytes { get; init; }
    public string? ContentType { get; init; }
    public DateTimeOffset? DownloadedAtUtc { get; init; }
    public DateTimeOffset? RemovedUpstreamAt { get; init; }

    // Raw exception text is only shown to admins, so it's kept out of the public JSON export.
    [JsonIgnore]
    public string? LastError { get; init; }
}

/// <summary>
/// Identifies an upstream attachment. Downloads are verified against <see cref="HashValue"/>, and <see cref="UpstreamUrl"/> and
/// <see cref="HashValue"/> are re-checked before persisting a completed download so it's never recorded for a different file.
/// </summary>
public sealed record ContractAttachmentSource(long ContractId, int AttachmentIndex, string FileName, string? UpstreamUrl, string? HashAlgorithm, string? HashValue);

/// <summary>A queued contract loaded with everything needed to re-evaluate it against the retention rules.</summary>
public sealed record ContractSyncItem(ContractSummary Summary, IReadOnlyList<ContractParty> Parties, IReadOnlyList<ContractSyncAttachment> Attachments, ContractEmbeddingDetails Details, string ContentHash, string? EmbeddedContentHash);

/// <summary>Contract metadata that's only needed to build the embedding text.</summary>
public sealed record ContractEmbeddingDetails(ContractParty? Publisher, string? ApprovedBy, string? Note, string? PriceNotStatedReason, string? ProcurementNumber, string? LinkedContractSubject);

public sealed record ContractSyncAttachment(ContractAttachmentSource Source, LocalAttachmentStatus Status, DateTimeOffset? NextAttemptAt, long? LocalSizeBytes, bool RemovedUpstream);

public sealed record ContractDetail
{
    public required ContractSummary Summary { get; init; }
    public ContractParty? PublisherDetail { get; init; }
    public IReadOnlyList<ContractParty> Parties { get; init; } = [];
    public string? ApprovedBy { get; init; }
    public string? Note { get; init; }
    public string? PriceNotStatedReason { get; init; }
    public string? ProcurementNumber { get; init; }
    public IReadOnlyList<ContractAttachmentInfo> Attachments { get; init; } = [];
    public IReadOnlyList<ContractSummary> AllVersions { get; init; } = [];

    /// <summary>The current (or latest) version of the contract <see cref="ContractSummary.LinkedContractId"/> refers to, if known locally.</summary>
    public ContractSummary? LinkedParent { get; init; }

    /// <summary>The current (or latest) version of each contract linking to this one.</summary>
    public IReadOnlyList<ContractSummary> FollowUps { get; init; } = [];

    /// <summary>The most recent current versions of other contracts between the publisher and any of the counterparties, in either direction.</summary>
    public IReadOnlyList<ContractSummary> ContractsBetweenParties { get; init; } = [];

    public string RawMetadataJson { get; init; } = string.Empty;
}

public sealed class ContractSearchRequest
{
    public string? Query { get; set; }
    public ContractSearchMode SearchMode { get; set; } = ContractSearchMode.Fts;
    public string? Publisher { get; set; }
    public string? PublisherIco { get; set; }
    public string? Party { get; set; }
    public string? PartyIco { get; set; }
    public DateOnly? PublishedFrom { get; set; }
    public DateOnly? PublishedTo { get; set; }
    public decimal? MinValueCzk { get; set; }
    public decimal? MaxValueCzk { get; set; }
    public string? ContractId { get; set; }
    public string? VersionId { get; set; }
    public string? Reference { get; set; }
    public ContractVersionFilter VersionFilter { get; set; } = ContractVersionFilter.Current;
    public ContractUpstreamFilter UpstreamFilter { get; set; } = ContractUpstreamFilter.Any;
    public ContractAttachmentFilter AttachmentFilter { get; set; } = ContractAttachmentFilter.Any;
    public string? RuleId { get; set; }
    public ContractSortOrder SortBy { get; set; } = ContractSortOrder.Newest;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;

    /// <summary>Overrides the offset derived from <see cref="Page"/> (used to continue keyword results past the hybrid fusion window).</summary>
    [JsonIgnore]
    public int? Offset { get; set; }

    /// <summary>Contracts to leave out of the results (used to skip the vector hits already shown in the hybrid fusion window).</summary>
    [JsonIgnore]
    public long[] ExcludeIds { get; set; } = [];

    public int GetOffset(int pageSize) => Offset is int offset ? Math.Max(0, offset) : (Math.Max(1, Page) - 1) * pageSize;

    public ContractSearchRequest Clone() => (ContractSearchRequest)MemberwiseClone();
}

/// <summary>Aggregate stats over the current versions of contracts an IČO appears in, either as the publisher or as a counterparty.</summary>
public sealed record ContractEntitySummary
{
    public required string Ico { get; init; }
    public bool AsPublisher { get; init; }
    public string? Name { get; init; }
    public int ContractCount { get; init; }
    public decimal TotalValueCzk { get; init; }
    public string? FirstSigned { get; init; }
    public string? LastSigned { get; init; }

    /// <summary>The counterparties (for a publisher) or publishers (for a counterparty) with the most contracts.</summary>
    public IReadOnlyList<ContractCounterpartStats> TopCounterparts { get; init; } = [];
}

public sealed record ContractCounterpartStats(string Ico, string? Name, int ContractCount, decimal TotalValueCzk);

public sealed record ContractSearchResponse
{
    public IReadOnlyList<ContractSummary> Entries { get; init; } = [];
    public bool HasMore { get; init; }
    public long ElapsedMs { get; init; }
    public ContractSearchMode SearchModeUsed { get; init; }
    public bool SemanticAvailable { get; init; }
    public string? Notice { get; init; }
    public string? QueryPlan { get; init; }
}

public sealed record ContractRegistryStoreStats
{
    public int TotalMonths { get; init; }
    public int ImportedMonths { get; init; }
    public int CurrentMonths { get; init; }
    public long TotalRecords { get; init; }
    public long DeletedUpstreamRecords { get; init; }
    public long EmbeddedRecords { get; init; }
    public long EmbeddingBacklog { get; init; }
    public long AttachmentBacklog { get; init; }
    public string? LastIndexFetchedUtc { get; init; }
}

public sealed record ContractRegistryStatus
{
    public int TotalMonths { get; init; }
    public int ImportedMonths { get; init; }
    public int CurrentMonths { get; init; }
    public long TotalRecords { get; init; }
    public long DeletedUpstreamRecords { get; init; }
    public long EmbeddedRecords { get; init; }
    public long? AttachmentContentVectors { get; init; }
    public long EmbeddingBacklog { get; init; }
    public long AttachmentBacklog { get; init; }
    public int ArchivedAttachmentCount { get; init; }
    public long ArchivedAttachmentBytes { get; init; }
    public string? LastIndexFetchedUtc { get; init; }
    public bool IsMetadataSyncRunning { get; init; }
    public string? MetadataSyncProgress { get; init; }
    public string? LastMetadataSyncError { get; init; }
    public bool IsAttachmentSyncRunning { get; init; }
    public string? AttachmentSyncProgress { get; init; }
    public string? LastAttachmentSyncError { get; init; }
    public IReadOnlyList<ContractAttachmentTiming> RecentAttachmentTimings { get; init; } = [];
    public string? RuleBackfillProgress { get; init; }
    public bool SemanticAvailable { get; init; }
}

public sealed record ContractAttachmentTiming(long ContractId, int AttachmentIndex, string FileName, DateTimeOffset CompletedAtUtc, LocalAttachmentStatus? Status, double? DownloadMs, double? UploadMs, double? ExtractionMs, double TotalMs);

public sealed record RegistryMonthManifest(int Month, string Url, long ExpectedBytes, string HashAlgorithm, string ExpectedHash, string Generated);

public sealed record MonthSyncResult(int Month, int TotalInDump, int Inserted, int Updated, int SoftDeleted);

public sealed record ParsedAttachment(string FileName, string? HashAlgorithm, string? HashValue, string? UpstreamUrl);

public sealed record ParsedContractRecord
{
    public int Month { get; init; }
    public string? ContractId { get; init; }
    public required string VersionId { get; init; }
    public string? Published { get; init; }
    public string? Signed { get; init; }
    public bool? Active { get; init; }
    public string? Subject { get; init; }
    public string? Publisher { get; init; }
    public string? PublisherIco { get; init; }
    public ContractParty? PublisherDetail { get; init; }
    public string? Reference { get; init; }
    public decimal? ValueWithoutVatCzk { get; init; }
    public decimal? ValueWithVatCzk { get; init; }
    public string? ForeignCurrency { get; init; }
    public decimal? ForeignCurrencyValue { get; init; }
    public string? ApprovedBy { get; init; }
    public string? Note { get; init; }

    /// <summary>The <c>cenaNeuvedena</c> reason the contract value isn't stated (e.g. a trade secret).</summary>
    public string? PriceNotStatedReason { get; init; }

    /// <summary>The <c>evidencniCisloZakazky</c> public procurement registry (VVZ) number.</summary>
    public string? ProcurementNumber { get; init; }

    /// <summary>The <c>navazanyZaznam</c> contract ID (<c>idSmlouvy</c>) this contract amends or follows up on.</summary>
    public string? LinkedContractId { get; init; }

    public IReadOnlyList<ContractParty> Parties { get; init; } = [];
    public IReadOnlyList<ParsedAttachment> Attachments { get; init; } = [];
    public required string PublisherSearchText { get; init; }
    public required string PartySearchText { get; init; }
    public required string SubjectSearchText { get; init; }
    public required string SearchText { get; init; }
    public required string ContentHash { get; init; }
}

public sealed record ContractEmbeddingCandidate(long ContractId, string ContentHash, string EmbeddingText);

/// <summary>An archived attachment whose extracted text changed since its content embeddings were last written.</summary>
public sealed record AttachmentContentEmbeddingCandidate(long ContractId, int AttachmentIndex, string FileName, string? ContractSubject, string? ExtractedText, DateTimeOffset? ExtractedAt, int PreviousChunkCount);

public sealed class RetentionRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string[] PublisherIcos { get; set; } = [];
    public string[] PartyIcos { get; set; } = [];
    public string[] PublisherNameContains { get; set; } = [];
    public string[] PartyNameContains { get; set; } = [];
    public string[] SubjectContains { get; set; } = [];
    public decimal? MinValueCzk { get; set; }
    public DateOnly? PublishedAfter { get; set; }
    public bool DownloadAttachments { get; set; } = true;
    public bool SyncEmbeddings { get; set; } = true;
    public long? MaxAttachmentSizeBytes { get; set; } = 50 * 1024 * 1024;

    [JsonIgnore]
    public bool HasAnyCriteria =>
        PublisherIcos.Length > 0 ||
        PartyIcos.Length > 0 ||
        PublisherNameContains.Length > 0 ||
        PartyNameContains.Length > 0 ||
        SubjectContains.Length > 0 ||
        MinValueCzk.HasValue ||
        PublishedAfter.HasValue;
}
