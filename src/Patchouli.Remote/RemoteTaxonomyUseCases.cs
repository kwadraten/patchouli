using System.Text.Json.Serialization;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Remote;

public static class PeerTaxonomyProtocol
{
    public const string PathPrefix = "/peer/v1/taxonomy/";
    public const string ListTagsPath = PathPrefix + "tags/list";
    public const string AddTagToItemPath = PathPrefix + "tags/add-to-item";
    public const string RemoveTagFromItemPath = PathPrefix + "tags/remove-from-item";
    public const string RenameTagPath = PathPrefix + "tags/rename";
    public const string DeleteTagPath = PathPrefix + "tags/delete";
    public const string SetTagPinnedPath = PathPrefix + "tags/set-pinned";
    public const string MergeTagsPath = PathPrefix + "tags/merge";
    public const string ListCollectionsPath = PathPrefix + "collections/list";
    public const string CreateCollectionPath = PathPrefix + "collections/create";
    public const string RenameCollectionPath = PathPrefix + "collections/rename";
    public const string DissolveCollectionPath = PathPrefix + "collections/dissolve";
    public const string AddCollectionItemsPath = PathPrefix + "collections/add-items";
    public const string RemoveCollectionItemsPath = PathPrefix + "collections/remove-items";
    public const int MaxItemIds = 500;

    public static bool IsPath(string path)
    {
        return path is ListTagsPath or AddTagToItemPath or RemoveTagFromItemPath or RenameTagPath or DeleteTagPath
            or SetTagPinnedPath or MergeTagsPath or ListCollectionsPath or CreateCollectionPath or RenameCollectionPath
            or DissolveCollectionPath or AddCollectionItemsPath or RemoveCollectionItemsPath;
    }
}

public sealed record PeerTaxonomyItemTag(ItemId ItemId, string TagName);

public sealed record PeerTaxonomyTag(string TagName);

public sealed record PeerTaxonomyTagRename(string OldName, string NewName);

public sealed record PeerTaxonomyTagMerge(string SourceName, string TargetName);

public sealed record PeerTaxonomyTagPin(string TagName, [property: JsonRequired] bool IsPinned);

public sealed record PeerTaxonomyCollectionCreate(string Name, CollectionId? ParentId);

public sealed record PeerTaxonomyCollectionRename(CollectionId CollectionId, string NewName);

public sealed record PeerTaxonomyCollection(CollectionId CollectionId);

public sealed record PeerTaxonomyCollectionItems(CollectionId CollectionId, IReadOnlyList<ItemId> ItemIds);

public sealed record PeerTaxonomyAck(bool Accepted);

