using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

#nullable disable

namespace MihuBot.ContractRegistry;

public sealed class ContractRegistryDbContext(DbContextOptions<ContractRegistryDbContext> options) : DbContext(options)
{
    public DbSet<CrCatalogEntry> Catalog { get; set; }
    public DbSet<CrMonthEntry> Months { get; set; }
    public DbSet<CrContractEntry> Contracts { get; set; }
    public DbSet<CrPartyEntry> Parties { get; set; }
    public DbSet<CrAttachmentEntry> Attachments { get; set; }
    public DbSet<CrEmbeddingEntry> Embeddings { get; set; }
    public DbSet<CrBacklogEntry> Backlog { get; set; }

    public const string BacklogSequenceName = "cr_backlog_seq";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasSequence<long>(BacklogSequenceName);

        modelBuilder.Entity<CrBacklogEntry>(entity =>
        {
            entity.Property(e => e.Seq).HasDefaultValueSql($"nextval('{BacklogSequenceName}')");
        });

        modelBuilder.Entity<CrContractEntry>(entity =>
        {
            entity.HasIndex(e => e.DeletedUpstreamAt).HasFilter("deleted_upstream_at IS NOT NULL");
            entity.HasIndex(e => e.LinkedContractId).HasFilter("linked_contract_id IS NOT NULL");

            // Each field gets its own weight so filters can match words from just that field (e.g. "policie:*A" only matches publishers).
            entity.Property(e => e.SearchVector).HasComputedColumnSql(
                $"setweight(to_tsvector('simple', publisher_search_text), '{SearchWeights.Publisher}') || " +
                $"setweight(to_tsvector('simple', party_search_text), '{SearchWeights.Party}') || " +
                $"setweight(to_tsvector('simple', subject_search_text), '{SearchWeights.Subject}') || " +
                "to_tsvector('simple', search_text)",
                stored: true);

            entity.HasIndex(e => e.SearchVector).HasMethod("GIN");

            // Searches default to current versions; a smaller index over just those keeps common-term lookups cheaper.
            entity.HasIndex(e => e.SearchVector, "IX_cr_contracts_search_vector_active")
                .HasMethod("GIN")
                .HasFilter("active");
        });

        modelBuilder.Entity<CrPartyEntry>(entity =>
        {
            entity.HasIndex(e => new { e.Ico, e.ContractId }).HasFilter("ico IS NOT NULL");
        });

        modelBuilder.Entity<CrAttachmentEntry>(entity =>
        {
            entity.HasIndex(e => new { e.LocalStatus, e.ContractId }).HasFilter("local_status <> 0");
            entity.HasIndex(e => new { e.ContractId, e.AttachmentIndex }).HasFilter("content_embedding_pending");
            entity.Property(e => e.LocalStatus).HasDefaultValue(0);
            entity.Property(e => e.AttemptCount).HasDefaultValue(0);
            entity.Property(e => e.ContentEmbeddingPending).HasDefaultValue(false);
            entity.Property(e => e.ContentEmbeddingChunks).HasDefaultValue(0);
            entity.Property(e => e.ExtractedSearchText).HasDefaultValue(string.Empty);

            entity
                .HasGeneratedTsVectorColumn(e => e.ExtractedSearchVector, "simple", e => e.ExtractedSearchText)
                .HasIndex(e => e.ExtractedSearchVector)
                .HasMethod("GIN");
        });

        base.OnModelCreating(modelBuilder);
    }
}

