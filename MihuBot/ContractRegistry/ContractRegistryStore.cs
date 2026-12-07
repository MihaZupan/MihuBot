using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MihuBot.RuntimeUtils;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// EF Core PostgreSQL store for Czech Contract Registry metadata with GIN FTS,
/// local attachment state tracking in <c>cr_attachments</c>, and soft-delete preservation.
/// </summary>
public sealed class ContractRegistryStore(IDbContextFactory<ContractRegistryDbContext> dbFactory)
{
    // Serializes month imports with pruning, so pruning never removes a copy that an in-progress import marks as removed or deleted upstream.
    private readonly SemaphoreSlim _importLock = new(1, 1);

    public async Task<ContractRegistryStoreStats> GetStoreStatsAsync(CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        int totalMonths = await db.Months.CountAsync(cancellationToken);
        int importedMonths = await db.Months.CountAsync(m => m.ImportedHash != null, cancellationToken);
        int currentMonths = await db.Months.CountAsync(m => m.ImportedHash == m.ExpectedHash, cancellationToken);
        long totalRecords = await db.Months.SumAsync(m => (long)(m.RecordCount ?? 0), cancellationToken);
        long deletedRecords = await db.Contracts.LongCountAsync(c => c.DeletedUpstreamAt != null, cancellationToken);
        long embeddedRecords = await db.Embeddings.LongCountAsync(cancellationToken);
        long embeddingBacklog = await db.Backlog.LongCountAsync(b => b.Queue == ContractBacklogQueue.Embeddings, cancellationToken);
        long attachmentBacklog = await db.Backlog.LongCountAsync(b => b.Queue == ContractBacklogQueue.Attachments, cancellationToken);
        DateTimeOffset? fetched = await db.Catalog.AsNoTracking()
            .Where(c => c.Id == 1)
            .Select(c => (DateTimeOffset?)c.FetchedAt)
            .FirstOrDefaultAsync(cancellationToken);

        return new ContractRegistryStoreStats
        {
            TotalMonths = totalMonths,
            ImportedMonths = importedMonths,
            CurrentMonths = currentMonths,
            TotalRecords = totalRecords,
            DeletedUpstreamRecords = deletedRecords,
            EmbeddedRecords = embeddedRecords,
            EmbeddingBacklog = embeddingBacklog,
            AttachmentBacklog = attachmentBacklog,
            LastIndexFetchedUtc = fetched?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        };
    }

    public Task<ContractSearchResponse> SearchAsync(ContractSearchRequest request, RetentionRule? filterRule, CancellationToken cancellationToken) =>
        SearchAsync(request, filterRule, explain: false, cancellationToken);

    /// <summary>Runs <c>EXPLAIN (ANALYZE, BUFFERS)</c> on the queries a search would execute, instead of returning results.</summary>
    public Task<ContractSearchResponse> ExplainSearchAsync(ContractSearchRequest request, RetentionRule? filterRule, CancellationToken cancellationToken) =>
        SearchAsync(request, filterRule, explain: true, cancellationToken);

    private async Task<ContractSearchResponse> SearchAsync(ContractSearchRequest request, RetentionRule? filterRule, bool explain, CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();

        int pageSize = Math.Clamp(request.PageSize, 1, 100);
        int offset = request.GetOffset(pageSize);

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        IQueryable<CrContractEntry> query = db.Contracts.AsNoTracking();

        List<string> contentTerms = [.. TextNormalization.ExtractSearchTerms(request.Query).Select(TextNormalization.ToTsQueryTerm)];
        List<string> entityTerms =
        [
            .. TextNormalization.ExtractSearchTerms(request.Publisher).Select(term => TextNormalization.ToTsQueryTerm(term, SearchWeights.Publisher)),
            .. TextNormalization.ExtractSearchTerms(request.Party).Select(term => TextNormalization.ToTsQueryTerm(term, SearchWeights.Party)),
        ];

        string? contentTsQuery = contentTerms.Count > 0 ? string.Join(" & ", contentTerms) : null;
        string? entityTsQuery = entityTerms.Count > 0 ? string.Join(" & ", entityTerms) : null;
        string? tsQuery = contentTerms.Count + entityTerms.Count > 0 ? string.Join(" & ", contentTerms.Concat(entityTerms)) : null;

        // Common terms can match millions of rows; with the default work_mem the match bitmap goes lossy and every
        // candidate row has to be rechecked. SET LOCAL only lasts for this (read-only) transaction.
        await using IDbContextTransaction? transaction = tsQuery is not null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;

        if (transaction is not null)
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL work_mem = '256MB'", cancellationToken);
        }

        if (entityTsQuery is not null)
        {
            query = query.Where(c => c.SearchVector.Matches(EF.Functions.ToTsQuery("simple", entityTsQuery)));
        }

        string publisherIco = TextNormalization.NormalizeIco(request.PublisherIco);

        if (publisherIco.Length > 0)
        {
            query = query.Where(c => c.PublisherIco == publisherIco);
        }

        string partyIco = TextNormalization.NormalizeIco(request.PartyIco);

        if (partyIco.Length > 0)
        {
            query = query.Where(c => c.Parties.Any(p => p.Ico == partyIco));
        }

        string contractId = request.ContractId?.Trim() ?? string.Empty;

        if (contractId.Length > 0)
        {
            query = query.Where(c => c.ContractId == contractId);
        }

        string versionId = request.VersionId?.Trim() ?? string.Empty;

        if (versionId.Length > 0)
        {
            query = query.Where(c => c.VersionId == versionId);
        }

        string reference = request.Reference?.Trim() ?? string.Empty;

        if (reference.Length > 0)
        {
            string refPattern = $"%{reference}%";
            query = query.Where(c => c.Reference != null && EF.Functions.ILike(c.Reference, refPattern));
        }

        if (request.PublishedFrom.HasValue)
        {
            string fromStr = request.PublishedFrom.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            query = query.Where(c => c.PublishedAt != null && c.PublishedAt.CompareTo(fromStr) >= 0);
        }

        if (request.PublishedTo.HasValue)
        {
            string toStr = request.PublishedTo.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\uffff";
            query = query.Where(c => c.PublishedAt != null && c.PublishedAt.CompareTo(toStr) <= 0);
        }

        if (request.MinValueCzk.HasValue)
        {
            decimal min = request.MinValueCzk.Value;
            query = query.Where(c => c.EffectiveValueCzk >= min);
        }

        if (request.MaxValueCzk.HasValue)
        {
            decimal max = request.MaxValueCzk.Value;
            query = query.Where(c => c.EffectiveValueCzk <= max);
        }

        if (request.VersionFilter == ContractVersionFilter.Current)
        {
            query = query.Where(c => c.Active == true);
        }
        else if (request.VersionFilter == ContractVersionFilter.Historical)
        {
            query = query.Where(c => c.Active == false);
        }
        else if (request.VersionFilter == ContractVersionFilter.Unknown)
        {
            query = query.Where(c => c.Active == null);
        }

        if (request.UpstreamFilter == ContractUpstreamFilter.Present)
        {
            query = query.Where(c => c.DeletedUpstreamAt == null);
        }
        else if (request.UpstreamFilter == ContractUpstreamFilter.DeletedUpstream)
        {
            query = query.Where(c => c.DeletedUpstreamAt != null);
        }

        if (request.AttachmentFilter == ContractAttachmentFilter.HasAny)
        {
            query = query.Where(c => c.AttachmentCount > 0);
        }
        else if (request.AttachmentFilter == ContractAttachmentFilter.None)
        {
            query = query.Where(c => c.AttachmentCount == 0);
        }
        else if (request.AttachmentFilter == ContractAttachmentFilter.ArchivedLocally)
        {
            query = query.Where(c => c.Attachments.Any(a => a.LocalStatus == (int)LocalAttachmentStatus.Downloaded && a.StoragePath != null));
        }

        if (filterRule is not null)
        {
            query = ApplyRuleFilter(query, filterRule);
        }

