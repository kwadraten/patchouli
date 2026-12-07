using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Patchouli.Core.Documents;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Search;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private async Task HandleMediaSearchAsync(HttpContext context, CatalogPeerCredentials.Grant grant,
        ILibraryRequestLease lease)
    {
        if (!await RequireScopeAsync(context, grant, CatalogPeerScope.Read).ConfigureAwait(false))
        {
            return;
        }

        ILibraryUseCases useCases = lease.UseCases;
        await (context.Request.Path.Value switch
        {
            CatalogPeerProtocol.DocumentPageCountPath =>
                ReadMediaSearchAsync<CatalogPeerPageCountRequest, CatalogPeerPageCount>(context, grant, lease,
                    useCases.Capabilities.DocumentMedia, async (request, token) =>
                    {
                        Result<int> count = await useCases.DocumentMedia.GetPageCountAsync(request.DocumentId, token)
                            .ConfigureAwait(false);
                        return count.IsSuccess
                            ? Result<CatalogPeerPageCount>.Success(new CatalogPeerPageCount(count.Value))
                            : Result<CatalogPeerPageCount>.Failure(count.ErrorCode!, count.ErrorMessage!);
                    }),
            CatalogPeerProtocol.DocumentPageGeometryPath =>
                ReadMediaSearchAsync<CatalogPeerPageGeometryRequest, DocumentPageGeometry>(context, grant, lease,
                    useCases.Capabilities.DocumentMedia, (request, token) =>
                        useCases.DocumentMedia.GetPageGeometryAsync(request.DocumentId, request.PageId, token)),
            CatalogPeerProtocol.DocumentPageImagePath =>
                ReadMediaSearchAsync<DocumentPageImageRequest, DocumentPageImage>(context, grant, lease,
                    useCases.Capabilities.DocumentMedia,
                    useCases.DocumentMedia.RenderPageAsync, WritePageImageAsync),
            CatalogPeerProtocol.FullTextSearchPath =>
                ReadMediaSearchAsync<LibraryFullTextSearchRequest, LibrarySearchPage>(context, grant, lease,
                    useCases.Capabilities.Search, useCases.Search.SearchAsync),
            CatalogPeerProtocol.SearchContextPath =>
                ReadMediaSearchAsync<LibrarySearchContextRequest, CatalogPeerSearchContext>(context, grant, lease,
                    useCases.Capabilities.Search, async (request, token) =>
                    {
                        Result<IReadOnlyList<SearchMatchedUnit>> units = await useCases.Search
                            .GetContextAsync(request, token).ConfigureAwait(false);
                        return units.IsSuccess
                            ? Result<CatalogPeerSearchContext>.Success(new CatalogPeerSearchContext(units.Value))
                            : Result<CatalogPeerSearchContext>.Failure(units.ErrorCode!, units.ErrorMessage!);
                    }),
            CatalogPeerProtocol.SearchEvidencePath =>
                ReadMediaSearchAsync<LibraryEvidenceRequest, EvidencePageText>(context, grant, lease,
                    useCases.Capabilities.Search, useCases.Search.ResolveEvidenceAsync),
            _ => ErrorAsync(context, StatusCodes.Status404NotFound, CatalogPeerProtocol.InvalidRequest)
        }).ConfigureAwait(false);
    }

    private async Task ReadMediaSearchAsync<TRequest, TResponse>(HttpContext context,
        CatalogPeerCredentials.Grant grant, ILibraryRequestLease lease, bool supported,
        Func<TRequest, CancellationToken, Task<Result<TResponse>>> read,
        Func<HttpContext, TRequest, TResponse, CancellationToken, Task>? write = null)
        where TRequest : class where TResponse : class
    {
        if (context.Request.ContentLength > CatalogPeerProtocol.MaxRequestBytes)
        {
            await ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (!string.Equals(context.Request.ContentType?.Split(';', 2)[0], "application/json",
                StringComparison.OrdinalIgnoreCase))
        {
            await ErrorAsync(context, StatusCodes.Status415UnsupportedMediaType, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        CatalogPeerReadRequest<TRequest>? request;
        using (MemoryStream body = new())
        {
            byte[] chunk = new byte[8192];
            int count;
            while ((count = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)
                       .ConfigureAwait(false)) != 0)
            {
                if (body.Length + count > CatalogPeerProtocol.MaxRequestBytes)
                {
                    await ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, CatalogPeerProtocol.InvalidRequest);
                    return;
                }

                body.Write(chunk, 0, count);
            }

            try
            {
                request = JsonSerializer.Deserialize<CatalogPeerReadRequest<TRequest>>(
                    body.GetBuffer().AsSpan(0, (int)body.Length), CatalogPeerProtocol.Json);
            }
            catch (JsonException)
            {
                await ErrorAsync(context, StatusCodes.Status400BadRequest, CatalogPeerProtocol.InvalidRequest);
                return;
            }
        }

        if (request?.Request is null)
        {
            await ErrorAsync(context, StatusCodes.Status400BadRequest, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        TimeSpan remaining = grant.Expires - _clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero || !_credentials.Validate(grant, request.LibraryId))
        {
            await ErrorAsync(context, StatusCodes.Status401Unauthorized, CatalogPeerProtocol.Unauthorized);
            return;
        }

        using CancellationTokenSource invalidation = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, lease.Invalidation, grant.Invalidated.Token);
        invalidation.CancelAfter(remaining);
        CancellationToken token = invalidation.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!lease.IsCurrent)
            {
                await ErrorAsync(context, StatusCodes.Status503ServiceUnavailable, SessionErrorCodes.Unavailable);
                return;
            }

            Result<LibraryCatalogIdentity> identity = await lease.UseCases.Catalog.GetIdentityAsync(token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (identity.IsFailure)
            {
                await DomainErrorAsync(context, identity.ErrorCode).ConfigureAwait(false);
                return;
            }

            if (identity.Value.LibraryId != request.LibraryId)
            {
                await ErrorAsync(context, StatusCodes.Status401Unauthorized, CatalogPeerProtocol.Unauthorized);
                return;
            }

            if (!supported)
            {
                await ErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                    SessionErrorCodes.CapabilityUnavailable);
                return;
            }

            Result<TResponse> result = await read(request.Request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!lease.IsCurrent)
            {
                await ErrorAsync(context, StatusCodes.Status503ServiceUnavailable, SessionErrorCodes.Unavailable);
                return;
            }

            if (!_credentials.Validate(grant, request.LibraryId))
            {
                await ErrorAsync(context, StatusCodes.Status401Unauthorized, CatalogPeerProtocol.Unauthorized);
                return;
            }

            if (result.IsFailure)
            {
                if (CatalogPeerProtocol.MediaSearchErrorStatus(result.ErrorCode) is { } status)
                {
                    await ErrorAsync(context, (int)status, result.ErrorCode!).ConfigureAwait(false);
                }
                else
                {
                    await DomainErrorAsync(context, result.ErrorCode).ConfigureAwait(false);
                }
            }
            else if (write is not null)
            {
                await write(context, request.Request, result.Value, token).ConfigureAwait(false);
            }
            else
            {
                await ReplyAsync(context, StatusCodes.Status200OK, new CatalogPeerReply<TResponse>(result.Value, null),
                    token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested &&
                                                 !context.RequestAborted.IsCancellationRequested)
        {
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }

            context.Response.Headers.Remove(CatalogPeerProtocol.PageImageMetadataHeader);
            bool authorized = _credentials.Validate(grant, request.LibraryId);
            await ErrorAsync(context,
                authorized ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status401Unauthorized,
                authorized ? SessionErrorCodes.Unavailable : CatalogPeerProtocol.Unauthorized).ConfigureAwait(false);
        }
    }

    private static async Task WritePageImageAsync(HttpContext context, DocumentPageImageRequest request,
        DocumentPageImage image, CancellationToken token)
    {
        CatalogPeerPageImageMetadata metadata = new(image.DocumentId, image.PageId, image.Dpi, image.WidthPixels,
            image.HeightPixels, image.Stride, image.LeftPixels, image.TopPixels, image.PageWidthPixels,
            image.PageHeightPixels, image.RotationDegrees, image.UserRotationDegrees, image.CoordinateBasis);
        if (!metadata.Matches(request, image.BgraBytes.Length))
        {
            await ErrorAsync(context, StatusCodes.Status503ServiceUnavailable, AppErrorCodes.InvalidState);
            return;
        }

        string header = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(metadata, CatalogPeerProtocol.Json));
        if (header.Length > CatalogPeerProtocol.MaxPageImageMetadataChars)
        {
            await ErrorAsync(context, StatusCodes.Status503ServiceUnavailable, AppErrorCodes.InvalidState);
            return;
        }

        token.ThrowIfCancellationRequested();
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = CatalogPeerProtocol.PageImageContentType;
        context.Response.ContentLength = image.BgraBytes.Length;
        context.Response.Headers[CatalogPeerProtocol.PageImageMetadataHeader] = header;
        await context.Response.Body.WriteAsync(image.BgraBytes, token).ConfigureAwait(false);
    }
}
