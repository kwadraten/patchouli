using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Database;
using Patchouli.UseCases.Browse;

namespace Patchouli.Infrastructure.LibraryIdentity;

/// <summary>One snapshot, bounded page, SQL-side filters/totals. No offset and no per-row calls.</summary>
public sealed class LibraryItemBrowser(SqliteConnectionFactory factory)
{
    internal static (string Sql, Dictionary<string, object> Parameters) PageSql(LibraryBrowseRequest request,
        string library)
    {
        (string Sql, Dictionary<string, object> Parameters) filter = LibraryBrowseSql.Filters(request.Filters);
        Dictionary<string, object> parameters = filter.Parameters;
        parameters["Library"] = library;
        parameters["Limit"] = request.Limit + 1;
        string predicates = "library_id = @Library and deleted_at is null and merged_into_item_id is null" + filter.Sql;
        if (!string.IsNullOrWhiteSpace(request.Query))
        {
            predicates += " and " + LibraryBrowseSql.Search;
            parameters["Pattern"] = request.Query.ToLowerInvariant();
        }

        string keyset = "";
        if (request.After is { } after)
        {
            // <= supplies a genuine updated_at index range; the second predicate keeps ASC id ties exact.
            keyset = " and updated_at <= @AfterUpdated and (updated_at < @AfterUpdated or item_id > @AfterItem)";
            parameters["AfterUpdated"] = after.UpdatedAt;
            parameters["AfterItem"] = after.ItemId.ToString();
        }

        return ($"""
                 with paged_items as (
                   select item_id, title, item_type, status, citation_key, updated_at
                   from items indexed by idx_items_active_browse where {predicates}{keyset}
                   order by updated_at desc, item_id asc limit @Limit
                 )
                 select item_id as ItemId, title as Title, item_type as ItemType, status as Status,
                        citation_key as CitationKey, updated_at as UpdatedAt,
                        {LibraryBrowseSql.PrimaryOcr("paged_items.item_id")} as Ocr
                 from paged_items order by updated_at desc, item_id asc;
                 """, parameters);
    }

    public async Task<Result<LibraryBrowsePage>> BrowseAsync(LibraryBrowseRequest request,
        CancellationToken cancellationToken = default)
    {
        Result valid = LibraryBrowseValidation.Validate(request);
        if (valid.IsFailure)
        {
            return Result<LibraryBrowsePage>.Failure(valid.ErrorCode!, valid.ErrorMessage!);
        }

        await using SqliteConnection connection = factory.CreateReadConnection();
        await connection.OpenAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction(true);
        Identity identity = await connection.QuerySingleAsync<Identity>(new CommandDefinition(
            "select library_id as LibraryId, library_revision as Revision from library_metadata limit 1;",
            transaction: transaction, cancellationToken: cancellationToken));
        (string Sql, Dictionary<string, object> Parameters) query = PageSql(request, identity.LibraryId);
        (string Sql, Dictionary<string, object> Parameters) filter = LibraryBrowseSql.Filters(request.Filters);
        string predicate = "library_id = @Library and deleted_at is null and merged_into_item_id is null";
        int total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "select count(*) from items where " + predicate,
            query.Parameters, transaction, cancellationToken: cancellationToken));
        string matching = predicate + filter.Sql +
                          (string.IsNullOrWhiteSpace(request.Query) ? "" : " and " + LibraryBrowseSql.Search);
        int filtered = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "select count(*) from items where " + matching,
            query.Parameters, transaction, cancellationToken: cancellationToken));
        Row[] rows = (await connection.QueryAsync<Row>(new CommandDefinition(query.Sql, query.Parameters, transaction,
            cancellationToken: cancellationToken))).ToArray();
        bool more = rows.Length > request.Limit;
        Row[] page = rows.Take(request.Limit).ToArray();
        LibraryBrowseCursor? next =
            more ? new LibraryBrowseCursor(page[^1].UpdatedAt, ItemId.Parse(page[^1].ItemId)) : null;
        return Result<LibraryBrowsePage>.Success(new LibraryBrowsePage(page.Select(row =>
                new LibraryBrowseItem(ItemId.Parse(row.ItemId), row.Title, row.ItemType,
                    row.Status, row.CitationKey, DateTimeOffset.Parse(row.UpdatedAt, CultureInfo.InvariantCulture),
                    row.Ocr)).ToArray(), total, filtered, next,
            new LibraryWatermark(LibraryId.Parse(identity.LibraryId), identity.Revision)));
    }

    private sealed record Identity(string LibraryId, long Revision);

    private sealed class Row
    {
        public string ItemId { get; init; } = "";
        public string Title { get; init; } = "";
        public string ItemType { get; init; } = "";
        public string? Status { get; init; }
        public string? CitationKey { get; init; }
        public string UpdatedAt { get; init; } = "";
        public string Ocr { get; init; } = "";
    }
}
