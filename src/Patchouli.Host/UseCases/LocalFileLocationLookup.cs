using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;

namespace Patchouli.Host.UseCases;

/// <summary>
/// Host-owned device-local file location lookup (issue #84, ADR 0058): bounded batches of item
/// ids resolved through the existing first-screen query — no second SQL surface, no path
/// leaking into the Library session contract. Items without a usable local source path are
/// simply absent; a batch above <see cref="LocalFileLocationLimits.MaxItemIds"/> fails
/// explicitly rather than scanning unboundedly.
/// </summary>
internal sealed class LocalFileLocationLookup : ILocalFileLocationLookup
{
    private readonly ILibraryItemQueryService _query;

    internal LocalFileLocationLookup(ILibraryItemQueryService query)
    {
        _query = query;
    }

    public async Task<Result<IReadOnlyDictionary<ItemId, LocalFileLocation>>> LocateAsync(
        IReadOnlyCollection<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count == 0)
        {
            return Result<IReadOnlyDictionary<ItemId, LocalFileLocation>>.Success(
                new Dictionary<ItemId, LocalFileLocation>());
        }

        if (itemIds.Count > LocalFileLocationLimits.MaxItemIds)
        {
            return Result<IReadOnlyDictionary<ItemId, LocalFileLocation>>.Failure(
                AppErrorCodes.ValidationFailed,
                $"A file location lookup accepts at most {LocalFileLocationLimits.MaxItemIds} item ids; split the batch.");
        }

        Result<IReadOnlyList<LibraryItemRow>> rows =
            await _query.GetRowsByIdsAsync(itemIds, cancellationToken).ConfigureAwait(false);
        if (rows.IsFailure)
        {
            return Result<IReadOnlyDictionary<ItemId, LocalFileLocation>>.Failure(
                rows.ErrorCode!, rows.ErrorMessage!);
        }

        Dictionary<ItemId, LocalFileLocation> located = new();
        foreach (LibraryItemRow row in rows.Value)
        {
            if (!string.IsNullOrWhiteSpace(row.SourcePath))
            {
                located[row.ItemId] = new LocalFileLocation(row.LinkedFileName ?? "", row.SourcePath);
            }
        }

        return Result<IReadOnlyDictionary<ItemId, LocalFileLocation>>.Success(located);
    }
}
