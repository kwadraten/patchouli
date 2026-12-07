using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.UseCases.ItemRead;

namespace Patchouli.Infrastructure.Mcp;

public sealed partial class McpReadApi
{
    private const string ItemMetadataColumns = """
                                               item_id as ItemId, item_type as ItemType, citation_key as CitationKey, title as Title, subtitle as Subtitle,
                                               title_short as TitleShort, creators_json as CreatorsJson, date as Date, publication_title as PublicationTitle,
                                               container_title_short as ContainerTitleShort, collection_title as CollectionTitle, publisher as Publisher,
                                               place as Place, edition as Edition, genre as Genre, number as Number, chapter_number as ChapterNumber,
                                               volume as Volume, version as Version, issue as Issue, pages as Pages, language as Language, status as Status,
                                               note as Note, abstract as Abstract, tags_json as TagsJson, collections_json as CollectionsJson,
                                               custom_fields_json as CustomFieldsJson, updated_at as UpdatedAt, deleted_at as DeletedAt,
                                               merged_into_item_id as MergedIntoItemId
                                               """;

    internal static string ItemReadLookupSql(bool citationKey)
    {
        return
            $"select {ItemMetadataColumns} from items where {(citationKey ? "citation_key = @Key" : "item_id = @Id")} and library_id = @Library limit 1;";
    }

    private async Task<Result<McpItemMetadataResponse>> ReadActiveMetadataAsync(SqliteConnection connection, ItemId id,
        CancellationToken ct)
    {
        ItemRow? row = await connection.QuerySingleOrDefaultAsync<ItemRow>(new CommandDefinition(
            $"select {ItemMetadataColumns} from items where item_id = @Id and deleted_at is null and merged_into_item_id is null;",
            new { Id = id.ToString() }, cancellationToken: ct));
        return row is null
            ? Result<McpItemMetadataResponse>.Failure(AppErrorCodes.NotFound, "Item was not found.")
            : Result<McpItemMetadataResponse>.Success(await ReadMetadataChildrenAsync(connection, null, row,
                int.MaxValue, ct));
    }

    private static async Task<McpItemMetadataResponse> ReadMetadataChildrenAsync(SqliteConnection connection,
        SqliteTransaction? transaction,
        ItemRow row, int limit, CancellationToken ct)
    {
        var args = new { ItemId = row.ItemId, Limit = limit };
        McpItemIdentifier[] identifiers = (await connection.QueryAsync<IdentifierRow>(new CommandDefinition(
                "select lower(trim(scheme)) as Scheme, value as Value, note as Note from item_identifiers where item_id = @ItemId order by created_at, rowid limit @Limit;",
                args, transaction, cancellationToken: ct)))
            .Select(value => new McpItemIdentifier(value.Scheme, value.Value, value.Note)).ToArray();
        McpItemCreator[] creators = (await connection.QueryAsync<CreatorRow>(new CommandDefinition("""
            select role as Role, family as Family, given as Given, literal as Literal, suffix as Suffix,
                   particles as Particles, sequence_index as SequenceIndex
            from item_creators where item_id = @ItemId order by role, sequence_index, creator_id limit @Limit;
            """, args, transaction, cancellationToken: ct))).Select(value => value.ToCreator()).ToArray();
        McpItemDate[] dates = (await connection.QueryAsync<DateRow>(new CommandDefinition("""
            select role as Role, date_parts_json as DatePartsJson, circa as Circa, season as Season, literal as Literal
            from item_dates where item_id = @ItemId
            order by case role when 'issued' then 0 when 'accessed' then 1 else 2 end, role limit @Limit;
            """, args, transaction, cancellationToken: ct))).Select(value => value.ToDate()).ToArray();
        return row.ToResponse(creators.Length == 0 ? LegacyCreators(row) : creators,
            dates.Length == 0 ? LegacyDates(row) : dates, identifiers);
    }

