using System.Globalization;
using System.Text.Json;
using System.Data.Common;
using Dapper;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Infrastructure.Database;

namespace Patchouli.Infrastructure.LibraryIdentity;

/// <summary>
/// The first-screen library read model. It selects the core Item rows first and then aggregates
/// authors, primary document, page count, latest OCR, SearchUnit count, and source status for
/// only those selected IDs in batch — no per-row correlated subqueries over the whole table and
/// no extra read of every DocumentInstance just to find source paths. Reads use the read-only
/// connection pool.
/// </summary>
public sealed class LibraryItemQueryService : ILibraryItemQueryService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly IQueryRewriter? _rewriter;

    public LibraryItemQueryService(SqliteConnectionFactory connectionFactory, IQueryRewriter? rewriter = null)
    {
        _connectionFactory = connectionFactory;
        _rewriter = rewriter;
    }

    private enum QueryScope
    {
        Active,
        Trash
    }

    public async Task<Result<IReadOnlyList<LibraryItemRow>>> ListRowsAsync(
        IReadOnlyList<string>? requiredTags = null,
        CancellationToken cancellationToken = default)
    {
        (Result<IReadOnlyList<LibraryItemRow>> result, _) =
            await QueryPageAsync(null, null, QueryScope.Active, cancellationToken, requiredTags: requiredTags);
        return result;
    }

    public async Task<Result<LibraryItemPage>> ListRowsAsync(
        int limit,
        LibraryItemCursor? after,
        IReadOnlyList<string>? requiredTags = null,
        CollectionId? requiredCollection = null,
        bool untaggedOnly = false,
        BibliographicItemSearch? search = null,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Result<LibraryItemPage>.Failure(AppErrorCodes.ValidationFailed,
                "Page limit must be a positive integer.");
        }

        string filterSql = "";
        Dictionary<string, object?>? filterParameters = null;
        if (search is not null)
        {
            Result<(string Sql, Dictionary<string, object?> Parameters)> filter =
                await BuildSearchFilterAsync(search, cancellationToken);
            if (filter.IsFailure)
            {
                return Result<LibraryItemPage>.Failure(filter.ErrorCode!, filter.ErrorMessage!);
            }

            (filterSql, filterParameters) = filter.Value;
        }

        (Result<IReadOnlyList<LibraryItemRow>> result, bool hasMore) =
            await QueryPageAsync(limit, after, QueryScope.Active, cancellationToken,
                requiredTags: requiredTags, requiredCollection: requiredCollection,
                untaggedOnly: untaggedOnly, extraFilter: filterSql, extraParameters: filterParameters);
        if (result.IsFailure)
        {
            return Result<LibraryItemPage>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        return Result<LibraryItemPage>.Success(BuildPage(result.Value.ToArray(), hasMore));
    }

    /// <summary>
    /// Same filtered keyset page as the paged <see cref="ListRowsAsync"/>, plus the Library
    /// watermark. One explicit deferred read transaction covers the page rows, their batched
    /// enrichment and the <c>library_metadata</c> read, so the reported revision belongs to the
    /// snapshot that produced the rows (issue #84 catalog contract).
    /// </summary>
    public async Task<Result<LibraryItemWatermarkedPage>> ListRowsWithWatermarkAsync(
        int limit,
        LibraryItemCursor? after,
        IReadOnlyList<string>? requiredTags = null,
        CollectionId? requiredCollection = null,
        bool untaggedOnly = false,
        BibliographicItemSearch? search = null,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Result<LibraryItemWatermarkedPage>.Failure(AppErrorCodes.ValidationFailed,
                "Page limit must be a positive integer.");
        }

        string filterSql = "";
        Dictionary<string, object?>? filterParameters = null;
        if (search is not null)
        {
            Result<(string Sql, Dictionary<string, object?> Parameters)> filter =
                await BuildSearchFilterAsync(search, cancellationToken);
            if (filter.IsFailure)
            {
                return Result<LibraryItemWatermarkedPage>.Failure(filter.ErrorCode!, filter.ErrorMessage!);
            }

            (filterSql, filterParameters) = filter.Value;
        }

        try
        {
            await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
            await connection.OpenAsync(cancellationToken);
            // Deferred by name, not by the ADO default: the read pool runs with
            // PRAGMA query_only, and a default Serializable begin acquires a write-intent
            // lock that fails immediately there. A deferred begin starts the snapshot at the
            // first read and never attempts a write.
            await using DbTransaction transaction = connection.BeginTransaction(true);
            (Result<IReadOnlyList<LibraryItemRow>> result, bool hasMore) = await QueryPageCoreAsync(
                connection, transaction, limit, after, QueryScope.Active, cancellationToken,
                requiredTags: requiredTags, requiredCollection: requiredCollection,
                untaggedOnly: untaggedOnly, extraFilter: filterSql, extraParameters: filterParameters);
            if (result.IsFailure)
            {
                return Result<LibraryItemWatermarkedPage>.Failure(result.ErrorCode!, result.ErrorMessage!);
            }

            LibraryItemRow[] rows = result.Value.ToArray();
            WatermarkRow? metadata = await connection.QuerySingleOrDefaultAsync<WatermarkRow>(
                WatermarkSql, transaction: transaction);
            if (metadata is null || string.IsNullOrWhiteSpace(metadata.LibraryId))
            {
                return Result<LibraryItemWatermarkedPage>.Failure(AppErrorCodes.InvalidState,
                    "Current library metadata was not found.");
            }

            await transaction.CommitAsync(cancellationToken);
            return Result<LibraryItemWatermarkedPage>.Success(new LibraryItemWatermarkedPage(
                BuildPage(rows, hasMore),
                new LibraryWatermark(LibraryId.Parse(metadata.LibraryId), metadata.LibraryRevision)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.library-item-query"))
        {
            return Result<LibraryItemWatermarkedPage>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Builds the search WHERE fragment, running the per-library rewrite plan first, so paged
    /// and watermarked callers share one free-text execution point.
    /// </summary>
    private async Task<Result<(string Sql, Dictionary<string, object?> Parameters)>> BuildSearchFilterAsync(
        BibliographicItemSearch search, CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<string>> rewrites = await RewriteSearchQueryAsync(search.Query, cancellationToken);
        if (rewrites.IsFailure)
        {
            return Result<(string, Dictionary<string, object?>)>.Failure(rewrites.ErrorCode!, rewrites.ErrorMessage!);
        }

        (string sql, Dictionary<string, object?> parameters) = BuildSearchFilter(search, rewrites.Value);
        return Result<(string, Dictionary<string, object?>)>.Success((sql, parameters));
    }

    private static LibraryItemPage BuildPage(LibraryItemRow[] rows, bool hasMore)
    {
        LibraryItemCursor? nextCursor = rows.Length == 0
            ? null
            : new LibraryItemCursor(rows[^1].ItemId, rows[^1].CreatedAt);
        return new LibraryItemPage(rows, nextCursor, hasMore);
    }

    private const string WatermarkSql =
        """
        select library_id as LibraryId, coalesce(library_revision, 0) as LibraryRevision
        from library_metadata
        order by created_at, library_id
        limit 1;
        """;

    private sealed class WatermarkRow
    {
        public string LibraryId { get; init; } = "";
        public long LibraryRevision { get; init; }
    }

    public async Task<Result<IReadOnlyList<LibraryItemRow>>> GetRowsByIdsAsync(
        IReadOnlyCollection<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0)
        {
            return Result<IReadOnlyList<LibraryItemRow>>.Success([]);
        }

        (Result<IReadOnlyList<LibraryItemRow>> result, _) =
            await QueryPageAsync(null, null, QueryScope.Active, cancellationToken, itemIds, null);
        return result;
    }

    public async Task<Result<IReadOnlyList<LibraryItemRow>>> ListTrashedRowsAsync(
        CancellationToken cancellationToken = default)
    {
        (Result<IReadOnlyList<LibraryItemRow>> result, _) =
            await QueryPageAsync(null, null, QueryScope.Trash, cancellationToken);
        return result;
    }

    public async Task<Result<LibraryItemPage>> ListTrashedRowsAsync(
        int limit,
        LibraryItemCursor? after,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return Result<LibraryItemPage>.Failure(AppErrorCodes.ValidationFailed,
                "Page limit must be a positive integer.");
        }

        (Result<IReadOnlyList<LibraryItemRow>> result, bool hasMore) =
            await QueryPageAsync(limit, after, QueryScope.Trash, cancellationToken);
        if (result.IsFailure)
        {
            return Result<LibraryItemPage>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        return Result<LibraryItemPage>.Success(BuildPage(result.Value.ToArray(), hasMore));
    }

    public async Task<Result<IReadOnlyList<LibraryItemRow>>> SearchRowsAsync(
        BibliographicItemSearch search,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(search.Query) && search.Filters.Count == 0 &&
            !search.ExcludeGeneralItems)
        {
            return Result<IReadOnlyList<LibraryItemRow>>.Success([]);
        }

        Result<IReadOnlyList<string>> rewrites = await RewriteSearchQueryAsync(search.Query, cancellationToken);
        if (rewrites.IsFailure)
        {
            return Result<IReadOnlyList<LibraryItemRow>>.Failure(rewrites.ErrorCode!, rewrites.ErrorMessage!);
        }

        (string filterSql, Dictionary<string, object?> filterParameters) = BuildSearchFilter(search, rewrites.Value);
        int limit = Math.Clamp(search.Limit <= 0 ? 500 : search.Limit, 1, 1000);
        (Result<IReadOnlyList<LibraryItemRow>> result, _) = await QueryPageAsync(
            limit, null, QueryScope.Active, cancellationToken, extraFilter: filterSql,
            extraParameters: filterParameters);
        return result;
    }

    private async Task<Result<IReadOnlyList<string>>> RewriteSearchQueryAsync(
        string? query, CancellationToken cancellationToken)
    {
        if (_rewriter is null || string.IsNullOrWhiteSpace(query))
        {
            return Result<IReadOnlyList<string>>.Success([]);
        }

        await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
        await connection.OpenAsync(cancellationToken);
        string? libraryText = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition("select library_id from library_metadata limit 1;",
                cancellationToken: cancellationToken));
        if (libraryText is null)
        {
            return Result<IReadOnlyList<string>>.Success([]);
        }

        LibraryId libraryId = LibraryId.Parse(libraryText);
        if (!await _rewriter.IsRewriteEnabledAsync(libraryId, cancellationToken))
        {
            return Result<IReadOnlyList<string>>.Success([]);
        }

        Result<SearchRewritePlan> plan = await _rewriter.BuildRewritePlanAsync(query,
            new SearchRewriteOptions(libraryId), cancellationToken);
        return plan.IsSuccess
            ? Result<IReadOnlyList<string>>.Success(plan.Value.ExpandedQueries)
            : Result<IReadOnlyList<string>>.Failure(plan.ErrorCode!, plan.ErrorMessage!);
    }

    public async Task<Result<IReadOnlyList<LibraryItemRow>>> ResolveRowsByCitationKeysAsync(
        IReadOnlyCollection<string> citationKeys,
        CancellationToken cancellationToken = default)
    {
        // Preserve first-occurrence order of the requested keys; duplicates and
        // blanks never reach SQL.
        List<string> orderedKeys = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string key in citationKeys)
        {
            string trimmed = key.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
            {
                orderedKeys.Add(trimmed);
            }
        }

        if (orderedKeys.Count == 0)
        {
            return Result<IReadOnlyList<LibraryItemRow>>.Success([]);
        }

        try
        {
            await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
            await connection.OpenAsync(cancellationToken);
            IEnumerable<CitationKeyItemRow> pairs = await connection.QueryAsync<CitationKeyItemRow>(
                """
                select citation_key as CitationKey, item_id as ItemId
                from items
                where citation_key in @Keys
                  and deleted_at is null
                  and merged_into_item_id is null;
                """,
                new { Keys = orderedKeys.ToArray() });
            Dictionary<string, ItemId> idByKey = new(StringComparer.Ordinal);
            foreach (CitationKeyItemRow pair in pairs)
            {
                idByKey[pair.CitationKey] = ItemId.Parse(pair.ItemId);
            }

            List<ItemId> orderedIds = new();
            foreach (string key in orderedKeys)
            {
                if (idByKey.TryGetValue(key, out ItemId itemId))
                {
                    orderedIds.Add(itemId);
                }
            }

            if (orderedIds.Count == 0)
            {
                return Result<IReadOnlyList<LibraryItemRow>>.Success([]);
            }

            Result<IReadOnlyList<LibraryItemRow>> rows = await GetRowsByIdsAsync(orderedIds, cancellationToken);
            if (rows.IsFailure)
            {
                return rows;
            }

            Dictionary<ItemId, LibraryItemRow> rowById = rows.Value.ToDictionary(row => row.ItemId);
            List<LibraryItemRow> ordered = new(orderedIds.Count);
            foreach (ItemId itemId in orderedIds)
            {
                if (rowById.TryGetValue(itemId, out LibraryItemRow? row))
                {
                    ordered.Add(row);
                }
            }

            return Result<IReadOnlyList<LibraryItemRow>>.Success(ordered);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.library-item-query"))
        {
            return Result<IReadOnlyList<LibraryItemRow>>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    public async Task<Result<BibliographicSearchFilterOptions>> GetSearchFilterOptionsAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
            await connection.OpenAsync(cancellationToken);
            const string activeItems = "from items i where i.deleted_at is null and i.merged_into_item_id is null";
            List<string> itemTypes = (await connection.QueryAsync<string>(
                $"select distinct i.item_type as Value {activeItems} order by i.item_type;")).ToList();
            List<string> itemStatuses = (await connection.QueryAsync<string>(
                $"select distinct coalesce(i.status, 'unset') as Value {activeItems} order by Value;")).ToList();
            List<string> ocrStatuses = (await connection.QueryAsync<string>(
                $"""
                 select distinct {PrimaryDocumentOcrIndexStatusExpression("i.item_id")} as Value
                 {activeItems} order by Value;
                 """)).ToList();
            IReadOnlyList<CollectionOptionRow> collectionRows = (await connection.QueryAsync<CollectionOptionRow>(
                """
                select c.collection_id as CollectionId, c.name as Name
                from collections c
                where c.library_id = (select library_id from library_metadata order by created_at, library_id limit 1)
                order by c.name collate binary, c.collection_id;
                """)).ToArray();
            return Result<BibliographicSearchFilterOptions>.Success(new BibliographicSearchFilterOptions(
                itemTypes.Select(value => new SearchFilterOption(value, CslItemTypeDisplayNames.For(value)))
                    .ToArray(),
                itemStatuses.Select(value => new SearchFilterOption(value,
                        string.Equals(value, "unset", StringComparison.Ordinal) ? "未设置" : value))
                    .ToArray(),
                ocrStatuses.Select(value =>
                        new SearchFilterOption(value, PrimaryDocumentOcrIndexState.FromValue(value).ChineseLabel))
                    .ToArray(),
                collectionRows.Select(row => new SearchFilterOption(row.CollectionId, row.Name)).ToArray()));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.library-item-query"))
        {
            return Result<BibliographicSearchFilterOptions>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    private static (string Sql, Dictionary<string, object?> Parameters) BuildSearchFilter(
        BibliographicItemSearch search, IReadOnlyList<string>? rewrittenQueries)
    {
        (List<string> clauses, Dictionary<string, object?> parameters) = BuildFilterClauses(search.Filters, "F");
        if (search.ExcludeGeneralItems)
        {
            // Pushed into the WHERE so the caller's limit counts post-filter
            // rows: general items are not citable (the same rule export and
            // pick validation enforce) and must not consume result slots.
            clauses.Add("i.item_type <> 'general'");
        }

        if (!string.IsNullOrWhiteSpace(search.Query))
        {
            // Free text covers title, citation key, creators, identifiers, the
            // publication (journal/container) title and the issued year
            // (issue #14: BBT/TexPile search parity for year and venue).
            IReadOnlyList<string> queries = rewrittenQueries is { Count: > 0 } ? rewrittenQueries : [search.Query];
            List<string> alternatives = [];
            foreach (string query in queries.Distinct(StringComparer.Ordinal))
            {
                string key = "Q" + alternatives.Count.ToString(CultureInfo.InvariantCulture);
                alternatives.Add($"""
                                  (instr(lower(i.title), @{key}) > 0
                                   or instr(lower(i.citation_key), @{key}) > 0
                                   or instr(lower(i.creators_json), @{key}) > 0
                                   or instr(lower(coalesce(i.publication_title, '')), @{key}) > 0
                                   or instr(i.date, @{key}) > 0
                                   or i.item_id in (select issued_date.item_id from item_dates issued_date
                                                    where issued_date.role = 'issued'
                                                      and (instr(lower(coalesce(issued_date.literal, '')), @{key}) > 0
                                                           or instr(issued_date.date_parts_json, @{key}) > 0))
                                   or i.item_id in (select ident.item_id from item_identifiers ident
                                                    where instr(lower(ident.value), @{key}) > 0
                                                       or instr(lower(ident.scheme), @{key}) > 0))
                                  """);
                parameters[key] = query.Trim().ToLowerInvariant();
            }

            clauses.Insert(0, "(" + string.Join(" or ", alternatives) + ")");
        }

        string sql = clauses.Count == 0 ? "" : "and " + string.Join(" and ", clauses) + " ";
        return (sql, parameters);
    }

    internal static (string Sql, Dictionary<string, object?> Parameters) BuildFilterSql(
        IReadOnlyList<BibliographicSearchFilter> filters, string parameterPrefix)
    {
        (List<string> clauses, Dictionary<string, object?> parameters) =
            BuildFilterClauses(filters, parameterPrefix, true);
        string sql = clauses.Count == 0 ? "" : "and " + string.Join(" and ", clauses) + " ";
        return (sql, parameters);
    }

    private static (List<string> Clauses, Dictionary<string, object?> Parameters) BuildFilterClauses(
        IReadOnlyList<BibliographicSearchFilter> filters, string parameterPrefix, bool scopeToOuterItem = false)
    {
        List<string> clauses = new();
        Dictionary<string, object?> parameters = new(StringComparer.Ordinal);
        int sequence = 0;
        foreach (BibliographicSearchFilter filter in filters)
        {
            if (string.IsNullOrWhiteSpace(filter.Value))
            {
                continue;
            }

            string name = $"{parameterPrefix}{sequence++}";
            switch (filter.Key)
            {
                case BibliographicSearchFilterKeys.Title:
                    clauses.Add($"instr(lower(i.title), @{name}) > 0");
                    parameters[name] = filter.Value.Trim().ToLowerInvariant();
                    break;
                case BibliographicSearchFilterKeys.Author:
                    clauses.Add(
                        scopeToOuterItem
                            ? $"""
                               exists (select 1 from item_creators c
                                       where c.item_id = i.item_id
                                         and instr(lower(coalesce(c.literal, '') || ' ' || coalesce(c.given, '') || ' ' ||
                                                         coalesce(c.particles, '') || ' ' || coalesce(c.family, '') || ' ' ||
                                                         coalesce(c.suffix, '')), @{name}) > 0)
                               """
                            : $"""
                               i.item_id in (select c.item_id from item_creators c
                                             where instr(lower(coalesce(c.literal, '') || ' ' || coalesce(c.given, '') || ' ' ||
                                                               coalesce(c.particles, '') || ' ' || coalesce(c.family, '') || ' ' ||
                                                               coalesce(c.suffix, '')), @{name}) > 0)
                               """);
                    parameters[name] = filter.Value.Trim().ToLowerInvariant();
                    break;
                case BibliographicSearchFilterKeys.Identifier:
                    clauses.Add(
                        scopeToOuterItem
                            ? $"""
                               exists (select 1 from item_identifiers ident
                                       where ident.item_id = i.item_id
                                         and (instr(lower(ident.value), @{name}) > 0
                                              or instr(lower(ident.scheme), @{name}) > 0))
                               """
                            : $"""
                               i.item_id in (select ident.item_id from item_identifiers ident
                                             where instr(lower(ident.value), @{name}) > 0
                                                or instr(lower(ident.scheme), @{name}) > 0)
                               """);
                    parameters[name] = filter.Value.Trim().ToLowerInvariant();
                    break;
                case BibliographicSearchFilterKeys.ItemType:
                    clauses.Add($"i.item_type = @{name}");
                    parameters[name] = filter.Value.Trim();
                    break;
                case BibliographicSearchFilterKeys.ItemStatus:
                    clauses.Add($"coalesce(i.status, 'unset') = @{name}");
                    parameters[name] = filter.Value.Trim();
                    break;
                case BibliographicSearchFilterKeys.Citable:
                    clauses.Add(string.Equals(filter.Value, "true", StringComparison.OrdinalIgnoreCase)
                        ? "(i.item_type <> 'general' or length(trim(i.title)) > 0)"
                        : "(i.item_type = 'general' and length(trim(i.title)) = 0)");
                    break;
                case BibliographicSearchFilterKeys.PrimaryDocumentOcrIndexStatus:
                    clauses.Add($"{PrimaryDocumentOcrIndexStatusExpression("i.item_id")} = @{name}");
                    parameters[name] = filter.Value.Trim();
                    break;
                case BibliographicSearchFilterKeys.Tag:
                    clauses.Add(
                        $"i.item_id in (select tm.item_id from item_tag_memberships tm where tm.tag = @{name})");
                    parameters[name] = filter.Value.Trim();
                    break;
                case BibliographicSearchFilterKeys.CollectionId:
                    clauses.Add(
                        $"i.item_id in (select ic.item_id from item_collections ic where ic.collection_id = @{name})");
                    parameters[name] = filter.Value.Trim();
                    break;
                default:
                    continue;
            }
        }

        return (clauses, parameters);
    }

    private static string PrimaryDocumentOcrIndexStatusExpression(string itemIdSql)
    {
        return $"""
                coalesce((select {DocumentOcrIndexStatusExpression("primary_di.document_instance_id")}
                          from document_instances primary_di
                          where primary_di.item_id = {itemIdSql} and primary_di.is_primary = 1
                          limit 1), 'no_primary_document')
                """;
    }

    private static string DocumentOcrIndexStatusExpression(string documentIdSql)
    {
        return $"""
                case
                  when (select r.state from ocr_runs r where r.document_instance_id = {documentIdSql}
                        and r.hidden = 0 order by r.created_at desc, r.ocr_run_id desc limit 1)
                       in ('failed', 'completed_with_errors') then 'ocr_failed'
                  when (select r.state from ocr_runs r where r.document_instance_id = {documentIdSql}
                        and r.hidden = 0 order by r.created_at desc, r.ocr_run_id desc limit 1) = 'running'
                       then 'ocr_running'
                  when not exists (select 1 from document_tree_revisions revision
                                   where revision.document_instance_id = {documentIdSql}
                                     and revision.status = 'committed' and revision.is_current = 1) then 'no_ocr'
                  when exists (select 1 from search_index_status search_status
                               where search_status.scope_type = 'document_instance'
                                 and search_status.scope_id = {documentIdSql}
                                 and search_status.status = 'current') then 'indexed'
                  else 'ocr_not_indexed'
                end
                """;
    }

    public async Task<Result<int>> CountUntaggedItemsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
            await connection.OpenAsync(cancellationToken);
            int count = await connection.ExecuteScalarAsync<int>(
                """
                select count(1)
                from items i
                where i.deleted_at is null
                  and i.merged_into_item_id is null
                  and not exists (select 1 from item_tag_memberships utm where utm.item_id = i.item_id);
                """);
            return Result<int>.Success(count);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.library-item-query"))
        {
            return Result<int>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    public async Task<Result<IReadOnlyList<ItemId>>> GetItemIdsByDocumentInstanceIdsAsync(
        IReadOnlyCollection<DocumentInstanceId> documentInstanceIds,
        CancellationToken cancellationToken = default)
    {
        Result<IReadOnlyDictionary<DocumentInstanceId, ItemId>> pairs =
            await GetDocumentItemIdsAsync(documentInstanceIds, cancellationToken);
        return pairs.IsFailure
            ? Result<IReadOnlyList<ItemId>>.Failure(pairs.ErrorCode!, pairs.ErrorMessage!)
            : Result<IReadOnlyList<ItemId>>.Success(pairs.Value.Values.Distinct().ToArray());
    }

    public async Task<Result<IReadOnlyDictionary<DocumentInstanceId, ItemId>>> GetDocumentItemIdsAsync(
        IReadOnlyCollection<DocumentInstanceId> documentInstanceIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentInstanceIds);
        cancellationToken.ThrowIfCancellationRequested();
        if (documentInstanceIds.Count == 0)
        {
            return Result<IReadOnlyDictionary<DocumentInstanceId, ItemId>>.Success(
                new Dictionary<DocumentInstanceId, ItemId>());
        }

        try
        {
            await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
            await connection.OpenAsync(cancellationToken);
            string ids = JsonSerializer.Serialize(documentInstanceIds.Select(static id => id.ToString()).Distinct());
            IEnumerable<DocumentItemDbRow> rows = await connection.QueryAsync<DocumentItemDbRow>(
                new CommandDefinition(
                    """
                    select document_instance_id as DocumentInstanceId, item_id as ItemId
                    from document_instances
                    where document_instance_id in (select value from json_each(@Ids));
                    """, new { Ids = ids }, cancellationToken: cancellationToken));
            return Result<IReadOnlyDictionary<DocumentInstanceId, ItemId>>.Success(rows.ToDictionary(
                static row => DocumentInstanceId.Parse(row.DocumentInstanceId),
                static row => ItemId.Parse(row.ItemId)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.library-item-query"))
        {
            return Result<IReadOnlyDictionary<DocumentInstanceId, ItemId>>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    private sealed class DocumentItemDbRow
    {
        public string DocumentInstanceId { get; set; } = "";
        public string ItemId { get; set; } = "";
    }

    public async Task<Result<DocumentNavigationRow?>> GetDocumentNavigationAsync(
        DocumentInstanceId documentInstanceId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
            await connection.OpenAsync(cancellationToken);
            DocumentNavigationDbRow? row = await connection.QuerySingleOrDefaultAsync<DocumentNavigationDbRow>(
                """
                select di.item_id as ItemId,
                       di.document_instance_id as DocumentInstanceId,
                       di.file_asset_id as FileAssetId,
                       coalesce(fa.file_name, '') as FileName,
                       coalesce(fa.original_path, '') as SourcePath,
                       (select count(1) from pages p where p.document_instance_id = di.document_instance_id) as PageCount,
                       (select count(1) from search_units su
                        where su.document_instance_id = di.document_instance_id and su.status = 'current') as SearchUnitCount,
                       coalesce((select sis.status from search_index_status sis
                                 where sis.scope_type = 'document_instance'
                                   and sis.scope_id = di.document_instance_id), 'not_indexed') as IndexStatus
                from document_instances di
                left join file_assets fa on fa.file_asset_id = di.file_asset_id
                where di.document_instance_id = @DocumentInstanceId;
                """,
                new { DocumentInstanceId = documentInstanceId.ToString() });
            return Result<DocumentNavigationRow?>.Success(row is null
                ? null
                : new DocumentNavigationRow(
                    ItemId.Parse(row.ItemId),
                    DocumentInstanceId.Parse(row.DocumentInstanceId),
                    NullIfWhiteSpace(row.FileAssetId),
                    row.FileName,
                    row.SourcePath,
                    row.PageCount,
                    row.SearchUnitCount,
                    row.IndexStatus));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.library-item-query"))
        {
            return Result<DocumentNavigationRow?>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    private async Task<(Result<IReadOnlyList<LibraryItemRow>> Result, bool HasMore)> QueryPageAsync(
        int? limit,
        LibraryItemCursor? after,
        QueryScope scope,
        CancellationToken cancellationToken,
        IReadOnlyCollection<ItemId>? itemIds = null,
        IReadOnlyList<string>? requiredTags = null,
        CollectionId? requiredCollection = null,
        bool untaggedOnly = false,
        string extraFilter = "",
        Dictionary<string, object?>? extraParameters = null)
    {
        try
        {
            await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
            await connection.OpenAsync(cancellationToken);
            return await QueryPageCoreAsync(connection, null, limit, after, scope, cancellationToken,
                itemIds, requiredTags, requiredCollection, untaggedOnly, extraFilter, extraParameters);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.library-item-query"))
        {
            return (Result<IReadOnlyList<LibraryItemRow>>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}"), false);
        }
    }

    /// <summary>
    /// Page query over an already-open connection. Every statement binds the caller's optional
    /// transaction, so a caller that opened a read transaction (the watermarked catalog path)
    /// reads its page, enrichment and watermark from one SQLite snapshot.
    /// </summary>
    private async Task<(Result<IReadOnlyList<LibraryItemRow>> Result, bool HasMore)> QueryPageCoreAsync(
        SqliteConnection connection,
        DbTransaction? transaction,
        int? limit,
        LibraryItemCursor? after,
        QueryScope scope,
        CancellationToken cancellationToken,
        IReadOnlyCollection<ItemId>? itemIds = null,
        IReadOnlyList<string>? requiredTags = null,
        CollectionId? requiredCollection = null,
        bool untaggedOnly = false,
        string extraFilter = "",
        Dictionary<string, object?>? extraParameters = null)
    {
        bool probeHasMore = limit is not null;
        int take = limit is null ? int.MaxValue : limit.Value + 1;
        string itemIdFilter = itemIds is null
            ? ""
            : "and i.item_id in @ItemIds ";
        string lifecycleClause = scope == QueryScope.Trash
            ? "and i.deleted_at is not null and i.merged_into_item_id is null"
            : "and i.deleted_at is null and i.merged_into_item_id is null";
        string tagFilter = BuildTagFilter(requiredTags);
        string collectionFilter = requiredCollection is null
            ? ""
            : """
              and i.item_id in (
                  select ic.item_id
                  from item_collections ic
                  where ic.collection_id = @RequiredCollectionId
              )
              """;
        string untaggedFilter = untaggedOnly
            ? """
              and not exists (
                  select 1 from item_tag_memberships utm where utm.item_id = i.item_id
              )
              """
            : "";
        string keysetClause = after is null
            ? ""
            : "and (i.created_at, i.item_id) < (@AfterCreatedAt, @AfterItemId) ";
        DynamicParameters parameters = new();
        parameters.Add("Limit", take);
        if (after is not null)
        {
            parameters.Add("AfterCreatedAt", after.CreatedAt);
            parameters.Add("AfterItemId", after.ItemId.ToString());
        }

        parameters.Add("ItemIds", itemIds?.Select(static id => id.ToString()).ToArray());
        parameters.Add("RequiredTags", requiredTags?.ToArray());
        parameters.Add("RequiredTagCount", requiredTags?.Count ?? 0);
        parameters.Add("RequiredCollectionId", requiredCollection?.ToString());
        if (extraParameters is not null)
        {
            foreach (KeyValuePair<string, object?> pair in extraParameters)
            {
                parameters.Add(pair.Key, pair.Value);
            }
        }

        IEnumerable<CoreRow> rows = await connection.QueryAsync<CoreRow>(
            string.Format(CultureInfo.InvariantCulture, CoreRowSqlTemplate, itemIdFilter, lifecycleClause,
                tagFilter, extraFilter, keysetClause, collectionFilter, untaggedFilter),
            parameters, transaction);

        CoreRow[] coreRows = rows.ToArray();
        bool hasMore = probeHasMore && coreRows.Length > limit;
        if (probeHasMore && coreRows.Length > limit)
        {
            coreRows = coreRows.Take(limit.Value).ToArray();
        }

        if (coreRows.Length == 0)
        {
            return (Result<IReadOnlyList<LibraryItemRow>>.Success([]), false);
        }

        string[] itemIdTexts = coreRows.Select(static row => row.ItemId).ToArray();
        string[] docIdTexts = coreRows
            .Select(static row => row.DocumentInstanceId)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Dictionary<string, string> authorsByItem = (await connection.QueryAsync<AuthorRow>(
                AuthorRowSql, new { ItemIds = itemIdTexts }, transaction))
            .GroupBy(static row => row.ItemId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => string.Join(", ", group
                .Select(row =>
                    ItemCreatorNameFormatter.Format(row.Family, row.Given, row.Literal, row.Suffix, row.Particles))
                .Where(name => !string.IsNullOrWhiteSpace(name))), StringComparer.Ordinal);
        Dictionary<string, string> issuedDates = (await connection.QueryAsync<IssuedDateRow>(
                IssuedDateRowSql, new { ItemIds = itemIdTexts }, transaction))
            .GroupBy(static row => row.ItemId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First().Literal, StringComparer.Ordinal);

        Dictionary<string, int> pageCounts = ToCountMap(await connection.QueryAsync<DocCountRow>(
            PageCountSql, new { DocIds = docIdTexts }, transaction));
        Dictionary<string, int> searchUnitCounts = ToCountMap(await connection.QueryAsync<DocCountRow>(
            SearchUnitCountSql, new { DocIds = docIdTexts }, transaction));
        HashSet<string> currentLayouts = (await connection.QueryAsync<string>(CurrentLayoutSql,
            new { DocIds = docIdTexts }, transaction)).ToHashSet(StringComparer.Ordinal);
        HashSet<string> documentsWithOcrText = (await connection.QueryAsync<string>(OcrTextDocumentSql,
            new { DocIds = docIdTexts }, transaction)).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, string> indexStatusByDoc = (await connection.QueryAsync<IndexStatusRow>(
                IndexStatusSql, new { DocIds = docIdTexts }, transaction))
            .ToDictionary(static row => row.DocumentInstanceId, static row => row.IndexStatus,
                StringComparer.Ordinal);
        Dictionary<string, string> latestOcrStateByDoc = (await connection.QueryAsync<LatestOcrStateRow>(
                LatestOcrStateSql, new { DocIds = docIdTexts }, transaction))
            .ToDictionary(static row => row.DocumentInstanceId, static row => row.State,
                StringComparer.Ordinal);
        Dictionary<string, string> latestOcrErrorByDoc = (await connection.QueryAsync<LatestOcrErrorRow>(
                LatestOcrErrorSql, new { DocIds = docIdTexts }, transaction))
            .GroupBy(static row => row.DocumentInstanceId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First().ErrorMessage,
                StringComparer.Ordinal);

        List<LibraryItemRow> models = new(coreRows.Length);
        foreach (CoreRow row in coreRows)
        {
            int pageCount = row.DocumentInstanceId is not null &&
                            pageCounts.TryGetValue(row.DocumentInstanceId, out int pages)
                ? pages
                : 0;
            int searchUnitCount = row.DocumentInstanceId is not null &&
                                  searchUnitCounts.TryGetValue(row.DocumentInstanceId, out int units)
                ? units
                : 0;
            string indexStatus = row.DocumentInstanceId is not null &&
                                 indexStatusByDoc.TryGetValue(row.DocumentInstanceId, out string? status)
                ? status
                : "not_indexed";
            string? latestState = row.DocumentInstanceId is not null &&
                                  latestOcrStateByDoc.TryGetValue(row.DocumentInstanceId, out string? state)
                ? state
                : null;
            string? latestError = row.DocumentInstanceId is not null &&
                                  latestOcrErrorByDoc.TryGetValue(row.DocumentInstanceId, out string? error)
                ? error
                : null;

            authorsByItem.TryGetValue(row.ItemId, out string? authors);
            issuedDates.TryGetValue(row.ItemId, out string? issuedLiteral);

            models.Add(new LibraryItemRow(
                ItemId.Parse(row.ItemId),
                row.Title,
                row.ItemType,
                string.IsNullOrWhiteSpace(authors) ? FormatCreators(row.CreatorsJson) : authors,
                string.IsNullOrWhiteSpace(issuedLiteral) ? NullIfWhiteSpace(row.Date) : issuedLiteral,
                NullIfWhiteSpace(row.PublicationTitle),
                NullIfWhiteSpace(row.Publisher),
                string.IsNullOrWhiteSpace(row.DocumentInstanceId)
                    ? null
                    : DocumentInstanceId.Parse(row.DocumentInstanceId),
                NullIfWhiteSpace(row.LinkedFileName),
                NullIfWhiteSpace(row.FileAssetId),
                row.SourcePath,
                row.CreatedAt,
                pageCount,
                searchUnitCount,
                row.DocumentInstanceId is not null && documentsWithOcrText.Contains(row.DocumentInstanceId),
                PrimaryDocumentOcrIndexState.Resolve(row.DocumentInstanceId is not null, latestState, latestError,
                    row.DocumentInstanceId is not null && currentLayouts.Contains(row.DocumentInstanceId),
                    string.Equals(indexStatus, "current", StringComparison.Ordinal)),
                indexStatus,
                NullIfWhiteSpace(row.DeletedAt),
                NullIfWhiteSpace(row.MergedIntoItemId),
                ParseTags(row.TagsJson)));
        }

        return (Result<IReadOnlyList<LibraryItemRow>>.Success(models), hasMore);
    }

    private const string CoreRowSqlTemplate =
        """
        select
            i.item_id as ItemId,
            i.title as Title,
            i.item_type as ItemType,
            i.creators_json as CreatorsJson,
            i.date as Date,
            i.publication_title as PublicationTitle,
            i.publisher as Publisher,
            i.created_at as CreatedAt,
            i.deleted_at as DeletedAt,
            i.merged_into_item_id as MergedIntoItemId,
            i.tags_json as TagsJson,
            di.document_instance_id as DocumentInstanceId,
            fa.file_name as LinkedFileName,
            fa.file_asset_id as FileAssetId,
            coalesce(fa.original_path, '') as SourcePath
        from items i
        left join document_instances di on di.item_id = i.item_id and di.is_primary = 1
        left join file_assets fa on fa.file_asset_id = di.file_asset_id
        where 1 = 1
          {1}
          {4}
          {0}
          {2}
          {5}
          {6}
          {3}
        order by i.created_at desc, i.item_id desc
        limit @Limit;
        """;

    private const string AuthorRowSql =
        """
        select
            c.item_id as ItemId,
            c.family as Family, c.given as Given, c.literal as Literal,
            c.suffix as Suffix, c.particles as Particles
        from item_creators c
        where c.item_id in @ItemIds and c.role = 'author'
        order by c.item_id, c.sequence_index, c.creator_id;
        """;

    private const string IssuedDateRowSql =
        """
        select item_id as ItemId, literal as Literal
        from item_dates
        where item_id in @ItemIds and role = 'issued';
        """;

    private const string PageCountSql =
        """
        select document_instance_id as DocumentInstanceId, count(1) as Value
        from pages
        where document_instance_id in @DocIds
        group by document_instance_id;
        """;

    private const string SearchUnitCountSql =
        """
        select document_instance_id as DocumentInstanceId, count(1) as Value
        from search_units
        where document_instance_id in @DocIds and status = 'current'
        group by document_instance_id;
        """;

    private const string IndexStatusSql =
        """
        select scope_id as DocumentInstanceId, status as IndexStatus
        from search_index_status
        where scope_type = 'document_instance' and scope_id in @DocIds;
        """;

    private const string CurrentLayoutSql =
        """
        select di.document_instance_id
        from document_instances di
        where di.document_instance_id in @DocIds
          and exists (
              select 1 from document_tree_revisions r
              where r.document_instance_id = di.document_instance_id
                and r.status = 'committed' and r.is_current = 1
          );
        """;

    private const string OcrTextDocumentSql =
        """
        select di.document_instance_id
        from document_instances di
        where di.document_instance_id in @DocIds
          and exists (
              select 1
              from document_tree_revisions r
              join document_boxes b on b.tree_revision_id = r.tree_revision_id
              where r.document_instance_id = di.document_instance_id
                and r.status = 'committed'
                and r.is_current = 1
                and b.suppressed = 0
                and b.payload_json is not null
                and json_valid(b.payload_json) = 1
                and (
                    length(trim(coalesce(json_extract(b.payload_json, '$.markdown'), ''))) > 0
                    or length(trim(coalesce(json_extract(b.payload_json, '$.latex'), ''))) > 0
                    or length(trim(coalesce(json_extract(b.payload_json, '$.code'), ''))) > 0
                    or length(trim(coalesce(json_extract(b.payload_json, '$.description'), ''))) > 0
                )
          );
        """;

    private const string LatestOcrStateSql =
        """
        select document_instance_id as DocumentInstanceId, state as State
        from (
            select r.document_instance_id, r.state,
                   row_number() over (
                       partition by r.document_instance_id
                       order by r.created_at desc, r.ocr_run_id desc) as rn
            from ocr_runs r
            where r.document_instance_id in @DocIds and r.hidden = 0
        )
        where rn = 1;
        """;

    private const string LatestOcrErrorSql =
        """
        select document_instance_id as DocumentInstanceId, error_message as ErrorMessage
        from (
            select r.document_instance_id, pr.error_message,
                   row_number() over (
                       partition by r.document_instance_id
                       order by r.created_at desc, r.ocr_run_id desc, pr.created_at desc) as rn
            from ocr_runs r
            join ocr_page_results pr on pr.ocr_run_id = r.ocr_run_id
            where r.document_instance_id in @DocIds and r.hidden = 0
              and length(trim(coalesce(pr.error_message, ''))) > 0
        )
        where rn = 1;
        """;

    private static Dictionary<string, int> ToCountMap(IEnumerable<DocCountRow> rows)
    {
        return rows.ToDictionary(static row => row.DocumentInstanceId, static row => row.Value,
            StringComparer.Ordinal);
    }

    private static string BuildTagFilter(IReadOnlyList<string>? requiredTags)
    {
        if (requiredTags is null || requiredTags.Count == 0)
        {
            return "";
        }

        return """
               and i.item_id in (
                   select item_id
                   from item_tag_memberships
                   where tag in @RequiredTags
                   group by item_id
                   having count(distinct tag) = @RequiredTagCount
               )
               """;
    }

    private static IReadOnlyList<string> ParseTags(string? tagsJson)
    {
        if (string.IsNullOrWhiteSpace(tagsJson))
        {
            return Array.Empty<string>();
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(tagsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            return document.RootElement.EnumerateArray()
                .Select(element => element.GetString())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string? NullIfWhiteSpace(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string FormatCreators(string creatorsJson)
    {
        try
        {
            using JsonDocument document =
                JsonDocument.Parse(string.IsNullOrWhiteSpace(creatorsJson) ? "[]" : creatorsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return string.Empty;
            }

            return string.Join(", ", document.RootElement.EnumerateArray()
                .Select(element =>
                    element.TryGetProperty("name", out JsonElement name) ? name.GetString() :
                    element.TryGetProperty("Name", out JsonElement upperName) ? upperName.GetString() :
                    null)
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        }
        catch
        {
            return string.Empty;
        }
    }

    private sealed class CollectionOptionRow
    {
        public string CollectionId { get; init; } = "";
        public string Name { get; init; } = "";
    }

    private sealed class CitationKeyItemRow
    {
        public string CitationKey { get; init; } = "";
        public string ItemId { get; init; } = "";
    }

    private sealed class CoreRow
    {
        public string ItemId { get; init; } = "";
        public string Title { get; init; } = "";
        public string ItemType { get; init; } = "";
        public string CreatorsJson { get; init; } = "[]";
        public string? Date { get; init; }
        public string? PublicationTitle { get; init; }
        public string? Publisher { get; init; }
        public string CreatedAt { get; init; } = "";
        public string? DeletedAt { get; init; }
        public string? MergedIntoItemId { get; init; }
        public string TagsJson { get; init; } = "[]";
        public string? DocumentInstanceId { get; init; }
        public string? LinkedFileName { get; init; }
        public string? FileAssetId { get; init; }
        public string SourcePath { get; init; } = "";
    }

    private sealed class AuthorRow
    {
        public string ItemId { get; init; } = "";
        public string? Family { get; init; }
        public string? Given { get; init; }
        public string? Literal { get; init; }
        public string? Suffix { get; init; }
        public string? Particles { get; init; }
    }

    private sealed class IssuedDateRow
    {
        public string ItemId { get; init; } = "";
        public string Literal { get; init; } = "";
    }

    private sealed class DocCountRow
    {
        public string DocumentInstanceId { get; init; } = "";
        public int Value { get; init; }
    }

    private sealed class IndexStatusRow
    {
        public string DocumentInstanceId { get; init; } = "";
        public string IndexStatus { get; init; } = "";
    }

    private sealed class LatestOcrStateRow
    {
        public string DocumentInstanceId { get; init; } = "";
        public string State { get; init; } = "";
    }

    private sealed class LatestOcrErrorRow
    {
        public string DocumentInstanceId { get; init; } = "";
        public string ErrorMessage { get; init; } = "";
    }

    private sealed class DocumentNavigationDbRow
    {
        public string ItemId { get; init; } = "";
        public string DocumentInstanceId { get; init; } = "";
        public string? FileAssetId { get; init; }
        public string FileName { get; init; } = "";
        public string SourcePath { get; init; } = "";
        public int PageCount { get; init; }
        public int SearchUnitCount { get; init; }
        public string IndexStatus { get; init; } = "";
    }
}
