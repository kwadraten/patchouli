using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.ItemWrite;

public sealed record LibraryTrashItemSummary(
    ItemId ItemId,
    string Title,
    string ItemType,
    string Authors,
    string? Year,
    DateTimeOffset DeletedAt);

/// <summary>Score is 1 for a matched rule. The detector does not produce a similarity probability.</summary>
public sealed record LibraryDuplicatePair(
    ItemId FirstItemId,
    string FirstTitle,
    ItemId SecondItemId,
    string SecondTitle,
    string Reason,
    double Score);

public sealed record LibraryDuplicateDetectionResult(
    IReadOnlyList<LibraryDuplicatePair> Pairs,
    LibraryWatermark Watermark);

public sealed record LibraryBiblatexImportTextResult(
    int CreatedCount,
    int UpdatedCount,
    int SkippedCount,
    IReadOnlyList<ItemId> AffectedItemIds);

public sealed record LibraryMetadataLookupBatchResult(
    int RequestedCount,
    int UpdatedCount,
    int FailedCount,
    string? Summary);

public sealed record LibraryFullTranslationEnqueueResult(Guid TaskId, DocumentInstanceId DocumentId, string Status);

public interface ILibraryItemLifecycleUseCases
{
    Task<Result<ItemMetadata>> CreateItemAsync(string itemType, string title,
        CancellationToken cancellationToken = default);

    Task<Result<int>> SoftDeleteItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<LibraryTrashItemSummary>>> ListTrashItemsAsync(
        CancellationToken cancellationToken = default);

    Task<Result<int>> RestoreItemsAsync(IReadOnlyList<ItemId> itemIds, CancellationToken cancellationToken = default);

    Task<Result<int>> PurgeItemsAsync(IReadOnlyList<ItemId> itemIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies the existing pairwise merge in source order, retaining survivor values on conflicts.
    /// Each successful pair is committed before the next source is processed.
    /// </summary>
    Task<Result<ItemId>> MergeItemsAsync(ItemId survivorItemId, IReadOnlyList<ItemId> sourceItemIds,
        CancellationToken cancellationToken = default);

    Task<Result<LibraryDuplicateDetectionResult>> DetectDuplicatesAsync(CancellationToken cancellationToken = default);

    Task<Result<string>> ExportBiblatexAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default);

    /// <summary>Imports bibliographic text. A unique existing match can be updated. Ambiguous matches are skipped.</summary>
    Task<Result<LibraryBiblatexImportTextResult>> ImportBiblatexTextAsync(string biblatexText,
        CancellationToken cancellationToken = default);

    Task<Result<LibraryMetadataLookupBatchResult>> LookupMetadataBatchAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default);

    Task<Result<LibraryFullTranslationEnqueueResult>> StartFullTranslationAsync(DocumentInstanceId documentId,
        string? targetLanguage = null, CancellationToken cancellationToken = default);
}

public interface ILibraryItemLifecycleProvider
{
    ILibraryItemLifecycleUseCases ItemLifecycle => UnavailableLibraryItemLifecycle.Instance;
}

public sealed class UnavailableLibraryItemLifecycle : ILibraryItemLifecycleUseCases
{
    public static UnavailableLibraryItemLifecycle Instance { get; } = new();

    private UnavailableLibraryItemLifecycle()
    {
    }

    public Task<Result<ItemMetadata>> CreateItemAsync(string itemType, string title,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<ItemMetadata>();
    }

    public Task<Result<int>> SoftDeleteItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<int>();
    }

    public Task<Result<IReadOnlyList<LibraryTrashItemSummary>>> ListTrashItemsAsync(
        CancellationToken cancellationToken = default)
    {
        return Unavailable<IReadOnlyList<LibraryTrashItemSummary>>();
    }

    public Task<Result<int>> RestoreItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<int>();
    }

    public Task<Result<int>> PurgeItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<int>();
    }

    public Task<Result<ItemId>> MergeItemsAsync(ItemId survivorItemId, IReadOnlyList<ItemId> sourceItemIds,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<ItemId>();
    }

    public Task<Result<LibraryDuplicateDetectionResult>> DetectDuplicatesAsync(
        CancellationToken cancellationToken = default)
    {
        return Unavailable<LibraryDuplicateDetectionResult>();
    }

    public Task<Result<string>> ExportBiblatexAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<string>();
    }

    public Task<Result<LibraryBiblatexImportTextResult>> ImportBiblatexTextAsync(string biblatexText,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<LibraryBiblatexImportTextResult>();
    }

    public Task<Result<LibraryMetadataLookupBatchResult>> LookupMetadataBatchAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<LibraryMetadataLookupBatchResult>();
    }

    public Task<Result<LibraryFullTranslationEnqueueResult>> StartFullTranslationAsync(DocumentInstanceId documentId,
        string? targetLanguage = null, CancellationToken cancellationToken = default)
    {
        return Unavailable<LibraryFullTranslationEnqueueResult>();
    }

    private static Task<Result<T>> Unavailable<T>()
    {
        return Task.FromResult(Result<T>.Failure(
            SessionErrorCodes.CapabilityUnavailable,
            "Item lifecycle operations are unavailable in this Library session."));
    }
}
