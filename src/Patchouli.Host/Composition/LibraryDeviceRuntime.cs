using Patchouli.Core.Library;
using Patchouli.Infrastructure.Credentials;
using Patchouli.Core.Time;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.Import;
using Patchouli.Host.Mcp;
using Patchouli.Host.ZoteroConnector;
using Patchouli.Infrastructure.Mcp;
using Patchouli.UseCases;
using Patchouli.UI;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.Host.Remote;

namespace Patchouli.Host.Composition;

/// <summary>Device listeners outlive the single admitted Library. Switches never restart them.</summary>
public sealed class LibraryDeviceRuntime : ILibraryDeviceRuntime, ILibraryRequestSource, ILocalFileLocationLookup,
    IDeviceLibraryListeners<McpServerHost, CitationInteropHost>, ICatalogPeerControl
{
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly object _gate = new();
    private AdmittedSession? _session;
    private readonly Func<HttpMessageHandler>? _remoteTransportFactory;
    private readonly string _settingsPath;
    private readonly Patchouli.Core.Capture.IWebCaptureTargetProvider _captureTargets;
    private CancellationTokenSource? _invalidation;
    private TaskCompletionSource? _drained;
    private int _active;
    private bool _admitting;
    private bool _disposed;
    private long _generation;

    public LibraryDeviceRuntime(LibrarySessionOpenRequest configuration) : this(configuration, null)
    {
    }

    internal LibraryDeviceRuntime(LibrarySessionOpenRequest configuration,
        Func<HttpMessageHandler>? remoteTransportFactory)
    {
        _remoteTransportFactory = remoteTransportFactory;
        if (configuration.DeviceCitationBridge is not null and not ICitationDesktopBridge)
        {
            throw new ArgumentException("DeviceCitationBridge must implement ICitationDesktopBridge.",
                nameof(configuration));
        }

        ICitationDesktopBridge desktopBridge = configuration.DeviceCitationBridge as ICitationDesktopBridge ??
                                               UnavailableCitationDesktopBridge.Instance;
        _captureTargets = configuration.CaptureTargets ??
                          desktopBridge as Patchouli.Core.Capture.IWebCaptureTargetProvider ??
                          Core.Capture.LibraryRootCaptureTargetProvider.Instance;
        Action<Exception, string, string?> report = configuration.ReportUnexpected ??
                                                    ((exception, boundary, operation) =>
                                                        System.Diagnostics.Trace.WriteLine(
                                                            $"{boundary}/{operation}: {exception}"));
        IAppPaths? paths = configuration.AppPaths as IAppPaths;
        _settingsPath = configuration.SettingsPath ?? paths?.Resolve().UserSettingsPath ??
            new PlatformAppPaths().Resolve().UserSettingsPath;
        Mcp = new McpServerHost(new McpServerHostDependencies(
            new McpServerSettingsService(_settingsPath, new SystemClock()), null,
            new DeviceMcpServerInstanceFactory(this)), report);
        string staging = Path.Combine(paths?.Resolve().DataDirectory ??
                                      Path.Combine(Path.GetTempPath(), "patchouli"), "connector-uploads");
        UploadStagingService uploads = new(staging, ZoteroConnectorRequestHandler.MaxAttachmentBodyBytes,
            reportCleanupFailure: exception => report(exception, "connector-uploads", "cleanup"));
        CitationInterop = new CitationInteropHost(this, report, uploads, desktopBridge)
        {
            Translators = new TranslatorStore(
                new TranslatorRegistry((paths ?? new PlatformAppPaths()).Resolve().DataDirectory),
                CreateTranslatorClient)
        };
        CatalogPeer = new CatalogPeerHost(this, report);
    }

    private HttpClient CreateTranslatorClient()
    {
        lock (_gate)
        {
            if (_session?.Local is { } local)
            {
                return local.Services.CreateHttpClient(HostHttpPurpose.PluginCatalog);
            }
        }

        PatchouliAppSettings settings = PatchouliAppSettings.Load(_settingsPath);
        HostHttpClientFactory clients = new(null,
            HostServices.CreateNetworkPolicy(settings.Network, new CredentialStore(_settingsPath)));
        return clients.CreateClient(HostHttpPurpose.PluginCatalog);
    }

    public McpServerHost Mcp { get; }
    public CitationInteropHost CitationInterop { get; }
    public CatalogPeerHost CatalogPeer { get; }
    CatalogPeerStatus ICatalogPeerControl.Status => CatalogPeer.Status;
    string? ICatalogPeerControl.PersistentToken => CatalogPeer.PersistentToken;
    bool ICatalogPeerControl.PersistentReadOnly => CatalogPeer.PersistentReadOnly;

    async Task ICatalogPeerControl.StartAsync(int port, CancellationToken cancellationToken)
    {
        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (CatalogPeer.Status.State == CatalogPeerState.Listening)
            {
                await CatalogPeer.StartAsync(port, cancellationToken).ConfigureAwait(false);
                return;
            }

            RemotePeerAppSettings? peer = PatchouliAppSettings.Load(_settingsPath).RemotePeer;
            if (peer is not null && !string.IsNullOrWhiteSpace(peer.PersistentToken))
            {
                await CatalogPeer.SetPersistentCredentialAsync(peer.PersistentToken,
                    peer.PersistentScope == "read", cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await CatalogPeer.StartAsync(port, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await CatalogPeer.SetPersistentCredentialAsync(null).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _switchGate.Release();
        }
    }

    async Task ICatalogPeerControl.StopAsync()
    {
        await _switchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CatalogPeer.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    Task<CatalogPeerCredentialGrant> ICatalogPeerControl.IssueCredentialAsync(TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        return CatalogPeer.IssueCredentialAsync(lifetime, cancellationToken);
    }

    Task<CatalogPeerCredentialGrant> ICatalogPeerControl.IssueCredentialAsync(TimeSpan lifetime, bool readOnly,
        CancellationToken cancellationToken)
    {
        return CatalogPeer.IssueCredentialAsync(lifetime, readOnly, cancellationToken);
    }

    async Task ICatalogPeerControl.SetPersistentCredentialAsync(string? token, bool readOnly,
        CancellationToken cancellationToken)
    {
        CatalogPeerCredentials.ValidatePersistentToken(token);
        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PatchouliAppSettings settings = PatchouliAppSettings.Load(_settingsPath);
            RemotePeerAppSettings peer = settings.RemotePeer ?? new RemotePeerAppSettings();
            PatchouliAppSettings updated = settings with
            {
                RemotePeer = peer with
                {
                    PersistentToken = string.IsNullOrWhiteSpace(token) ? "" : token,
                    PersistentScope = readOnly ? "read" : "full"
                }
            };

            if (CatalogPeer.Status.State == CatalogPeerState.Listening || string.IsNullOrWhiteSpace(token))
            {
                await CatalogPeer.UpdatePersistentCredentialAsync(token, readOnly, SaveAsync, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await SaveAsync(cancellationToken).ConfigureAwait(false);
            }

            async Task SaveAsync(CancellationToken saveCancellation)
            {
                SettingsSaveResult result = await updated.SaveFieldLevelAsync(_settingsPath,
                    new HashSet<string>(StringComparer.Ordinal) { nameof(PatchouliAppSettings.RemotePeer) },
                    saveCancellation).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    throw new IOException($"Could not save the remote peer settings ({result.ErrorCode}).");
                }
            }
        }
        finally
        {
            _switchGate.Release();
        }
    }

    CatalogPeerRevokeResult ICatalogPeerControl.RevokeCredential(string handle)
    {
        return CatalogPeer.RevokeCredential(handle);
    }

    public long Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return _admitting;
            }
        }
    }

    public async Task<Result<IReadOnlyDictionary<Core.Ids.ItemId, LocalFileLocation>>> LocateAsync(
        IReadOnlyCollection<Core.Ids.ItemId> itemIds, CancellationToken cancellationToken = default)
    {
        using RequestLease? lease = Acquire();
        if (lease?.LocalSession is not { } local)
        {
            return Result<IReadOnlyDictionary<Core.Ids.ItemId, LocalFileLocation>>.Failure(
                lease is null ? SessionErrorCodes.Unavailable : SessionErrorCodes.CapabilityUnavailable,
                "File locations are available only for an admitted local Library.");
        }

        return await Task.Run(() => local.Services.LocalFileLocations.LocateAsync(itemIds, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public ILibraryRequestLease? TryAcquire()
    {
        return Acquire();
    }

    internal RequestLease? Acquire()
    {
        lock (_gate)
        {
            if (!_admitting || _session is null || _invalidation is null)
            {
                return null;
            }

            _active++;
            return new RequestLease(this, _session, _generation, _invalidation.Token);
        }
    }

    public async Task<object> OpenAsync(LibrarySessionOpenRequest request,
        CancellationToken cancellationToken = default)
    {
        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await CloseCoreAsync().ConfigureAwait(false);
            LibrarySession incoming = await LibrarySession.OpenForDeviceAsync(request, this, cancellationToken)
                .ConfigureAwait(false);
            lock (_gate)
            {
                _session = new AdmittedSession(incoming.UseCases, incoming, incoming);
                _invalidation = new CancellationTokenSource();
                _generation++;
                _admitting = true;
            }

            return incoming;
        }
        finally
        {
            _switchGate.Release();
        }
    }

    public async Task<object> OpenRemoteAsync(RemoteLibraryConnectionProfile profile,
        CancellationToken cancellationToken = default)
    {
        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await CloseCoreAsync().ConfigureAwait(false);
            Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(profile,
                    _remoteTransportFactory, cancellationToken: cancellationToken, captureTargets: _captureTargets)
                .ConfigureAwait(false);
            if (connected.IsFailure)
            {
                throw new RemoteLibraryConnectionException(connected.ErrorCode!);
            }

            AdmittedSession binding = new(connected.Value.UseCases, null, connected.Value);
            lock (_gate)
            {
                _session = binding;
                _invalidation = new CancellationTokenSource();
                _generation++;
                _admitting = true;
            }

            return new RemoteHandle(this, binding);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CloseCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    internal async Task CloseSessionAsync(LibrarySession session)
    {
        await _switchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session?.Local, session))
            {
                await CloseCoreAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private async Task CloseCoreAsync(bool preserveManualDrafts = false)
    {
        AdmittedSession? outgoing;
        CancellationTokenSource? invalidation;
        Task drain;
        lock (_gate)
        {
            _admitting = false;
            outgoing = _session;
            invalidation = _invalidation;
            drain = _active == 0
                ? Task.CompletedTask
                : (_drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        try
        {
            // Only interactive waits observe invalidation. Short work and its HTTP response drain intact.
            invalidation?.Cancel();
        }
        finally
        {
            // A throwing cancellation callback must not bypass the actual drain or Library release.
            await drain.ConfigureAwait(false);
            try
            {
                if (outgoing is not null)
                {
                    if (outgoing.Local is { } local)
                    {
                        await local.DisposeResourcesAsync(preserveManualDrafts).ConfigureAwait(false);
                    }
                    else
                    {
                        await outgoing.Lifetime.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    _session = null;
                    _invalidation = null;
                    _drained = null;
                }

                invalidation?.Dispose();
                if (Mcp.Server is { } server)
                {
                    server.HostInstanceId = null;
                    server.HostLibraryId = null;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _switchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                await CloseCoreAsync(true).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    try
                    {
                        await CatalogPeer.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        await CitationInterop.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await Mcp.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _switchGate.Release();
        }
    }

    internal sealed record AdmittedSession(ILibraryUseCases UseCases, LibrarySession? Local, IAsyncDisposable Lifetime);

    private sealed class RemoteHandle(LibraryDeviceRuntime owner, AdmittedSession binding) : ILibrarySessionHandle
    {
        public ILibraryUseCases UseCases => binding.UseCases;

        public async ValueTask DisposeAsync()
        {
            await owner._switchGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(owner._session, binding))
                {
                    await owner.CloseCoreAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                owner._switchGate.Release();
            }
        }
    }

    internal sealed class RequestLease(
        LibraryDeviceRuntime owner,
        AdmittedSession session,
        long generation,
        CancellationToken invalidation) : ILibraryRequestLease
    {
        private int _released;
        private AdmittedSession Binding { get; } = session;
        internal LibrarySession? LocalSession => Binding.Local;
        public ILibraryUseCases UseCases => Binding.UseCases;
        public long Generation { get; } = generation;
        public CancellationToken Invalidation { get; } = invalidation;

        public bool IsCurrent
        {
            get
            {
                lock (owner._gate)
                {
                    return _released == 0 && owner._admitting && owner._generation == Generation &&
                           ReferenceEquals(owner._session, Binding);
                }
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                {
                    return;
                }

                if (--owner._active == 0)
                {
                    owner._drained?.TrySetResult();
                }
            }
        }
    }
}