        if (request.ExcludeIds.Length > 0)
        {
            long[] excludeIds = request.ExcludeIds;
            query = query.Where(c => !excludeIds.Contains(c.Id));
        }

        string? rankTsQuery = tsQuery is not null && request.SortBy == ContractSortOrder.Relevance ? tsQuery : null;

        // A keyword can match either the contract metadata or extracted attachment text. Rather than collecting the union of
        // all matching ids before sorting (expensive for common terms), each side is sorted and limited on its own so
        // PostgreSQL can stop early, and the two sorted lists are merged here.
        IQueryable<CrContractEntry>[] sources = contentTsQuery is null
            ? [query]
            :
            [
                query.Where(c => c.SearchVector.Matches(EF.Functions.ToTsQuery("simple", contentTsQuery))),
                query.Where(c => db.Attachments
                    .Where(a => a.ExtractedSearchVector.Matches(EF.Functions.ToTsQuery("simple", contentTsQuery)))
                    .Select(a => a.ContractId)
                    .Contains(c.Id)),
            ];

        // With a single source the database can skip to the page directly; merged sources need every candidate up to the page end.
        int dbSkip = sources.Length == 1 ? offset : 0;
        int dbTake = sources.Length == 1 ? pageSize + 1 : offset + pageSize + 1;
        int appliedDbSkip = 0;
        bool byRelevance = rankTsQuery is not null;
        var candidates = new List<SearchCandidate>();
        var queryPlans = new List<string>();

        foreach (IQueryable<CrContractEntry> source in sources)
        {
            IQueryable<SearchCandidate> unsorted = SelectCandidates(source, request.SortBy, rankTsQuery);

            if (tsQuery is not null)
            {
                // PostgreSQL can't estimate how many rows a prefix term matches and may assume a rare term is common, choosing to
                // walk the sort index until it finds a page of matches - which scans the whole table if there are only a few.
                // Probe without ORDER BY first: if the full match set is small, sort it here; only common terms use the sorted query.
                IQueryable<SearchCandidate> probe = unsorted.Take(MaxInMemorySortMatches + 1);

                // A misestimate could equally make the probe pick a sequential (or sort index) scan expecting to hit the LIMIT
                // early, so force it to go through the GIN indexes via a bitmap scan.
                await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off; SET LOCAL enable_indexscan = off", cancellationToken);

                if (explain)
                {
                    queryPlans.Add(await ExplainAsync(db, probe, cancellationToken));
                }

                List<SearchCandidate> allMatches = await probe.ToListAsync(cancellationToken);

                await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = on; SET LOCAL enable_indexscan = on", cancellationToken);

                if (allMatches.Count <= MaxInMemorySortMatches)
                {
                    candidates.AddRange(allMatches);
                    continue;
                }
            }

            IQueryable<SearchCandidate> candidateQuery = SortCandidates(unsorted, request.SortBy, byRelevance)
                .Skip(dbSkip)
                .Take(dbTake);

            appliedDbSkip = dbSkip;

            if (explain)
            {
                queryPlans.Add(await ExplainAsync(db, candidateQuery, cancellationToken));
                continue;
            }

            candidates.AddRange(await candidateQuery.ToListAsync(cancellationToken));
        }

        if (explain)
        {
            return new ContractSearchResponse
            {
                ElapsedMs = sw.ElapsedMilliseconds,
                SearchModeUsed = ContractSearchMode.Fts,
                QueryPlan = string.Join("\n\n", queryPlans.Select((plan, i) => $"-- Query {i + 1} of {queryPlans.Count}\n{plan}")),
            };
        }

        long[] pageIds = [.. SortCandidates(candidates.DistinctBy(c => c.Id), request.SortBy, byRelevance)
            .Skip(offset - appliedDbSkip)
            .Take(pageSize + 1)
            .Select(c => c.Id)];

        Dictionary<long, ContractSummary> summaries = await db.Contracts.AsNoTracking()
            .Where(c => pageIds.Contains(c.Id))
            .Select(ToSummaryExpression)
            .ToDictionaryAsync(s => s.Id, cancellationToken);

        List<ContractSummary> entries = [.. pageIds.Select(id => summaries[id])];

        bool hasMore = entries.Count > pageSize;

        if (hasMore)
        {
            entries.RemoveAt(pageSize);
        }

