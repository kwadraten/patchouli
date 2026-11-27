using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels.Editor;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Changes;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _changeStop;
    private Task? _changePump;
    private TaskCompletionSource? _changeReady;
    private int _changeEpoch;
    [ObservableProperty] public partial string LibraryChangeStatus { get; private set; } = "变更：已断开";

    private Task EnsureSessionChangeNotifications(ILibraryUseCases source)
    {
        if (ReferenceEquals(source, _observedChangeUseCases))
        {
            return _changeReady?.Task ?? Task.CompletedTask;
        }

        DetachLibraryChangeNotifications(false);
        _observedChangeUseCases = source;
        Shell.ObserveSessionChanges(true);
        CancellationTokenSource stop = new();
        _changeStop = stop;
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _changeReady = ready;
        int epoch = _changeEpoch;
        int generation = LibraryGeneration;
        LibraryCatalogBrowseRequest request = source.Kind == LibrarySessionKind.Remote
            ? RemoteLibrary.ChangeSnapshotRequest()
            : new LibraryCatalogBrowseRequest(100);
        // Local SubscribeAsync registers synchronously before its existing Catalog worker boundary.
        _changePump = PumpSessionChangesAsync(source, request, epoch, generation, stop, ready);
        _changePump.Observe("session-changes", "consume");
        return ready.Task;
    }

    internal async Task RestartSessionChangesAsync()
    {
        ILibraryUseCases source = await UseCasesAsync();
        DetachLibraryChangeNotifications(false);
        EnsureSessionChangeNotifications(source).Observe("session-changes", "restart");
    }

    private void DetachLibraryChangeNotifications(bool resetShell = true)
    {
        Interlocked.Increment(ref _changeEpoch);
        _changeReady?.TrySetResult(); // Release page readers even if teardown interrupts baseline registration.
        _observedChangeUseCases = null;
        CancellationTokenSource? stop = _changeStop;
        _changeStop = null;
        if (stop is not null)
        {
            stop.Cancel();
            (_changePump ?? Task.CompletedTask).ContinueWith(_ => stop.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        if (resetShell)
        {
            Shell.ObserveSessionChanges(false);
        }

        LibraryChangeStatus = "变更：已断开";
    }

    private bool CurrentChangeConsumer(ILibraryUseCases source, int epoch, int generation)
    {
        return epoch == _changeEpoch && generation == LibraryGeneration &&
               ReferenceEquals(source, _observedChangeUseCases);
    }

    private Task OnChangeUiAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        return Observable.Start(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return action();
            }, _uiScheduler)
            .ToTask(cancellationToken).Unwrap();
    }

    private async Task PumpSessionChangesAsync(ILibraryUseCases source, LibraryCatalogBrowseRequest request,
        int epoch, int generation, CancellationTokenSource stop, TaskCompletionSource ready)
    {
        try
        {
            Result<ILibraryChangeSubscription> opened =
                await source.Changes.SubscribeAsync(request, stop.Token).ConfigureAwait(false);
            if (opened.IsFailure)
            {
                await OnChangeUiAsync(() =>
                {
                    if (CurrentChangeConsumer(source, epoch, generation))
                    {
                        LibraryChangeStatus = "变更：已断开 (" + opened.ErrorCode + ")";
                        // A not-yet-initialized local Library has no baseline to subscribe to yet.
                        if (source.Kind == LibrarySessionKind.Local &&
                            opened.ErrorCode != SessionErrorCodes.CapabilityUnavailable)
                        {
                            _observedChangeUseCases = null;
                        }
                    }

                    return Task.CompletedTask;
                }, stop.Token).ConfigureAwait(false);
                // A failed baseline must still release anything waiting on it: a Library that is
                // not initialized yet (first open, before creation) has nothing to subscribe to,
                // and holding the barrier would stall the page load that legitimately runs later.
                ready.TrySetResult();
                return;
            }

            await using ILibraryChangeSubscription subscription = opened.Value;
            LibraryChangeSubscriptionState baselineState = subscription.State;
            await OnChangeUiAsync(() =>
            {
                if (CurrentChangeConsumer(source, epoch, generation))
                {
                    SetChangeStatus(baselineState);
                }

                // Local page readers await this baseline before their normal in-process query.
                // Do not start a competing refresh that cancels an explicit/manual refresh.
                return Task.CompletedTask;
            }, stop.Token).ConfigureAwait(false);
            ready.TrySetResult();
            await using SessionNoticeReader reader = new(subscription, stop.Token);
            while (true)
            {
                LibraryChangeNotice? notice = await reader.ReadAsync().ConfigureAwait(false);
                if (notice is null)
                {
                    break;
                }

                // Wait for an in-flight visible refresh off the dispatcher: awaiting it inside the
                // UI-scheduled callback would hold the dispatcher queue and delay unrelated work
                // (searches, selection) that needs the same thread. Only the application itself
                // is scheduled on the UI thread, and it stays short.
                if (source.Kind == LibrarySessionKind.Remote)
                {
                    await RemoteLibrary.WaitForVisibleRefreshAsync(stop.Token).ConfigureAwait(false);
                }
                else
                {
                    await Shell.WaitForVisibleRefreshAsync(stop.Token).ConfigureAwait(false);
                }

                if (!CurrentChangeConsumer(source, epoch, generation))
                {
                    continue;
                }

                LibraryChangeNotice merged = reader.DrainAvailable(notice);
                await OnChangeUiAsync(() => ApplySessionNoticeAsync(source, merged, stop.Token), stop.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            ready.TrySetResult();
        }
    }

    private sealed class SessionNoticeReader : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly IAsyncEnumerator<LibraryChangeNotice> _reader;
        private Task<bool> _next;

        internal SessionNoticeReader(ILibraryChangeSubscription subscription, CancellationToken cancellationToken)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _reader = subscription.ReadAllAsync(_stop.Token).GetAsyncEnumerator(_stop.Token);
            _next = _reader.MoveNextAsync().AsTask();
        }

        internal async Task<LibraryChangeNotice?> ReadAsync()
        {
            if (!await _next.ConfigureAwait(false))
            {
                return null;
            }

            LibraryChangeNotice notice = _reader.Current;
            _next = _reader.MoveNextAsync().AsTask();
            return notice;
        }

        internal LibraryChangeNotice DrainAvailable(LibraryChangeNotice notice)
        {
            for (int count = 0;
                 count < LibraryChangeLimits.BufferCapacity && _next.IsCompletedSuccessfully && _next.Result;
                 count++)
            {
                notice = Merge(notice, _reader.Current);
                _next = _reader.MoveNextAsync().AsTask();
            }

            return notice;
        }

        private static LibraryChangeNotice Merge(LibraryChangeNotice left, LibraryChangeNotice right)
        {
            if (right.Kind is LibraryChangeKind.ResyncRequired or LibraryChangeKind.Disconnected)
            {
                return right;
            }

            if (left.Kind is LibraryChangeKind.ResyncRequired or LibraryChangeKind.Disconnected)
            {
                return left;
            }

            if (left.Watermark.LibraryId != right.Watermark.LibraryId)
            {
                return new LibraryChangeNotice(left.Watermark, LibraryChangeKind.ResyncRequired,
                    ErrorCode: SessionErrorCodes.ResyncRequired);
            }

            if (left.Kind != LibraryChangeKind.ItemsChanged || right.Kind != LibraryChangeKind.ItemsChanged ||
                left.ItemIds is null || right.ItemIds is null)
            {
                return new LibraryChangeNotice(right.Watermark, LibraryChangeKind.FullRefresh);
            }

            ItemId[] ids = left.ItemIds.Concat(right.ItemIds).Distinct().ToArray();
            return ids.Length <= LibraryChangeLimits.MaxItemIds
                ? new LibraryChangeNotice(right.Watermark, LibraryChangeKind.ItemsChanged, ids)
                : new LibraryChangeNotice(right.Watermark, LibraryChangeKind.FullRefresh);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try
            {
                await _next.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            await _reader.DisposeAsync().ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    private void SetChangeStatus(LibraryChangeSubscriptionState state)
    {
        LibraryChangeStatus = state switch
        {
            LibraryChangeSubscriptionState.Subscribed => "变更：已订阅",
            LibraryChangeSubscriptionState.ResyncRequired => "变更：需要完整刷新（点击刷新重新订阅）",
            _ => "变更：已断开"
        };
    }

    private async Task ApplySessionNoticeAsync(ILibraryUseCases source, LibraryChangeNotice notice,
        CancellationToken cancellationToken)
    {
        if (notice.Kind == LibraryChangeKind.Disconnected)
        {
            SetChangeStatus(LibraryChangeSubscriptionState.Disconnected);
            return;
        }

        bool resync = notice.Kind == LibraryChangeKind.ResyncRequired;
        if (resync)
        {
            SetChangeStatus(LibraryChangeSubscriptionState.ResyncRequired);
        }

        if (source.Kind == LibrarySessionKind.Remote)
        {
            await RemoteLibrary.RefreshForChangeAsync(cancellationToken);
            return;
        }

        if (_services is null)
        {
            return;
        }

        if (notice.Kind == LibraryChangeKind.ItemsChanged && notice.ItemIds is { } itemIds)
        {
            LibraryChangeSet change = new(notice.Watermark.LibraryRevision, itemIds, [], [], [], [], []);
            await Shell.ApplySessionChangeAsync(change, cancellationToken);
            await RefreshAfterLibraryChangeAsync(source, change, cancellationToken);
            return;
        }

        // Unknown/oversized scopes and resync never become a truncated item patch.
        await Shell.RefreshForSessionChangeAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        ItemId[] openIds = OpenTabs.Select(tab => tab.Content).OfType<ItemEditorViewModel>()
            .Where(editor => Guid.TryParse(editor.ItemIdText, out _)).Select(editor => ItemId.Parse(editor.ItemIdText))
            .Distinct().ToArray();
        await RefreshOpenItemEditorsAsync(openIds, notice.Watermark.LibraryRevision);
        cancellationToken.ThrowIfCancellationRequested();
        if (_settingsViewModel is { } settings)
        {
            await settings.CslStyleManager.RefreshIfLoadedAsync();
        }

        cancellationToken.ThrowIfCancellationRequested();
        await RefreshCslPreviewsAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (_searchFilters is { } filters)
        {
            await filters.ReloadOptionsAsync();
        }

        foreach (ItemEditorViewModel editor in OpenTabs.Select(tab => tab.Content).OfType<ItemEditorViewModel>()
                     .ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await editor.RefreshCollectionCatalogAsync();
        }

        if (_searchEvidenceViewModel is { FullTextResults.Count: > 0 } search)
        {
            await search.SearchCommand.ExecuteAsync();
        }
    }
}