[Table("cr_catalog")]
public sealed class CrCatalogEntry
{
    [Key]
    [Column("id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Id { get; set; }

    [Column("fetched_at")]
    public DateTimeOffset FetchedAt { get; set; }
}

[Table("cr_months")]
public sealed class CrMonthEntry
{
    [Key]
    [Column("month")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Month { get; set; }

    [Required]
    [Column("source")]
    public string Source { get; set; }

    [Column("expected_bytes")]
    public long ExpectedBytes { get; set; }

    [Required]
    [Column("hash_algorithm")]
    public string HashAlgorithm { get; set; }

    [Required]
    [Column("expected_hash")]
    public string ExpectedHash { get; set; }

    [Required]
    [Column("generated")]
    public string Generated { get; set; }

    [Column("imported_hash")]
    public string ImportedHash { get; set; }

    [Column("record_count")]
    public int? RecordCount { get; set; }

    [Column("deleted_count")]
    public int DeletedCount { get; set; }

    [Column("last_synced_at")]
    public DateTimeOffset? LastSyncedAt { get; set; }
}

[Table("cr_contracts")]
[Index(nameof(VersionId), IsUnique = true)]
[Index(nameof(Month), nameof(VersionId))]
[Index(nameof(ContractId), nameof(Id), IsDescending = [false, true])]
[Index(nameof(PublisherIco), nameof(Id), IsDescending = [false, true])]
[Index(nameof(PublishedAt), nameof(Id), AllDescending = true)]
[Index(nameof(EffectiveValueCzk), nameof(Id), AllDescending = true)]
public sealed class CrContractEntry
{
    [Key]
    [Column("id")]
    public long Id { get; set; }

    [Required]
    [Column("version_id")]
    public string VersionId { get; set; }

    [Column("month")]
    public int Month { get; set; }

    [Column("contract_id")]
    public string ContractId { get; set; }

    [Column("published_at")]
    public string PublishedAt { get; set; }

    [Column("signed_at")]
    public string SignedAt { get; set; }

    [Column("active")]
    public bool? Active { get; set; }

    [Column("subject")]
    public string Subject { get; set; }

    [Column("publisher")]
    public string Publisher { get; set; }

    [Column("publisher_ico")]
    public string PublisherIco { get; set; }

    [Column("publisher_data_box")]
    public string PublisherDataBox { get; set; }

    [Column("publisher_address")]
    public string PublisherAddress { get; set; }

    [Column("publisher_department")]
    public string PublisherDepartment { get; set; }

    [Column("publisher_is_recipient")]
    public string PublisherIsRecipient { get; set; }

    [Column("publisher_is_payer")]
    public string PublisherIsPayer { get; set; }

    [Column("reference")]
    public string Reference { get; set; }

    [Column("value_without_vat_czk", TypeName = "numeric(18,2)")]
    public decimal? ValueWithoutVatCzk { get; set; }

    [Column("value_with_vat_czk", TypeName = "numeric(18,2)")]
    public decimal? ValueWithVatCzk { get; set; }

    [Column("effective_value_czk", TypeName = "numeric(18,2)")]
    public decimal? EffectiveValueCzk { get; set; }

    [Column("foreign_currency")]
    public string ForeignCurrency { get; set; }

    [Column("foreign_currency_value", TypeName = "numeric(18,2)")]
    public decimal? ForeignCurrencyValue { get; set; }

    [Column("approved_by")]
    public string ApprovedBy { get; set; }

    [Column("note")]
    public string Note { get; set; }

    [Column("price_not_stated_reason")]
    public string PriceNotStatedReason { get; set; }

    [Column("procurement_number")]
    public string ProcurementNumber { get; set; }

    [Column("linked_contract_id")]
    public string LinkedContractId { get; set; }

    [Column("attachment_count")]
    public int AttachmentCount { get; set; }

    [Required]
    [Column("publisher_search_text")]
    public string PublisherSearchText { get; set; } = string.Empty;

    [Required]
    [Column("party_search_text")]
    public string PartySearchText { get; set; } = string.Empty;

    [Required]
    [Column("subject_search_text")]
    public string SubjectSearchText { get; set; } = string.Empty;

    /// <summary>Normalized text of every other searchable field (identifiers, data boxes, attachment names, notes).</summary>
    [Required]
    [Column("search_text")]
    public string SearchText { get; set; } = string.Empty;

    [Column("search_vector")]
    public NpgsqlTsVector SearchVector { get; set; }

    [Required]
    [Column("content_hash")]
    public string ContentHash { get; set; }

    [Column("first_seen_at")]
    public DateTimeOffset FirstSeenAt { get; set; }

    [Column("last_seen_at")]
    public DateTimeOffset LastSeenAt { get; set; }

    [Column("deleted_upstream_at")]
    public DateTimeOffset? DeletedUpstreamAt { get; set; }

    public ICollection<CrPartyEntry> Parties { get; set; } = [];
    public ICollection<CrAttachmentEntry> Attachments { get; set; } = [];
    public CrEmbeddingEntry Embedding { get; set; }
}

[Table("cr_parties")]
[PrimaryKey(nameof(ContractId), nameof(PartyIndex))]
public sealed class CrPartyEntry
{
    [Column("contract_id")]
    public long ContractId { get; set; }

    [Column("party_index")]
    public int PartyIndex { get; set; }

    [Column("name")]
    public string Name { get; set; }

    [Column("ico")]
    public string Ico { get; set; }

    [Column("data_box")]
    public string DataBox { get; set; }

    [Column("address")]
    public string Address { get; set; }

    [Column("department")]
    public string Department { get; set; }

    [Column("is_recipient")]
    public string IsRecipient { get; set; }

    [Column("is_payer")]
    public string IsPayer { get; set; }

    [Column("type")]
    public string Type { get; set; }

    public CrContractEntry Contract { get; set; }
}

[Table("cr_attachments")]
[PrimaryKey(nameof(ContractId), nameof(AttachmentIndex))]
public sealed class CrAttachmentEntry
{
    [Column("contract_id")]
    public long ContractId { get; set; }

    [Column("attachment_index")]
    public int AttachmentIndex { get; set; }

    [Required]
    [Column("file_name")]
    public string FileName { get; set; }

    [Column("hash_algorithm")]
    public string HashAlgorithm { get; set; }

    [Column("hash_value")]
    public string HashValue { get; set; }

    [Column("upstream_url")]
    public string UpstreamUrl { get; set; }

    [Column("local_status")]
    public int LocalStatus { get; set; }

    [Column("storage_path")]
    public string StoragePath { get; set; }

    [Column("local_size_bytes")]
    public long? LocalSizeBytes { get; set; }

    [Column("content_type")]
    public string ContentType { get; set; }

    [Column("downloaded_at")]
    public DateTimeOffset? DownloadedAt { get; set; }

    [Column("last_error")]
    public string LastError { get; set; }

    [Column("attempt_count")]
    public int AttemptCount { get; set; }

    [Column("next_attempt_at")]
    public DateTimeOffset? NextAttemptAt { get; set; }

    [Column("extracted_text")]
    public string ExtractedText { get; set; }

    [Required]
    [Column("extracted_search_text")]
    public string ExtractedSearchText { get; set; } = string.Empty;

    [Column("extracted_search_vector")]
    public NpgsqlTsVector ExtractedSearchVector { get; set; }

    [Column("extracted_by")]
    public string ExtractedBy { get; set; }

    [Column("extracted_at")]
    public DateTimeOffset? ExtractedAt { get; set; }

    [Column("content_embedding_pending")]
    public bool ContentEmbeddingPending { get; set; }

    [Column("content_embedding_chunks")]
    public int ContentEmbeddingChunks { get; set; }

    /// <summary>When the file was removed or replaced in the upstream metadata. The row (and any local copy) is kept.</summary>
    [Column("removed_upstream_at")]
    public DateTimeOffset? RemovedUpstreamAt { get; set; }

    public CrContractEntry Contract { get; set; }
}

[Table("cr_embeddings")]
public sealed class CrEmbeddingEntry
{
    [Key]
    [ForeignKey(nameof(Contract))]
    [Column("contract_id")]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long ContractId { get; set; }

    [Required]
    [Column("content_hash")]
    public string ContentHash { get; set; }

    [Column("embedded_at")]
    public DateTimeOffset EmbeddedAt { get; set; }

    public CrContractEntry Contract { get; set; }
}

/// <summary>
/// Work queue of contracts whose embeddings/attachments need to be (re)evaluated against the retention rules,
/// so background workers never have to scan <c>cr_contracts</c> to find work.
/// </summary>
[Table("cr_backlog")]
[PrimaryKey(nameof(Queue), nameof(ContractId))]
public sealed class CrBacklogEntry
{
    [Column("queue")]
    public ContractBacklogQueue Queue { get; set; }

    [Column("contract_id")]
    public long ContractId { get; set; }

    /// <summary>Bumped whenever the entry is re-queued, so a worker only completes the exact version it processed.</summary>
    [Column("seq")]
    public long Seq { get; set; }

    /// <summary>Redo work even if it looks up to date (re-embed, retry permanently failed downloads).</summary>
    [Column("force")]
    public bool Force { get; set; }
}

public enum ContractBacklogQueue : short
{
    Embeddings = 0,
    Attachments = 1,
}

/// <summary>The <c>tsvector</c> weights of the individually searchable fields in <see cref="CrContractEntry.SearchVector"/>.</summary>
public static class SearchWeights
{
    public const char Publisher = 'A';
    public const char Party = 'B';
    public const char Subject = 'C';
}
