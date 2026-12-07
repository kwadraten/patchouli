using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Patchouli.Core.Capture;
using Patchouli.Core.Library;
using Patchouli.Core.Ids;
using Patchouli.UseCases.Changes;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Ocr;
using Patchouli.UseCases.Search;

namespace Patchouli.Remote;

/// <summary>Pass-through to an authenticated peer Library over an owned HTTP connection.</summary>
public sealed class RemoteLibrarySession : ILibrarySessionHandle, ILibraryUseCases, ILibraryCatalogUseCases,
    ILibraryConnectionState, IPeerInteractionClient, IAuthenticatedPeerDataNegotiation
{
    private static long _nextConnection;
    private readonly HttpClient _client;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private int _active;
    private bool _stopping;
    private string? _disconnected;
    private TaskCompletionSource? _drained;
    private Task? _dispose;
    private long _connectionGeneration = Interlocked.Increment(ref _nextConnection);
    private readonly RemoteCitationUseCases _citations;
    private readonly RemoteCaptureUseCases _capture;
    private readonly RemoteTranslationUseCases _translation;
    private readonly RemoteLibraryChanges _changes;
    private readonly RemoteLibraryImports _imports;
    private readonly RemoteBrowseUseCases _browse;
    private readonly RemoteItemReadUseCases _itemRead;
    private readonly RemoteDocumentPageReadUseCases _documentPageRead;
    private readonly RemoteLibraryItemWriteUseCases _itemWrite;
    private readonly RemotePageContentUseCases _pageContent;
    private readonly RemoteDocumentMediaUseCases _documentMedia;
    private readonly RemoteLibrarySearchUseCases _search;
    private readonly RemoteOcrQueueUseCases _ocrQueue;
    private readonly RemoteOcrPresetUseCases _ocrPresets;
    private readonly RemoteTaxonomyUseCases _taxonomy;
    private readonly RemoteItemLifecycleUseCases _itemLifecycle;
    private AuthenticatedPeerDataCapabilities? _negotiatedData;
    AuthenticatedPeerDataCapabilities? IAuthenticatedPeerDataNegotiation.NegotiatedDataCapabilities => _negotiatedData;

    private RemoteLibrarySession(HttpClient client, TimeSpan timeout, IWebCaptureTargetProvider? captureTargets,
        TimeProvider clock)
    {
        _client = client;
        _timeout = timeout;
        _pageContent = new RemotePageContentUseCases(this, client, () => Identity.LibraryId,
            () => LibraryDataDelivery.PageContent(this),
            () => ConnectionGeneration, () => CurrentError, Disconnect, clock);
        _citations = new RemoteCitationUseCases(this);
        _browse = new RemoteBrowseUseCases(this, () => Identity.LibraryId, () => Capabilities?.ItemBrowse == true);
        _itemRead = new RemoteItemReadUseCases(this, () => Identity.LibraryId, () => Capabilities?.ItemRead == true);
        _documentMedia = new RemoteDocumentMediaUseCases(this);
        _search = new RemoteLibrarySearchUseCases(this);
        _ocrQueue = new RemoteOcrQueueUseCases(this, () => Capabilities.OcrQueue, () => Identity.LibraryId);
        _ocrPresets = new RemoteOcrPresetUseCases(this, () => Capabilities.OcrPresets);
        _taxonomy = new RemoteTaxonomyUseCases(this, () => Capabilities.Catalog, () => Capabilities.ItemWrite,
            () => Identity.LibraryId);
        _itemLifecycle = new RemoteItemLifecycleUseCases(this, () => Capabilities.Catalog, () => Capabilities.ItemWrite,
            () => Capabilities.BibliographyImport, () => Capabilities.TranslationInvocation,
            () => Identity.LibraryId);
        _documentPageRead = new RemoteDocumentPageReadUseCases(this,
            () => _negotiatedData?.DocumentPageRead == true && Capabilities.DocumentPageRead);
        _itemWrite =
            new RemoteLibraryItemWriteUseCases(this,
                () => _negotiatedData?.ItemWrite == true && Capabilities.ItemWrite);
        _changes = new RemoteLibraryChanges(client, () => Identity.LibraryId, () => CurrentError, timeout);
        _imports = new RemoteLibraryImports(client, () => Identity.LibraryId, () => CurrentError);
        _capture = new RemoteCaptureUseCases(this, _imports, () => Identity.LibraryId,
            captureTargets ?? LibraryRootCaptureTargetProvider.Instance);
        _translation = new RemoteTranslationUseCases(this, () => Identity.LibraryId,
            captureTargets ?? LibraryRootCaptureTargetProvider.Instance);
    }

    public ILibraryUseCases UseCases => this;
    public LibrarySessionKind Kind => LibrarySessionKind.Remote;
    public LibrarySessionCapabilities Capabilities { get; private set; } = null!;
    public ICitationUseCases Citations => _citations;
    public IWebCaptureService Capture => _capture;
    public ITranslationCaptureService Translation => _translation;
    public ILibraryCatalogUseCases Catalog => this;
    public ILibraryTaxonomyUseCases Taxonomy => _taxonomy;
    public UseCases.ItemWrite.ILibraryItemLifecycleUseCases ItemLifecycle => _itemLifecycle;
    public UseCases.Browse.ILibraryBrowseUseCases Browse => _browse;
    public UseCases.ItemRead.ILibraryItemReadUseCases ItemRead => _itemRead;

    public UseCases.Documents.IDocumentExportUseCases DocumentExport =>
        global::Patchouli.UseCases.Documents.UnavailableDocumentExport.Instance;

    public UseCases.Documents.IPageContentUseCases PageContent =>
        _pageContent;

    public UseCases.Documents.IDocumentPageReadUseCases DocumentPageRead =>
        _documentPageRead;

    public IDocumentMediaUseCases DocumentMedia =>
        Capabilities.DocumentMedia ? _documentMedia : UnavailableDocumentMediaUseCases.Instance;

    public ILibrarySearchUseCases Search =>
        Capabilities.Search ? _search : UnavailableLibrarySearchUseCases.Instance;

    public UseCases.ItemWrite.ILibraryItemWriteUseCases ItemWrite =>
        _itemWrite;

    public UseCases.Documents.IDocumentMapReadUseCases DocumentMapRead =>
        global::Patchouli.UseCases.Documents.UnavailableDocumentMapRead.Instance;

    public UseCases.Documents.ITranslationReadUseCases TranslationRead =>
        global::Patchouli.UseCases.Documents.UnavailableTranslationRead.Instance;

    public UseCases.Resources.IStyleReadUseCases StyleRead =>
        global::Patchouli.UseCases.Resources.UnavailableStyleRead.Instance;

    public UseCases.Resources.ILibraryAggregateReadUseCases LibraryAggregateRead =>
        global::Patchouli.UseCases.Resources.UnavailableLibraryAggregateRead.Instance;

    public UseCases.Resources.ILegacyBibReadUseCases LegacyBibRead =>
        global::Patchouli.UseCases.Resources.UnavailableLegacyBibRead.Instance;

    public UseCases.Snapshots.ILibrarySnapshotUseCases Snapshots =>
        global::Patchouli.UseCases.Snapshots.UnavailableLibrarySnapshots.Instance;

    public ILibraryOcrQueueUseCases OcrQueue =>
        Capabilities.OcrQueue ? _ocrQueue : UnavailableOcrQueue.Instance;

    public ILibraryOcrPresetUseCases OcrPresets =>
        Capabilities.OcrPresets ? _ocrPresets : UnavailableOcrPresets.Instance;

    public ILibraryChangeUseCases Changes => _changes;
    public UseCases.Import.ILibraryImportUseCases Import => _imports;
    public long ConnectionGeneration => Interlocked.Read(ref _connectionGeneration);
    public string? ConnectionError => CurrentError;
    public LibraryCatalogIdentity Identity { get; private set; } = null!;

    private string? CurrentError
    {
        get
        {
            lock (_gate)
            {
                return _stopping ? SessionErrorCodes.Unavailable : _disconnected;
            }
        }
    }

    public static async Task<Result<RemoteLibrarySession>> ConnectAsync(RemoteLibraryConnectionProfile profile,
        Func<HttpMessageHandler>? transportFactory = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default, IWebCaptureTargetProvider? captureTargets = null,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(profile.Credential))
        {
            return Failure<RemoteLibrarySession>(SessionErrorCodes.AuthenticationFailed);
        }

        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(15);
        if (!Uri.TryCreate(profile.Endpoint, UriKind.Absolute, out Uri? endpoint) || endpoint.Scheme != "http" ||
            endpoint.Host is not ("127.0.0.1" or "localhost") || endpoint.UserInfo.Length != 0 ||
            endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(profile.Credential) || profile.Credential.Length > 128 ||
            profile.Credential.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_' and not '.') ||
            effectiveTimeout < TimeSpan.FromMilliseconds(50) || effectiveTimeout > TimeSpan.FromSeconds(30))
        {
            return Failure<RemoteLibrarySession>(CatalogPeerProtocol.InvalidRequest);
        }

        // Canonicalize localhost to IPv4 loopback rather than trusting DNS or a device proxy.
        Uri address = new UriBuilder(endpoint) { Host = "127.0.0.1" }.Uri;
        HttpMessageHandler handler = transportFactory?.Invoke() ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = effectiveTimeout,
            AutomaticDecompression = DecompressionMethods.None
        };
        HttpClient client = new(handler) { BaseAddress = address, Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", profile.Credential);
        RemoteLibrarySession session = new(client, effectiveTimeout, captureTargets,
            timeProvider ?? TimeProvider.System);
        Result<CatalogPeerSession> connected;
        try
        {
            connected = await session.CallAsync<CatalogPeerSession>(HttpMethod.Get,
                CatalogPeerProtocol.SessionPath, null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (connected.IsSuccess && ValidDescriptor(connected.Value))
        {
            session.Identity = connected.Value.Identity;
            session.Capabilities = connected.Value.Capabilities with
            {
                DocumentExport = false, DocumentMapRead = false, TranslationRead = false, StyleRead = false,
                LibraryAggregateRead = false, LegacyBibRead = false, Snapshot = false
            };
            session._negotiatedData = new AuthenticatedPeerDataCapabilities(session.Capabilities.ItemRead,
                session.Capabilities.DocumentPageRead, session.Capabilities.ItemWrite,
                session.Capabilities.PageContent);
            return Result<RemoteLibrarySession>.Success(session);
        }

        await session.DisposeAsync().ConfigureAwait(false);
        return Failure<RemoteLibrarySession>(connected.IsFailure
            ? connected.ErrorCode!
            : SessionErrorCodes.InvalidResponse);
    }

    public async Task<Result<LibraryCatalogIdentity>> GetIdentityAsync(CancellationToken cancellationToken = default)
    {
        Result<CatalogPeerSession> result = await CallAsync<CatalogPeerSession>(HttpMethod.Get,
            CatalogPeerProtocol.SessionPath, null, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Failure<LibraryCatalogIdentity>(result.ErrorCode!);
        }

        if (!ValidDescriptor(result.Value) || result.Value.Identity.LibraryId != Identity.LibraryId)
        {
            Disconnect(SessionErrorCodes.InvalidResponse);
            return Failure<LibraryCatalogIdentity>(SessionErrorCodes.InvalidResponse);
        }

        Capabilities = result.Value.Capabilities with
        {
            DocumentExport = false, DocumentMapRead = false, TranslationRead = false, StyleRead = false,
            LibraryAggregateRead = false, LegacyBibRead = false, Snapshot = false
        };
        _negotiatedData = new AuthenticatedPeerDataCapabilities(Capabilities.ItemRead, Capabilities.DocumentPageRead,
            Capabilities.ItemWrite, Capabilities.PageContent);
        return Result<LibraryCatalogIdentity>.Success(result.Value.Identity);
    }

    public async Task<Result<LibraryCatalogPage>> BrowseItemsAsync(LibraryCatalogBrowseRequest request,
        CancellationToken cancellationToken = default)
    {
        if (CurrentError is { } unavailable)
        {
            return Failure<LibraryCatalogPage>(unavailable);
        }

        if (!CatalogPeerProtocol.ValidBrowse(request))
        {
            return Failure<LibraryCatalogPage>(CatalogPeerProtocol.InvalidRequest);
        }

        Result<CatalogPeerPage> wire = await CallAsync<CatalogPeerPage>(HttpMethod.Post,
                CatalogPeerProtocol.BrowsePath, new CatalogPeerBrowse(Identity.LibraryId, request), cancellationToken)
            .ConfigureAwait(false);
        if (wire.IsFailure)
        {
            return Failure<LibraryCatalogPage>(wire.ErrorCode!);
        }

        LibraryCatalogPage page;
        try
        {
            page = wire.Value.ToDomain();
        }
        catch (InvalidDataException)
        {
            Disconnect(SessionErrorCodes.InvalidResponse);
            return Failure<LibraryCatalogPage>(SessionErrorCodes.InvalidResponse);
        }

        if (!ValidPage(page, request, Identity.LibraryId))
        {
            Disconnect(SessionErrorCodes.InvalidResponse);
            return Failure<LibraryCatalogPage>(SessionErrorCodes.InvalidResponse);
        }

        return Result<LibraryCatalogPage>.Success(page);
    }

    internal static bool ValidPage(LibraryCatalogPage page, LibraryCatalogBrowseRequest request, LibraryId libraryId)
    {
        return !(page.Items is null || page.Items.Count > request.Limit || page.Watermark is null ||
                 page.Watermark.LibraryId != libraryId || page.Watermark.LibraryRevision < 0 ||
                 page.Items.Any(item => item is null || item.ItemId.Value == Guid.Empty || item.Title is null ||
                                        item.ItemType is null || item.Authors is null || item.IndexStatus is null ||
                                        item.PageCount < 0 ||
                                        item.SearchUnitCount < 0 || item.DocumentInstanceId?.Value == Guid.Empty ||
                                        !DateTimeOffset.TryParse(item.CreatedAt, out _)) ||
                 (page.NextCursor is { } cursor && (cursor.ItemId.Value == Guid.Empty ||
                                                    !DateTimeOffset.TryParse(cursor.CreatedAt, out _))) ||
                 page.Items.Select(item => item.ItemId).Distinct().Count() != page.Items.Count ||
                 (page.HasMore && (page.Items.Count == 0 || page.NextCursor is null ||
                                   page.NextCursor.ItemId != page.Items[^1].ItemId ||
                                   page.NextCursor.CreatedAt != page.Items[^1].CreatedAt ||
                                   page.NextCursor == request.After)));
    }

    private static bool ValidDescriptor(CatalogPeerSession value)
    {
        return value.Version == CatalogPeerProtocol.Version &&
               value.Identity is
                   { LibraryId.Value: var id, DisplayName.Length: > 0 and <= 1024, LibraryRevision: >= 0 } &&
               id != Guid.Empty && value.Capabilities is { Catalog: true };
    }

    async Task<Result<T>> IPeerInteractionClient.InvokeAsync<T>(string path, string operation, object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            using PeerBoundedPayload encoded = new(PeerInteractionProtocol.MaxRequestBytes);
            await JsonSerializer.SerializeAsync(encoded, payload, payload.GetType(), CatalogPeerProtocol.Json,
                cancellationToken);
            using JsonDocument document = JsonDocument.Parse(encoded.GetBuffer().AsMemory(0, (int)encoded.Length));
            using PeerBoundedPayload envelope = new(PeerInteractionProtocol.MaxRequestBytes);
            await JsonSerializer.SerializeAsync(envelope,
                new PeerInteractionRequest(Identity.LibraryId, operation, document.RootElement.Clone()),
                CatalogPeerProtocol.Json, cancellationToken);
            return await CallAsync<T>(HttpMethod.Post, path, envelope.ToArray(), cancellationToken);
        }
        catch (InvalidDataException)
        {
            return Failure<T>(WebCaptureErrorCodes.RequestTooLarge);
        }
        catch (JsonException)
        {
            return Failure<T>(CatalogPeerProtocol.InvalidRequest);
        }
    }

    internal async Task<Result<TResponse>> InvokeMediaSearchAsync<TRequest, TResponse>(string path, TRequest input,
        CancellationToken cancellationToken, Func<TResponse, bool>? validValue = null,
        Func<HttpResponseMessage, CancellationToken, Task<TResponse>>? readSuccess = null)
        where TRequest : class where TResponse : class
    {
        bool supported = CatalogPeerProtocol.IsDocumentMediaPath(path)
            ? Capabilities.DocumentMedia
            : Capabilities.Search;
        if (!supported)
        {
            return Failure<TResponse>(SessionErrorCodes.CapabilityUnavailable);
        }

        try
        {
            using PeerBoundedPayload body = new(CatalogPeerProtocol.MaxRequestBytes);
            await JsonSerializer.SerializeAsync(body, new CatalogPeerReadRequest<TRequest>(Identity.LibraryId, input),
                CatalogPeerProtocol.Json, cancellationToken).ConfigureAwait(false);
            return await CallAsync(HttpMethod.Post, path, body.ToArray(), cancellationToken, validValue, readSuccess)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException)
        {
            return Failure<TResponse>(CatalogPeerProtocol.InvalidRequest);
        }
    }

    private async Task<Result<T>> CallAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken, Func<T, bool>? validValue = null,
        Func<HttpResponseMessage, CancellationToken, Task<T>>? readSuccess = null) where T : class
    {
        long generation;
        lock (_gate)
        {
            if (_stopping || _disconnected is not null)
            {
                return Failure<T>(_stopping ? SessionErrorCodes.Unavailable : _disconnected!);
            }

            _active++;
            generation = _connectionGeneration;
        }

        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_timeout);
            using HttpRequestMessage request = new(method, path);
            if (body is not null)
            {
                request.Content = body is byte[] encodedBody
                    ? new ByteArrayContent(encodedBody)
                    : JsonContent.Create(body, body.GetType(), options: CatalogPeerProtocol.Json);
                if (PeerInteractionProtocol.IsPath(path) || CatalogPeerProtocol.IsMediaSearchPath(path) ||
                    PeerOcrProtocol.IsPath(path) || PeerTaxonomyProtocol.IsPath(path) ||
                    PeerLifecycleProtocol.IsPath(path))
                {
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    request.Headers.ExpectContinue = true;
                }
            }

            using HttpResponseMessage response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
                Disconnect(SessionErrorCodes.AuthenticationFailed);
                return Failure<T>(SessionErrorCodes.AuthenticationFailed);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return Failure<T>(SessionErrorCodes.RateLimited);
            }

            Result<T> result = readSuccess is not null && response.IsSuccessStatusCode
                ? Result<T>.Success(await readSuccess(response, deadline.Token).ConfigureAwait(false))
                : await ReadJsonReplyAsync<T>(response, path, deadline.Token).ConfigureAwait(false);
            if (result.IsFailure)
            {
                return result;
            }

            if (validValue is not null && !validValue(result.Value))
            {
                throw new InvalidDataException();
            }

            lock (_gate)
            {
                return generation == _connectionGeneration
                    ? result
                    : Failure<T>(_disconnected ?? SessionErrorCodes.Disconnected);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Disconnect(SessionErrorCodes.Timeout);
            return Failure<T>(SessionErrorCodes.Timeout);
        }
        catch (HttpRequestException)
        {
            Disconnect(SessionErrorCodes.Disconnected);
            return Failure<T>(SessionErrorCodes.Disconnected);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or NotSupportedException)
        {
            Disconnect(SessionErrorCodes.InvalidResponse);
            return Failure<T>(SessionErrorCodes.InvalidResponse);
        }
        catch (IOException)
        {
            Disconnect(SessionErrorCodes.Disconnected);
            return Failure<T>(SessionErrorCodes.Disconnected);
        }
        finally
        {
            lock (_gate)
            {
                if (--_active == 0)
                {
                    _drained?.TrySetResult();
                }
            }
        }
    }

    private static async Task<Result<T>> ReadJsonReplyAsync<T>(HttpResponseMessage response, string path,
        CancellationToken cancellationToken) where T : class
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/json" ||
            response.Content.Headers.ContentLength > CatalogPeerProtocol.MaxResponseBytes)
        {
            throw new InvalidDataException();
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using PeerBoundedPayload buffer = new(CatalogPeerProtocol.MaxResponseBytes);
        byte[] bytes = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(bytes, cancellationToken).ConfigureAwait(false)) != 0)
        {
            buffer.Write(bytes, 0, count);
        }

        CatalogPeerReply<T>? reply = JsonSerializer.Deserialize<CatalogPeerReply<T>>(
            buffer.GetBuffer().AsSpan(0, (int)buffer.Length), CatalogPeerProtocol.Json);
        if (reply is null || reply.Value is null == reply.ErrorCode is null)
        {
            throw new InvalidDataException();
        }

        if (reply.ErrorCode is { } error)
        {
            string code = error switch
            {
                _ when (PeerInteractionProtocol.IsPath(path) || PeerTaxonomyProtocol.IsPath(path) ||
                        PeerLifecycleProtocol.IsPath(path)) && PeerInteractionProtocol.SafeError(error) => error,
                _ when CatalogPeerProtocol.IsMediaSearchPath(path) &&
                       CatalogPeerProtocol.MediaSearchErrorStatus(error) is { } status &&
                       response.StatusCode == status => error,
                CatalogPeerProtocol.InvalidRequest => CatalogPeerProtocol.InvalidRequest,
                SessionErrorCodes.Unavailable => SessionErrorCodes.Unavailable,
                SessionErrorCodes.CapabilityUnavailable => SessionErrorCodes.CapabilityUnavailable,
                CatalogPeerProtocol.InternalError or CatalogPeerProtocol.ResponseTooLarge => SessionErrorCodes
                    .Unavailable,
                _ => SessionErrorCodes.InvalidResponse
            };
            return Failure<T>(code);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidDataException();
        }

        return Result<T>.Success(reply.Value!);
    }

    private void Disconnect(string code)
    {
        lock (_gate)
        {
            if (_disconnected is null)
            {
                _disconnected = code;
                Interlocked.Increment(ref _connectionGeneration);
            }
        }

        _pageContent.ConnectionLost();
    }

    private static Result<T> Failure<T>(string code)
    {
        return Result<T>.Failure(code, "Remote Library request failed: " + code);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_dispose ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _pageContent.StopAsync().ConfigureAwait(false);
        Task drain;
        lock (_gate)
        {
            _stopping = true;
            drain = _active == 0
                ? Task.CompletedTask
                : (_drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        await _changes.StopAsync().ConfigureAwait(false);
        await _imports.StopAsync().ConfigureAwait(false);
        await drain.ConfigureAwait(false);
        _client.Dispose();
    }
}
