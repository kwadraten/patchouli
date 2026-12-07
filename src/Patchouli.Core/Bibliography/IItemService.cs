using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Core.Bibliography;

public interface IItemService
{
    Task<Result<ItemMetadata>> CreateItemAsync(
        CreateItemRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates every requested item in one transaction and one Library revision, or none
    /// (issue #59 batch capture). Unlike <see cref="CreateItemAsync(CreateItemRequest, CancellationToken)"/>,
    /// unsupported creator or date roles are rejected instead of normalized, so a caller's
    /// explicit role mapping can never be silently replaced. A failure carries
    /// <see cref="ItemBatchFailureDetails"/> naming the offending request. Returns the created
    /// ids in request order (no per-item read-back).
    /// </summary>
    Task<Result<IReadOnlyList<ItemId>>> CreateItemsAsync(
        IReadOnlyList<CreateItemRequest> requests,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<IReadOnlyList<ItemId>>.Failure(AppErrorCodes.UnsupportedOperation,
            "Atomic batch item creation is unavailable."));
    }

    /// <summary>Creates an imported item and its primary document atomically, rejecting owned file content.</summary>
    Task<Result<ItemMetadata>> CreateItemWithPrimaryDocumentAsync(
        CreateItemRequest request,
        FileAssetId fileAssetId,
        string? documentTitle = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<ItemMetadata>.Failure(AppErrorCodes.UnsupportedOperation,
            "Atomic item and document import is unavailable."));
    }

    Task<Result<ItemMetadata>> CreateItemAsync(
        string itemType,
        string title,
        string? subtitle = null,
        string? titleShort = null,
        string? creatorsJson = null,
        string? date = null,
        string? publicationTitle = null,
        string? containerTitleShort = null,
        string? collectionTitle = null,
        string? publisher = null,
        string? place = null,
        string? edition = null,
        string? genre = null,
        string? number = null,
        string? chapterNumber = null,
        string? volume = null,
        string? version = null,
        string? issue = null,
        string? pages = null,
        string? language = null,
        string? status = null,
        string? note = null,
        string? abstractText = null,
        string? tagsJson = null,
        string? collectionsJson = null,
        string? customFieldsJson = null,
        IReadOnlyList<ItemCreatorInput>? creators = null,
        IReadOnlyList<ItemDateInput>? dates = null,
        CancellationToken cancellationToken = default);

    Task<Result<ItemMetadata>> GetItemAsync(
        ItemId itemId,
        CancellationToken cancellationToken = default);

    Task<Result<ItemLifecycleInfo>> GetItemLifecycleAsync(
        ItemId itemId,
        CancellationToken cancellationToken = default);

    Task<Result<ItemMetadata>> UpdateItemAsync(
        ItemId itemId,
        UpdateItemRequest request,
        CancellationToken cancellationToken = default);

    Task<Result<ItemMetadata>> ReplaceItemAsync(
        ItemId itemId,
        UpdateItemRequest request,
        IReadOnlyList<ItemIdentifierInput> identifiers,
        CancellationToken cancellationToken = default);

    /// <summary>Updates fields and appends identifiers in the same optimistic transaction, preserving existing identifier identities.</summary>
    Task<Result<ItemMetadata>> UpdateAndAddIdentifiersAsync(ItemId itemId, UpdateItemRequest request,
        IReadOnlyList<ItemIdentifierInput> identifiers, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<ItemMetadata>.Failure(AppErrorCodes.UnsupportedOperation,
            "Atomic metadata candidate application is unavailable."));
    }

    Task<Result> DeleteItemAsync(
        ItemId itemId,
        CancellationToken cancellationToken = default);

    Task<Result> DeleteItemsAsync(
        IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default);

    Task<Result<ItemMetadata>> RestoreItemAsync(
        ItemId itemId,
        CancellationToken cancellationToken = default);

    Task<Result> RestoreItemsAsync(
        IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default);

    Task<Result<ItemListPage>> ListItemsAsync(
        ListItemsRequest request,
        CancellationToken cancellationToken = default);

    Task<Result<ItemListPage>> ListTrashedItemsAsync(
        int pageSize = 50,
        string? cursor = null,
        CancellationToken cancellationToken = default);

    Task<Result<ItemIdentifier>> AddIdentifierAsync(
        ItemId itemId,
        string scheme,
        string value,
        string? note,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<ItemIdentifier>>> ListIdentifiersAsync(
        ItemId itemId,
        CancellationToken cancellationToken = default);

    Task<Result> RemoveIdentifierAsync(
        ItemId itemId,
        IdentifierId identifierId,
        CancellationToken cancellationToken = default);
}

/// <summary>Identifies the request of a failed <see cref="IItemService.CreateItemsAsync"/> batch.</summary>
public sealed record ItemBatchFailureDetails(int RequestIndex) : IResultFailureDetails
{
    public string Kind => "item_batch";
}

/// <summary>Bounded exact identifier lookup used for capture duplicate candidates (no full-library scan).</summary>
public interface IItemIdentifierLookup
{
    /// <summary>Maximum number of identifiers per lookup.</summary>
    const int MaxIdentifiers = 1000;

    /// <summary>Maximum returned candidate matches; excess fails explicitly instead of truncating.</summary>
    const int MaxMatches = 4000;

    const string MatchLimitExceeded = "identifier_match_limit_exceeded";

    /// <summary>
    /// Returns active, non-merged items in the current Library having any of the identifiers.
    /// Schemes compare exactly after normalization; values compare case-insensitively (ASCII).
    /// </summary>
    Task<Result<IReadOnlyList<ItemIdentifierMatch>>> FindActiveItemsAsync(
        IReadOnlyList<ItemIdentifierInput> identifiers,
        CancellationToken cancellationToken = default);
}

public sealed record ItemIdentifierMatch(string Scheme, string Value, ItemId ItemId);
