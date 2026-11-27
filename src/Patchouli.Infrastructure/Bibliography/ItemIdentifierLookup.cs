using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Database;

namespace Patchouli.Infrastructure.Bibliography;

/// <summary>
/// Bounded exact identifier probe for capture duplicate candidates. One query drives from the
/// requested (scheme, value) pairs through <c>idx_item_identifiers_scheme_value</c>; it never
/// scans every identifier of the Library.
/// </summary>
public sealed class ItemIdentifierLookup : IItemIdentifierLookup
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly ILibraryIdentityService _library;

    public ItemIdentifierLookup(SqliteConnectionFactory connectionFactory, ILibraryIdentityService library)
    {
        _connectionFactory = connectionFactory;
        _library = library;
    }

    public async Task<Result<IReadOnlyList<ItemIdentifierMatch>>> FindActiveItemsAsync(
        IReadOnlyList<ItemIdentifierInput> identifiers,
        CancellationToken cancellationToken = default)
    {
        var pairs = identifiers
            .Where(static identifier =>
                !string.IsNullOrWhiteSpace(identifier.Scheme) && !string.IsNullOrWhiteSpace(identifier.Value))
            .Select(static identifier => new
            {
                s = BuiltInIdentifierSchemes.Normalize(identifier.Scheme),
                v = identifier.Value.Trim()
            })
            .Distinct()
            .ToArray();
        if (pairs.Length == 0)
        {
            return Result<IReadOnlyList<ItemIdentifierMatch>>.Success([]);
        }

        if (pairs.Length > IItemIdentifierLookup.MaxIdentifiers)
        {
            return Result<IReadOnlyList<ItemIdentifierMatch>>.Failure(AppErrorCodes.InvalidArgument,
                $"At most {IItemIdentifierLookup.MaxIdentifiers} identifiers can be looked up at once.");
        }

        Result<LibraryMetadata> library = await _library.GetCurrentLibraryAsync(cancellationToken);
        if (library.IsFailure)
        {
            return Result<IReadOnlyList<ItemIdentifierMatch>>.Failure(library.ErrorCode!, library.ErrorMessage!);
        }

        await using SqliteConnection connection = _connectionFactory.CreateReadConnection();
        await connection.OpenAsync(cancellationToken);
        IEnumerable<MatchRow> rows = await connection.QueryAsync<MatchRow>(new CommandDefinition(
            """
            select distinct i.scheme as Scheme, i.value as Value, i.item_id as ItemId
            from json_each(@Pairs) p
            cross join item_identifiers i
              on i.scheme = json_extract(p.value, '$.s')
             and i.value = json_extract(p.value, '$.v') collate nocase
            join items it on it.item_id = i.item_id
            where it.library_id = @LibraryId
              and it.deleted_at is null
              and it.merged_into_item_id is null
            limit @MatchLimit;
            """,
            new
            {
                Pairs = JsonSerializer.Serialize(pairs),
                LibraryId = library.Value.LibraryId.ToString(),
                MatchLimit = IItemIdentifierLookup.MaxMatches + 1
            },
            cancellationToken: cancellationToken));
        MatchRow[] matches = rows.ToArray();
        if (matches.Length > IItemIdentifierLookup.MaxMatches)
        {
            // Never truncate silently: a partial candidate list would look like a complete duplicate check.
            return Result<IReadOnlyList<ItemIdentifierMatch>>.Failure(IItemIdentifierLookup.MatchLimitExceeded,
                "Too many matching identifiers to return a complete duplicate-candidate result.");
        }

        return Result<IReadOnlyList<ItemIdentifierMatch>>.Success(matches
            .Select(static row => new ItemIdentifierMatch(row.Scheme, row.Value, ItemId.Parse(row.ItemId)))
            .ToArray());
    }

    private sealed class MatchRow
    {
        public string Scheme { get; init; } = "";
        public string Value { get; init; } = "";
        public string ItemId { get; init; } = "";
    }
}
