using System.Collections.ObjectModel;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.UI.ViewModels;

/// <summary>Remote Library connection controls and catalog state.</summary>
public sealed partial class RemoteLibraryViewModel : ViewModelBase
{
    private readonly Func<RemoteLibraryConnectionProfile, Task> _connect;
    private readonly Func<ILibraryRequestLease?> _acquire;
    private readonly Func<Task>? _restartChanges;
    private readonly Func<CancellationToken, Task>? _awaitChangeBaseline;
    private readonly Func<Task>? _disconnect;
    private readonly Func<bool>? _isRemoteSession;
    private Func<Task>? _dialogDisconnect;
    private Func<bool>? _dialogIsRemoteSession;
    private CancellationTokenSource? _pendingSshConnection;
    private RemoteSshTunnelSession? _sshTunnel;
    private bool _connectedRemote;
    private bool _disposed;
    private long _lastAppliedRevision = -1;
    private TaskCompletionSource? _visibleLoad;
    private int _generation;
    private LibraryItemCursor? _after;
    private string _pageSearch = "";
    [ObservableProperty] private string _endpoint = "http://127.0.0.1:4537";
    [ObservableProperty] [JsonIgnore] public partial string Credential { get; set; } = "";
    [ObservableProperty] private bool _isSshMode = true;
    [ObservableProperty] private string _sshTarget = "";
    [ObservableProperty] private string _sshRemoteExecutable = "";
    [ObservableProperty] private string _sshRemoteDatabase = "";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasMore;
    public ObservableCollection<LibraryCatalogItem> Items { get; } = [];
    public CatalogSharingViewModel Sharing { get; }
    public AsyncCommand ConnectCommand { get; }
    public AsyncCommand ConnectSshCommand { get; }
    public AsyncCommand DisconnectCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand LoadMoreCommand { get; }
    public RelayCommand CloseCommand { get; }
    public Action<bool>? RequestClose { get; set; }

    [ExcludeFromDerivedGeneration] public bool IsManualMode => !IsSshMode;

    [ExcludeFromDerivedGeneration]
    public AsyncCommand ActiveConnectCommand => IsSshMode ? ConnectSshCommand : ConnectCommand;

    [ExcludeFromDerivedGeneration]
    public bool IsConnectedRemote => _isRemoteSession?.Invoke() ?? _dialogIsRemoteSession?.Invoke() ?? _connectedRemote;

    public RemoteLibraryViewModel(Func<RemoteLibraryConnectionProfile, Task> connect,
        Func<ILibraryRequestLease?> acquire,
        CatalogSharingViewModel sharing, Func<Task>? restartChanges = null,
        Func<CancellationToken, Task>? awaitChangeBaseline = null,
        Func<Task>? disconnect = null, Func<bool>? isRemoteSession = null)
    {
        _restartChanges = restartChanges;
        _awaitChangeBaseline = awaitChangeBaseline;
        Sharing = sharing;
        _connect = connect;
        _acquire = acquire;
        _disconnect = disconnect;
        _isRemoteSession = isRemoteSession;
        ConnectCommand = new AsyncCommand(ConnectAsync, () => !_disposed && !IsBusy);
        ConnectSshCommand = new AsyncCommand(ConnectSshAsync,
            () => !_disposed && !IsBusy && !string.IsNullOrWhiteSpace(SshTarget));
        DisconnectCommand = new AsyncCommand(DisconnectAsync,
            () => !_disposed && !IsBusy && IsConnectedRemote && (_disconnect ?? _dialogDisconnect) is not null);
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
        ConnectSshCommand?.NotifyCanExecuteChanged();
        DisconnectCommand?.NotifyCanExecuteChanged();
        RefreshCommand?.NotifyCanExecuteChanged();
        LoadMoreCommand?.NotifyCanExecuteChanged();
    }

    partial void OnHasMoreChanged(bool value)
    {
        LoadMoreCommand?.NotifyCanExecuteChanged();
    }

