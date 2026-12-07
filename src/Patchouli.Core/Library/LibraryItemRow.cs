using Patchouli.Core.Ids;

namespace Patchouli.Core.Library;

public sealed record LibraryItemRow(
    ItemId ItemId,
    string Title,
    string ItemType,
    string Authors,
    string? Year,
    string? PublicationTitle,
    string? Publisher,
    DocumentInstanceId? DocumentInstanceId,
    string? LinkedFileName,
    string? FileAssetId,
    string SourcePath,
    string CreatedAt,
    int PageCount,
    int SearchUnitCount,
    bool HasOcrText,
    PrimaryDocumentOcrIndexState PrimaryDocumentOcrIndexState,
    string IndexStatus,
    string? DeletedAt = null,
    string? MergedIntoItemId = null,
    IReadOnlyList<string>? Tags = null);

/// <summary>
/// A stable keyset cursor over the first-screen library read model, ordered by
/// <c>created_at desc, item_id desc</c>.
/// </summary>
public sealed record LibraryItemCursor(ItemId ItemId, string CreatedAt);

public sealed record LibraryItemPage(
    IReadOnlyList<LibraryItemRow> Rows,
    LibraryItemCursor? NextCursor,
    bool HasMore);

/// <summary>
/// Observation watermark of one composite Library read: the Library identity plus the persistent
/// <c>library_revision</c> counter at the moment the page was read. A revision is an observation
/// aid only; it never replaces item versions, page revisions or edit-session preconditions.
/// </summary>
public sealed record LibraryWatermark(LibraryId LibraryId, long LibraryRevision);

/// <summary>
/// A keyset page together with the watermark of the same SQLite read snapshot, so a consumer can
/// tell which revision the returned rows actually belong to (ADR 0058 snapshot consistency).
/// </summary>
public sealed record LibraryItemWatermarkedPage(LibraryItemPage Page, LibraryWatermark Watermark);
