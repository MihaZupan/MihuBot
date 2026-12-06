using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// EF Core PostgreSQL store for Czech Contract Registry metadata with GIN FTS,
/// local attachment state tracking in <c>cr_attachments</c>, and soft-delete preservation.
/// </summary>
public sealed class ContractRegistryStore(IDbContextFactory<ContractRegistryDbContext> dbFactory)
{
    public async Task<ContractRegistryStoreStats> GetStoreStatsAsync(CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        int totalMonths = await db.Months.CountAsync(cancellationToken);
        int importedMonths = await db.Months.CountAsync(m => m.ImportedHash != null, cancellationToken);
        int currentMonths = await db.Months.CountAsync(m => m.ImportedHash == m.ExpectedHash, cancellationToken);
        long totalRecords = await db.Months.SumAsync(m => (long)(m.RecordCount ?? 0), cancellationToken);
        long deletedRecords = await db.Contracts.LongCountAsync(c => c.DeletedUpstreamAt != null, cancellationToken);
        long embeddedRecords = await db.Embeddings.LongCountAsync(cancellationToken);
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
        List<string> entityTerms = [];

        foreach (string term in TextNormalization.ExtractSearchTerms(request.Publisher))
        {
            entityTerms.Add(TextNormalization.ToTsQueryTerm(term));
        }

        foreach (string term in TextNormalization.ExtractSearchTerms(request.Party))
        {
            entityTerms.Add(TextNormalization.ToTsQueryTerm(term));
        }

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

        ContractParty? publisherDetail = !string.IsNullOrWhiteSpace(row.Publisher) || !string.IsNullOrWhiteSpace(row.PublisherIco)
            ? new ContractParty
            {
                Name = row.Publisher,
                Ico = row.PublisherIco,
                DataBox = row.PublisherDataBox,
                Address = row.PublisherAddress,
                Department = row.PublisherDepartment,
                IsRecipient = row.PublisherIsRecipient,
                IsPayer = row.PublisherIsPayer,
            }
            : null;

        List<ContractParty> parties = row.Parties
            .OrderBy(p => p.PartyIndex)
            .Select(p => new ContractParty
            {
                Name = p.Name,
                Ico = p.Ico,
                DataBox = p.DataBox,
                Address = p.Address,
                Department = p.Department,
                IsRecipient = p.IsRecipient,
                IsPayer = p.IsPayer,
            })
            .ToList();

        List<ContractAttachmentInfo> attachments = row.Attachments
            .OrderBy(a => a.AttachmentIndex)
            .Select(a => new ContractAttachmentInfo
            {
                Index = a.AttachmentIndex,
                FileName = a.FileName,
                HashAlgorithm = a.HashAlgorithm,
                HashValue = a.HashValue,
                LocalStatus = (LocalAttachmentStatus)a.LocalStatus,
                LocalUrl = a.LocalStatus == (int)LocalAttachmentStatus.Downloaded && !string.IsNullOrEmpty(a.StoragePath)
                    ? ContractRegistryAttachmentService.GetPublicStorageUrl(a.StoragePath)
                    : null,
                LocalSizeBytes = a.LocalSizeBytes,
                ContentType = a.ContentType,
                DownloadedAtUtc = a.DownloadedAt,
                LastError = a.LastError,
            })
            .ToList();

        IReadOnlyList<ContractSummary> versions = !string.IsNullOrWhiteSpace(summary.ContractId)
            ? await GetVersionsByContractIdAsync(summary.ContractId, cancellationToken)
            : [summary];

        string structuredJson = ContractMetadataParser.SerializeStructuredJson(summary, publisherDetail, parties, row.ApprovedBy, row.Note, attachments);

        return new ContractDetail
        {
            Summary = summary,
            PublisherDetail = publisherDetail,
            Parties = parties,
            ApprovedBy = row.ApprovedBy,
            Note = row.Note,
            Attachments = attachments,
            AllVersions = versions,
            RawMetadataJson = structuredJson,
        };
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
                g => (IReadOnlyList<ContractParty>)g.Select(p => new ContractParty
                {
                    Name = p.Name,
                    Ico = p.Ico,
                    DataBox = p.DataBox,
                    Address = p.Address,
                    Department = p.Department,
                    IsRecipient = p.IsRecipient,
                    IsPayer = p.IsPayer,
                }).ToList());
    }

    private const int RuleScanBatchSize = 200;
    private const int MaxRuleScanContractsPerCall = 5_000;

    public async Task<RuleCandidatePage<ContractAttachmentSource>> FindAttachmentsForRuleAsync(RetentionRule rule, int limit, long? beforeContractId, CancellationToken cancellationToken)
    {
        if (!rule.Enabled || !rule.DownloadAttachments || !rule.HasAnyCriteria)
        {
            return new RuleCandidatePage<ContractAttachmentSource>([], null);
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        IQueryable<CrContractEntry> matchingContracts = ApplyRuleFilter(db.Contracts.AsNoTracking().Where(c => c.AttachmentCount > 0), rule);
        int boundedLimit = Math.Clamp(limit, 1, 500);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var results = new List<ContractAttachmentSource>(boundedLimit);
        long? cursor = beforeContractId;
        int scanned = 0;

        // Keyset-scan past contracts the coarse SQL filter selects but the exact matcher rejects (and past attachments
        // still in retry backoff) so they can never permanently occupy the candidate window.
        while (scanned < MaxRuleScanContractsPerCall)
        {
            long? before = cursor;
            List<CrContractEntry> batch = await matchingContracts
                .Where(c => before == null || c.Id < before)
                .Where(c => c.Attachments.Any(a => a.LocalStatus == 0 || (a.LocalStatus == (int)LocalAttachmentStatus.Failed && (a.NextAttemptAt == null || a.NextAttemptAt <= now))))
                .Include(c => c.Parties)
                .Include(c => c.Attachments)
                .AsSplitQuery()
                .OrderByDescending(c => c.Id)
                .Take(RuleScanBatchSize)
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
            {
                return new RuleCandidatePage<ContractAttachmentSource>(results, null);
            }

            foreach (CrContractEntry row in batch)
            {
                scanned++;
                cursor = row.Id;

                ContractSummary summary = ToSummary(row);
                List<ContractParty> parties = row.Parties.OrderBy(p => p.PartyIndex).Select(ToParty).ToList();

                // Enforce exact field-scoped rule semantics matching PruneUnmatchedAttachmentsAsync.
                if (!RetentionRuleMatcher.Matches(rule, summary, parties))
                {
                    continue;
                }

                foreach (CrAttachmentEntry a in row.Attachments.OrderBy(a => a.AttachmentIndex))
                {
                    if (AttachmentRetryPolicy.IsEligible((LocalAttachmentStatus)a.LocalStatus, a.NextAttemptAt, now))
                    {
                        results.Add(new ContractAttachmentSource(a.ContractId, a.AttachmentIndex, a.FileName, a.UpstreamUrl, a.HashValue));
                    }
                }

                if (results.Count >= boundedLimit)
                {
                    // Resume at this contract next time in case some of its attachments didn't fit into the caller's budget.
                    return new RuleCandidatePage<ContractAttachmentSource>(results, row.Id + 1);
                }
            }

            if (batch.Count < RuleScanBatchSize)
            {
                return new RuleCandidatePage<ContractAttachmentSource>(results, null);
            }
        }

        return new RuleCandidatePage<ContractAttachmentSource>(results, cursor);
    }

    public async Task<RuleCandidatePage<ContractEmbeddingCandidate>> FindContractsForEmbeddingAsync(RetentionRule rule, int limit, long? beforeContractId, CancellationToken cancellationToken)
    {
        if (!rule.Enabled || !rule.SyncEmbeddings || !rule.HasAnyCriteria)
        {
            return new RuleCandidatePage<ContractEmbeddingCandidate>([], null);
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        IQueryable<CrContractEntry> query = ApplyRuleFilter(
            db.Contracts.AsNoTracking().Where(c => c.Embedding == null || c.Embedding.ContentHash != c.ContentHash),
            rule);

        int boundedLimit = Math.Clamp(limit, 1, 200);
        var candidates = new List<ContractEmbeddingCandidate>(boundedLimit);
        long? cursor = beforeContractId;
        int scanned = 0;

        while (scanned < MaxRuleScanContractsPerCall)
        {
            long? before = cursor;
            List<CrContractEntry> batch = await query
                .Where(c => before == null || c.Id < before)
                .Include(c => c.Parties)
                .Include(c => c.Attachments)
                .AsSplitQuery()
                .OrderByDescending(c => c.Id)
                .Take(RuleScanBatchSize)
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
            {
                return new RuleCandidatePage<ContractEmbeddingCandidate>(candidates, null);
            }

            foreach (CrContractEntry row in batch)
            {
                scanned++;
                cursor = row.Id;

                ContractSummary summary = ToSummary(row);
                List<ContractParty> parties = row.Parties.OrderBy(p => p.PartyIndex).Select(ToParty).ToList();

                if (!RetentionRuleMatcher.Matches(rule, summary, parties))
                {
                    continue;
                }

                List<string> attachmentNames = row.Attachments
                    .OrderBy(a => a.AttachmentIndex)
                    .Select(a => a.FileName)
                    .ToList();

                string text = ContractMetadataParser.BuildEmbeddingText(summary, parties, attachmentNames, row.Note);

                if (!string.IsNullOrWhiteSpace(text))
                {
                    candidates.Add(new ContractEmbeddingCandidate(row.Id, row.ContentHash, text));
                }

                if (candidates.Count >= boundedLimit)
                {
                    return new RuleCandidatePage<ContractEmbeddingCandidate>(candidates, row.Id);
                }
            }

            if (batch.Count < RuleScanBatchSize)
            {
                return new RuleCandidatePage<ContractEmbeddingCandidate>(candidates, null);
            }
        }

        return new RuleCandidatePage<ContractEmbeddingCandidate>(candidates, cursor);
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

    public async Task<bool> IsAttachmentAttemptedAsync(long contractId, int attachmentIndex, CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return await db.Attachments.AsNoTracking()
            .AnyAsync(a => a.ContractId == contractId && a.AttachmentIndex == attachmentIndex &&
                a.LocalStatus != 0 &&
                !(a.LocalStatus == (int)LocalAttachmentStatus.Failed && (a.NextAttemptAt == null || a.NextAttemptAt <= now)), cancellationToken);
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
            entry.ExtractedSearchText = TextNormalization.FoldDiacritics(record.ExtractedText);
            entry.ExtractedBy = record.ExtractedBy;
            entry.ExtractedAt = DateTimeOffset.UtcNow;
            entry.ContentEmbeddingPending = true;
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<LocalAttachmentRecord>> GetDownloadedAttachmentsAsync(CancellationToken cancellationToken)
    {
        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        List<CrAttachmentEntry> rows = await db.Attachments.AsNoTracking()
            .Where(a => a.LocalStatus == (int)LocalAttachmentStatus.Downloaded && a.StoragePath != null)
            .ToListAsync(cancellationToken);

        return rows.Select(a => new LocalAttachmentRecord(
            a.ContractId, a.AttachmentIndex, a.FileName, LocalAttachmentStatus.Downloaded, a.StoragePath,
            ContractRegistryAttachmentService.GetPublicStorageUrl(a.StoragePath!),
            a.LocalSizeBytes, a.ContentType, a.DownloadedAt, LastError: null)).ToList();
    }

    public async Task<IReadOnlyList<string>> ClearLocalAttachmentStatesAsync(IReadOnlyList<(long ContractId, int AttachmentIndex)> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return [];
        }

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);

        long[] contractIds = items.Select(i => i.ContractId).Distinct().ToArray();
        var targetSet = new HashSet<(long, int)>(items);

        List<CrAttachmentEntry> rows = await db.Attachments
            .Where(a => contractIds.Contains(a.ContractId))
            .ToListAsync(cancellationToken);

        var clearedPaths = new List<string>();

        foreach (CrAttachmentEntry row in rows)
        {
            if (!targetSet.Contains((row.ContractId, row.AttachmentIndex)))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(row.StoragePath))
            {
                clearedPaths.Add(row.StoragePath);
            }

            row.LocalStatus = 0;
            row.AttemptCount = 0;
            row.NextAttemptAt = null;
            row.StoragePath = null;
            row.LocalSizeBytes = null;
            row.ContentType = null;
            row.DownloadedAt = null;
            row.LastError = null;
        }

        await db.SaveChangesAsync(cancellationToken);
        return clearedPaths;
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
    public async Task<MonthSyncResult> UpsertMonthWithSoftDeleteAsync(int month, string checksum, IAsyncEnumerable<ParsedContractRecord> records, CancellationToken cancellationToken)
    {
        const int BatchSize = 1000;

        await using ContractRegistryDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var seenVersionIds = new HashSet<string>(StringComparer.Ordinal);
        var batch = new List<ParsedContractRecord>(BatchSize);
        var detachedStoragePaths = new HashSet<string>(StringComparer.Ordinal);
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
                (int batchInserted, int batchUpdated) = await ImportBatchAsync(db, batch, now, detachedStoragePaths, cancellationToken);
                inserted += batchInserted;
                updated += batchUpdated;
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            (int batchInserted, int batchUpdated) = await ImportBatchAsync(db, batch, now, detachedStoragePaths, cancellationToken);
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
        return new MonthSyncResult(month, totalInDump, inserted, updated, softDeleted, [.. detachedStoragePaths]);
    }

    private static async Task<(int Inserted, int Updated)> ImportBatchAsync(ContractRegistryDbContext db, List<ParsedContractRecord> batch, DateTimeOffset now, HashSet<string> detachedStoragePaths, CancellationToken cancellationToken)
    {
        string[] versionIds = [.. batch.Select(r => r.VersionId)];

        Dictionary<string, CrContractEntry> existing = await db.Contracts
            .Include(c => c.Parties)
            .Include(c => c.Attachments)
            .AsSplitQuery()
            .Where(c => versionIds.Contains(c.VersionId))
            .ToDictionaryAsync(c => c.VersionId, StringComparer.Ordinal, cancellationToken);

        int inserted = 0;
        int updated = 0;

        foreach (ParsedContractRecord record in batch)
        {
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
            contract.AttachmentCount = record.Attachments.Count;
            contract.SearchText = record.SearchText;
            contract.ContentHash = record.ContentHash;
            contract.LastSeenAt = now;
            contract.DeletedUpstreamAt = null;

            SyncParties(db, contract, record.Parties);
            SyncAttachments(db, contract, record.Attachments, detachedStoragePaths);
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        return (inserted, updated);
    }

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
        }

        db.Parties.RemoveRange(existing.Values);
    }

    private static void SyncAttachments(ContractRegistryDbContext db, CrContractEntry contract, IReadOnlyList<ParsedAttachment> attachments, HashSet<string> detachedStoragePaths)
    {
        Dictionary<int, CrAttachmentEntry> existing = contract.Attachments.ToDictionary(a => a.AttachmentIndex);

        foreach (ParsedAttachment attachment in attachments)
        {
            if (!existing.Remove(attachment.Index, out CrAttachmentEntry? entry))
            {
                entry = new CrAttachmentEntry { AttachmentIndex = attachment.Index };
                contract.Attachments.Add(entry);
            }
            else if (!string.Equals(entry.HashValue, attachment.HashValue, StringComparison.Ordinal) || !string.Equals(entry.UpstreamUrl, attachment.UpstreamUrl, StringComparison.Ordinal))
            {
                // The file was replaced upstream, so any local copy and derived data are stale.
                if (entry.StoragePath is not null)
                {
                    detachedStoragePaths.Add(entry.StoragePath);
                }

                entry.LocalStatus = 0;
                entry.AttemptCount = 0;
                entry.NextAttemptAt = null;
                entry.StoragePath = null;
                entry.LocalSizeBytes = null;
                entry.ContentType = null;
                entry.DownloadedAt = null;
                entry.LastError = null;
                entry.ExtractedText = null;
                entry.ExtractedSearchText = string.Empty;
                entry.ExtractedBy = null;
                entry.ExtractedAt = null;
                entry.ContentEmbeddingPending = entry.ContentEmbeddingChunks > 0;
            }

            entry.FileName = attachment.FileName;
            entry.HashAlgorithm = attachment.HashAlgorithm;
            entry.HashValue = attachment.HashValue;
            entry.UpstreamUrl = attachment.UpstreamUrl;
        }

        foreach (CrAttachmentEntry removed in existing.Values)
        {
            if (removed.StoragePath is not null)
            {
                detachedStoragePaths.Add(removed.StoragePath);
            }

            db.Attachments.Remove(removed);
        }
    }
    private static IQueryable<CrContractEntry> ApplyRuleFilter(IQueryable<CrContractEntry> query, RetentionRule rule)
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

        string[] pubIcos = rule.PublisherIcos.Select(TextNormalization.NormalizeIco).Where(s => s.Length > 0).ToArray();
        string[] partyIcos = rule.PartyIcos.Select(TextNormalization.NormalizeIco).Where(s => s.Length > 0).ToArray();
        string[] kwQueries = rule.PublisherNameContains
            .Concat(rule.PartyNameContains)
            .Concat(rule.SubjectContains)
            .Select(kw => TextNormalization.ExtractSearchTerms(kw, 8))
            .Where(terms => terms.Length > 0)
            .Select(terms => string.Join(" & ", terms.Select(TextNormalization.ToTsQueryTerm)))
            .ToArray();

        string? combinedKeywordTsQuery = kwQueries.Length > 0
            ? string.Join(" | ", kwQueries.Select(q => $"({q})"))
            : null;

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
    };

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
