using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Changes;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private async Task StreamChangesAsync(HttpContext context, CatalogPeerCredentials.Grant grant,
        CancellationToken stopping)
    {
        if (!await RequireScopeAsync(context, grant, CatalogPeerScope.Read))
        {
            return;
        }

        using CancellationTokenSource handshake =
            CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping, grant.Invalidated.Token);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        if (context.Request.ContentLength > CatalogPeerProtocol.MaxRequestBytes ||
            !string.Equals(context.Request.ContentType?.Split(';', 2)[0], "application/json",
                StringComparison.OrdinalIgnoreCase))
        {
            await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        using MemoryStream body = new();
        byte[] chunk = new byte[8192];
        int count;
        while ((count = await context.Request.Body.ReadAsync(chunk, handshake.Token)) != 0)
        {
            if (body.Length + count > CatalogPeerProtocol.MaxRequestBytes)
            {
                await ErrorAsync(context, 413, CatalogPeerProtocol.InvalidRequest);
                return;
            }

            body.Write(chunk, 0, count);
        }

        CatalogPeerBrowse? request;
        try
        {
            request = JsonSerializer.Deserialize<CatalogPeerBrowse>(body.GetBuffer().AsSpan(0, (int)body.Length),
                CatalogPeerProtocol.Json);
        }
        catch (JsonException)
        {
            await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (request is null || !CatalogPeerProtocol.ValidBrowse(request.Request) || request.Request.After is not null)
        {
            await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (request.LibraryId != grant.Library || !_credentials.Validate(grant, request.LibraryId))
        {
            await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
            return;
        }

        ILibraryChangeSubscription subscription;
        CancellationToken invalidation;
        using (ILibraryRequestLease? lease = _requests.TryAcquire())
        {
            if (lease is null || lease.UseCases.Kind != LibrarySessionKind.Local ||
                !lease.UseCases.Capabilities.Changes)
            {
                await ErrorAsync(context, 503, SessionErrorCodes.Unavailable);
                return;
            }

            invalidation = lease.Invalidation;
            Result<ILibraryChangeSubscription> opened = await lease.UseCases.Changes
                .SubscribeAsync(request.Request, handshake.Token).ConfigureAwait(false);
            if (opened.IsFailure)
            {
                await DomainErrorAsync(context, opened.ErrorCode);
                return;
            }

            subscription = opened.Value;
            if (!lease.IsCurrent || subscription.InitialSnapshot.Watermark.LibraryId != request.LibraryId ||
                !_credentials.Validate(grant, request.LibraryId))
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }
        } // Never hold the device admission lease for the streaming lifetime.

        await using (subscription.ConfigureAwait(false))
        using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
                   stopping, invalidation, grant.Invalidated.Token))
        {
            // Serialize the bounded first page before starting a success response.
            using BoundedResponse first = new();
            try
            {
                await JsonSerializer.SerializeAsync(first,
                    new CatalogPeerChangeFrame(CatalogPeerPage.FromDomain(subscription.InitialSnapshot)),
                    CatalogPeerProtocol.Json, handshake.Token);
            }
            catch (InvalidDataException)
            {
                await ErrorAsync(context, 503, CatalogPeerProtocol.ResponseTooLarge);
                return;
            }

            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/x-ndjson";
            await WriteFrameBytesAsync(context, first);
            LibraryWatermark last = subscription.InitialSnapshot.Watermark;
            await using IAsyncEnumerator<LibraryChangeNotice> notices =
                subscription.ReadAllAsync(wait.Token).GetAsyncEnumerator(wait.Token);
            Task<bool>? next = null;
            try
            {
                next = notices.MoveNextAsync().AsTask();
                while (true)
                {
                    using CancellationTokenSource tick = CancellationTokenSource.CreateLinkedTokenSource(wait.Token);
                    Task heartbeat = Task.Delay(TimeSpan.FromSeconds(5), tick.Token);
                    Task completed = await Task.WhenAny(next, heartbeat).ConfigureAwait(false);
                    if (completed == heartbeat)
                    {
                        await heartbeat.ConfigureAwait(false);
                        if (!_credentials.Validate(grant, request.LibraryId))
                        {
                            await WriteChangeFrameAsync(context,
                                new CatalogPeerChangeFrame(Notice: new LibraryChangeNotice(last,
                                    LibraryChangeKind.Disconnected,
                                    ErrorCode: SessionErrorCodes.AuthenticationFailed)));
                            break;
                        }

                        await WriteChangeFrameAsync(context, new CatalogPeerChangeFrame(Heartbeat: true));
                        continue;
                    }

                    tick.Cancel();
                    if (!await next.ConfigureAwait(false))
                    {
                        break;
                    }

                    LibraryChangeNotice notice = notices.Current;
                    last = notice.Watermark;
                    if (stopping.IsCancellationRequested || invalidation.IsCancellationRequested)
                    {
                        await WriteChangeFrameAsync(context,
                            new CatalogPeerChangeFrame(Notice: new LibraryChangeNotice(last,
                                LibraryChangeKind.ResyncRequired, ErrorCode: SessionErrorCodes.ResyncRequired)));
                        break;
                    }

                    if (!_credentials.Validate(grant, request.LibraryId))
                    {
                        await WriteChangeFrameAsync(context,
                            new CatalogPeerChangeFrame(Notice: new LibraryChangeNotice(last,
                                LibraryChangeKind.Disconnected, ErrorCode: SessionErrorCodes.AuthenticationFailed)));
                        break;
                    }

                    await WriteChangeFrameAsync(context, new CatalogPeerChangeFrame(Notice: SanitizeNotice(notice)));
                    if (notice.Kind is LibraryChangeKind.Disconnected or LibraryChangeKind.ResyncRequired)
                    {
                        break;
                    }

                    next = notices.MoveNextAsync().AsTask();
                }
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                bool revoked = !stopping.IsCancellationRequested && !invalidation.IsCancellationRequested &&
                               grant.Invalidated.IsCancellationRequested;
                await WriteChangeFrameAsync(context, new CatalogPeerChangeFrame(Notice: new LibraryChangeNotice(last,
                    revoked ? LibraryChangeKind.Disconnected : LibraryChangeKind.ResyncRequired,
                    ErrorCode: revoked ? SessionErrorCodes.AuthenticationFailed : SessionErrorCodes.ResyncRequired)));
            }
            finally
            {
                wait.Cancel();
                if (next is not null)
                {
                    try
                    {
                        await next.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }
    }

    private static LibraryChangeNotice SanitizeNotice(LibraryChangeNotice notice)
    {
        bool scoped = notice.Kind == LibraryChangeKind.ItemsChanged &&
                      notice.ItemIds is { Count: > 0 and <= LibraryChangeLimits.MaxItemIds } &&
                      notice.ItemIds.All(id => id.Value != Guid.Empty);
        if (notice.Kind is LibraryChangeKind.Disconnected or LibraryChangeKind.ResyncRequired)
        {
            string code = notice.ErrorCode is SessionErrorCodes.AuthenticationFailed or SessionErrorCodes.Unavailable or
                SessionErrorCodes.Disconnected or SessionErrorCodes.ResyncRequired
                ? notice.ErrorCode
                : SessionErrorCodes.ResyncRequired;
            return notice with { ItemIds = null, ErrorCode = code };
        }

        return notice with
        {
            Kind = scoped ? LibraryChangeKind.ItemsChanged : LibraryChangeKind.FullRefresh,
            ItemIds = scoped ? notice.ItemIds : null, ErrorCode = null
        };
    }

    private static async Task WriteChangeFrameAsync(HttpContext context, CatalogPeerChangeFrame frame)
    {
        using BoundedResponse buffer = new();
        await JsonSerializer.SerializeAsync(buffer, frame, CatalogPeerProtocol.Json, context.RequestAborted);
        await WriteFrameBytesAsync(context, buffer);
    }

    private static async Task WriteFrameBytesAsync(HttpContext context, MemoryStream buffer)
    {
        using CancellationTokenSource
            deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await context.Response.Body.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), deadline.Token);
        await context.Response.Body.WriteAsync(new byte[] { (byte)'\n' }, deadline.Token);
        await context.Response.Body.FlushAsync(deadline.Token);
    }
}
