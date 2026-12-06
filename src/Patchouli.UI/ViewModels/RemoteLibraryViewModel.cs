using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UI.ViewModels.Core;

namespace Patchouli.UI.ViewModels;

/// <summary>Explicit, read-only remote Catalog surface; no peer settings, editors or file actions.</summary>
public sealed partial class RemoteLibraryViewModel : ViewModelBase
{
    private readonly Func<RemoteLibraryConnectionProfile, Task> _connect;
    private readonly Func<ILibraryRequestLease?> _acquire;
    private readonly Func<Task>? _restartChanges;
    private readonly Func<CancellationToken, Task>? _awaitChangeBaseline;
    private long _lastAppliedRevision = -1;
    private TaskCompletionSource? _visibleLoad;
    private int _generation;
    private LibraryItemCursor? _after;
    private string _pageSearch = "";
    [ObservableProperty] private string _endpoint = "http://127.0.0.1:4537";
    [ObservableProperty] [JsonIgnore] public partial string Credential { get; set; } = "";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasMore;
    public ObservableCollection<LibraryCatalogItem> Items { get; } = [];
    public CatalogSharingViewModel Sharing { get; }
    public AsyncCommand ConnectCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand LoadMoreCommand { get; }
    public RelayCommand CloseCommand { get; }
    public Action<bool>? RequestClose { get; set; }

    public RemoteLibraryViewModel(Func<RemoteLibraryConnectionProfile, Task> connect,
        Func<ILibraryRequestLease?> acquire,
        CatalogSharingViewModel sharing, Func<Task>? restartChanges = null,
        Func<CancellationToken, Task>? awaitChangeBaseline = null)
    {
        _restartChanges = restartChanges;
        _awaitChangeBaseline = awaitChangeBaseline;
        Sharing = sharing;
        _connect = connect;
        _acquire = acquire;
        ConnectCommand = new AsyncCommand(ConnectAsync, () => !IsBusy);
        RefreshCommand = new AsyncCommand(async () =>
        {
            _pageSearch = SearchText;
            if (_restartChanges is not null)
            {
                await _restartChanges();
            }

            await LoadAsync(true);
        }, () => !IsBusy);
        LoadMoreCommand = new AsyncCommand(() => LoadAsync(false), () => !IsBusy && HasMore);
        CloseCommand = new RelayCommand(_ => RequestClose?.Invoke(false));
    }

    partial void OnIsBusyChanged(bool value)
    {
        ConnectCommand?.NotifyCanExecuteChanged();
        RefreshCommand?.NotifyCanExecuteChanged();
        LoadMoreCommand?.NotifyCanExecuteChanged();
    }

    partial void OnHasMoreChanged(bool value)
    {
        LoadMoreCommand?.NotifyCanExecuteChanged();
    }

    private async Task ConnectAsync()
    {
        _pageSearch = SearchText;
        IsBusy = true;
        try
        {
            await _connect(new RemoteLibraryConnectionProfile(Endpoint, Credential));
            Credential = "";
        }
        catch (RemoteLibraryConnectionException exception)
        {
            Status = exception.ErrorCode;
            return;
        }
        catch (OperationCanceledException)
        {
            Status = SessionErrorCodes.Unavailable;
            return;
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync(true);
        RequestClose?.Invoke(true);
    }

    public void Detach()
    {
        Sharing.RefreshStatus();
        Interlocked.Increment(ref _generation);
        Items.Clear();
        _lastAppliedRevision = -1;
        _after = null;
        HasMore = false;
        Status = SessionErrorCodes.Unavailable;
    }

    internal LibraryCatalogBrowseRequest ChangeSnapshotRequest()
    {
        return new LibraryCatalogBrowseRequest(100, Search: string.IsNullOrWhiteSpace(_pageSearch)
            ? null
            : new Patchouli.Core.Search.BibliographicItemSearch(_pageSearch, []));
    }

    internal async Task WaitForVisibleRefreshAsync(CancellationToken cancellationToken)
    {
        while (_visibleLoad is { Task.IsCompleted: false } pending)
        {
            await pending.Task.WaitAsync(cancellationToken);
        }
    }

    internal Task RefreshForChangeAsync(CancellationToken cancellationToken)
    {
        return LoadAsync(true, cancellationToken, false);
    }

    private async Task LoadAsync(bool reset, CancellationToken cancellationToken = default, bool useInput = true)
    {
        if (reset)
        {
            Sharing.RefreshStatus();
        }

        int generation = reset ? Interlocked.Increment(ref _generation) : _generation;
        using ILibraryRequestLease? lease = _acquire();
        if (lease is null || lease.UseCases.Kind != LibrarySessionKind.Remote)
        {
            Status = SessionErrorCodes.Unavailable;
            return;
        }

        TaskCompletionSource visible = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _visibleLoad = visible;
        IsBusy = true;
        ILibraryConnectionState? connection = lease.UseCases as ILibraryConnectionState;
        long connectionGeneration = connection?.ConnectionGeneration ?? 0;
        if (reset && useInput)
        {
            _pageSearch = SearchText;
        }

        try
        {
            if (_awaitChangeBaseline is not null)
            {
                await _awaitChangeBaseline(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Result<LibraryCatalogIdentity> identity = await lease.UseCases.Catalog.GetIdentityAsync(cancellationToken);
            Result<LibraryCatalogPage> page = await lease.UseCases.Catalog.BrowseItemsAsync(
                new LibraryCatalogBrowseRequest(100,
                    reset ? null : _after,
                    Search: string.IsNullOrWhiteSpace(_pageSearch)
                        ? null
                        : new Patchouli.Core.Search.BibliographicItemSearch(_pageSearch, [])), cancellationToken);
            if (!lease.IsCurrent || generation != _generation)
            {
                return;
            }

            if (identity.IsFailure || page.IsFailure)
            {
                Status = identity.IsFailure ? identity.ErrorCode! : page.ErrorCode!;
                return;
            }

            if (connection is not null && connection.ConnectionGeneration != connectionGeneration)
            {
                Status = connection.ConnectionError ?? SessionErrorCodes.Disconnected;
                return;
            }

            if (page.Value.Watermark.LibraryRevision < _lastAppliedRevision)
            {
                return;
            }

            _lastAppliedRevision = page.Value.Watermark.LibraryRevision;
            if (reset)
            {
                Items.Clear();
            }

            foreach (LibraryCatalogItem item in page.Value.Items)
            {
                Items.Add(item);
            }

            _after = page.Value.NextCursor;
            HasMore = page.Value.HasMore;
            Status = $"{identity.Value.DisplayName} · lib:{page.Value.Watermark.LibraryRevision}";
        }
        finally
        {
            visible.TrySetResult();
            if (generation == _generation)
            {
                IsBusy = false;
            }
        }
    }
}
