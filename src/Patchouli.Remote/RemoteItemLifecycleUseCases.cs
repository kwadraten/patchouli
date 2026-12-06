using System.Text.Json.Serialization;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Remote;

public static class PeerLifecycleProtocol
{
    public const string PathPrefix = "/peer/v1/lifecycle/";
    public const string CreateItemPath = PathPrefix + "items/create";
    public const string SoftDeleteItemsPath = PathPrefix + "items/delete";
    public const string ListTrashItemsPath = PathPrefix + "trash/list";
    public const string RestoreItemsPath = PathPrefix + "items/restore";
    public const string PurgeItemsPath = PathPrefix + "items/purge";
    public const string MergeItemsPath = PathPrefix + "items/merge";
    public const string DetectDuplicatesPath = PathPrefix + "duplicates/detect";
    public const string ExportBiblatexPath = PathPrefix + "biblatex/export";
    public const string ImportBiblatexPath = PathPrefix + "biblatex/import";
    public const string LookupMetadataPath = PathPrefix + "metadata/lookup";
    public const string StartFullTranslationPath = PathPrefix + "translation/start";
    public const int MaxItemIds = 500;
    public const int MaxBiblatexTextLength = 256 * 1024;

    public static bool IsPath(string path)
    {
        return path is CreateItemPath or SoftDeleteItemsPath or ListTrashItemsPath or RestoreItemsPath or PurgeItemsPath
            or MergeItemsPath or DetectDuplicatesPath or ExportBiblatexPath or ImportBiblatexPath or LookupMetadataPath
            or StartFullTranslationPath;
    }

    public static bool ValidItemIds(IReadOnlyList<ItemId>? ids)
    {
        return ids is { Count: <= MaxItemIds } && ids.All(static id => id.Value != Guid.Empty);
    }
}

public sealed record PeerLifecycleCreateItem(string ItemType, string Title);

public sealed record PeerLifecycleItems(IReadOnlyList<ItemId> ItemIds);

public sealed record PeerLifecycleMergeItems(ItemId SurvivorItemId, IReadOnlyList<ItemId> SourceItemIds);

public sealed record PeerLifecycleTranslation(DocumentInstanceId DocumentId, string? TargetLanguage);

public sealed record PeerLifecycleText(string Text);

public sealed record PeerLifecycleCount([property: JsonRequired] int Count);

public sealed record PeerLifecycleItem(ItemId ItemId);

