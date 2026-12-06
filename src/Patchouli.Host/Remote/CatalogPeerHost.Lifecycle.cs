using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private async Task HandleLifecycleAsync(HttpContext context, CatalogPeerCredentials.Grant grant)
    {
        string path = context.Request.Path.Value ?? "";
        if (!HttpMethods.IsPost(context.Request.Method) || !PeerLifecycleProtocol.IsPath(path))
        {
            await ErrorAsync(context, StatusCodes.Status404NotFound, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        CatalogPeerScope scope = path switch
        {
            PeerLifecycleProtocol.ListTrashItemsPath or PeerLifecycleProtocol.DetectDuplicatesPath or
                PeerLifecycleProtocol.ExportBiblatexPath => CatalogPeerScope.Read,
            PeerLifecycleProtocol.ImportBiblatexPath => CatalogPeerScope.BibliographyImport,
            PeerLifecycleProtocol.StartFullTranslationPath => CatalogPeerScope.TranslationInvocation,
            _ => CatalogPeerScope.ItemWrite
        };
        if (!await RequireScopeAsync(context, grant, scope))
        {
            return;
        }

        if (!string.Equals(context.Request.ContentType?.Split(';', 2)[0], "application/json",
                StringComparison.OrdinalIgnoreCase))
        {
            await ErrorAsync(context, StatusCodes.Status400BadRequest, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (context.Request.ContentLength > PeerInteractionProtocol.MaxRequestBytes)
        {
            await ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = PeerInteractionProtocol.MaxRequestBytes;
        }

        if (!_credentials.AdmitInteraction(grant))
        {
            await ErrorAsync(context, StatusCodes.Status429TooManyRequests, SessionErrorCodes.RateLimited);
            return;
        }

        try
        {
            using ILibraryRequestLease? lease = _requests.TryAcquire();
            if (lease is null || lease.UseCases is not { Kind: LibrarySessionKind.Local, Capabilities.Catalog: true } ||
                !lease.IsCurrent)
            {
                await ErrorAsync(context, StatusCodes.Status503ServiceUnavailable, SessionErrorCodes.Unavailable);
                return;
            }

            TimeSpan remaining = grant.Expires - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                await ErrorAsync(context, StatusCodes.Status401Unauthorized, CatalogPeerProtocol.Unauthorized);
                return;
            }

            using CancellationTokenSource invalidation = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, lease.Invalidation, grant.Invalidated.Token);
            if (remaining < TimeSpan.FromSeconds(30))
            {
                invalidation.CancelAfter(remaining);
            }

            CancellationToken token = invalidation.Token;
            try
            {
                PeerInteractionRequest? request = await JsonSerializer.DeserializeAsync<PeerInteractionRequest>(
                    context.Request.Body, CatalogPeerProtocol.Json, token);
                if (request is null || request.Operation != path[PeerLifecycleProtocol.PathPrefix.Length..] ||
                    request.Payload.ValueKind != JsonValueKind.Object)
                {
                    await ErrorAsync(context, StatusCodes.Status400BadRequest, CatalogPeerProtocol.InvalidRequest);
                    return;
                }

                if (!_credentials.Validate(grant, request.LibraryId))
                {
                    await ErrorAsync(context, StatusCodes.Status401Unauthorized, CatalogPeerProtocol.Unauthorized);
                    return;
                }

                Result<LibraryCatalogIdentity> identity = await lease.UseCases.Catalog.GetIdentityAsync(token);
                token.ThrowIfCancellationRequested();
                if (!lease.IsCurrent)
                {
                    await ErrorAsync(context, StatusCodes.Status503ServiceUnavailable, SessionErrorCodes.Unavailable);
                    return;
                }

                if (identity.IsFailure)
                {
                    await DomainErrorAsync(context, identity.ErrorCode);
                    return;
                }

                if (identity.Value.LibraryId != request.LibraryId || !_credentials.Validate(grant, request.LibraryId))
                {
                    await ErrorAsync(context, StatusCodes.Status401Unauthorized, CatalogPeerProtocol.Unauthorized);
                    return;
                }

                ILibraryItemLifecycleUseCases lifecycle = lease.UseCases is ILibraryItemLifecycleProvider provider
                    ? provider.ItemLifecycle
                    : UnavailableLibraryItemLifecycle.Instance;
                await DispatchLifecycleAsync(context, lifecycle, path, request.Payload, token);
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
                await ErrorAsync(context,
                    authorized ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status401Unauthorized,
                    authorized ? SessionErrorCodes.Unavailable : CatalogPeerProtocol.Unauthorized);
            }
            catch (JsonException)
            {
                await ErrorAsync(context, StatusCodes.Status400BadRequest, CatalogPeerProtocol.InvalidRequest);
            }
        }
        finally
        {
            _credentials.EndInteraction(grant);
        }
    }

    private static async Task DispatchLifecycleAsync(HttpContext context, ILibraryItemLifecycleUseCases lifecycle,
        string path, JsonElement payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (path)
        {
            case PeerLifecycleProtocol.ListTrashItemsPath:
            case PeerLifecycleProtocol.DetectDuplicatesPath:
                if (payload.EnumerateObject().MoveNext())
                {
                    throw new JsonException();
                }

                if (path == PeerLifecycleProtocol.ListTrashItemsPath)
                {
                    await LifecycleReplyAsync(context, await lifecycle.ListTrashItemsAsync(token), token);
                }
                else
                {
                    await LifecycleReplyAsync(context, await lifecycle.DetectDuplicatesAsync(token), token);
                }

                break;
            case PeerLifecycleProtocol.CreateItemPath:
            {
                PeerLifecycleCreateItem input = Decode<PeerLifecycleCreateItem>(payload);
                if (input.ItemType is not { Length: > 0 and <= 128 } || input.Title is not { Length: > 0 and <= 4096 })
                {
                    throw new JsonException();
                }

                await LifecycleReplyAsync(context, await lifecycle.CreateItemAsync(input.ItemType, input.Title, token),
                    token);
                break;
            }
            case PeerLifecycleProtocol.MergeItemsPath:
            {
                PeerLifecycleMergeItems input = Decode<PeerLifecycleMergeItems>(payload);
                if (input.SurvivorItemId.Value == Guid.Empty || input.SourceItemIds is not { Count: > 0 } sources ||
                    !PeerLifecycleProtocol.ValidItemIds(sources) || sources.Contains(input.SurvivorItemId))
                {
                    throw new JsonException();
                }

                await LifecycleReplyAsync(context,
                    await lifecycle.MergeItemsAsync(input.SurvivorItemId, sources, token),
                    token, static itemId => new PeerLifecycleItem(itemId));
                break;
            }
            case PeerLifecycleProtocol.ImportBiblatexPath:
            {
                PeerLifecycleText input = Decode<PeerLifecycleText>(payload);
                if (input.Text is not { Length: > 0 and <= PeerLifecycleProtocol.MaxBiblatexTextLength })
                {
                    throw new JsonException();
                }

                await LifecycleReplyAsync(context, await lifecycle.ImportBiblatexTextAsync(input.Text, token), token);
                break;
            }
            case PeerLifecycleProtocol.StartFullTranslationPath:
            {
                PeerLifecycleTranslation input = Decode<PeerLifecycleTranslation>(payload);
                if (input.DocumentId.Value == Guid.Empty || !SafeIdentifier(input.TargetLanguage, 64))
                {
                    throw new JsonException();
                }

                await LifecycleReplyAsync(context,
                    await lifecycle.StartFullTranslationAsync(input.DocumentId, input.TargetLanguage, token), token);
                break;
            }
            default:
                await DispatchLifecycleBatchAsync(context, lifecycle, path, payload, token);
                break;
        }
    }

    private static async Task DispatchLifecycleBatchAsync(HttpContext context, ILibraryItemLifecycleUseCases lifecycle,
        string path, JsonElement payload, CancellationToken token)
    {
        IReadOnlyList<ItemId> ids = Decode<PeerLifecycleItems>(payload).ItemIds;
        if (!PeerLifecycleProtocol.ValidItemIds(ids))
        {
            throw new JsonException();
        }

        switch (path)
        {
            case PeerLifecycleProtocol.ExportBiblatexPath:
                await LifecycleReplyAsync(context, await lifecycle.ExportBiblatexAsync(ids, token), token,
                    static text => new PeerLifecycleText(text));
                return;
            case PeerLifecycleProtocol.LookupMetadataPath:
                await LifecycleReplyAsync(context, await lifecycle.LookupMetadataBatchAsync(ids, token), token);
                return;
        }

        Result<int> result = path switch
        {
            PeerLifecycleProtocol.SoftDeleteItemsPath => await lifecycle.SoftDeleteItemsAsync(ids, token),
            PeerLifecycleProtocol.RestoreItemsPath => await lifecycle.RestoreItemsAsync(ids, token),
            PeerLifecycleProtocol.PurgeItemsPath => await lifecycle.PurgeItemsAsync(ids, token),
            _ => throw new JsonException()
        };
        await LifecycleReplyAsync(context, result, token, static count => new PeerLifecycleCount(count));
    }

    private static Task LifecycleReplyAsync<T>(HttpContext context, Result<T> result, CancellationToken token)
        where T : class
    {
        return LifecycleReplyAsync(context, result, token, static value => value);
    }

    private static Task LifecycleReplyAsync<T, TReply>(HttpContext context, Result<T> result, CancellationToken token,
        Func<T, TReply> project) where TReply : class
    {
        if (result.IsSuccess)
        {
            return ReplyAsync(context, StatusCodes.Status200OK,
                new CatalogPeerReply<TReply>(project(result.Value), null),
                token);
        }

        string code = PeerInteractionProtocol.SafeError(result.ErrorCode!)
            ? result.ErrorCode!
            : SessionErrorCodes.Unavailable;
        return ReplyAsync(context, StatusCodes.Status400BadRequest, new CatalogPeerReply<TReply>(null, code), token);
    }
}