    /// <summary>Fixed-number SQL reads under one SQLite read transaction; no filesystem or per-row probes.</summary>
    public async Task<Result<LibraryItemReadResult>> ReadItemAsync(LibraryItemReadRequest request,
        CancellationToken cancellationToken = default)
    {
        Result valid = LibraryItemReadValidation.Validate(request);
        if (valid.IsFailure)
        {
            return Result<LibraryItemReadResult>.Failure(valid.ErrorCode!, valid.ErrorMessage!);
        }

        await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
        await connection.OpenAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction(true);
        ItemReadIdentity identity = await connection.QuerySingleAsync<ItemReadIdentity>(new CommandDefinition(
            "select library_id as LibraryId, library_revision as Revision from library_metadata limit 1;",
            transaction: transaction, cancellationToken: cancellationToken));
        LibraryWatermark watermark = new(LibraryId.Parse(identity.LibraryId), identity.Revision);
        ItemRow? row = await connection.QuerySingleOrDefaultAsync<ItemRow>(new CommandDefinition(
            ItemReadLookupSql(request.CitationKey is not null),
            new { Id = request.ItemId?.ToString(), Key = request.CitationKey, Library = identity.LibraryId },
            transaction, cancellationToken: cancellationToken));
        if (row is null)
        {
            string? purged = request.ItemId is null
                ? null
                : await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                    "select purged_at from item_purge_records where item_id = @Id;",
                    new { Id = request.ItemId.Value.ToString() }, transaction, cancellationToken: cancellationToken));
            return Result<LibraryItemReadResult>.Success(new LibraryItemReadResult(watermark,
                purged is null ? LibraryItemReadState.NotFound : LibraryItemReadState.Purged,
                request.ItemId, null, null, ParseReadDate(purged), null, null, [], [], []));
        }

        ItemId id = ItemId.Parse(row.ItemId);
        if (row.MergedIntoItemId is not null || row.DeletedAt is not null)
        {
            return Result<LibraryItemReadResult>.Success(new LibraryItemReadResult(watermark,
                row.MergedIntoItemId is not null ? LibraryItemReadState.Merged : LibraryItemReadState.Trash,
                id, row.MergedIntoItemId is null ? null : ItemId.Parse(row.MergedIntoItemId),
                ParseReadDate(row.DeletedAt), null, ParseReadDate(row.UpdatedAt), null, [], [], []));
        }

        McpItemMetadataResponse metadata = await ReadMetadataChildrenAsync(connection, transaction, row,
            LibraryItemReadValidation.MaxRelatedRows + 1, cancellationToken);
        CollectionId[] collections = (await connection.QueryAsync<string>(new CommandDefinition("""
                select ic.collection_id from item_collections ic join collections c on c.collection_id = ic.collection_id
                where ic.item_id = @ItemId order by c.name collate binary, c.collection_id limit @Limit;
                """, new { ItemId = row.ItemId, Limit = LibraryItemReadValidation.MaxRelatedRows + 1 }, transaction,
            cancellationToken: cancellationToken))).Select(CollectionId.Parse).ToArray();
        LibraryItemDocumentLink[] documents = (await connection.QueryAsync<ItemDocumentLinkRow>(new CommandDefinition(
                """
                select document_instance_id as DocumentInstanceId, title as Title, is_primary as IsPrimary
                from document_instances where item_id = @ItemId order by is_primary desc, created_at, document_instance_id limit @Limit;
                """, new { ItemId = row.ItemId, Limit = LibraryItemReadValidation.MaxRelatedRows + 1 }, transaction,
                cancellationToken: cancellationToken)))
            .Select(value => new LibraryItemDocumentLink(DocumentInstanceId.Parse(value.DocumentInstanceId),
                value.Title, value.IsPrimary)).ToArray();
        if (metadata.Creators.Count > LibraryItemReadValidation.MaxRelatedRows || metadata.Dates.Count >
                                                                               LibraryItemReadValidation.MaxRelatedRows
                                                                               || metadata.Identifiers.Count >
                                                                               LibraryItemReadValidation
                                                                                   .MaxRelatedRows ||
                                                                               collections.Length >
                                                                               LibraryItemReadValidation
                                                                                   .MaxRelatedRows ||
                                                                               documents.Length >
                                                                               LibraryItemReadValidation.MaxRelatedRows)
        {
            return Result<LibraryItemReadResult>.Failure("item_read_too_large",
                "Item read exceeds the related-row bound.");
        }

        LibraryItemField[] fields = McpItemYamlCodec.Project(metadata, true).Select(field =>
            new LibraryItemField(field.Key, JsonSerializer.SerializeToElement(field.Value))).ToArray();
        LibraryItemMetadata typed = new(metadata.ItemId, metadata.ItemType, metadata.CitationKey, metadata.Title,
            metadata.Subtitle,
            metadata.TitleShort, metadata.CreatorsJson, metadata.Date, metadata.PublicationTitle,
            metadata.ContainerTitleShort,
            metadata.CollectionTitle, metadata.Publisher, metadata.Place, metadata.Edition, metadata.Genre,
            metadata.Number,
            metadata.ChapterNumber, metadata.Volume, metadata.Version, metadata.Issue, metadata.Pages,
            metadata.Language, metadata.Status,
            metadata.Note, metadata.Abstract, metadata.TagsJson, metadata.CollectionsJson, metadata.CustomFieldsJson,
            metadata.UpdatedAt,
            metadata.Creators.Select(value => new LibraryItemCreator(value.Role, value.Family, value.Given,
                value.Literal, value.Suffix, value.Particles, value.SequenceIndex, value.DisplayName)).ToArray(),
            metadata.Dates.Select(value =>
                    new LibraryItemDate(value.Role, value.DatePartsJson, value.Circa, value.Season, value.Literal))
                .ToArray(),
            metadata.Identifiers.Select(value => new LibraryItemIdentifier(value.Scheme, value.Value, value.Note))
                .ToArray());
        LibraryItemReadResult result = new(watermark, LibraryItemReadState.Active, id, null, null, null,
            metadata.UpdatedAt, typed, fields, collections, documents);
        return JsonSerializer.SerializeToUtf8Bytes(result).Length > LibraryItemReadValidation.MaxProjectionBytes
            ? Result<LibraryItemReadResult>.Failure("item_read_too_large",
                "Item read exceeds the projection byte bound.")
            : Result<LibraryItemReadResult>.Success(result);
    }

    private static DateTimeOffset? ParseReadDate(string? value)
    {
        return value is null ? null : DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
    }

    private sealed record ItemReadIdentity(string LibraryId, long Revision);
}