internal sealed class RemoteItemLifecycleUseCases(
    IPeerInteractionClient peer,
    Func<bool> canRead,
    Func<bool> canWrite,
    Func<bool> canImportBiblatex,
    Func<bool> canStartTranslation,
    Func<LibraryId> library) : ILibraryItemLifecycleUseCases
{
    public async Task<Result<ItemMetadata>> CreateItemAsync(string itemType, string title,
        CancellationToken cancellationToken = default)
    {
        Result<ItemMetadata> result = await InvokeAsync<ItemMetadata>(PeerLifecycleProtocol.CreateItemPath,
            new PeerLifecycleCreateItem(itemType, title), canWrite(), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess && (result.Value.LibraryId != library() || result.Value.ItemId.Value == Guid.Empty ||
                                    result.Value.ItemType is null || result.Value.Title is null ||
                                    result.Value.CitationKey is null || result.Value.Creators is null ||
                                    result.Value.Dates is null || result.Value.Identifiers is null)
            ? InvalidResponse<ItemMetadata>()
            : result;
    }

    public Task<Result<int>> SoftDeleteItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return ApplyBatchAsync(PeerLifecycleProtocol.SoftDeleteItemsPath, itemIds, cancellationToken);
    }

    public async Task<Result<IReadOnlyList<LibraryTrashItemSummary>>> ListTrashItemsAsync(
        CancellationToken cancellationToken = default)
    {
        Result<IReadOnlyList<LibraryTrashItemSummary>> result =
            await InvokeAsync<IReadOnlyList<LibraryTrashItemSummary>>(PeerLifecycleProtocol.ListTrashItemsPath,
                new { }, canRead(), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess && result.Value.Any(static item =>
            item is not { ItemId.Value: var id, Title: not null, ItemType: not null, Authors: not null } ||
            id == Guid.Empty || item.DeletedAt == default)
            ? InvalidResponse<IReadOnlyList<LibraryTrashItemSummary>>()
            : result;
    }

    public Task<Result<int>> RestoreItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return ApplyBatchAsync(PeerLifecycleProtocol.RestoreItemsPath, itemIds, cancellationToken);
    }

    public Task<Result<int>> PurgeItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return ApplyBatchAsync(PeerLifecycleProtocol.PurgeItemsPath, itemIds, cancellationToken);
    }

    public async Task<Result<ItemId>> MergeItemsAsync(ItemId survivorItemId, IReadOnlyList<ItemId> sourceItemIds,
        CancellationToken cancellationToken = default)
    {
        Result<PeerLifecycleItem> result = await InvokeAsync<PeerLifecycleItem>(PeerLifecycleProtocol.MergeItemsPath,
                new PeerLifecycleMergeItems(survivorItemId, sourceItemIds), canWrite(), cancellationToken)
            .ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result<ItemId>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        return result.Value.ItemId == survivorItemId && survivorItemId.Value != Guid.Empty
            ? Result<ItemId>.Success(result.Value.ItemId)
            : InvalidResponse<ItemId>();
    }

    public async Task<Result<LibraryDuplicateDetectionResult>> DetectDuplicatesAsync(
        CancellationToken cancellationToken = default)
    {
        Result<LibraryDuplicateDetectionResult> result = await InvokeAsync<LibraryDuplicateDetectionResult>(
            PeerLifecycleProtocol.DetectDuplicatesPath, new { }, canRead(), cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return result;
        }

        LibraryDuplicateDetectionResult value = result.Value;
        return value.Watermark is { LibraryRevision: >= 0 } watermark && watermark.LibraryId == library() &&
               value.Pairs is { } pairs && pairs.All(ValidPair)
            ? result
            : InvalidResponse<LibraryDuplicateDetectionResult>();
    }

    public async Task<Result<string>> ExportBiblatexAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        Result<PeerLifecycleText> result = await InvokeAsync<PeerLifecycleText>(
            PeerLifecycleProtocol.ExportBiblatexPath,
            new PeerLifecycleItems(itemIds), canRead(), cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result<string>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        return result.Value.Text is { } text ? Result<string>.Success(text) : InvalidResponse<string>();
    }

    public async Task<Result<LibraryBiblatexImportTextResult>> ImportBiblatexTextAsync(string biblatexText,
        CancellationToken cancellationToken = default)
    {
        Result<LibraryBiblatexImportTextResult> result = await InvokeAsync<LibraryBiblatexImportTextResult>(
            PeerLifecycleProtocol.ImportBiblatexPath, new PeerLifecycleText(biblatexText), canImportBiblatex(),
            cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return result;
        }

        LibraryBiblatexImportTextResult value = result.Value;
        return value is { CreatedCount: >= 0, UpdatedCount: >= 0, SkippedCount: >= 0 } &&
               value.AffectedItemIds is { } ids && PeerLifecycleProtocol.ValidItemIds(ids) &&
               ids.Distinct().Count() == ids.Count && ids.Count >= value.CreatedCount &&
               ids.Count <= (long)value.CreatedCount + value.UpdatedCount
            ? result
            : InvalidResponse<LibraryBiblatexImportTextResult>();
    }

    public async Task<Result<LibraryMetadataLookupBatchResult>> LookupMetadataBatchAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        int expected = itemIds.Distinct().Count();
        Result<LibraryMetadataLookupBatchResult> result = await InvokeAsync<LibraryMetadataLookupBatchResult>(
                PeerLifecycleProtocol.LookupMetadataPath, new PeerLifecycleItems(itemIds), canWrite(),
                cancellationToken)
            .ConfigureAwait(false);
        if (result.IsFailure)
        {
            return result;
        }

        LibraryMetadataLookupBatchResult value = result.Value;
        return value.RequestedCount == expected && value is { UpdatedCount: >= 0, FailedCount: >= 0 } &&
               (long)value.UpdatedCount + value.FailedCount == expected
            ? result
            : InvalidResponse<LibraryMetadataLookupBatchResult>();
    }

    public async Task<Result<LibraryFullTranslationEnqueueResult>> StartFullTranslationAsync(
        DocumentInstanceId documentId, string? targetLanguage = null, CancellationToken cancellationToken = default)
    {
        Result<LibraryFullTranslationEnqueueResult> result = await InvokeAsync<LibraryFullTranslationEnqueueResult>(
            PeerLifecycleProtocol.StartFullTranslationPath, new PeerLifecycleTranslation(documentId, targetLanguage),
            canStartTranslation(), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess && (result.Value.TaskId == Guid.Empty || result.Value.DocumentId != documentId ||
                                    !Enum.GetNames<TranslationRunLifecycle>().Contains(result.Value.Status))
            ? InvalidResponse<LibraryFullTranslationEnqueueResult>()
            : result;
    }

    private async Task<Result<int>> ApplyBatchAsync(string path, IReadOnlyList<ItemId> ids,
        CancellationToken cancellationToken)
    {
        int expected = ids.Distinct().Count();
        Result<PeerLifecycleCount> result = await InvokeAsync<PeerLifecycleCount>(path, new PeerLifecycleItems(ids),
            canWrite(), cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result<int>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        return result.Value.Count == expected ? Result<int>.Success(expected) : InvalidResponse<int>();
    }

    private Task<Result<T>> InvokeAsync<T>(string path, object payload, bool available,
        CancellationToken cancellationToken) where T : class
    {
        return available
            ? peer.InvokeAsync<T>(path, path[PeerLifecycleProtocol.PathPrefix.Length..], payload, cancellationToken)
            : Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
                "This item lifecycle operation is unavailable on the peer."));
    }

    private static bool ValidPair(LibraryDuplicatePair? pair)
    {
        return pair is { FirstTitle: not null, SecondTitle: not null, Reason.Length: > 0, Score: >= 0 and <= 1 } &&
               pair.FirstItemId.Value != Guid.Empty && pair.SecondItemId.Value != Guid.Empty &&
               pair.FirstItemId != pair.SecondItemId;
    }

    private static Result<T> InvalidResponse<T>()
    {
        return Result<T>.Failure(SessionErrorCodes.InvalidResponse, "Invalid item lifecycle response.");
    }
}
