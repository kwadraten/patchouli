using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.UseCases.Catalog;

namespace Patchouli.UseCases.Changes;

public enum LibraryChangeSubscriptionState
{
    Subscribed,
    Disconnected,
    ResyncRequired
}

public enum LibraryChangeKind
{
    ItemsChanged,
    FullRefresh,
    Disconnected,
    ResyncRequired
}

/// <summary>Only Library/item identities cross this boundary, never document or device identities.</summary>
public sealed record LibraryChangeNotice(
    LibraryWatermark Watermark,
    LibraryChangeKind Kind,
    IReadOnlyList<ItemId>? ItemIds = null,
    string? ErrorCode = null);

public static class LibraryChangeLimits
{
    public const int BufferCapacity = 64;
    public const int MaxItemIds = 128;
    public const int MaxFrameBytes = 2 * 1024 * 1024;
}

public interface ILibraryChangeSubscription : IAsyncDisposable
{
    /// <summary>Exactly one bounded first Catalog page, taken AFTER notification registration.</summary>
    LibraryCatalogPage InitialSnapshot { get; }

    LibraryChangeSubscriptionState State { get; }
    long Generation { get; }
    IAsyncEnumerable<LibraryChangeNotice> ReadAllAsync(CancellationToken cancellationToken = default);
}

public interface ILibraryChangeUseCases
{
    /// <summary>
    /// Registers first, snapshots one page, then suppresses notices at/below its watermark.
    /// This is NOT arbitrary replay from a historical watermark. Further pages use Catalog.
    /// </summary>
    Task<Result<ILibraryChangeSubscription>> SubscribeAsync(LibraryCatalogBrowseRequest snapshotRequest,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableLibraryChanges : ILibraryChangeUseCases
{
    public static readonly ILibraryChangeUseCases Instance = new UnavailableLibraryChanges();

    public Task<Result<ILibraryChangeSubscription>> SubscribeAsync(LibraryCatalogBrowseRequest snapshotRequest,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<ILibraryChangeSubscription>.Failure(
            SessionErrorCodes.CapabilityUnavailable, "Library changes are unavailable."));
    }
}
