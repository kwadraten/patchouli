using System.Runtime.CompilerServices;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Host.Composition;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Host.UseCases;

internal sealed class LocalLibraryTaxonomyUseCases : ILibraryTaxonomyUseCases
{
    private const int SnapshotAttempts = 3;
    private static readonly ConditionalWeakTable<HostServices, PinState> PinStates = new();
    private readonly HostServices _services;
    private readonly PinState _pins;
    private readonly LocalUseCaseExecution _execution = new();

    internal LocalLibraryTaxonomyUseCases(HostServices services)
    {
        _services = services;
        _pins = PinStates.GetValue(services, static host => new PinState(host));
    }

    public Task<Result<TaxonomyTagListResult>> ListTagsAsync(CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => ReadWatermarkedAsync(async watermark =>
        {
            Result<IReadOnlyList<TagInfo>> tags = await _services.Tags.ListTagsAsync(cancellationToken)
                .ConfigureAwait(false);
            if (tags.IsFailure)
            {
                return Result<TaxonomyTagListResult>.Failure(tags.ErrorCode!, tags.ErrorMessage!);
            }

            Result<int> untagged = await _services.LibraryItems.CountUntaggedItemsAsync(cancellationToken)
                .ConfigureAwait(false);
            if (untagged.IsFailure)
            {
                return Result<TaxonomyTagListResult>.Failure(untagged.ErrorCode!, untagged.ErrorMessage!);
            }

            await _pins.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            Result<PinnedTagsAppSettings?> pinned;
            try
            {
                pinned = await ReadPinsAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _pins.Gate.Release();
            }

            if (pinned.IsFailure)
            {
                return Result<TaxonomyTagListResult>.Failure(pinned.ErrorCode!, pinned.ErrorMessage!);
            }

            Dictionary<string, int> pinnedOrder = TagNormalizer.NormalizeMany(pinned.Value)
                .Select((name, index) => (name, index)).ToDictionary(pair => pair.name, pair => pair.index,
                    StringComparer.Ordinal);
            TaxonomyTagSummary[] summaries = tags.Value
                .OrderBy(tag => pinnedOrder.GetValueOrDefault(tag.Name, int.MaxValue))
                .Select(tag => new TaxonomyTagSummary(tag.Name, tag.Count, null, pinnedOrder.ContainsKey(tag.Name)))
                .ToArray();
            return Result<TaxonomyTagListResult>.Success(new TaxonomyTagListResult(summaries, untagged.Value,
                watermark));
        }, cancellationToken), cancellationToken);
    }

    public Task<Result<TaxonomyCollectionListResult>> ListCollectionsAsync(
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => ReadWatermarkedAsync(async watermark =>
        {
            Result<IReadOnlyList<Collection>> collections = await _services.Collections
                .ListCollectionsAsync(cancellationToken).ConfigureAwait(false);
            return collections.IsSuccess
                ? Result<TaxonomyCollectionListResult>.Success(new TaxonomyCollectionListResult(
                    collections.Value.Select(ToSummary).ToArray(), watermark))
                : Result<TaxonomyCollectionListResult>.Failure(collections.ErrorCode!, collections.ErrorMessage!);
        }, cancellationToken), cancellationToken);
    }

    public Task<Result> AddTagToItemAsync(ItemId itemId, string tagName, CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => _services.Tags.AddTagsToItemsAsync([itemId], [tagName], cancellationToken),
            cancellationToken);
    }

    public Task<Result> RemoveTagFromItemAsync(ItemId itemId, string tagName,
        CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => _services.Tags.RemoveTagFromItemsAsync([itemId], tagName, cancellationToken),
            cancellationToken);
    }

    public Task<Result> RenameTagAsync(string oldName, string newName, CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => _services.Tags.RenameTagAsync(oldName, newName, cancellationToken),
            cancellationToken);
    }

    public Task<Result> DeleteTagAsync(string tagName, CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => _services.Tags.RemoveTagAsync(tagName, cancellationToken), cancellationToken);
    }

    public Task<Result> SetTagPinnedAsync(string tagName, bool isPinned, CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => SetPinAsync(tagName, isPinned, cancellationToken), cancellationToken);
    }

    public Task<Result> MergeTagsAsync(string sourceName, string targetName,
        CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => _services.Tags.MergeTagsAsync(sourceName, targetName, cancellationToken),
            cancellationToken);
    }

    public Task<Result<TaxonomyCollectionSummary>> CreateCollectionAsync(string name, CollectionId? parentId = null,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            if (parentId is not null)
            {
                return Result<TaxonomyCollectionSummary>.Failure(AppErrorCodes.UnsupportedOperation,
                    "The collection catalog supports one level.");
            }

            Result<Collection> created = await _services.Collections.CreateCollectionAsync(name, cancellationToken)
                .ConfigureAwait(false);
            return created.IsSuccess
                ? Result<TaxonomyCollectionSummary>.Success(ToSummary(created.Value))
                : Result<TaxonomyCollectionSummary>.Failure(created.ErrorCode!, created.ErrorMessage!,
                    created.Conflicts,
                    created.Details);
        }, cancellationToken);
    }

    public Task<Result> RenameCollectionAsync(CollectionId collectionId, string newName,
        CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(async () =>
        {
            Result<Collection> renamed = await _services.Collections.RenameCollectionAsync(collectionId, newName,
                cancellationToken).ConfigureAwait(false);
            return renamed.IsSuccess
                ? Result.Success()
                : Result.Failure(renamed.ErrorCode!, renamed.ErrorMessage!, renamed.Conflicts, renamed.Details);
        }, cancellationToken);
    }

    public Task<Result> DissolveCollectionAsync(CollectionId collectionId,
        CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => _services.Collections.DissolveCollectionAsync(collectionId, cancellationToken),
            cancellationToken);
    }

    public Task<Result> AddItemsToCollectionAsync(CollectionId collectionId, IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => _services.Collections.AddItemsAsync(collectionId, itemIds, cancellationToken),
            cancellationToken);
    }

    public Task<Result> RemoveItemsFromCollectionAsync(CollectionId collectionId, IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return RunCommandAsync(() => _services.Collections.RemoveItemsAsync(collectionId, itemIds, cancellationToken),
            cancellationToken);
    }

    internal Task StopAdmissionAndDrainAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    private async Task<Result<T>> ReadWatermarkedAsync<T>(Func<LibraryWatermark, Task<Result<T>>> read,
        CancellationToken cancellationToken)
    {
        // The existing services use separate read connections. Accept only a stable Library revision.
        for (int attempt = 0; attempt < SnapshotAttempts; attempt++)
        {
            Result<LibraryMetadata> before = await _services.Library.GetCurrentLibraryAsync(cancellationToken)
                .ConfigureAwait(false);
            if (before.IsFailure)
            {
                return Result<T>.Failure(before.ErrorCode!, before.ErrorMessage!);
            }

            LibraryWatermark watermark = new(before.Value.LibraryId, before.Value.LibraryRevision);
            Result<T> result = await read(watermark).ConfigureAwait(false);
            if (result.IsFailure)
            {
                return result;
            }

            Result<LibraryMetadata> after = await _services.Library.GetCurrentLibraryAsync(cancellationToken)
                .ConfigureAwait(false);
            if (after.IsFailure)
            {
                return Result<T>.Failure(after.ErrorCode!, after.ErrorMessage!);
            }

            if (after.Value.LibraryId == watermark.LibraryId &&
                after.Value.LibraryRevision == watermark.LibraryRevision)
            {
                return result;
            }
        }

        return Result<T>.Failure(SessionErrorCodes.Unavailable, "The library changed while reading its taxonomy.");
    }

    private async Task<Result> SetPinAsync(string tagName, bool isPinned, CancellationToken cancellationToken)
    {
        string? name = TagNormalizer.Normalize(tagName);
        if (name is null)
        {
            return Result.Failure(AppErrorCodes.ValidationFailed, "A tag name is required.");
        }

        await _pins.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Result<PinnedTagsAppSettings?> current = await ReadPinsAsync(cancellationToken).ConfigureAwait(false);
            if (current.IsFailure)
            {
                return Result.Failure(current.ErrorCode!, current.ErrorMessage!, current.Conflicts, current.Details);
            }

            PinnedTagsAppSettings next = [];
            next.AddRange(TagNormalizer.NormalizeMany(current.Value));
            if (next.Contains(name, StringComparer.Ordinal) == isPinned)
            {
                return Result.Success();
            }

            if (isPinned)
            {
                next.Add(name);
            }
            else
            {
                next.Remove(name);
            }

            // Once admitted, finish the revision commit or the coordinator's restoration of the previous setting.
            cancellationToken.ThrowIfCancellationRequested();
            SettingsSaveResult saved = await _services.LibrarySettingCoordinator.SaveEnabledAsync(
                LibrarySettingKeys.PinnedTags, next, _pins.DeviceId, CommitPinRevisionAsync).ConfigureAwait(false);
            return saved.IsSuccess
                ? Result.Success()
                : Result.Failure(saved.ErrorCode!, saved.ErrorMessage!);
        }
        finally
        {
            _pins.Gate.Release();
        }
    }

    private Task<Result<PinnedTagsAppSettings?>> ReadPinsAsync(CancellationToken cancellationToken)
    {
        return _services.LibrarySettingCoordinator.ReadAsync<PinnedTagsAppSettings>(LibrarySettingKeys.PinnedTags,
            true, cancellationToken);
    }

    private async Task<SettingsSaveResult> CommitPinRevisionAsync(CancellationToken cancellationToken)
    {
        Result<long> committed = await _services.LibraryRevisions.CommitAsync(
            LibraryChangeSet.Empty with { TagCatalogChanged = true }, cancellationToken).ConfigureAwait(false);
        return committed.IsSuccess
            ? SettingsSaveResult.Success
            : new SettingsSaveResult(false, committed.ErrorCode, committed.ErrorMessage, "library_setting_record",
                true);
    }

    private async Task<Result> RunCommandAsync(Func<Task<Result>> command, CancellationToken cancellationToken)
    {
        Result<Result> executed = await _execution.RunAsync(async () =>
            Result<Result>.Success(await command().ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        return executed.IsSuccess ? executed.Value : Result.Failure(executed.ErrorCode!, executed.ErrorMessage!);
    }

    private static TaxonomyCollectionSummary ToSummary(Collection collection)
    {
        // The collection service already provides the name order for the flat catalog.
        return new TaxonomyCollectionSummary(collection.CollectionId, collection.Name, null, collection.ItemCount, 0);
    }

    private sealed class PinState(HostServices host)
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public string DeviceId { get; } = string.IsNullOrWhiteSpace(host.StartupSettings.Sync.DeviceId)
            ? Guid.NewGuid().ToString("D")
            : host.StartupSettings.Sync.DeviceId;
    }

    // The settings catalog registers this CLR name and stores its value as a JSON array.
    private sealed class PinnedTagsAppSettings : List<string>
    {
        public PinnedTagsAppSettings()
        {
        }
    }
}
