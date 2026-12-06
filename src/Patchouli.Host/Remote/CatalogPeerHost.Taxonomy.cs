using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.UseCases;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private async Task HandleTaxonomyAsync(HttpContext context, CatalogPeerCredentials.Grant grant)
    {
        string path = context.Request.Path.Value ?? "";
        if (!HttpMethods.IsPost(context.Request.Method) || !PeerTaxonomyProtocol.IsPath(path))
        {
            await ErrorAsync(context, StatusCodes.Status404NotFound, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        bool read = path is PeerTaxonomyProtocol.ListTagsPath or PeerTaxonomyProtocol.ListCollectionsPath;
        if (!await RequireScopeAsync(context, grant, read ? CatalogPeerScope.Read : CatalogPeerScope.ItemWrite))
        {
            return;
        }

        if (!string.Equals(context.Request.ContentType?.Split(';', 2)[0], "application/json",
                StringComparison.OrdinalIgnoreCase))
        {
            await ErrorAsync(context, StatusCodes.Status400BadRequest, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (context.Request.ContentLength > CatalogPeerProtocol.MaxRequestBytes)
        {
            await ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, WebCaptureErrorCodes.RequestTooLarge);
            return;
        }

        if (!_credentials.AdmitInteraction(grant))
        {
            await ErrorAsync(context, StatusCodes.Status429TooManyRequests, SessionErrorCodes.RateLimited);
            return;
        }

        try
        {
            using ILibraryRequestLease? admitted = _requests.TryAcquire();
            if (admitted is not LibraryDeviceRuntime.RequestLease { LocalSession: { } local } ||
                admitted.UseCases is not { Kind: LibrarySessionKind.Local, Capabilities.Catalog: true } ||
                !admitted.IsCurrent)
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
                context.RequestAborted, admitted.Invalidation, grant.Invalidated.Token);
            // HandleAsync already limits the request to 30 seconds, including for persistent credentials.
            if (remaining < TimeSpan.FromSeconds(30))
            {
                invalidation.CancelAfter(remaining);
            }

            CancellationToken token = invalidation.Token;
            try
            {
                // The listener's Kestrel body limit also covers chunked requests.
                PeerInteractionRequest? request = await JsonSerializer.DeserializeAsync<PeerInteractionRequest>(
                    context.Request.Body, CatalogPeerProtocol.Json, token);
                if (request is null || request.Operation != path[PeerTaxonomyProtocol.PathPrefix.Length..] ||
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

                Result<LibraryCatalogIdentity> identity = await admitted.UseCases.Catalog.GetIdentityAsync(token);
                token.ThrowIfCancellationRequested();
                if (!admitted.IsCurrent)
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

                LocalLibraryTaxonomyUseCases taxonomy = new(local.Services);
                await DispatchTaxonomyAsync(context, taxonomy, path, request.Payload, token);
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

    private static async Task DispatchTaxonomyAsync(HttpContext context, ILibraryTaxonomyUseCases taxonomy,
        string path, JsonElement payload, CancellationToken token)
    {
        if (path is PeerTaxonomyProtocol.ListTagsPath or PeerTaxonomyProtocol.ListCollectionsPath)
        {
            if (payload.EnumerateObject().MoveNext())
            {
                throw new JsonException();
            }

            if (path == PeerTaxonomyProtocol.ListTagsPath)
            {
                await TaxonomyReplyAsync(context, await taxonomy.ListTagsAsync(token), token);
            }
            else
            {
                await TaxonomyReplyAsync(context, await taxonomy.ListCollectionsAsync(token), token);
            }

            return;
        }

        if (path == PeerTaxonomyProtocol.CreateCollectionPath)
        {
            PeerTaxonomyCollectionCreate create = TaxonomyPayload<PeerTaxonomyCollectionCreate>(payload,
                static value => value.Name is not null &&
                                (value.ParentId is not { } parent || parent.Value != Guid.Empty));
            await TaxonomyReplyAsync(context, await taxonomy.CreateCollectionAsync(create.Name, create.ParentId, token),
                token);
            return;
        }

        Result result = await ApplyTaxonomyCommandAsync(taxonomy, path, payload, token);
        Result<PeerTaxonomyAck> reply = result.IsSuccess
            ? Result<PeerTaxonomyAck>.Success(new PeerTaxonomyAck(true))
            : Result<PeerTaxonomyAck>.Failure(result.ErrorCode!, result.ErrorMessage!);
        await TaxonomyReplyAsync(context, reply, token);
    }

    private static Task<Result> ApplyTaxonomyCommandAsync(ILibraryTaxonomyUseCases taxonomy, string path,
        JsonElement payload, CancellationToken token)
    {
        switch (path)
        {
            case PeerTaxonomyProtocol.AddTagToItemPath:
            case PeerTaxonomyProtocol.RemoveTagFromItemPath:
            {
                PeerTaxonomyItemTag item = TaxonomyPayload<PeerTaxonomyItemTag>(payload,
                    static value => value.ItemId.Value != Guid.Empty && value.TagName is not null);
                return path == PeerTaxonomyProtocol.AddTagToItemPath
                    ? taxonomy.AddTagToItemAsync(item.ItemId, item.TagName, token)
                    : taxonomy.RemoveTagFromItemAsync(item.ItemId, item.TagName, token);
            }
            case PeerTaxonomyProtocol.RenameTagPath:
            {
                PeerTaxonomyTagRename rename = TaxonomyPayload<PeerTaxonomyTagRename>(payload,
                    static value => value.OldName is not null && value.NewName is not null);
                return taxonomy.RenameTagAsync(rename.OldName, rename.NewName, token);
            }
            case PeerTaxonomyProtocol.DeleteTagPath:
            {
                PeerTaxonomyTag tag = TaxonomyPayload<PeerTaxonomyTag>(payload,
                    static value => value.TagName is not null);
                return taxonomy.DeleteTagAsync(tag.TagName, token);
            }
            case PeerTaxonomyProtocol.SetTagPinnedPath:
            {
                PeerTaxonomyTagPin pin = TaxonomyPayload<PeerTaxonomyTagPin>(payload,
                    static value => value.TagName is not null);
                return taxonomy.SetTagPinnedAsync(pin.TagName, pin.IsPinned, token);
            }
            case PeerTaxonomyProtocol.MergeTagsPath:
            {
                PeerTaxonomyTagMerge merge = TaxonomyPayload<PeerTaxonomyTagMerge>(payload,
                    static value => value.SourceName is not null && value.TargetName is not null);
                return taxonomy.MergeTagsAsync(merge.SourceName, merge.TargetName, token);
            }
            case PeerTaxonomyProtocol.RenameCollectionPath:
            {
                PeerTaxonomyCollectionRename rename = TaxonomyPayload<PeerTaxonomyCollectionRename>(payload,
                    static value => value.CollectionId.Value != Guid.Empty && value.NewName is not null);
                return taxonomy.RenameCollectionAsync(rename.CollectionId, rename.NewName, token);
            }
            case PeerTaxonomyProtocol.DissolveCollectionPath:
            {
                PeerTaxonomyCollection collection = TaxonomyPayload<PeerTaxonomyCollection>(payload,
                    static value => value.CollectionId.Value != Guid.Empty);
                return taxonomy.DissolveCollectionAsync(collection.CollectionId, token);
            }
            case PeerTaxonomyProtocol.AddCollectionItemsPath:
            case PeerTaxonomyProtocol.RemoveCollectionItemsPath:
            {
                PeerTaxonomyCollectionItems items = TaxonomyPayload<PeerTaxonomyCollectionItems>(payload,
                    static value => value.CollectionId.Value != Guid.Empty &&
                                    value.ItemIds is { Count: <= PeerTaxonomyProtocol.MaxItemIds } &&
                                    value.ItemIds.All(static item => item.Value != Guid.Empty));
                return path == PeerTaxonomyProtocol.AddCollectionItemsPath
                    ? taxonomy.AddItemsToCollectionAsync(items.CollectionId, items.ItemIds, token)
                    : taxonomy.RemoveItemsFromCollectionAsync(items.CollectionId, items.ItemIds, token);
            }
            default:
                throw new JsonException();
        }
    }

    private static T TaxonomyPayload<T>(JsonElement payload, Func<T, bool> valid) where T : class
    {
        T decoded = Decode<T>(payload);
        return valid(decoded) ? decoded : throw new JsonException();
    }

    private static Task TaxonomyReplyAsync<T>(HttpContext context, Result<T> result, CancellationToken token)
        where T : class
    {
        if (result.IsSuccess)
        {
            return ReplyAsync(context, StatusCodes.Status200OK, new CatalogPeerReply<T>(result.Value, null), token);
        }

        string code = PeerInteractionProtocol.SafeError(result.ErrorCode!)
            ? result.ErrorCode!
            : SessionErrorCodes.Unavailable;
        return ReplyAsync(context, StatusCodes.Status400BadRequest, new CatalogPeerReply<T>(null, code), token);
    }
}
