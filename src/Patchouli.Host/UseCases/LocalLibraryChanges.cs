using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Caching;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Changes;

namespace Patchouli.Host.UseCases;

/// <summary>Direct in-process event registration. No transport, serialization or polling worker.</summary>
internal sealed class LocalLibraryChanges(
    ILibraryRevisionService revisions,
    ILibraryCatalogUseCases catalog,
    LibraryRevisionMonitor? monitor = null) : ILibraryChangeUseCases
{
    private readonly object _gate = new();
    private readonly HashSet<LibraryChangeBuffer> _subscriptions = [];
    private bool _stopping;

    public async Task<Result<ILibraryChangeSubscription>> SubscribeAsync(LibraryCatalogBrowseRequest snapshotRequest,
        CancellationToken cancellationToken = default)
    {
        if (snapshotRequest.After is not null || snapshotRequest.Limit is < 1 or > CatalogLimits.MaxPageSize)
        {
            return Result<ILibraryChangeSubscription>.Failure(AppErrorCodes.ValidationFailed,
                "A bounded first page is required.");
        }

        // Stable owner cell breaks the constructor/event-handler cycle without a reassigned captured local.
        System.Runtime.CompilerServices.StrongBox<LibraryChangeBuffer?> owner = new();
        EventHandler<LibraryRevisionCommittedEventArgs> committed = (_, args) => owner.Value!.Publish(args.ChangeSet);
        EventHandler external = (_, _) =>
            owner.Value!.Terminate(LibraryChangeKind.ResyncRequired, SessionErrorCodes.ResyncRequired);
        LibraryChangeBuffer buffer = new(() =>
        {
            revisions.ChangeCommitted -= committed;
            if (monitor is not null)
            {
                monitor.ExternalChangeDetected -= external;
            }

            lock (_gate)
            {
                _subscriptions.Remove(owner.Value!);
            }

            return ValueTask.CompletedTask;
        });
        owner.Value = buffer;
        lock (_gate)
        {
            if (_stopping)
            {
                return Result<ILibraryChangeSubscription>.Failure(SessionErrorCodes.Unavailable,
                    "Library changes are unavailable.");
            }

            _subscriptions.Add(buffer);
            revisions.ChangeCommitted += committed;
            if (monitor is not null)
            {
                monitor.ExternalChangeDetected += external;
            }
        }

        try
        {
            // Registration above must precede this existing bounded Catalog snapshot.
            Result<LibraryCatalogPage> snapshot =
                await catalog.BrowseItemsAsync(snapshotRequest, cancellationToken).ConfigureAwait(false);
            if (snapshot.IsFailure)
            {
                await buffer.DisposeAsync().ConfigureAwait(false);
                return Result<ILibraryChangeSubscription>.Failure(snapshot.ErrorCode!,
                    "Change snapshot is unavailable.");
            }

            buffer.Initialize(snapshot.Value);
            return Result<ILibraryChangeSubscription>.Success(buffer);
        }
        catch
        {
            await buffer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task StopAsync()
    {
        LibraryChangeBuffer[] outgoing;
        lock (_gate)
        {
            _stopping = true;
            outgoing = _subscriptions.ToArray();
        }

        foreach (LibraryChangeBuffer subscription in outgoing)
        {
            subscription.Terminate(LibraryChangeKind.Disconnected, SessionErrorCodes.Unavailable);
            await subscription.DisposeAsync().ConfigureAwait(false);
        }
    }
}
