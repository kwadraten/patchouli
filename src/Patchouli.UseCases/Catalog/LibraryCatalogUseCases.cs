using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Search;

namespace Patchouli.UseCases.Catalog;

public static class CatalogLimits
{
    /// <summary>
    /// Hard ceiling for one catalog page (issue #84). A request above it is an explicit
    /// validation failure, never a silently truncated or unbounded page.
    /// </summary>
    public const int MaxPageSize = 500;
}

/// <summary>
/// Path-free summary row of the Library first screen (ADR 0058): bibliographic projection and
/// document facts only. It deliberately carries no source path, directory, linked file name,
/// FileAsset id or native handle — device-local file locations are resolved separately by the
/// Host-owned local lookup for the rows actually being displayed or acted on.
/// </summary>
public sealed record LibraryCatalogItem(
    ItemId ItemId,
    string Title,
    string ItemType,
    string Authors,
    string? Year,
    string? PublicationTitle,
    string? Publisher,
    DocumentInstanceId? DocumentInstanceId,
    string CreatedAt,
    int PageCount,
    int SearchUnitCount,
    bool HasOcrText,
    PrimaryDocumentOcrIndexState PrimaryDocumentOcrIndexState,
    string IndexStatus);

/// <summary>One bounded keyset page plus its cursor state and snapshot watermark.</summary>
public sealed record LibraryCatalogPage(
    IReadOnlyList<LibraryCatalogItem> Items,
    LibraryItemCursor? NextCursor,
    bool HasMore,
    LibraryWatermark Watermark);

/// <summary>
/// One catalog browse interaction. The filter slots keep the semantics of the first-screen read
/// model: required tags and the exact collection push into the keyset query, an untagged-only
/// flag, and an optional structured bibliographic search.
/// </summary>
public sealed record LibraryCatalogBrowseRequest(
    int Limit,
    LibraryItemCursor? After = null,
    IReadOnlyList<string>? RequiredTags = null,
    CollectionId? RequiredCollection = null,
    bool UntaggedOnly = false,
    BibliographicItemSearch? Search = null);

/// <summary>
/// Bounded, path-free browsing of the Library first screen (issue #84 catalog slice). Domain
/// filtering runs once on the Library-owning Host; the local implementation returns in-process
/// results and owns its worker boundary, so callers await directly. A stopped session fails
/// explicitly instead of answering with an empty page.
/// </summary>
public sealed record LibraryCatalogIdentity(LibraryId LibraryId, string DisplayName, long LibraryRevision);

public interface ILibraryCatalogUseCases
{
    /// <summary>Identity and observation revision from one Library metadata snapshot; never a device path.</summary>
    Task<Result<LibraryCatalogIdentity>> GetIdentityAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<LibraryCatalogIdentity>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Catalog identity is unavailable."));
    }

    /// <summary>
    /// Returns the requested keyset page ordered by <c>created_at desc, item_id desc</c>, the
    /// cursor of the next page, whether more rows exist, and the watermark of the snapshot the
    /// page was read from. <paramref name="request"/> must be positive and no larger than
    /// <see cref="CatalogLimits.MaxPageSize"/>.
    /// </summary>
    Task<Result<LibraryCatalogPage>> BrowseItemsAsync(LibraryCatalogBrowseRequest request,
        CancellationToken cancellationToken = default);
}
