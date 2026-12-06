using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Catalog;

/// <summary>A tag and its metadata for the active Library.</summary>
public sealed record TaxonomyTagSummary(string Name, int ItemCount, string? ColorHex, bool IsPinned);

public sealed record TaxonomyTagListResult(
    IReadOnlyList<TaxonomyTagSummary> Tags,
    int UntaggedItemCount,
    LibraryWatermark Watermark);

public sealed record TaxonomyCollectionSummary(
    CollectionId CollectionId,
    string Name,
    CollectionId? ParentId,
    int ItemCount,
    int SortOrder);

public sealed record TaxonomyCollectionListResult(
    IReadOnlyList<TaxonomyCollectionSummary> Collections,
    LibraryWatermark Watermark);

/// <summary>Library taxonomy reads and mutations shared by local and Peer sessions.</summary>
public interface ILibraryTaxonomyUseCases
{
    Task<Result<TaxonomyTagListResult>> ListTagsAsync(CancellationToken cancellationToken = default);
    Task<Result<TaxonomyCollectionListResult>> ListCollectionsAsync(CancellationToken cancellationToken = default);
    Task<Result> AddTagToItemAsync(ItemId itemId, string tagName, CancellationToken cancellationToken = default);
    Task<Result> RemoveTagFromItemAsync(ItemId itemId, string tagName, CancellationToken cancellationToken = default);
    Task<Result> RenameTagAsync(string oldName, string newName, CancellationToken cancellationToken = default);
    Task<Result> DeleteTagAsync(string tagName, CancellationToken cancellationToken = default);
    Task<Result> SetTagPinnedAsync(string tagName, bool isPinned, CancellationToken cancellationToken = default);
    Task<Result> MergeTagsAsync(string sourceName, string targetName, CancellationToken cancellationToken = default);

    Task<Result<TaxonomyCollectionSummary>> CreateCollectionAsync(string name, CollectionId? parentId = null,
        CancellationToken cancellationToken = default);

    Task<Result> RenameCollectionAsync(CollectionId collectionId, string newName,
        CancellationToken cancellationToken = default);

    Task<Result> DissolveCollectionAsync(CollectionId collectionId, CancellationToken cancellationToken = default);

    Task<Result> AddItemsToCollectionAsync(CollectionId collectionId, IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default);

    Task<Result> RemoveItemsFromCollectionAsync(CollectionId collectionId, IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableLibraryTaxonomy : ILibraryTaxonomyUseCases
{
    private const string Message = "Library taxonomy is unavailable in this session.";

    private static readonly Task<Result> Unavailable =
        Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable, Message));

    private UnavailableLibraryTaxonomy()
    {
    }

    public static UnavailableLibraryTaxonomy Instance { get; } = new();

    public Task<Result<TaxonomyTagListResult>> ListTagsAsync(CancellationToken cancellationToken = default)
    {
        return UnavailableResult<TaxonomyTagListResult>();
    }

    public Task<Result<TaxonomyCollectionListResult>> ListCollectionsAsync(
        CancellationToken cancellationToken = default)
    {
        return UnavailableResult<TaxonomyCollectionListResult>();
    }

    public Task<Result> AddTagToItemAsync(ItemId itemId, string tagName, CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result> RemoveTagFromItemAsync(ItemId itemId, string tagName,
        CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result> RenameTagAsync(string oldName, string newName, CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result> DeleteTagAsync(string tagName, CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result> SetTagPinnedAsync(string tagName, bool isPinned, CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result> MergeTagsAsync(string sourceName, string targetName,
        CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result<TaxonomyCollectionSummary>> CreateCollectionAsync(string name, CollectionId? parentId = null,
        CancellationToken cancellationToken = default)
    {
        return UnavailableResult<TaxonomyCollectionSummary>();
    }

    public Task<Result> RenameCollectionAsync(CollectionId collectionId, string newName,
        CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result> DissolveCollectionAsync(CollectionId collectionId,
        CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result> AddItemsToCollectionAsync(CollectionId collectionId, IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    public Task<Result> RemoveItemsFromCollectionAsync(CollectionId collectionId, IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return Unavailable;
    }

    private static Task<Result<T>> UnavailableResult<T>()
    {
        return Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable, Message));
    }
}