internal sealed class RemoteTaxonomyUseCases(
    IPeerInteractionClient peer,
    Func<bool> canRead,
    Func<bool> canWrite,
    Func<LibraryId> library) : ILibraryTaxonomyUseCases
{
    public async Task<Result<TaxonomyTagListResult>> ListTagsAsync(CancellationToken cancellationToken = default)
    {
        Result<TaxonomyTagListResult> result = await InvokeAsync<TaxonomyTagListResult>(
            PeerTaxonomyProtocol.ListTagsPath, new { }, canRead(), cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return result;
        }

        TaxonomyTagListResult value = result.Value;
        return ValidWatermark(value.Watermark) && value.UntaggedItemCount >= 0 && value.Tags is { } tags &&
               tags.All(static tag => tag is { ItemCount: >= 0 } && !string.IsNullOrWhiteSpace(tag.Name) &&
                                      ValidColor(tag.ColorHex)) &&
               tags.Select(static tag => tag.Name).Distinct(StringComparer.Ordinal).Count() == tags.Count
            ? result
            : InvalidResponse<TaxonomyTagListResult>();
    }

    public async Task<Result<TaxonomyCollectionListResult>> ListCollectionsAsync(
        CancellationToken cancellationToken = default)
    {
        Result<TaxonomyCollectionListResult> result = await InvokeAsync<TaxonomyCollectionListResult>(
            PeerTaxonomyProtocol.ListCollectionsPath, new { }, canRead(), cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return result;
        }

        TaxonomyCollectionListResult value = result.Value;
        return ValidWatermark(value.Watermark) && value.Collections is { } collections &&
               collections.All(ValidCollection) &&
               collections.Select(static collection => collection.CollectionId).Distinct().Count() == collections.Count
            ? result
            : InvalidResponse<TaxonomyCollectionListResult>();
    }

    public Task<Result> AddTagToItemAsync(ItemId itemId, string tagName, CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.AddTagToItemPath, new PeerTaxonomyItemTag(itemId, tagName),
            cancellationToken);
    }

    public Task<Result> RemoveTagFromItemAsync(ItemId itemId, string tagName,
        CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.RemoveTagFromItemPath, new PeerTaxonomyItemTag(itemId, tagName),
            cancellationToken);
    }

    public Task<Result> RenameTagAsync(string oldName, string newName, CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.RenameTagPath, new PeerTaxonomyTagRename(oldName, newName),
            cancellationToken);
    }

    public Task<Result> DeleteTagAsync(string tagName, CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.DeleteTagPath, new PeerTaxonomyTag(tagName), cancellationToken);
    }

    public Task<Result> SetTagPinnedAsync(string tagName, bool isPinned, CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.SetTagPinnedPath, new PeerTaxonomyTagPin(tagName, isPinned),
            cancellationToken);
    }

    public Task<Result> MergeTagsAsync(string sourceName, string targetName,
        CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.MergeTagsPath, new PeerTaxonomyTagMerge(sourceName, targetName),
            cancellationToken);
    }

    public async Task<Result<TaxonomyCollectionSummary>> CreateCollectionAsync(string name,
        CollectionId? parentId = null,
        CancellationToken cancellationToken = default)
    {
        Result<TaxonomyCollectionSummary> result = await InvokeAsync<TaxonomyCollectionSummary>(
            PeerTaxonomyProtocol.CreateCollectionPath, new PeerTaxonomyCollectionCreate(name, parentId), canWrite(),
            cancellationToken).ConfigureAwait(false);
        return result.IsSuccess && (!ValidCollection(result.Value) || result.Value.ParentId != parentId)
            ? InvalidResponse<TaxonomyCollectionSummary>()
            : result;
    }

    public Task<Result> RenameCollectionAsync(CollectionId collectionId, string newName,
        CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.RenameCollectionPath,
            new PeerTaxonomyCollectionRename(collectionId, newName), cancellationToken);
    }

    public Task<Result> DissolveCollectionAsync(CollectionId collectionId,
        CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.DissolveCollectionPath, new PeerTaxonomyCollection(collectionId),
            cancellationToken);
    }

    public Task<Result> AddItemsToCollectionAsync(CollectionId collectionId, IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.AddCollectionItemsPath,
            new PeerTaxonomyCollectionItems(collectionId, itemIds), cancellationToken);
    }

    public Task<Result> RemoveItemsFromCollectionAsync(CollectionId collectionId, IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return CommandAsync(PeerTaxonomyProtocol.RemoveCollectionItemsPath,
            new PeerTaxonomyCollectionItems(collectionId, itemIds), cancellationToken);
    }

    private Task<Result<T>> InvokeAsync<T>(string path, object payload, bool available,
        CancellationToken cancellationToken)
        where T : class
    {
        return available
            ? peer.InvokeAsync<T>(path, path[PeerTaxonomyProtocol.PathPrefix.Length..], payload, cancellationToken)
            : Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
                "This taxonomy operation is unavailable on the peer."));
    }

    private async Task<Result> CommandAsync(string path, object payload, CancellationToken cancellationToken)
    {
        Result<PeerTaxonomyAck> result =
            await InvokeAsync<PeerTaxonomyAck>(path, payload, canWrite(), cancellationToken)
                .ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        return result.Value.Accepted
            ? Result.Success()
            : Result.Failure(SessionErrorCodes.InvalidResponse, "Invalid taxonomy operation acknowledgement.");
    }

    private bool ValidWatermark(LibraryWatermark? watermark)
    {
        return watermark is { LibraryRevision: >= 0 } && watermark.LibraryId.Value != Guid.Empty &&
               watermark.LibraryId == library();
    }

    private static bool ValidCollection(TaxonomyCollectionSummary? collection)
    {
        return collection is { ItemCount: >= 0 } && collection.CollectionId.Value != Guid.Empty &&
               !string.IsNullOrWhiteSpace(collection.Name) &&
               (collection.ParentId is not { } parent ||
                (parent.Value != Guid.Empty && parent != collection.CollectionId));
    }

    private static bool ValidColor(string? color)
    {
        return color is null || (color.Length is 7 or 9 && color[0] == '#' &&
                                 color.Skip(1).All(Uri.IsHexDigit));
    }

    private static Result<T> InvalidResponse<T>()
    {
        return Result<T>.Failure(SessionErrorCodes.InvalidResponse, "Invalid taxonomy response.");
    }
}