    partial void OnIsSshModeChanged(bool value)
    {
        Raise(nameof(IsManualMode));
        Raise(nameof(ActiveConnectCommand));
    }

    partial void OnSshTargetChanged(string value)
    {
        ConnectSshCommand?.NotifyCanExecuteChanged();
    }

    private async Task ConnectAsync()
    {
        _pageSearch = SearchText;
        IsBusy = true;
        try
        {
            await _connect(new RemoteLibraryConnectionProfile(Endpoint, Credential));
            Credential = "";
            await ReleaseSshTunnelAsync();
            _connectedRemote = true;
            NotifyConnectionStateChanged();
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

    private async Task ConnectSshAsync(CancellationToken cancellationToken)
    {
        if (_disposed || IsBusy)
        {
            return;
        }

        _pageSearch = SearchText;
        IsBusy = true;
        Status = "正在连接 SSH…";
        RemoteSshTunnelSession? tunnel = null;
        try
        {
            using (CancellationTokenSource pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                _pendingSshConnection = pending;
                try
                {
                    RemoteSshConnectRequest request = new(SshTarget, SshRemoteExecutable, SshRemoteDatabase);
                    tunnel = await RemoteSshTunnelSession.ConnectAsync(request, pending.Token);
                    pending.Token.ThrowIfCancellationRequested();
                }
                finally
                {
                    _pendingSshConnection = null;
                }
            }

            // Switching the Library calls Detach, which owns the previous tunnel.
            await _connect(new RemoteLibraryConnectionProfile(tunnel.Endpoint, tunnel.Token));
            if (_disposed)
            {
                return;
            }

            await ReleaseSshTunnelAsync();
            _sshTunnel = tunnel;
            tunnel = null;
            _connectedRemote = true;
            NotifyConnectionStateChanged();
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
        catch (Exception exception) when (exception is IOException or SocketException or TimeoutException
                                              or ArgumentException)
        {
            Status = exception.Message;
            return;
        }
        finally
        {
            try
            {
                if (tunnel is not null)
                {
                    await tunnel.DisposeAsync();
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        await LoadAsync(true);
        RequestClose?.Invoke(true);
    }

    private async Task DisconnectAsync()
    {
        Func<Task>? disconnect = _disconnect ?? _dialogDisconnect;
        if (_disposed || IsBusy || !IsConnectedRemote || disconnect is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await disconnect();
            await ReleaseSshTunnelAsync();
            _connectedRemote = false;
            Status = "";
        }
        catch (InvalidOperationException exception)
        {
            Status = exception.Message;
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
            NotifyConnectionStateChanged();
        }

        RequestClose?.Invoke(true);
    }

    internal void SetDialogSessionActions(Func<Task>? disconnect, Func<bool>? isRemoteSession)
    {
        _dialogDisconnect = disconnect;
        _dialogIsRemoteSession = isRemoteSession;
        NotifyConnectionStateChanged();
    }

    internal void CancelPendingSshConnection()
    {
        _pendingSshConnection?.Cancel();
    }

    private void NotifyConnectionStateChanged()
    {
        Raise(nameof(IsConnectedRemote));
        DisconnectCommand.NotifyCanExecuteChanged();
    }

    private ValueTask ReleaseSshTunnelAsync()
    {
        RemoteSshTunnelSession? tunnel = _sshTunnel;
        _sshTunnel = null;
        return tunnel?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            CancelPendingSshConnection();
            ReleaseSshTunnelAsync().AsTask().Observe("remote-library", "dispose-ssh-tunnel");
        }

        base.Dispose(disposing);
    }

    public void Detach()
    {
        CancelPendingSshConnection();
        ReleaseSshTunnelAsync().AsTask().Observe("remote-library", "detach-ssh-tunnel");
        _connectedRemote = false;
        NotifyConnectionStateChanged();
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
