using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Search;

namespace Patchouli.Core.Library;

public interface ILibraryItemQueryService
{
    Task<Result<IReadOnlyList<LibraryItemRow>>> ListRowsAsync(
        IReadOnlyList<string>? requiredTags = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Membership predicates are pushed into the SQL so the keyset cursor and the page limit
    /// apply to the filtered set; a small Collection in a large Library must not scan and
    /// enrich the whole items table just to fill one page.
    /// </summary>
    Task<Result<LibraryItemPage>> ListRowsAsync(
        int limit,
        LibraryItemCursor? after,
        IReadOnlyList<string>? requiredTags = null,
        CollectionId? requiredCollection = null,
        bool untaggedOnly = false,
        BibliographicItemSearch? search = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Same filtered keyset page as the paged <see cref="ListRowsAsync"/>, plus the Library
    /// watermark read inside one explicit SQLite read transaction, so the reported revision
    /// belongs to the same snapshot that produced the rows (issue #84 catalog contract).
    /// </summary>
    Task<Result<LibraryItemWatermarkedPage>> ListRowsWithWatermarkAsync(
        int limit,
        LibraryItemCursor? after,
        IReadOnlyList<string>? requiredTags = null,
        CollectionId? requiredCollection = null,
        bool untaggedOnly = false,
        BibliographicItemSearch? search = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<LibraryItemWatermarkedPage>.Failure(
            AppErrorCodes.UnsupportedOperation, "Watermarked library paging is not supported."));
    }

    Task<Result<IReadOnlyList<LibraryItemRow>>> GetRowsByIdsAsync(
        IReadOnlyCollection<ItemId> itemIds,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<LibraryItemRow>>> ListTrashedRowsAsync(
        CancellationToken cancellationToken = default);

    Task<Result<int>> CountUntaggedItemsAsync(
        CancellationToken cancellationToken = default);

    Task<Result<LibraryItemPage>> ListTrashedRowsAsync(
        int limit,
        LibraryItemCursor? after,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<ItemId>>> GetItemIdsByDocumentInstanceIdsAsync(
        IReadOnlyCollection<DocumentInstanceId> documentInstanceIds,
        CancellationToken cancellationToken = default);

    /// <summary>Resolves every requested document, including non-primary documents, without losing its item association.</summary>
    Task<Result<IReadOnlyDictionary<DocumentInstanceId, ItemId>>> GetDocumentItemIdsAsync(
        IReadOnlyCollection<DocumentInstanceId> documentInstanceIds,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<IReadOnlyDictionary<DocumentInstanceId, ItemId>>.Failure(
            AppErrorCodes.UnsupportedOperation, "Batched document-to-item associations are not supported."));
    }

    Task<Result<DocumentNavigationRow?>> GetDocumentNavigationAsync(
        DocumentInstanceId documentInstanceId,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<LibraryItemRow>>> SearchRowsAsync(
        BibliographicItemSearch search,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves citation keys against the current library in bulk (issue #14).
    /// Only selectable items are returned — trashed and merged-away items are
    /// excluded — ordered by the first occurrence of each key in
    /// <paramref name="citationKeys"/>; keys with no selectable item are absent.
    /// </summary>
    Task<Result<IReadOnlyList<LibraryItemRow>>> ResolveRowsByCitationKeysAsync(
        IReadOnlyCollection<string> citationKeys,
        CancellationToken cancellationToken = default);

    Task<Result<BibliographicSearchFilterOptions>> GetSearchFilterOptionsAsync(
        CancellationToken cancellationToken = default);
}
