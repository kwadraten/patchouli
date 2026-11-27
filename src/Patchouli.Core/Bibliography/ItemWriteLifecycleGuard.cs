using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Core.Bibliography;

/// <summary>One lifecycle rule/text for item metadata and source-page writes.</summary>
public static class ItemWriteLifecycleGuard
{
    public static async Task<Result> ValidateAsync(IItemService items, ItemId itemId,
        CancellationToken cancellationToken = default)
    {
        Result<ItemLifecycleInfo> lifecycle =
            await items.GetItemLifecycleAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (lifecycle.IsFailure)
        {
            return Result.Failure(lifecycle.ErrorCode!, lifecycle.ErrorMessage!);
        }

        return lifecycle.Value.State switch
        {
            ItemLifecycleState.Trash => Result.Failure(AppErrorCodes.ItemInTrash,
                $"Item {itemId} is in trash (deleted_at: {lifecycle.Value.DeletedAt:O})."),
            ItemLifecycleState.Merged => Result.Failure(AppErrorCodes.ItemMerged,
                $"Item {itemId} is merged into {lifecycle.Value.MergedIntoItemId}."),
            ItemLifecycleState.Purged => Result.Failure(AppErrorCodes.NotFound,
                $"Item {itemId} was purged (purged_at: {lifecycle.Value.PurgedAt:O})."),
            _ => Result.Success()
        };
    }
}
