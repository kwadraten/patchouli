using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Documents;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private sealed record PeerHostIdentity(string InstanceId, long Epoch);

    private static readonly ConditionalWeakTable<IServer, PeerHostIdentity> PeerHostIdentities = new();
    private static long _nextPeerHostEpoch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly object _pageOwnerGate = new();
    private readonly Dictionary<Guid, PageOwner> _pageOwners = [];
    private readonly HashSet<Guid> _sealedPageOwners = [];
    private readonly Dictionary<string, int> _pageOwnerIssued = [];
    private readonly SemaphoreSlim _pageOwnerSlots = new(PeerPageContentProtocol.MaxOwners);

    // The table NEVER owns/disposes a Library lease. The stream handler is its sole lexical holder.
    private sealed class PageOwner(
        Guid id,
        Guid? clientSessionId,
        string credential,
        LibraryId library,
        long generation,
        IPageContentUseCases port)
    {
        internal readonly Guid Id = id;
        internal readonly Guid? ClientSessionId = clientSessionId;
        internal readonly Guid OwnershipToken = Guid.NewGuid();
        internal readonly string Credential = credential;
        internal readonly LibraryId Library = library;
        internal readonly long Generation = generation;
        internal readonly IPageContentUseCases Port = port;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly CancellationTokenSource Closing = new();
        internal readonly TaskCompletionSource Removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal PageEditSession? Session;
        internal bool Started;
        internal bool Ended;
        private readonly object _endGate = new();
        private Task? _end;
        private bool _forceDiscard;

        internal Task EndAsync(bool discard)
        {
            lock (_endGate)
            {
                _forceDiscard |= discard;
                return _end ??= EndCoreAsync();
            }
        }

        internal async Task ForceDiscardAfterDrainAsync()
        {
            await EndAsync(true).ConfigureAwait(false);
            if (Session is { } session && Port is LocalPageContentUseCases local)
            {
                Result result = await local.EndRemoteOwnershipAsync(session.SessionId, OwnershipToken,
                    false).ConfigureAwait(false);
                if (result.IsFailure)
                {
                    throw new InvalidOperationException("Remote force-discard failed: " + result.ErrorCode);
                }
            }
        }

        private async Task EndCoreAsync()
        {
            Closing.Cancel();
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Session is { } session)
                {
                    bool preserve;
                    lock (_endGate)
                    {
                        preserve = !_forceDiscard;
                    }

                    Result result = Port is LocalPageContentUseCases local
                        ? await local.EndRemoteOwnershipAsync(session.SessionId, OwnershipToken, preserve)
                            .ConfigureAwait(false)
                        : Ended
                            ? Result.Success()
                            : await Port.DiscardPageEditAsync(session.SessionId).ConfigureAwait(false);
                    if (result.IsFailure)
                    {
                        throw new InvalidOperationException("Remote page ownership cleanup failed: " +
                                                            result.ErrorCode);
                    }
                }

                Ended = true;
            }
            finally
            {
                Gate.Release();
            }
        }
    }

    private static bool TryReadClientSessionId(HttpContext context, out Guid? clientSessionId)
    {
        clientSessionId = null;
        if (!context.Request.Headers.TryGetValue(CatalogPeerProtocol.ClientSessionIdHeader, out StringValues values))
        {
            return true;
        }

        if (values.Count != 1 || !Guid.TryParseExact(values[0], "D", out Guid id) || id == Guid.Empty)
        {
            return false;
        }

        clientSessionId = id;
        return true;
    }

    private static PeerHostIdentity GetPeerHostIdentity(HttpContext context)
    {
        // Each Kestrel listener instance has its own lifetime, including across Stop/Start.
        return PeerHostIdentities.GetValue(context.RequestServices.GetRequiredService<IServer>(), static _ =>
            new PeerHostIdentity(Guid.NewGuid().ToString(), Interlocked.Increment(ref _nextPeerHostEpoch)));
    }

    private static Task ReplyAsync(HttpContext context, int status, CatalogPeerReply<CatalogPeerSession> reply)
    {
        if (reply.Value is { } descriptor && TryReadClientSessionId(context, out Guid? clientSessionId) &&
            clientSessionId is not null)
        {
            PeerHostIdentity host = GetPeerHostIdentity(context);
            reply = reply with { Value = descriptor with { HostInstanceId = host.InstanceId, HostEpoch = host.Epoch } };
        }

        return ReplyAsync(context, status, (object)reply);
    }

    private async Task StreamPageOwnerAsync(HttpContext context, CatalogPeerCredentials.Grant grant,
        CancellationToken shutdown)
    {
        if (!await RequireScopeAsync(context, grant, CatalogPeerScope.PageEdit))
        {
            return;
        }

        if (!Guid.TryParse(context.Request.Query["owner"], out Guid id) || id == Guid.Empty ||
            !Guid.TryParse(context.Request.Query["library"], out Guid libraryGuid) ||
            !_credentials.Validate(grant, new LibraryId(libraryGuid)))
        {
            await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
            return;
        }

        if (!TryReadClientSessionId(context, out Guid? clientSessionId))
        {
            await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        using ILibraryRequestLease? lease = _requests.TryAcquire(); // ONE lexical owner, no transfer/duplicate claim.
        if (lease is null || !lease.IsCurrent || lease.UseCases.Kind != LibrarySessionKind.Local ||
            !lease.UseCases.Capabilities.Catalog)
        {
            await ErrorAsync(context, 503, SessionErrorCodes.Unavailable);
            return;
        }

        if (!lease.UseCases.Capabilities.PageContent)
        {
            await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
            return;
        }

        Result<LibraryCatalogIdentity> identity = await lease.UseCases.Catalog.GetIdentityAsync(context.RequestAborted);
        if (identity.IsFailure || !_credentials.Validate(grant, identity.Value.LibraryId))
        {
            await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
            return;
        }

        PageOwner owner = new(id, clientSessionId, grant.Handle, identity.Value.LibraryId, lease.Generation,
            lease.UseCases.PageContent);
        bool admitted;
        lock (_pageOwnerGate)
        {
            _pageOwnerIssued.TryGetValue(grant.Handle, out int issued);
            admitted = !_sealedPageOwners.Contains(id) && !_pageOwners.ContainsKey(id) && issued < 64 &&
                       _pageOwners.Values.Count(value => value.Credential == grant.Handle) <
                       PeerPageContentProtocol.OwnersPerCredential;
            if (admitted)
            {
                _pageOwners.Add(id, owner);
                _pageOwnerIssued[grant.Handle] = issued + 1;
            }
        }

        if (!admitted)
        {
            bool sealedOwner;
            lock (_pageOwnerGate)
            {
                sealedOwner = _sealedPageOwners.Contains(id);
            }

            await ErrorAsync(context, sealedOwner ? 400 : 429,
                sealedOwner ? PageEditConcurrencyErrors.EndedSession : SessionErrorCodes.RateLimited);
            return;
        }

        TimeSpan lifetime = PeerPageContentProtocol.AbsoluteLifetime;
        if (grant.Expires - _clock.GetUtcNow() < lifetime)
        {
            lifetime = grant.Expires - _clock.GetUtcNow();
        }

        using CancellationTokenSource expiry = new(lifetime > TimeSpan.Zero ? lifetime : TimeSpan.Zero, _clock);
        using CancellationTokenSource ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
            lease.Invalidation, grant.Invalidated.Token, shutdown, expiry.Token, owner.Closing.Token);
        try
        {
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/x-ndjson";
            if (clientSessionId is not null)
            {
                PeerHostIdentity host = GetPeerHostIdentity(context);
                context.Response.Headers[CatalogPeerProtocol.HostInstanceIdHeader] = host.InstanceId;
                context.Response.Headers[CatalogPeerProtocol.HostEpochHeader] =
                    host.Epoch.ToString(CultureInfo.InvariantCulture);
            }

            await context.Response.WriteAsync(
                JsonSerializer.Serialize(new PeerPageOwnerHello(id, owner.Library, _clock.GetUtcNow() + lifetime),
                    CatalogPeerProtocol.Json) + "\n", ended.Token);
            await context.Response.Body.FlushAsync(ended.Token);
            while (!ended.IsCancellationRequested)
            {
                await Task.Delay(PeerPageContentProtocol.Heartbeat, _clock, ended.Token);
                await context.Response.WriteAsync("{}\n", ended.Token);
                await context.Response.Body.FlushAsync(ended.Token);
            }
        }
        catch (OperationCanceledException) when (ended.IsCancellationRequested)
        {
            /* Bounded owner cancellation is expected. */
        }
        catch (IOException)
        {
            /* A lost transport seals ownership below, never its durable adopted rows. */
        }
        finally
        {
            try
            {
                await owner.EndAsync(lease.Invalidation.IsCancellationRequested || shutdown.IsCancellationRequested)
                    .ConfigureAwait(false);
                if (lease.Invalidation.IsCancellationRequested || shutdown.IsCancellationRequested)
                {
                    await owner.ForceDiscardAfterDrainAsync().ConfigureAwait(false);
                }

                if (!context.RequestAborted.IsCancellationRequested && context.Response.HasStarted)
                {
                    using CancellationTokenSource finalBound = new(PeerPageContentProtocol.Heartbeat, _clock);
                    try
                    {
                        string code = grant.Invalidated.IsCancellationRequested
                            ? SessionErrorCodes.AuthenticationFailed
                            : PageEditConcurrencyErrors.EndedSession;
                        await context.Response.WriteAsync(
                            JsonSerializer.Serialize(new PeerPageOwnerEnd(code), CatalogPeerProtocol.Json) + "\n",
                            finalBound.Token);
                        await context.Response.Body.FlushAsync(finalBound.Token);
                    }
                    catch (Exception exception) when (exception is IOException or OperationCanceledException)
                    {
                        /* Final notice is best-effort and bounded, never lease ownership. */
                    }
                }
            }
            finally
            {
                lock (_pageOwnerGate)
                {
                    _pageOwners.Remove(id);
                    _sealedPageOwners.Add(id);
                }

                owner.Removed.TrySetResult();
                // Immediately after table removal, the sole lexical lease holder exits its using/finally.
            }
        }
    }

    private static string? SafeSourceError(string? code, string? message)
    {
        return code is null ? null :
            code is
                AppErrorCodes.InvalidArgument or AppErrorCodes.ValidationFailed or AppErrorCodes.NotFound
                or AppErrorCodes.Conflict or AppErrorCodes.ItemInTrash or AppErrorCodes.ItemMerged
                or PageEditConcurrencyErrors.StaleDraft or PageEditConcurrencyErrors.SupersededDraft
                or PageEditConcurrencyErrors.EndedSession ? message : code;
    }

    private async Task PageContentInteractionAsync(HttpContext context, CatalogPeerCredentials.Grant grant,
        ILibraryRequestLease lease, PeerInteractionRequest request, CancellationToken token)
    {
        if (!lease.UseCases.Capabilities.PageContent)
        {
            await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
            return;
        }

        PeerPageCall call = Decode<PeerPageCall>(request.Payload);
        PageContentRead? read = request.Operation == "read" ? Decode<PageContentRead>(call.Data) : null;
        if (read is not null && read.EditSessionId != call.SessionId)
        {
            await ErrorAsync(context, 400, PageEditConcurrencyErrors.EndedSession);
            return;
        }

        bool recovering = request.Operation == CatalogPeerProtocol.RecoverPageDraftOperation;
        bool opening = request.Operation == "begin" || recovering;
        bool needsOwner = request.Operation is not ("current" or "history" or "revert" or "put-target") &&
                          (read is null || read.EditSessionId is not null);
        PageOwner? owner = null;
        if (needsOwner)
        {
            lock (_pageOwnerGate)
            {
                _pageOwners.TryGetValue(call.OwnerId, out owner);
            }

            if (owner is null || owner.Closing.IsCancellationRequested)
            {
                await ErrorAsync(context, 400, PageEditConcurrencyErrors.EndedSession);
                return;
            }

            if (owner.Credential != grant.Handle || owner.Library != request.LibraryId ||
                !TryReadClientSessionId(context, out Guid? clientSessionId) ||
                owner.ClientSessionId != clientSessionId)
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            if (owner.Generation != lease.Generation)
            {
                await ErrorAsync(context, 400, PageEditConcurrencyErrors.StaleDraft);
                return;
            }

            if (request.Operation is "end-owner" or "seal-owner")
            {
                if (request.Operation == "end-owner")
                {
                    await owner.ForceDiscardAfterDrainAsync();
                }
                else
                {
                    await owner.EndAsync(false);
                }

                await owner.Removed.Task.WaitAsync(token);
                await InteractionReply(context, Result<PeerPageAck>.Success(new PeerPageAck(true)));
                return;
            }

            await owner.Gate.WaitAsync(token);
        }

        try
        {
            if (owner?.Closing.IsCancellationRequested == true)
            {
                await ErrorAsync(context, 400, PageEditConcurrencyErrors.EndedSession);
                return;
            }

            using CancellationTokenSource? linked = owner is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(token, owner.Closing.Token);
            CancellationToken ct = linked?.Token ?? token;
            IPageContentUseCases port = owner?.Port ?? lease.UseCases.PageContent;
            if (owner is not null && !opening &&
                (owner.Session is null || owner.Session.SessionId != call.SessionId))
            {
                await ErrorAsync(context, 400, PageEditConcurrencyErrors.EndedSession);
                return;
            }

            switch (request.Operation)
            {
                case "put-target":
                    PeerPagePutLocation targetRequest = Decode<PeerPagePutLocation>(call.Data);
                    Result<PageSourcePutTarget> target =
                        await port.ResolveSourcePutTargetAsync(targetRequest.DocumentId, targetRequest.PageIndex, ct);
                    await InteractionReply(context,
                        Result<PeerPageSourceTargetReply>.Success(new PeerPageSourceTargetReply(
                            target.IsSuccess ? target.Value : null, target.ErrorCode,
                            SafeSourceError(target.ErrorCode, target.ErrorMessage))));
                    break;
                case "source-boxes":
                    Result sourceResult = await port.ReplaceSourceBoxesAsync(call.SessionId!.Value,
                        Decode<IReadOnlyList<PageBoxContent>>(call.Data), ct);
                    await InteractionReply(context,
                        Result<PeerPageSourceReply>.Success(new PeerPageSourceReply(sourceResult.ErrorCode,
                            SafeSourceError(sourceResult.ErrorCode, sourceResult.ErrorMessage),
                            sourceResult.Details as BoxContentFailureDetails)));
                    break;
                case "abandon-put":
                    Result cleanup = await port.AbandonPagePutAsync(call.SessionId!.Value, ct);
                    await InteractionReply(context,
                        Result<PeerPageSourceReply>.Success(new PeerPageSourceReply(cleanup.ErrorCode,
                            SafeSourceError(cleanup.ErrorCode, cleanup.ErrorMessage))));
                    break;
                case "read":
                    await InteractionReply(context, await port.ReadAsync(read!, ct));
                    break;
                case "begin":
                case CatalogPeerProtocol.RecoverPageDraftOperation:
                    if (owner!.Started)
                    {
                        await ErrorAsync(context, 400, PageEditConcurrencyErrors.EndedSession);
                        break;
                    }

                    if (recovering && (owner.ClientSessionId is null ||
                                       call.SessionId is not { } draftId || draftId.Value == Guid.Empty))
                    {
                        await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
                        break;
                    }

                    owner.Started = true;
                    PeerPageLocation location = Decode<PeerPageLocation>(call.Data);
                    Result<PageEditStart> begun;
                    if (port is LocalPageContentUseCases local)
                    {
                        begun = await local.BeginRemotePageEditAsync(location.DocumentId, location.PageId,
                            location.RevisionId, recovering ? call.SessionId : null, owner.OwnershipToken,
                            owner.Credential, owner.ClientSessionId is not null, ct);
                    }
                    else if (recovering)
                    {
                        begun = Result<PageEditStart>.Failure(AppErrorCodes.UnsupportedOperation,
                            "Remote draft recovery is unavailable.");
                    }
                    else
                    {
                        begun = location.RevisionId is { } expectedRevision
                            ? await port.BeginPageEditAtRevisionAsync(location.DocumentId, location.PageId,
                                expectedRevision, ct)
                            : await port.BeginPageEditAsync(location.DocumentId, location.PageId, ct);
                    }

                    if (begun.IsSuccess)
                    {
                        owner.Session = begun.Value.Session;
                    }

                    if (begun.IsFailure && begun.ErrorCode == AppErrorCodes.InvalidState)
                    {
                        begun = Result<PageEditStart>.Failure(PageEditConcurrencyErrors.StaleDraft,
                            "An existing or preserved draft prevents starting another draft.");
                    }

                    await InteractionReply(context, begun);
                    break;
                case "adopt":
                    await PageAck(context, port.AdoptPageEdit(call.SessionId!.Value));
                    break;
                case "commit":
                    Result<DocumentTreeRevision> commit = await port.CommitPageEditAsync(call.SessionId!.Value, ct);
                    if (commit.IsSuccess)
                    {
                        owner!.Ended = true;
                    }

                    await InteractionReply(context, commit);
                    break;
                case "discard":
                    Result discard = await port.DiscardPageEditAsync(call.SessionId!.Value, ct);
                    if (discard.IsSuccess)
                    {
                        owner!.Ended = true;
                    }

                    await PageAck(context, discard);
                    break;
                case "current":
                    PeerPageLocation current = Decode<PeerPageLocation>(call.Data);
                    await InteractionReply(context,
                        await port.GetCurrentRevisionAsync(current.DocumentId, current.PageId, ct));
                    break;
                case "history":
                    PeerPageLocation history = Decode<PeerPageLocation>(call.Data);
                    Result<IReadOnlyList<DocumentTreeRevision>> rows =
                        await port.ListRevisionsAsync(history.DocumentId, history.PageId, ct);
                    await InteractionReply(context,
                        rows.IsSuccess
                            ? Result<PeerPageHistory>.Success(new PeerPageHistory(rows.Value))
                            : Result<PeerPageHistory>.Failure(rows.ErrorCode!, rows.ErrorMessage!));
                    break;
                case "revert":
                    PeerPageLocation revert = Decode<PeerPageLocation>(call.Data);
                    await InteractionReply(context,
                        await port.RevertToRevisionAsync(revert.DocumentId, revert.PageId, revert.RevisionId!.Value,
                            ct));
                    break;
                case "logical":
                    PeerLogicalPage logical = Decode<PeerLogicalPage>(call.Data);
                    await InteractionReply(context,
                        await port.InsertLogicalPageAsync(call.SessionId!.Value, logical.After, logical.BBox, ct));
                    break;
                case "draw":
                    await InteractionReply(context,
                        await port.DrawAndInsertLeafAsync(call.SessionId!.Value, Decode<InsertLeafCommand>(call.Data),
                            ct)); break;
                case "leaf":
                    await PageAck(context,
                        await port.UpdateLeafAsync(call.SessionId!.Value, Decode<UpdateLeafCommand>(call.Data), ct));
                    break;
                case "bbox":
                    PeerPageBox bbox = Decode<PeerPageBox>(call.Data);
                    await PageAck(context,
                        await port.UpdateBBoxAsync(call.SessionId!.Value, bbox.BoxId, bbox.BBox!.Value, ct));
                    break;
                case "move":
                    await PageAck(context,
                        await port.MoveBoxAsync(call.SessionId!.Value, Decode<MoveBoxCommand>(call.Data), ct)); break;
                case "split":
                    Result<IReadOnlyList<DocumentBox>> split = await port.SplitLeafAsync(call.SessionId!.Value,
                        Decode<SplitLeafCommand>(call.Data), ct);
                    await InteractionReply(context,
                        split.IsSuccess
                            ? Result<PeerPageBoxes>.Success(new PeerPageBoxes(split.Value))
                            : Result<PeerPageBoxes>.Failure(split.ErrorCode!, split.ErrorMessage!));
                    break;
                case "merge":
                    await InteractionReply(context,
                        await port.MergeLeavesAsync(call.SessionId!.Value, Decode<MergeLeavesCommand>(call.Data),
                            ct)); break;
                case "suppressed":
                    PeerPageBox suppressed = Decode<PeerPageBox>(call.Data);
                    await PageAck(context,
                        await port.SetSuppressedAsync(call.SessionId!.Value, suppressed.BoxId,
                            suppressed.Suppressed!.Value, ct));
                    break;
                case "continuation":
                    PeerPageBox continuation = Decode<PeerPageBox>(call.Data);
                    await PageAck(context,
                        await port.SetContinuationAsync(call.SessionId!.Value, continuation.BoxId,
                            continuation.SourceBoxId, ct));
                    break;
                case "delete":
                    await PageAck(context,
                        await port.DeleteBoxAsync(call.SessionId!.Value, Decode<PeerPageBox>(call.Data).BoxId, ct));
                    break;
                case "ocr":
                    PeerOcrAdoption ocr = Decode<PeerOcrAdoption>(call.Data);
                    await PageAck(context,
                        await port.AcceptLocalOcrCandidateAsync(call.SessionId!.Value, ocr.BoxId, ocr.Candidate, ct));
                    break;
                default: await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest); break;
            }
        }
        finally
        {
            owner?.Gate.Release();
        }
    }

    private Task PageAck(HttpContext context, Result result)
    {
        return InteractionReply(context,
            result.IsSuccess
                ? Result<PeerPageAck>.Success(new PeerPageAck(true))
                : Result<PeerPageAck>.Failure(result.ErrorCode!, result.ErrorMessage!));
    }
}
