using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Patchouli.Remote;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Library;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Host.Remote;

/// <summary>Opt-in device listener for a Catalog peer with scoped credentials issued on this device.</summary>
public sealed partial class CatalogPeerHost : IAsyncDisposable, ICatalogPeerControl
{
    private readonly ILibraryRequestSource _requests;
    private readonly Action<Exception, string, string?> _report;
    private readonly CatalogPeerCredentials _credentials;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _slots = new(16, 16);
    private readonly SemaphoreSlim _streamSlots = new(2, 2);
    private CancellationTokenSource _streamShutdown = new();
    private readonly object _rateGate = new();
    private readonly TimeProvider _clock;
    private DateTimeOffset _window;
    private int _globalRequests;
    private WebApplication? _app;
    private bool _disposed;
    public string? Endpoint { get; private set; }
    private int _activeRequests;
    private CatalogPeerStatus _status = new(CatalogPeerState.Stopped, null, 0);

    public CatalogPeerStatus Status =>
        Volatile.Read(ref _status) with { ActiveRequests = Volatile.Read(ref _activeRequests) };

    public string? PersistentToken => _credentials.PersistentToken;
    public bool PersistentReadOnly => _credentials.PersistentReadOnly;

    public CatalogPeerHost(ILibraryRequestSource requests, Action<Exception, string, string?> report,
        TimeProvider? clock = null, int requestsPerMinute = 60,
        string? uploadDirectory = null, long maxUploadBytes = PeerPdfUploadProtocol.MaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requestsPerMinute, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requestsPerMinute, 240);
        _requests = requests;
        _report = report;
        _clock = clock ?? TimeProvider.System;
        _credentials = new CatalogPeerCredentials(_clock, requestsPerMinute);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxUploadBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxUploadBytes, PeerPdfUploadProtocol.MaxBytes);
        _maxUploadBytes = maxUploadBytes;
        _uploads = new Import.UploadStagingService(uploadDirectory ??
                                                   Path.Combine(Path.GetTempPath(), "Patchouli", "peer-import",
                                                       Guid.NewGuid().ToString("N")), maxUploadBytes, 2);
    }

    public async Task StartAsync(int port, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_app is not null)
            {
                return;
            }

            if (_streamShutdown.IsCancellationRequested)
            {
                _streamShutdown = new CancellationTokenSource();
            }

            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, port);
                options.Limits.MaxRequestBodySize = CatalogPeerProtocol.MaxRequestBytes;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
                options.Limits.MaxConcurrentConnections = 32;
                options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            });
            WebApplication app = builder.Build();
            app.Run(HandleAsync);
            try
            {
                await app.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            _app = app;
            Endpoint = $"http://127.0.0.1:{port}";
            Volatile.Write(ref _status, new CatalogPeerStatus(CatalogPeerState.Listening, Endpoint, 0));
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _status,
                new CatalogPeerStatus(CatalogPeerState.Error, null, 0, CatalogPeerProtocol.InternalError));
            _report(exception, "catalog-peer", "start");
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public Task<CatalogPeerCredentialGrant> IssueCredentialAsync(TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        return IssueCredentialAsync(lifetime, false, cancellationToken);
    }

    public Task<CatalogPeerCredentialGrant> IssueCredentialAsync(TimeSpan lifetime, bool readOnly,
        CancellationToken cancellationToken = default)
    {
        return IssueCredentialAsync(readOnly ? CatalogPeerScope.Read : CatalogPeerScope.All, lifetime,
            cancellationToken);
    }

    public async Task<CatalogPeerCredentialGrant> IssueCredentialAsync(CatalogPeerScope scope, TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using ILibraryRequestLease lease = AcquireLocalCatalog();
            LibraryId library = await GetCatalogIdentityAsync(lease, cancellationToken).ConfigureAwait(false);
            return _credentials.Issue(library, lifetime, scope);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public Task SetPersistentCredentialAsync(string? token, bool readOnly = false,
        CancellationToken cancellationToken = default)
    {
        return UpdatePersistentCredentialAsync(token, readOnly, null, cancellationToken);
    }

    internal async Task UpdatePersistentCredentialAsync(string? token, bool readOnly,
        Func<CancellationToken, Task>? persist, CancellationToken cancellationToken)
    {
        CatalogPeerCredentials.ValidatePersistentToken(token);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using ILibraryRequestLease? lease = string.IsNullOrWhiteSpace(token) ? null : AcquireLocalCatalog();
            LibraryId library = lease is null
                ? default
                : await GetCatalogIdentityAsync(lease, cancellationToken).ConfigureAwait(false);
            if (persist is not null)
            {
                await persist(cancellationToken).ConfigureAwait(false);
            }

            _credentials.SetPersistent(library, token, readOnly ? CatalogPeerScope.Read : CatalogPeerScope.All);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private ILibraryRequestLease AcquireLocalCatalog()
    {
        ILibraryRequestLease? lease = _requests.TryAcquire();
        if (lease is not null && lease.UseCases is { Kind: LibrarySessionKind.Local, Capabilities.Catalog: true })
        {
            return lease;
        }

        lease?.Dispose();
        throw new InvalidOperationException("A local Catalog session is required.");
    }

    private static async Task<LibraryId> GetCatalogIdentityAsync(ILibraryRequestLease lease,
        CancellationToken cancellationToken)
    {
        Result<LibraryCatalogIdentity> identity =
            await lease.UseCases.Catalog.GetIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (identity.IsFailure || !lease.IsCurrent)
        {
            throw new InvalidOperationException("Catalog identity is unavailable.");
        }

        return identity.Value.LibraryId;
    }

    public CatalogPeerRevokeResult RevokeCredential(string handle)
    {
        return _credentials.Revoke(handle);
    }

    private async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        using CancellationTokenSource
            deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        bool pageOwner = context.Request.Path == PeerPageContentProtocol.OwnerPath &&
                         HttpMethods.IsGet(context.Request.Method);
        bool streaming = pageOwner || (context.Request.Path == CatalogPeerProtocol.ChangesPath &&
                                       HttpMethods.IsPost(context.Request.Method));
        bool uploading = context.Request.Path == PeerPdfUploadProtocol.Path &&
                         HttpMethods.IsPost(context.Request.Method);
        bool ocr = HttpMethods.IsPost(context.Request.Method) &&
                   PeerOcrProtocol.IsPath(context.Request.Path.Value ?? "");
        if (uploading && context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is
                { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = _maxUploadBytes;
        }

        if ((ocr || PeerInteractionProtocol.IsPath(context.Request.Path.Value ?? "")) &&
            context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is
                { IsReadOnly: false } interactionLimit)
        {
            interactionLimit.MaxRequestBodySize = PeerInteractionProtocol.MaxRequestBytes;
        }

        if (!streaming)
        {
            deadline.CancelAfter(uploading ? PeerPdfUploadProtocol.Timeout : TimeSpan.FromSeconds(30));
        }

        context.RequestAborted = deadline.Token;
        using CancellationTokenRegistration abort = deadline.Token.Register(context.Abort);
        try
        {
            bool allowed;
            lock (_rateGate)
            {
                DateTimeOffset now = _clock.GetUtcNow();
                if (now - _window >= TimeSpan.FromMinutes(1))
                {
                    _window = now;
                    _globalRequests = 0;
                }

                allowed = ++_globalRequests <= 240;
            }

            if (!allowed)
            {
                await ErrorAsync(context, 429, SessionErrorCodes.RateLimited);
                return;
            }

            if (context.Request.Host.Host is not ("127.0.0.1" or "localhost") ||
                context.Request.Headers.Origin.Count != 0)
            {
                await ErrorAsync(context, 403, CatalogPeerProtocol.Unauthorized);
                return;
            }

            string authorization = context.Request.Headers.Authorization.ToString();
            CatalogPeerCredentials.Grant? grant = authorization.StartsWith("Bearer ", StringComparison.Ordinal)
                ? _credentials.Authenticate(authorization[7..])
                : null;
            if (grant is null)
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            SemaphoreSlim slots = pageOwner ? _pageOwnerSlots :
                uploading ? _uploadSlots :
                streaming ? _streamSlots : _slots;
            if (!_credentials.Admit(grant) || !await slots.WaitAsync(0, context.RequestAborted))
            {
                await ErrorAsync(context, 429, SessionErrorCodes.RateLimited);
                return;
            }

            Interlocked.Increment(ref _activeRequests);
            try
            {
                if (uploading)
                {
                    await UploadPdfAsync(context, grant).ConfigureAwait(false);
                    return;
                }

                if (pageOwner)
                {
                    await StreamPageOwnerAsync(context, grant, _streamShutdown.Token).ConfigureAwait(false);
                    return;
                }

                if (streaming)
                {
                    await StreamChangesAsync(context, grant, _streamShutdown.Token).ConfigureAwait(false);
                    return;
                }

                if (HttpMethods.IsPost(context.Request.Method) &&
                    PeerTaxonomyProtocol.IsPath(context.Request.Path.Value ?? ""))
                {
                    await HandleTaxonomyAsync(context, grant).ConfigureAwait(false);
                    return;
                }

                if (HttpMethods.IsPost(context.Request.Method) &&
                    PeerLifecycleProtocol.IsPath(context.Request.Path.Value ?? ""))
                {
                    await HandleLifecycleAsync(context, grant).ConfigureAwait(false);
                    return;
                }

                using ILibraryRequestLease? lease = _requests.TryAcquire();
                if (lease is null || lease.UseCases.Kind != LibrarySessionKind.Local ||
                    !lease.UseCases.Capabilities.Catalog)
                {
                    await ErrorAsync(context, 503, SessionErrorCodes.Unavailable);
                    return;
                }

                if (ocr)
                {
                    await HandleOcrAsync(context, grant, lease);
                    return;
                }

                // Interactions reject bounded-body/credential binding failures before read work;
                // their own identity check below preserves actual-Library authorization and DomainError mapping.
                if (HttpMethods.IsPost(context.Request.Method) &&
                    PeerInteractionProtocol.IsPath(context.Request.Path.Value ?? ""))
                {
                    await InteractAsync(context, grant, lease);
                    return;
                }

                if (HttpMethods.IsPost(context.Request.Method) &&
                    CatalogPeerProtocol.IsMediaSearchPath(context.Request.Path.Value))
                {
                    await HandleMediaSearchAsync(context, grant, lease).ConfigureAwait(false);
                    return;
                }

                Result<LibraryCatalogIdentity> identity = await lease.UseCases.Catalog
                    .GetIdentityAsync(context.RequestAborted).ConfigureAwait(false);
                if (identity.IsFailure)
                {
                    await DomainErrorAsync(context, identity.ErrorCode);
                    return;
                }

                if (!_credentials.Validate(grant, identity.Value.LibraryId))
                {
                    await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                    return;
                }

                if (context.Request.Path == CatalogPeerProtocol.SessionPath &&
                    HttpMethods.IsGet(context.Request.Method))
                {
                    await ReplyAsync(context, 200, new CatalogPeerReply<CatalogPeerSession>(
                        new CatalogPeerSession(CatalogPeerProtocol.Version, identity.Value,
                            DescribeCapabilities(lease.UseCases.Capabilities, grant)), null));
                    return;
                }

                if (context.Request.Path != CatalogPeerProtocol.BrowsePath ||
                    !HttpMethods.IsPost(context.Request.Method))
                {
                    await ErrorAsync(context, 404, CatalogPeerProtocol.InvalidRequest);
                    return;
                }

                if (!await RequireScopeAsync(context, grant, CatalogPeerScope.Read))
                {
                    return;
                }

                if (context.Request.ContentLength > CatalogPeerProtocol.MaxRequestBytes)
                {
                    await ErrorAsync(context, 413, CatalogPeerProtocol.InvalidRequest);
                    return;
                }

                if (!string.Equals(context.Request.ContentType?.Split(';', 2)[0], "application/json",
                        StringComparison.OrdinalIgnoreCase))
                {
                    await ErrorAsync(context, 415, CatalogPeerProtocol.InvalidRequest);
                    return;
                }

                using MemoryStream buffer = new();
                byte[] chunk = new byte[8192];
                int read;
                while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) != 0)
                {
                    if (buffer.Length + read > CatalogPeerProtocol.MaxRequestBytes)
                    {
                        await ErrorAsync(context, 413, CatalogPeerProtocol.InvalidRequest);
                        return;
                    }

                    buffer.Write(chunk, 0, read);
                }

                CatalogPeerBrowse? request;
                try
                {
                    request = JsonSerializer.Deserialize<CatalogPeerBrowse>(
                        buffer.GetBuffer().AsSpan(0, (int)buffer.Length), CatalogPeerProtocol.Json);
                }
                catch (JsonException)
                {
                    await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
                    return;
                }

                if (request is null || !CatalogPeerProtocol.ValidBrowse(request.Request))
                {
                    await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
                    return;
                }

                if (request.LibraryId != identity.Value.LibraryId || !_credentials.Validate(grant, request.LibraryId))
                {
                    await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                    return;
                }

                Result<LibraryCatalogPage> result = await lease.UseCases.Catalog
                    .BrowseItemsAsync(request.Request, context.RequestAborted).ConfigureAwait(false);
                if (result.IsFailure)
                {
                    await DomainErrorAsync(context, result.ErrorCode);
                    return;
                }

                if (result.Value.Watermark.LibraryId != request.LibraryId)
                {
                    await ErrorAsync(context, 503, SessionErrorCodes.Unavailable);
                    return;
                }

                await ReplyAsync(context, 200,
                    new CatalogPeerReply<CatalogPeerPage>(CatalogPeerPage.FromDomain(result.Value), null));
            }
            finally
            {
                Interlocked.Decrement(ref _activeRequests);
                slots.Release();
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (BadHttpRequestException)
        {
            await ErrorAsync(context, 413, CatalogPeerProtocol.InvalidRequest);
        }
        catch (Exception exception)
        {
            _report(exception, "catalog-peer", "request");
            if (!context.Response.HasStarted)
            {
                await ErrorAsync(context, 503, CatalogPeerProtocol.InternalError);
            }
        }
    }

    private async Task HandleOcrAsync(HttpContext context, CatalogPeerCredentials.Grant grant,
        ILibraryRequestLease lease)
    {
        if (!string.Equals(context.Request.ContentType?.Split(';', 2)[0], "application/json",
                StringComparison.OrdinalIgnoreCase))
        {
            await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (context.Request.ContentLength > PeerInteractionProtocol.MaxRequestBytes)
        {
            await ErrorAsync(context, 413, WebCaptureErrorCodes.RequestTooLarge);
            return;
        }

        if (!_credentials.AdmitInteraction(grant))
        {
            await ErrorAsync(context, 429, SessionErrorCodes.RateLimited);
            return;
        }

        try
        {
            TimeSpan remaining = grant.Expires - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            using CancellationTokenSource invalidation = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, lease.Invalidation, grant.Invalidated.Token);
            invalidation.CancelAfter(remaining);
            CancellationToken token = invalidation.Token;
            try
            {
                // HandleAsync sets the Kestrel body limit before the first read, including chunked requests.
                PeerInteractionRequest? request = await JsonSerializer.DeserializeAsync<PeerInteractionRequest>(
                    context.Request.Body, CatalogPeerProtocol.Json, token);
                if (request is null || request.Operation is not { Length: > 0 and <= 32 } ||
                    request.Payload.ValueKind != JsonValueKind.Object)
                {
                    await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
                    return;
                }

                if (!_credentials.Validate(grant, request.LibraryId))
                {
                    await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                    return;
                }

                ILibraryUseCases useCases = lease.UseCases;
                Result<LibraryCatalogIdentity> identity = await useCases.Catalog.GetIdentityAsync(token);
                token.ThrowIfCancellationRequested();
                if (!lease.IsCurrent)
                {
                    await ErrorAsync(context, 503, SessionErrorCodes.Unavailable);
                    return;
                }

                if (identity.IsFailure)
                {
                    await DomainErrorAsync(context, identity.ErrorCode);
                    return;
                }

                if (identity.Value.LibraryId != request.LibraryId || !_credentials.Validate(grant, request.LibraryId))
                {
                    await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                    return;
                }

                await OcrInteractionAsync(context, useCases, request, grant, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested &&
                                                     !context.RequestAborted.IsCancellationRequested)
            {
                if (context.Response.HasStarted)
                {
                    context.Abort();
                    return;
                }

                bool authorized = _credentials.Validate(grant, grant.Library);
                await ErrorAsync(context, authorized ? 503 : 401,
                    authorized ? SessionErrorCodes.Unavailable : CatalogPeerProtocol.Unauthorized);
            }
            catch (JsonException)
            {
                await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            }
        }
        finally
        {
            _credentials.EndInteraction(grant);
        }
    }

    private static LibrarySessionCapabilities DescribeCapabilities(LibrarySessionCapabilities capabilities,
        CatalogPeerCredentials.Grant grant)
    {
        bool read = grant.Allows(CatalogPeerScope.Read);
        // Catalog identifies the session on the wire; browse requires its own Read authorization.
        return new LibrarySessionCapabilities(
            capabilities.CitationInterop && read,
            capabilities.BibliographyImport && grant.Allows(CatalogPeerScope.BibliographyImport),
            capabilities.WebCapture && grant.Allows(CatalogPeerScope.WebCapture),
            capabilities.Catalog,
            capabilities.Changes && read,
            capabilities.FileImport && grant.Allows(CatalogPeerScope.FileImport),
            capabilities.TranslationInvocation &&
            grant.Allows(CatalogPeerScope.TranslationInvocation),
            capabilities.ItemBrowse && read,
            capabilities.ItemRead && read,
            PageContent: capabilities.PageContent && grant.Allows(CatalogPeerScope.PageEdit),
            DocumentPageRead: capabilities.DocumentPageRead && read,
            ItemWrite: capabilities.ItemWrite && grant.Allows(CatalogPeerScope.ItemWrite),
            OcrQueue: capabilities.OcrQueue && read,
            OcrPresets: capabilities.OcrPresets && read,
            DocumentMedia: capabilities.DocumentMedia && read,
            Search: capabilities.Search && read);
    }

    private static async Task<bool> RequireScopeAsync(HttpContext context, CatalogPeerCredentials.Grant grant,
        CatalogPeerScope required)
    {
        if (grant.Allows(required))
        {
            return true;
        }

        await ErrorAsync(context, StatusCodes.Status403Forbidden, "insufficient_scope");
        return false;
    }

    private static Task DomainErrorAsync(HttpContext context, string? code)
    {
        return code switch
        {
            AppErrorCodes.InvalidArgument or AppErrorCodes.ValidationFailed => ErrorAsync(context, 400,
                CatalogPeerProtocol.InvalidRequest),
            SessionErrorCodes.Unavailable or AppErrorCodes.NotFound or AppErrorCodes.InvalidState => ErrorAsync(context,
                503, SessionErrorCodes.Unavailable),
            SessionErrorCodes.CapabilityUnavailable =>
                ErrorAsync(context, 503, SessionErrorCodes.CapabilityUnavailable),
            _ => ErrorAsync(context, 503, CatalogPeerProtocol.InternalError)
        };
    }

    private static Task ErrorAsync(HttpContext context, int status, string code)
    {
        return ReplyAsync(context, status, new CatalogPeerReply<CatalogPeerSession>(null, code));
    }

    private static async Task ReplyAsync(HttpContext context, int status, object value,
        CancellationToken? cancellationToken = null)
    {
        CancellationToken token = cancellationToken ?? context.RequestAborted;
        using BoundedResponse buffer = new();
        try
        {
            await JsonSerializer.SerializeAsync(buffer, value, value.GetType(), CatalogPeerProtocol.Json,
                token);
        }
        catch (InvalidDataException)
        {
            buffer.SetLength(0);
            byte[] error = JsonSerializer.SerializeToUtf8Bytes(
                new CatalogPeerReply<CatalogPeerSession>(null, CatalogPeerProtocol.ResponseTooLarge),
                CatalogPeerProtocol.Json);
            buffer.Write(error);
            status = 503;
        }

        token.ThrowIfCancellationRequested();
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = buffer.Length;
        await context.Response.Body.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), token);
    }

    private sealed class BoundedResponse : MemoryStream
    {
        private void Check(int count)
        {
            if (Length + count > CatalogPeerProtocol.MaxResponseBytes)
            {
                throw new InvalidDataException();
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private async Task StopCoreAsync()
    {
        WebApplication? app = _app;
        _app = null;
        Endpoint = null;
        Volatile.Write(ref _status, new CatalogPeerStatus(CatalogPeerState.Stopped, null, 0));
        _streamShutdown.Cancel();
        _credentials.Clear();
        if (app is not null)
        {
            try
            {
                await app.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }
}