        return new ContractSearchResponse
        {
            Entries = entries,
            HasMore = hasMore,
            ElapsedMs = sw.ElapsedMilliseconds,
            SearchModeUsed = ContractSearchMode.Fts,
        };
    }

    // Runs the exact SQL and parameters EF would send, on the same connection/transaction (so SET LOCAL settings apply).
    private static async Task<string> ExplainAsync<T>(ContractRegistryDbContext db, IQueryable<T> query, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);

        try
        {
            await using DbCommand command = query.CreateDbCommand();
            command.CommandText = $"EXPLAIN (ANALYZE, BUFFERS, SETTINGS)\n{command.CommandText}";
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();

            var plan = new StringBuilder();
            plan.AppendLine(query.ToQueryString());
            plan.AppendLine();

            await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

            while (await reader.ReadAsync(cancellationToken))
            {
                plan.AppendLine(reader.GetString(0));
            }

            return plan.ToString();
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private const int MaxInMemorySortMatches = 5_000;

    private sealed class SearchCandidate
    {
        public long Id { get; init; }
        public string? PublishedAt { get; init; }
        public decimal? EffectiveValueCzk { get; init; }
        public float Score { get; init; }
    }

    private static IQueryable<SearchCandidate> SelectCandidates(IQueryable<CrContractEntry> query, ContractSortOrder sortBy, string? rankTsQuery)
    {
        if (rankTsQuery is not null)
        {
            return query.Select(c => new SearchCandidate
            {
                Id = c.Id,
                PublishedAt = c.PublishedAt,
                EffectiveValueCzk = c.EffectiveValueCzk,
                Score = c.SearchVector.RankCoverDensity(EF.Functions.ToTsQuery("simple", rankTsQuery)),
            });
        }

        if (sortBy == ContractSortOrder.HighestValue)
        {
            // Contracts without a value are excluded so ORDER BY matches the (effective_value_czk DESC, id DESC) index.
            query = query.Where(c => c.EffectiveValueCzk != null);
        }

        return query.Select(c => new SearchCandidate { Id = c.Id, PublishedAt = c.PublishedAt, EffectiveValueCzk = c.EffectiveValueCzk });
    }

    private static IQueryable<SearchCandidate> SortCandidates(IQueryable<SearchCandidate> candidates, ContractSortOrder sortBy, bool byRelevance)
    {
        if (byRelevance)
        {
            return candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.Id);
        }

        return sortBy switch
        {
            ContractSortOrder.HighestValue => candidates.OrderByDescending(c => c.EffectiveValueCzk).ThenByDescending(c => c.Id),
            ContractSortOrder.Oldest => candidates.OrderBy(c => c.PublishedAt).ThenBy(c => c.Id),
            _ => candidates.OrderByDescending(c => c.PublishedAt).ThenByDescending(c => c.Id),
        };
    }

    // Mirrors the database ordering above, including PostgreSQL's default of sorting NULLs as the largest value.
    private static IEnumerable<SearchCandidate> SortCandidates(IEnumerable<SearchCandidate> candidates, ContractSortOrder sortBy, bool byRelevance)
    {
        if (byRelevance)
        {
            return candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.Id);
        }

        return sortBy switch
        {
            ContractSortOrder.HighestValue => candidates.OrderByDescending(c => c.EffectiveValueCzk).ThenByDescending(c => c.Id),
            ContractSortOrder.Oldest => candidates.OrderBy(c => c.PublishedAt is null).ThenBy(c => c.PublishedAt, StringComparer.Ordinal).ThenBy(c => c.Id),
            _ => candidates.OrderByDescending(c => c.PublishedAt is null).ThenByDescending(c => c.PublishedAt, StringComparer.Ordinal).ThenByDescending(c => c.Id),
        };
    }

    public async Task<ContractDetail?> GetContractAsync(long id, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        CrContractEntry? row = await db.Contracts.AsNoTracking()
            .Include(c => c.Parties)
            .Include(c => c.Attachments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

        if (row is null)
        {
            return null;
        }

        ContractSummary summary = ToSummary(row);
        ContractParty? publisherDetail = ToPublisher(row);
        List<ContractParty> parties = [.. row.Parties.OrderBy(p => p.PartyIndex).Select(ToParty)];

        List<ContractAttachmentInfo> attachments = row.Attachments
            .OrderBy(a => a.AttachmentIndex)
            .Select(a => new ContractAttachmentInfo
            {
                Index = a.AttachmentIndex,
                FileName = a.FileName,
                LocalStatus = (LocalAttachmentStatus)a.LocalStatus,
                LocalUrl = a.LocalStatus == (int)LocalAttachmentStatus.Downloaded && !string.IsNullOrEmpty(a.StoragePath)
                    ? ContractRegistryAttachmentService.GetPublicStorageUrl(a.StoragePath)
                    : null,
                LocalSizeBytes = a.LocalSizeBytes,
                ContentType = a.ContentType,
                DownloadedAtUtc = a.DownloadedAt,
                RemovedUpstreamAt = a.RemovedUpstreamAt,
                LastError = a.LastError,
            })
            .ToList();

        IReadOnlyList<ContractSummary> versions = !string.IsNullOrWhiteSpace(summary.ContractId)
            ? await GetVersionsByContractIdAsync(summary.ContractId, cancellationToken)
            : [summary];

        List<ContractSummary> linkedContracts = await GetLinkedContractsAsync(db, summary, cancellationToken);
        List<ContractSummary> contractsBetweenParties = await GetContractsBetweenPartiesAsync(db, row, cancellationToken);

        string structuredJson = ContractMetadataParser.SerializeStructuredJson(summary, publisherDetail, parties, row.ApprovedBy, row.Note, row.PriceNotStatedReason, row.ProcurementNumber, attachments);

        return new ContractDetail
        {
            Summary = summary,
            PublisherDetail = publisherDetail,
            Parties = parties,
            ApprovedBy = row.ApprovedBy,
            Note = row.Note,
            PriceNotStatedReason = row.PriceNotStatedReason,
            ProcurementNumber = row.ProcurementNumber,
            Attachments = attachments,
            AllVersions = versions,
            LinkedParent = linkedContracts.FirstOrDefault(c => c.ContractId == summary.LinkedContractId),
            FollowUps = [.. linkedContracts.Where(c => c.ContractId != summary.LinkedContractId)],
            ContractsBetweenParties = contractsBetweenParties,
            RawMetadataJson = structuredJson,
        };
    }

    private static async Task<List<ContractSummary>> GetContractsBetweenPartiesAsync(ContractRegistryDbContext db, CrContractEntry row, CancellationToken cancellationToken)
    {
        string? publisherIco = row.PublisherIco;
        string[] partyIcos = [.. row.Parties.Select(p => p.Ico).Where(ico => !string.IsNullOrEmpty(ico) && ico != publisherIco).Distinct()];

        if (string.IsNullOrEmpty(publisherIco) || partyIcos.Length == 0)
        {
            return [];
        }

        IQueryable<CrContractEntry> current = db.Contracts.AsNoTracking().Where(c => c.Active == true && c.ContractId != row.ContractId);

        // Two separate branches so each can use its own IČO index.
        IQueryable<CrContractEntry> published = current.Where(c => c.PublisherIco == publisherIco && c.Parties.Any(p => partyIcos.Contains(p.Ico)));
        IQueryable<CrContractEntry> received = current.Where(c => partyIcos.Contains(c.PublisherIco) && c.Parties.Any(p => p.Ico == publisherIco));

        return await published.Concat(received)
            .OrderByDescending(c => c.PublishedAt)
            .ThenByDescending(c => c.Id)
            .Take(20)
            .Select(ToSummaryExpression)
            .ToListAsync(cancellationToken);
    }

    public async Task<ContractEntitySummary?> GetEntitySummaryAsync(string ico, bool asPublisher, CancellationToken cancellationToken)
    {
        ico = TextNormalization.NormalizeIco(ico);

        if (ico.Length == 0)
        {
            return null;
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        IQueryable<CrContractEntry> contracts = db.Contracts.AsNoTracking().Where(c => c.Active == true);
        contracts = asPublisher
            ? contracts.Where(c => c.PublisherIco == ico)
            : contracts.Where(c => c.Parties.Any(p => p.Ico == ico));

        var totals = await contracts
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                TotalValue = g.Sum(c => c.EffectiveValueCzk),
                FirstSigned = g.Min(c => c.SignedAt),
                LastSigned = g.Max(c => c.SignedAt),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (totals is null)
        {
            return new ContractEntitySummary { Ico = ico, AsPublisher = asPublisher };
        }

        string? name = asPublisher
            ? await contracts.OrderByDescending(c => c.Id).Select(c => c.Publisher).FirstOrDefaultAsync(cancellationToken)
            : await db.Parties.Where(p => p.Ico == ico).OrderByDescending(p => p.ContractId).Select(p => p.Name).FirstOrDefaultAsync(cancellationToken);

        var topCounterparts = asPublisher
            ? await db.Parties
                .Where(p => p.Ico != null && p.Ico != ico && p.Contract.Active == true && p.Contract.PublisherIco == ico)
                .GroupBy(p => p.Ico)
                .Select(g => new { Ico = g.Key, Name = g.Max(p => p.Name), Count = g.Count(), TotalValue = g.Sum(p => p.Contract.EffectiveValueCzk) })
                .OrderByDescending(s => s.Count)
                .Take(10)
                .ToListAsync(cancellationToken)
            : await contracts
                .Where(c => c.PublisherIco != null && c.PublisherIco != ico)
                .GroupBy(c => c.PublisherIco)
                .Select(g => new { Ico = g.Key, Name = g.Max(c => c.Publisher), Count = g.Count(), TotalValue = g.Sum(c => c.EffectiveValueCzk) })
                .OrderByDescending(s => s.Count)
                .Take(10)
                .ToListAsync(cancellationToken);

        return new ContractEntitySummary
        {
            Ico = ico,
            AsPublisher = asPublisher,
            Name = name,
            ContractCount = totals.Count,
            TotalValueCzk = totals.TotalValue ?? 0,
            FirstSigned = totals.FirstSigned,
            LastSigned = totals.LastSigned,
            TopCounterparts = [.. topCounterparts.Select(s => new ContractCounterpartStats(s.Ico, s.Name, s.Count, s.TotalValue ?? 0))],
        };
    }

    /// <summary>Loads the contract this one links to and the contracts linking to it, one entry per contract: its current version if there is one, otherwise the latest.</summary>
    private static async Task<List<ContractSummary>> GetLinkedContractsAsync(ContractRegistryDbContext db, ContractSummary summary, CancellationToken cancellationToken)
    {
        string? parentId = summary.LinkedContractId;
        string? ownId = string.IsNullOrWhiteSpace(summary.ContractId) ? null : summary.ContractId;

        if (parentId is null && ownId is null)
        {
            return [];
        }

        List<ContractSummary> candidates = await db.Contracts.AsNoTracking()
            .Where(c => (parentId != null && c.ContractId == parentId) || (ownId != null && c.LinkedContractId == ownId))
            .OrderByDescending(c => c.Id)
            .Take(500)
            .Select(ToSummaryExpression)
            .ToListAsync(cancellationToken);

        return [.. candidates
            .GroupBy(c => c.ContractId)
            .Select(g => g.FirstOrDefault(c => c.Active == true) ?? g.First())
            .OrderBy(c => c.Published, StringComparer.Ordinal)];
    }

    public async Task<IReadOnlyList<ContractSummary>> GetVersionsByContractIdAsync(string contractId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(contractId))
        {
            return [];
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Contracts.AsNoTracking()
            .Where(c => c.ContractId == contractId)
            .OrderByDescending(c => c.Id)
            .Take(100)
            .Select(ToSummaryExpression)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<long, ContractSummary>> GetSummariesByIdsAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<long, ContractSummary>();
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        List<ContractSummary> list = await db.Contracts.AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .Select(ToSummaryExpression)
            .ToListAsync(cancellationToken);

        return list.ToDictionary(s => s.Id);
    }

    public async Task<IReadOnlyDictionary<long, IReadOnlyList<ContractParty>>> GetPartiesByContractIdsAsync(IReadOnlyList<long> contractIds, CancellationToken cancellationToken)
    {
        if (contractIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyList<ContractParty>>();
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        List<CrPartyEntry> rows = await db.Parties.AsNoTracking()
            .Where(p => contractIds.Contains(p.ContractId))
            .OrderBy(p => p.ContractId)
            .ThenBy(p => p.PartyIndex)
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(p => p.ContractId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ContractParty>)[.. g.Select(ToParty)]);
    }

    private const int EnqueueChunkSize = 50_000;

    /// <summary>Queues contracts for (re)evaluation by the embedding/attachment workers. Already-queued entries are re-armed.</summary>
    public async Task EnqueueAsync(ContractBacklogQueue queue, long[] contractIds, bool force, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await EnqueueAsync(db, queue, contractIds, force, cancellationToken);
    }

    private static async Task EnqueueAsync(ContractRegistryDbContext db, ContractBacklogQueue queue, long[] contractIds, bool force, CancellationToken cancellationToken)
    {
        foreach (long[] chunk in contractIds.Chunk(EnqueueChunkSize))
        {
            // Bumping seq on conflict prevents a worker that is processing an older snapshot from completing the new request.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO cr_backlog (queue, contract_id, force)
                SELECT {(short)queue}, unnest({chunk}), {force}
                ON CONFLICT (queue, contract_id) DO UPDATE SET seq = nextval('cr_backlog_seq'), force = cr_backlog.force OR excluded.force
                """, cancellationToken);
        }
    }

    /// <summary>Queues every contract matching <paramref name="rule"/>. This is a superset; workers re-check the exact rule semantics.</summary>
    public async Task<int> EnqueueRuleMatchesAsync(RetentionRule rule, bool embeddings, bool attachments, bool force, CancellationToken cancellationToken)
    {
        if (!rule.HasAnyCriteria || (!embeddings && !attachments))
        {
            return 0;
        }

        long start = Stopwatch.GetTimestamp();

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));

        Dictionary<long, bool> matches = [];

        foreach (IQueryable<CrContractEntry> branch in GetRuleFilterBranches(db.Contracts.AsNoTracking(), rule))
        {
            var branchMatches = await branch
                .Select(c => new { c.Id, HasAttachments = c.AttachmentCount > 0 })
                .ToListAsync(cancellationToken);

            foreach (var match in branchMatches)
            {
                matches[match.Id] = match.HasAttachments;
            }
        }

        if (embeddings)
        {
            await EnqueueAsync(db, ContractBacklogQueue.Embeddings, [.. matches.Keys], force, cancellationToken);
        }

        if (attachments)
        {
            await EnqueueAsync(db, ContractBacklogQueue.Attachments, [.. matches.Where(m => m.Value).Select(m => m.Key)], force, cancellationToken);
        }

        ServiceInfo.LastQueryTimes[$"ContractRegistry rule backfill: {rule.Name}"] = Stopwatch.GetElapsedTime(start);
        return matches.Count;
    }

    /// <summary>Re-queues contracts with failed downloads whose retry backoff has elapsed.</summary>
    public async Task EnqueueDueAttachmentRetriesAsync(CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Files removed upstream aren't downloaded anymore, so their failures are never retried.
        long[] contractIds = await db.Attachments.AsNoTracking()
            .Where(a => a.LocalStatus == (int)LocalAttachmentStatus.Failed && a.RemovedUpstreamAt == null && (a.NextAttemptAt == null || a.NextAttemptAt <= now))
            .Select(a => a.ContractId)
            .Distinct()
            .ToArrayAsync(cancellationToken);

        await EnqueueAsync(db, ContractBacklogQueue.Attachments, contractIds, force: false, cancellationToken);
    }

    public async Task<List<CrBacklogEntry>> GetBacklogAsync(ContractBacklogQueue queue, int limit, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        // Newest contracts first, as they're the most likely to be looked at.
        return await db.Backlog.AsNoTracking()
            .Where(b => b.Queue == queue)
            .OrderByDescending(b => b.ContractId)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    /// <summary>Removes processed entries, unless they were re-queued since they were read.</summary>
    public async Task CompleteBacklogAsync(ContractBacklogQueue queue, IReadOnlyCollection<CrBacklogEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        long[] contractIds = [.. entries.Select(e => e.ContractId)];
        long[] seqs = [.. entries.Select(e => e.Seq)];

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        await db.Backlog
            .Where(b => b.Queue == queue && contractIds.Contains(b.ContractId) && seqs.Contains(b.Seq))
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ContractSyncItem>> GetContractsForSyncAsync(long[] contractIds, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        List<CrContractEntry> rows = await db.Contracts.AsNoTracking()
            .Where(c => contractIds.Contains(c.Id))
            .Include(c => c.Parties)
            .Include(c => c.Attachments)
            .Include(c => c.Embedding)
            .AsSplitQuery()
            .ToListAsync(cancellationToken);

        string[] linkedContractIds = [.. rows.Select(r => r.LinkedContractId).OfType<string>().Distinct()];

        // Subject of each linked contract's current version, or its latest one if none is current.
        Dictionary<string, string> linkedSubjects = (await db.Contracts.AsNoTracking()
            .Where(c => linkedContractIds.Contains(c.ContractId))
            .OrderBy(c => c.Active == true ? 0 : 1)
            .ThenByDescending(c => c.Id)
            .Select(c => new { c.ContractId, c.Subject })
            .ToListAsync(cancellationToken))
            .DistinctBy(c => c.ContractId)
            .ToDictionary(c => c.ContractId, c => c.Subject);

        return [.. rows.Select(row => new ContractSyncItem(
            ToSummary(row),
            [.. row.Parties.OrderBy(p => p.PartyIndex).Select(ToParty)],
            [.. row.Attachments.OrderBy(a => a.AttachmentIndex).Select(a => new ContractSyncAttachment(
                new ContractAttachmentSource(a.ContractId, a.AttachmentIndex, a.FileName, a.UpstreamUrl, a.HashAlgorithm, a.HashValue),
                (LocalAttachmentStatus)a.LocalStatus,
                a.NextAttemptAt,
                a.LocalSizeBytes,
                a.RemovedUpstreamAt is not null))],
            new ContractEmbeddingDetails(
                ToPublisher(row),
                row.ApprovedBy,
                row.Note,
                row.PriceNotStatedReason,
                row.ProcurementNumber,
                row.LinkedContractId is not null ? linkedSubjects.GetValueOrDefault(row.LinkedContractId) : null),
            row.ContentHash,
            row.Embedding?.ContentHash))];
    }

    public async Task RemoveEmbeddingsAsync(long[] contractIds, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Embeddings.Where(e => contractIds.Contains(e.ContractId)).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// Flags attachment content whose embeddings are out of line with whether its contract matches an embedding rule:
    /// extracted text that isn't embedded for <paramref name="matchingIds"/>, and existing chunks for <paramref name="nonMatchingIds"/>.
    /// </summary>
    public async Task QueueAttachmentContentEmbeddingAsync(long[] matchingIds, long[] nonMatchingIds, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        if (matchingIds.Length > 0)
        {
            await db.Attachments
                .Where(a => matchingIds.Contains(a.ContractId) && !a.ContentEmbeddingPending && a.ContentEmbeddingChunks == 0 && a.ExtractedText != null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ContentEmbeddingPending, true), cancellationToken);
        }

        if (nonMatchingIds.Length > 0)
        {
            await db.Attachments
                .Where(a => nonMatchingIds.Contains(a.ContractId) && !a.ContentEmbeddingPending && a.ContentEmbeddingChunks > 0)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ContentEmbeddingPending, true), cancellationToken);
        }
    }

    public async Task MarkEmbeddedAsync(IReadOnlyList<(long ContractId, string ContentHash)> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return;
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        long[] ids = items.Select(i => i.ContractId).Distinct().ToArray();
        Dictionary<long, CrEmbeddingEntry> existing = await db.Embeddings
            .Where(e => ids.Contains(e.ContractId))
            .ToDictionaryAsync(e => e.ContractId, cancellationToken);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        foreach ((long contractId, string contentHash) in items)
        {
            if (existing.TryGetValue(contractId, out CrEmbeddingEntry? entry))
            {
                entry.ContentHash = contentHash;
                entry.EmbeddedAt = now;
            }
            else
            {
                db.Embeddings.Add(new CrEmbeddingEntry
                {
                    ContractId = contractId,
                    ContentHash = contentHash,
                    EmbeddedAt = now,
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AttachmentContentEmbeddingCandidate>> FindAttachmentsForContentEmbeddingAsync(int limit, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        return await db.Attachments.AsNoTracking()
            .Where(a => a.ContentEmbeddingPending)
            .OrderBy(a => a.ContractId)
            .ThenBy(a => a.AttachmentIndex)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(a => new AttachmentContentEmbeddingCandidate(a.ContractId, a.AttachmentIndex, a.FileName, a.Contract.Subject, a.ExtractedText, a.ExtractedAt, a.ContentEmbeddingChunks))
            .ToListAsync(cancellationToken);
    }

    public async Task MarkAttachmentContentEmbeddedAsync(AttachmentContentEmbeddingCandidate candidate, int chunkCount, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset? extractedAt = candidate.ExtractedAt;

        // Always record the chunk count actually present in Qdrant; only clear the pending flag if the text wasn't re-extracted meanwhile.
        await db.Attachments
            .Where(a => a.ContractId == candidate.ContractId && a.AttachmentIndex == candidate.AttachmentIndex)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(a => a.ContentEmbeddingChunks, chunkCount)
                .SetProperty(a => a.ContentEmbeddingPending, a => a.ContentEmbeddingPending && a.ExtractedAt != extractedAt), cancellationToken);
    }

    public async Task<(int Count, long TotalBytes)> GetArchivedAttachmentStatsAsync(CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        IQueryable<CrAttachmentEntry> archived = db.Attachments.AsNoTracking()
            .Where(a => a.LocalStatus == (int)LocalAttachmentStatus.Downloaded && a.StoragePath != null);

        int count = await archived.CountAsync(cancellationToken);
        long totalBytes = await archived.SumAsync(a => a.LocalSizeBytes ?? 0L, cancellationToken);

        return (count, totalBytes);
    }

    public async Task<Dictionary<long, int>> GetLocalAttachmentCountsAsync(IReadOnlyList<long> contractIds, CancellationToken cancellationToken)
    {
        if (contractIds.Count == 0)
        {
            return [];
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        return await db.Attachments.AsNoTracking()
            .Where(a => a.LocalStatus == (int)LocalAttachmentStatus.Downloaded && a.StoragePath != null && contractIds.Contains(a.ContractId))
            .GroupBy(a => a.ContractId)
            .Select(g => new { ContractId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ContractId, x => x.Count, cancellationToken);
    }

    public async Task<Dictionary<int, LocalAttachmentRecord>> GetLocalAttachmentsForContractAsync(long contractId, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        List<CrAttachmentEntry> rows = await db.Attachments.AsNoTracking()
            .Where(a => a.ContractId == contractId && a.LocalStatus != 0)
            .ToListAsync(cancellationToken);

        var result = new Dictionary<int, LocalAttachmentRecord>(rows.Count);

        foreach (CrAttachmentEntry a in rows)
        {
            var status = (LocalAttachmentStatus)a.LocalStatus;
            string? localUrl = status == LocalAttachmentStatus.Downloaded && !string.IsNullOrEmpty(a.StoragePath)
                ? ContractRegistryAttachmentService.GetPublicStorageUrl(a.StoragePath)
                : null;

            result[a.AttachmentIndex] = new LocalAttachmentRecord(
                a.ContractId, a.AttachmentIndex, a.FileName, status, a.StoragePath, localUrl,
                a.LocalSizeBytes, a.ContentType, a.DownloadedAt, a.LastError);
        }

        return result;
    }

    /// <summary>
    /// Persists local attachment state. Skips the write (returning false) if the upstream attachment was replaced
    /// since <paramref name="expectedSource"/> was read, so a concurrent import isn't overwritten with stale bytes.
    /// </summary>
    public async Task<bool> SaveLocalAttachmentStateAsync(LocalAttachmentRecord record, ContractAttachmentSource expectedSource, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        CrAttachmentEntry? entry = await db.Attachments
            .FirstOrDefaultAsync(a => a.ContractId == record.ContractId && a.AttachmentIndex == record.AttachmentIndex, cancellationToken);

        if (entry is null)
        {
            return false;
        }

        if (!string.Equals(entry.UpstreamUrl, expectedSource.UpstreamUrl, StringComparison.Ordinal) ||
            !string.Equals(entry.HashValue, expectedSource.HashValue, StringComparison.Ordinal))
        {
            return false;
        }

        (LocalAttachmentStatus status, int attemptCount, DateTimeOffset? nextAttemptAt) = AttachmentRetryPolicy.Apply(record.Status, entry.AttemptCount, DateTimeOffset.UtcNow);

        entry.LocalStatus = (int)status;
        entry.AttemptCount = attemptCount;
        entry.NextAttemptAt = nextAttemptAt;
        entry.StoragePath = record.StoragePath;
        entry.LocalSizeBytes = record.SizeBytes;
        entry.ContentType = record.ContentType;
        entry.DownloadedAt = record.DownloadedAtUtc;
        entry.LastError = record.LastError;

        if (!string.IsNullOrEmpty(record.ExtractedText))
        {
            entry.ExtractedText = record.ExtractedText;
            entry.ExtractedSearchText = TextNormalization.ToSearchText(record.ExtractedText);
            entry.ExtractedBy = record.ExtractedBy;
            entry.ExtractedAt = DateTimeOffset.UtcNow;
            entry.ContentEmbeddingPending = true;
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Archived attachments that could be downloaded again: copies of files removed upstream or of contracts deleted upstream are the only ones left.</summary>
    public async Task<IReadOnlyList<LocalAttachmentRecord>> GetRedownloadableArchivedAttachmentsAsync(CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        List<CrAttachmentEntry> rows = await db.Attachments.AsNoTracking()
            .Where(a => a.LocalStatus == (int)LocalAttachmentStatus.Downloaded && a.StoragePath != null && a.RemovedUpstreamAt == null && a.Contract.DeletedUpstreamAt == null)
            .ToListAsync(cancellationToken);

        return rows.Select(a => new LocalAttachmentRecord(
            a.ContractId, a.AttachmentIndex, a.FileName, LocalAttachmentStatus.Downloaded, a.StoragePath,
            ContractRegistryAttachmentService.GetPublicStorageUrl(a.StoragePath!),
            a.LocalSizeBytes, a.ContentType, a.DownloadedAt, LastError: null)).ToList();
    }

    /// <summary>
    /// Removes the local copies of the given archived attachments, returning the storage paths that are no longer referenced.
    /// Each one is skipped if it was since removed upstream, its contract was deleted upstream, or it was re-downloaded.
    /// </summary>
    public async Task<IReadOnlyList<string>> ClearLocalAttachmentStatesAsync(IReadOnlyList<LocalAttachmentRecord> items, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var clearedPaths = new List<string>();

        // Imports mark contracts deleted upstream in the same transaction; waiting for it means the checks below see its outcome.
        await _importLock.WaitAsync(cancellationToken);

        try
        {
            foreach (LocalAttachmentRecord item in items)
            {
                // A single conditional UPDATE, so a concurrent change to the row (e.g. a re-download) can't be overwritten.
                int cleared = await db.Attachments
                    .Where(a => a.ContractId == item.ContractId && a.AttachmentIndex == item.AttachmentIndex && a.StoragePath == item.StoragePath &&
                        a.RemovedUpstreamAt == null && a.Contract.DeletedUpstreamAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(a => a.LocalStatus, 0)
                        .SetProperty(a => a.AttemptCount, 0)
                        .SetProperty(a => a.NextAttemptAt, (DateTimeOffset?)null)
                        .SetProperty(a => a.StoragePath, (string?)null)
                        .SetProperty(a => a.LocalSizeBytes, (long?)null)
                        .SetProperty(a => a.ContentType, (string?)null)
                        .SetProperty(a => a.DownloadedAt, (DateTimeOffset?)null)
                        .SetProperty(a => a.LastError, (string?)null)
                        // Without the file, its text shouldn't keep matching searches either; the embedding worker removes any content chunks.
                        .SetProperty(a => a.ExtractedText, (string?)null)
                        .SetProperty(a => a.ExtractedSearchText, string.Empty)
                        .SetProperty(a => a.ExtractedBy, (string?)null)
                        .SetProperty(a => a.ExtractedAt, (DateTimeOffset?)null)
                        .SetProperty(a => a.ContentEmbeddingPending, a => a.ContentEmbeddingChunks > 0), cancellationToken);

                if (cleared > 0 && item.StoragePath is not null)
                {
                    clearedPaths.Add(item.StoragePath);
                }
            }
        }
        finally
        {
            _importLock.Release();
        }

        return clearedPaths;
    }

    /// <summary>
    /// Contracts deleted upstream never appear in a dump again, so a re-import doesn't fill search fields added later.
    /// Fills any that are still empty from the stored metadata, the same way the parser does.
    /// </summary>
    public async Task<int> BackfillDeletedContractSearchFieldsAsync(CancellationToken cancellationToken)
    {
        const int BatchSize = 1000;

        int updated = 0;
        long lastId = 0;

        while (true)
        {
            await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

            List<CrContractEntry> batch = await db.Contracts
                .Include(c => c.Parties)
                .Where(c => c.Id > lastId && c.DeletedUpstreamAt != null && c.PublisherSearchText == "" && c.PartySearchText == "" && c.SubjectSearchText == "")
                .OrderBy(c => c.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
            {
                return updated;
            }

            foreach (CrContractEntry contract in batch)
            {
                contract.PublisherSearchText = TextNormalization.ToSearchText(contract.Publisher);
                contract.PartySearchText = ContractMetadataParser.BuildPartySearchText([.. contract.Parties.OrderBy(p => p.PartyIndex).Select(ToParty)]);
                contract.SubjectSearchText = TextNormalization.ToSearchText(contract.Subject);
            }

            updated += await db.SaveChangesAsync(cancellationToken);
            lastId = batch[^1].Id;
        }
    }

    public async Task SaveCatalogAsync(DateTime fetchedUtc, IReadOnlyList<RegistryMonthManifest> months, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        CrCatalogEntry? catalog = await db.Catalog.FirstOrDefaultAsync(c => c.Id == 1, cancellationToken);

        if (catalog is null)
        {
            db.Catalog.Add(new CrCatalogEntry { Id = 1, FetchedAt = fetchedUtc });
        }
        else
        {
            catalog.FetchedAt = fetchedUtc;
        }

        Dictionary<int, CrMonthEntry> existingMonths = await db.Months.ToDictionaryAsync(m => m.Month, cancellationToken);

        foreach (RegistryMonthManifest m in months)
        {
            if (existingMonths.TryGetValue(m.Month, out CrMonthEntry? existing))
            {
                existing.Source = m.Url;
                existing.ExpectedBytes = m.ExpectedBytes;
                existing.HashAlgorithm = m.HashAlgorithm;
                existing.ExpectedHash = m.ExpectedHash;
                existing.Generated = m.Generated;
            }
            else
            {
                db.Months.Add(new CrMonthEntry
                {
                    Month = m.Month,
                    Source = m.Url,
                    ExpectedBytes = m.ExpectedBytes,
                    HashAlgorithm = m.HashAlgorithm,
                    ExpectedHash = m.ExpectedHash,
                    Generated = m.Generated,
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // VACUUM can't run inside a transaction, so it has to be issued on its own after imports complete.
    public async Task VacuumAsync(CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        db.Database.SetCommandTimeout(TimeSpan.FromHours(2));

        await db.Database.ExecuteSqlRawAsync("VACUUM (ANALYZE) cr_contracts, cr_parties, cr_attachments", cancellationToken);
    }

    public async Task<IReadOnlyDictionary<int, string?>> GetImportedMonthHashesAsync(CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Months.AsNoTracking()
            .ToDictionaryAsync(m => m.Month, m => (string?)m.ImportedHash, cancellationToken);
    }

    // Imports a month atomically. Versions missing from the dump are kept and only marked as deleted upstream.
    // New and changed contracts matching the retention rules are queued for the embedding/attachment workers.
    public async Task<MonthSyncResult> UpsertMonthWithSoftDeleteAsync(int month, string checksum, IAsyncEnumerable<ParsedContractRecord> records, IReadOnlyList<RetentionRule> rules, CancellationToken cancellationToken)
    {
        await _importLock.WaitAsync(cancellationToken);

        try
        {
            return await ImportMonthAsync(month, checksum, records, rules, cancellationToken);
        }
        finally
        {
            _importLock.Release();
        }
    }

    private async Task<MonthSyncResult> ImportMonthAsync(int month, string checksum, IAsyncEnumerable<ParsedContractRecord> records, IReadOnlyList<RetentionRule> rules, CancellationToken cancellationToken)
    {
        const int BatchSize = 1000;

        rules = [.. rules.Where(r => r.Enabled && r.HasAnyCriteria)];

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        // Large months (and the batch updates maintaining the GIN index) can easily exceed the default 30s per command.
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(15));

        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var seenVersionIds = new HashSet<string>(StringComparer.Ordinal);
        var batch = new List<ParsedContractRecord>(BatchSize);
        int totalInDump = 0;
        int inserted = 0;
        int updated = 0;

        await foreach (ParsedContractRecord record in records.WithCancellation(cancellationToken))
        {
            totalInDump++;

            if (!seenVersionIds.Add(record.VersionId))
            {
                continue;
            }

            batch.Add(record);

            if (batch.Count == BatchSize)
            {
                (int batchInserted, int batchUpdated) = await ImportBatchAsync(db, batch, rules, now, cancellationToken);
                inserted += batchInserted;
                updated += batchUpdated;
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            (int batchInserted, int batchUpdated) = await ImportBatchAsync(db, batch, rules, now, cancellationToken);
            inserted += batchInserted;
            updated += batchUpdated;
        }

        string[] seen = [.. seenVersionIds];

        int softDeleted = await db.Contracts
            .Where(c => c.Month == month && c.DeletedUpstreamAt == null && !EF.Parameter(seen).Contains(c.VersionId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedUpstreamAt, now), cancellationToken);

        if (await db.Months.FindAsync([month], cancellationToken) is { } monthEntry)
        {
            monthEntry.ImportedHash = checksum;
            monthEntry.RecordCount = await db.Contracts.CountAsync(c => c.Month == month, cancellationToken);
            monthEntry.DeletedCount = await db.Contracts.CountAsync(c => c.Month == month && c.DeletedUpstreamAt != null, cancellationToken);
            monthEntry.LastSyncedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new MonthSyncResult(month, totalInDump, inserted, updated, softDeleted);
    }

    private static async Task<(int Inserted, int Updated)> ImportBatchAsync(ContractRegistryDbContext db, List<ParsedContractRecord> batch, IReadOnlyList<RetentionRule> rules, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string[] versionIds = [.. batch.Select(r => r.VersionId)];

        Dictionary<string, CrContractEntry> existing = await db.Contracts
            .Include(c => c.Parties)
            .Include(c => c.Attachments)
            .Include(c => c.Embedding)
            .AsSplitQuery()
            .Where(c => versionIds.Contains(c.VersionId))
            .ToDictionaryAsync(c => c.VersionId, StringComparer.Ordinal, cancellationToken);

        int inserted = 0;
        int updated = 0;

        var queuedForEmbedding = new List<CrContractEntry>();
        var queuedForAttachments = new List<CrContractEntry>();

        foreach (ParsedContractRecord record in batch)
        {
            bool changed = true;

            if (!existing.TryGetValue(record.VersionId, out CrContractEntry? contract))
            {
                contract = new CrContractEntry { VersionId = record.VersionId, FirstSeenAt = now };
                db.Contracts.Add(contract);
                inserted++;
            }
            else if (!string.Equals(contract.ContentHash, record.ContentHash, StringComparison.Ordinal) || contract.DeletedUpstreamAt is not null)
            {
                updated++;
            }
            else
            {
                changed = false;
            }

            if (changed && rules.Count > 0)
            {
                ContractSummary summary = ToMatchSummary(record);

                // Contracts that stopped matching are queued too, so their stale embedding gets removed.
                if (contract.Embedding is not null || rules.Any(r => r.SyncEmbeddings && RetentionRuleMatcher.Matches(r, summary, record.Parties)))
                {
                    queuedForEmbedding.Add(contract);
                }

                if (record.Attachments.Count > 0 && rules.Any(r => r.DownloadAttachments && RetentionRuleMatcher.Matches(r, summary, record.Parties)))
                {
                    queuedForAttachments.Add(contract);
                }
            }

            contract.Month = record.Month;
            contract.ContractId = record.ContractId;
            contract.PublishedAt = record.Published;
            contract.SignedAt = record.Signed;
            contract.Active = record.Active;
            contract.Subject = record.Subject;
            contract.Publisher = record.Publisher;
            contract.PublisherIco = record.PublisherIco;
            contract.PublisherDataBox = record.PublisherDetail?.DataBox;
            contract.PublisherAddress = record.PublisherDetail?.Address;
            contract.PublisherDepartment = record.PublisherDetail?.Department;
            contract.PublisherIsRecipient = record.PublisherDetail?.IsRecipient;
            contract.PublisherIsPayer = record.PublisherDetail?.IsPayer;
            contract.Reference = record.Reference;
            contract.ValueWithoutVatCzk = record.ValueWithoutVatCzk;
            contract.ValueWithVatCzk = record.ValueWithVatCzk;
            contract.EffectiveValueCzk = record.ValueWithVatCzk ?? record.ValueWithoutVatCzk;
            contract.ForeignCurrency = record.ForeignCurrency;
            contract.ForeignCurrencyValue = record.ForeignCurrencyValue;
            contract.ApprovedBy = record.ApprovedBy;
            contract.Note = record.Note;
            contract.PriceNotStatedReason = record.PriceNotStatedReason;
            contract.ProcurementNumber = record.ProcurementNumber;
            contract.LinkedContractId = record.LinkedContractId;
            contract.AttachmentCount = record.Attachments.Count;
            contract.PublisherSearchText = record.PublisherSearchText;
            contract.PartySearchText = record.PartySearchText;
            contract.SubjectSearchText = record.SubjectSearchText;
            contract.SearchText = record.SearchText;
            contract.ContentHash = record.ContentHash;
            contract.LastSeenAt = now;
            contract.DeletedUpstreamAt = null;

            SyncParties(db, contract, record.Parties);
            SyncAttachments(contract, record.Attachments, now);
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        // Ids are only assigned once the new contracts are saved.
        await EnqueueAsync(db, ContractBacklogQueue.Embeddings, [.. queuedForEmbedding.Select(c => c.Id)], force: false, cancellationToken);
        await EnqueueAsync(db, ContractBacklogQueue.Attachments, [.. queuedForAttachments.Select(c => c.Id)], force: false, cancellationToken);

        return (inserted, updated);
    }

    private static ContractSummary ToMatchSummary(ParsedContractRecord r) => new()
    {
        Month = r.Month,
        ContractId = r.ContractId,
        VersionId = r.VersionId,
        Published = r.Published,
        Signed = r.Signed,
        Active = r.Active,
        Subject = r.Subject,
        Publisher = r.Publisher,
        PublisherIco = r.PublisherIco,
        Reference = r.Reference,
        ValueWithoutVatCzk = r.ValueWithoutVatCzk,
        ValueWithVatCzk = r.ValueWithVatCzk,
    };

    private static void SyncParties(ContractRegistryDbContext db, CrContractEntry contract, IReadOnlyList<ContractParty> parties)
    {
        Dictionary<int, CrPartyEntry> existing = contract.Parties.ToDictionary(p => p.PartyIndex);

        for (int i = 0; i < parties.Count; i++)
        {
            if (!existing.Remove(i, out CrPartyEntry? entry))
            {
                entry = new CrPartyEntry { PartyIndex = i };
                contract.Parties.Add(entry);
            }

            ContractParty party = parties[i];
            entry.Name = party.Name;
            entry.Ico = party.Ico;
            entry.DataBox = party.DataBox;
            entry.Address = party.Address;
            entry.Department = party.Department;
            entry.IsRecipient = party.IsRecipient;
            entry.IsPayer = party.IsPayer;
            entry.Type = party.Type;
        }

        db.Parties.RemoveRange(existing.Values);
    }

    /// <summary>
    /// Matches attachments to the stored rows by file (its hash, or its URL if it has none) rather than by position, so reordering upstream
    /// doesn't affect local copies. Files removed or replaced upstream keep their row and any local copy, and are only marked as removed.
    /// </summary>
    internal static void SyncAttachments(CrContractEntry contract, IReadOnlyList<ParsedAttachment> attachments, DateTimeOffset now)
    {
        Dictionary<string, Queue<CrAttachmentEntry>> existing = contract.Attachments
            .OrderBy(a => a.AttachmentIndex)
            .GroupBy(a => GetAttachmentKey(a.HashValue, a.UpstreamUrl), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new Queue<CrAttachmentEntry>(g), StringComparer.Ordinal);

        int nextIndex = contract.Attachments.Count > 0 ? contract.Attachments.Max(a => a.AttachmentIndex) + 1 : 0;

        foreach (ParsedAttachment attachment in attachments)
        {
            if (!existing.TryGetValue(GetAttachmentKey(attachment.HashValue, attachment.UpstreamUrl), out Queue<CrAttachmentEntry>? matches) ||
                !matches.TryDequeue(out CrAttachmentEntry? entry))
            {
                entry = new CrAttachmentEntry { AttachmentIndex = nextIndex++ };
                contract.Attachments.Add(entry);
            }

            entry.FileName = attachment.FileName;
            entry.HashAlgorithm = attachment.HashAlgorithm;
            entry.HashValue = attachment.HashValue;
            entry.UpstreamUrl = attachment.UpstreamUrl;
            entry.RemovedUpstreamAt = null;
        }

        foreach (CrAttachmentEntry removed in existing.Values.SelectMany(q => q))
        {
            removed.RemovedUpstreamAt ??= now;
        }
    }

    private static string GetAttachmentKey(string? hashValue, string? upstreamUrl) =>
        string.IsNullOrEmpty(hashValue) ? $"url:{upstreamUrl}" : $"hash:{hashValue}";

    private static IQueryable<CrContractEntry> ApplyRuleValueFilters(IQueryable<CrContractEntry> query, RetentionRule rule)
    {
        if (rule.MinValueCzk.HasValue)
        {
            decimal min = rule.MinValueCzk.Value;
            query = query.Where(c => c.EffectiveValueCzk >= min);
        }

        if (rule.PublishedAfter.HasValue)
        {
            string after = rule.PublishedAfter.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            query = query.Where(c => c.PublishedAt != null && c.PublishedAt.CompareTo(after) >= 0);
        }

        return query;
    }

    private static (string[] PubIcos, string[] PartyIcos, string? KeywordTsQuery) GetRuleFilterTerms(RetentionRule rule)
    {
        string[] pubIcos = rule.PublisherIcos.Select(TextNormalization.NormalizeIco).Where(s => s.Length > 0).ToArray();
        string[] partyIcos = rule.PartyIcos.Select(TextNormalization.NormalizeIco).Where(s => s.Length > 0).ToArray();
        string[] kwQueries =
        [
            .. ToWeightedTsQueries(rule.PublisherNameContains, SearchWeights.Publisher),
            .. ToWeightedTsQueries(rule.PartyNameContains, SearchWeights.Party),
            .. ToWeightedTsQueries(rule.SubjectContains, SearchWeights.Subject),
        ];

        string? keywordTsQuery = kwQueries.Length > 0
            ? string.Join(" | ", kwQueries.Select(q => $"({q})"))
            : null;

        return (pubIcos, partyIcos, keywordTsQuery);
    }

    // Mirrors RetentionRuleMatcher: every term of a keyword has to match a word of the keyword's field.
    private static IEnumerable<string> ToWeightedTsQueries(string[] keywords, char weight) => keywords
        .Select(keyword => TextNormalization.ExtractSearchTerms(keyword))
        .Where(terms => terms.Length > 0)
        .Select(terms => string.Join(" & ", terms.Select(term => TextNormalization.ToTsQueryTerm(term, weight))));

    /// <summary>
    /// Splits the rule's OR-ed criteria into separate queries. PostgreSQL can't combine a correlated EXISTS on cr_parties
    /// with index scans on cr_contracts, so a single OR-ed query degrades to a full table scan.
    /// </summary>
    private static List<IQueryable<CrContractEntry>> GetRuleFilterBranches(IQueryable<CrContractEntry> query, RetentionRule rule)
    {
        query = ApplyRuleValueFilters(query, rule);

        var (pubIcos, partyIcos, keywordTsQuery) = GetRuleFilterTerms(rule);

        List<IQueryable<CrContractEntry>> branches = [];

        if (pubIcos.Length > 0)
        {
            branches.Add(query.Where(c => c.PublisherIco != null && pubIcos.Contains(c.PublisherIco)));
        }

        if (partyIcos.Length > 0)
        {
            branches.Add(query.Where(c => c.Parties.Any(p => p.Ico != null && partyIcos.Contains(p.Ico))));
        }

        if (keywordTsQuery is not null)
        {
            branches.Add(query.Where(c => c.SearchVector.Matches(EF.Functions.ToTsQuery("simple", keywordTsQuery))));
        }

        if (branches.Count == 0)
        {
            branches.Add(query);
        }

        return branches;
    }

    private static IQueryable<CrContractEntry> ApplyRuleFilter(IQueryable<CrContractEntry> query, RetentionRule rule)
    {
        query = ApplyRuleValueFilters(query, rule);

        var (pubIcos, partyIcos, combinedKeywordTsQuery) = GetRuleFilterTerms(rule);

        bool hasPubIcos = pubIcos.Length > 0;
        bool hasPartyIcos = partyIcos.Length > 0;
        bool hasKeywords = combinedKeywordTsQuery is not null;

        // Emit only the active predicate branches so PostgreSQL can use B-tree/GIN indexes
        // without an always-present correlated OR EXISTS on cr_parties.
        if (hasPubIcos && !hasPartyIcos && !hasKeywords)
        {
            query = query.Where(c => c.PublisherIco != null && pubIcos.Contains(c.PublisherIco));
        }
        else if (!hasPubIcos && hasPartyIcos && !hasKeywords)
        {
            query = query.Where(c => c.Parties.Any(p => p.Ico != null && partyIcos.Contains(p.Ico)));
        }
        else if (!hasPubIcos && !hasPartyIcos && hasKeywords)
        {
            query = query.Where(c => c.SearchVector.Matches(EF.Functions.ToTsQuery("simple", combinedKeywordTsQuery!)));
        }
        else if (hasPubIcos && !hasPartyIcos && hasKeywords)
        {
            query = query.Where(c =>
                (c.PublisherIco != null && pubIcos.Contains(c.PublisherIco)) ||
                c.SearchVector.Matches(EF.Functions.ToTsQuery("simple", combinedKeywordTsQuery!)));
        }
        else if (hasPubIcos || hasPartyIcos || hasKeywords)
        {
            query = query.Where(c =>
                (hasPubIcos && c.PublisherIco != null && pubIcos.Contains(c.PublisherIco)) ||
                (hasPartyIcos && c.Parties.Any(p => p.Ico != null && partyIcos.Contains(p.Ico))) ||
                (hasKeywords && c.SearchVector.Matches(EF.Functions.ToTsQuery("simple", combinedKeywordTsQuery!))));
        }

        return query;
    }

    private static readonly Expression<Func<CrContractEntry, ContractSummary>> ToSummaryExpression = c => new ContractSummary
    {
        Id = c.Id,
        Month = c.Month,
        ContractId = c.ContractId,
        VersionId = c.VersionId,
        Published = c.PublishedAt,
        Signed = c.SignedAt,
        Active = c.Active,
        Subject = c.Subject,
        Publisher = c.Publisher,
        PublisherIco = c.PublisherIco,
        Reference = c.Reference,
        LinkedContractId = c.LinkedContractId,
        ValueWithoutVatCzk = c.ValueWithoutVatCzk,
        ValueWithVatCzk = c.ValueWithVatCzk,
        ForeignCurrency = c.ForeignCurrency,
        ForeignCurrencyValue = c.ForeignCurrencyValue,
        AttachmentCount = c.AttachmentCount,
        FirstSeenAt = c.FirstSeenAt,
        LastSeenAt = c.LastSeenAt,
        DeletedUpstreamAt = c.DeletedUpstreamAt,
    };

    private static ContractParty ToParty(CrPartyEntry p) => new()
    {
        Name = p.Name,
        Ico = p.Ico,
        DataBox = p.DataBox,
        Address = p.Address,
        Department = p.Department,
        IsRecipient = p.IsRecipient,
        IsPayer = p.IsPayer,
        Type = p.Type,
    };

    private static ContractParty? ToPublisher(CrContractEntry c) =>
        !string.IsNullOrWhiteSpace(c.Publisher) || !string.IsNullOrWhiteSpace(c.PublisherIco)
            ? new ContractParty
            {
                Name = c.Publisher,
                Ico = c.PublisherIco,
                DataBox = c.PublisherDataBox,
                Address = c.PublisherAddress,
                Department = c.PublisherDepartment,
                IsRecipient = c.PublisherIsRecipient,
                IsPayer = c.PublisherIsPayer,
            }
            : null;

    private static ContractSummary ToSummary(CrContractEntry c) => new()
    {
        Id = c.Id,
        Month = c.Month,
        ContractId = c.ContractId,
        VersionId = c.VersionId,
        Published = c.PublishedAt,
        Signed = c.SignedAt,
        Active = c.Active,
        Subject = c.Subject,
        Publisher = c.Publisher,
        PublisherIco = c.PublisherIco,
        Reference = c.Reference,
        LinkedContractId = c.LinkedContractId,
        ValueWithoutVatCzk = c.ValueWithoutVatCzk,
        ValueWithVatCzk = c.ValueWithVatCzk,
        ForeignCurrency = c.ForeignCurrency,
        ForeignCurrencyValue = c.ForeignCurrencyValue,
        AttachmentCount = c.AttachmentCount,
        FirstSeenAt = c.FirstSeenAt,
        LastSeenAt = c.LastSeenAt,
        DeletedUpstreamAt = c.DeletedUpstreamAt,
    };
}
