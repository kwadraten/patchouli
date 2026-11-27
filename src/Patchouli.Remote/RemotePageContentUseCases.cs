using System.Net;
using System.Text.Json;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Remote;

internal sealed class RemotePageContentUseCases(
    IPeerInteractionClient peer,
    HttpClient http,
    Func<LibraryId> library,
    Func<bool> available,
    Func<long> generation,
    Func<string?> connectionError,
    Action<string> disconnected,
    TimeProvider clock) : IPageContentUseCases
{
    private sealed class Owner(
        Guid id,
        CancellationTokenSource stop,
        HttpResponseMessage response,
        PeerPageOwnerFrameReader reader)
    {
        internal readonly Guid Id = id;
        internal readonly CancellationTokenSource Stop = stop;
        internal readonly HttpResponseMessage Response = response;
        internal readonly PeerPageOwnerFrameReader Reader = reader;
        internal Task Monitor = Task.CompletedTask;
        internal PageEditSession? Session;
        internal volatile bool Active = true;
    }

    private readonly object _gate = new();
    private readonly Dictionary<PageEditSessionId, Owner> _sessions = [];
    private readonly HashSet<Owner> _owners = [];
    private readonly HashSet<PageEditSessionId> _activeHints = [];
    private readonly Dictionary<PageId, (long Generation, PageContentSnapshot Snapshot)> _cache = [];
    private bool _stopping;
    private Task? _stop;
    private TaskCompletionSource _invalidated = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task CacheInvalidated
    {
        get
        {
            lock (_gate)
            {
                return _invalidated.Task;
            }
        }
    }

    internal Task OwnersEnded
    {
        get
        {
            lock (_gate)
            {
                return Task.WhenAll(_owners.Select(owner => owner.Monitor));
            }
        }
    }

    private void Clear()
    {
        lock (_gate)
        {
            _cache.Clear();
            _activeHints.Clear();
            _invalidated.TrySetResult();
            _invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal void ConnectionLost()
    {
        lock (_gate)
        {
            _cache.Clear();
            _activeHints.Clear();
            foreach (Owner owner in _owners)
            {
                owner.Active = false;
                owner.Stop.Cancel();
            }
        }
    }

    public bool IsCurrent(PageContentSnapshot snapshot)
    {
        lock (_gate)
        {
            return !_stopping && available() && connectionError() is null && _cache.TryGetValue(snapshot.Request.PageId,
                       out (long Generation, PageContentSnapshot Snapshot) cached) &&
                   cached.Generation == generation() && ReferenceEquals(cached.Snapshot, snapshot) &&
                   (snapshot.Request.EditSessionId is not { } id ||
                    (_sessions.TryGetValue(id, out Owner? owner) && owner.Active));
        }
    }

    public bool IsSessionActive(PageEditSessionId id)
    {
        lock (_gate)
        {
            return !_stopping && available() && connectionError() is null &&
                   _sessions.TryGetValue(id, out Owner? owner) &&
                   owner.Active && _activeHints.Contains(id);
        }
    }

    public Result AdoptPageEdit(PageEditSessionId id)
    {
        return IsSessionActive(id)
            ? Result.Success()
            : Result.Failure(PageEditConcurrencyErrors.EndedSession, "Remote page ownership ended.");
    }

    public void Invalidate(PageId id)
    {
        lock (_gate)
        {
            _cache.Remove(id);
        }
    }

    private Result<T> Failure<T>(string code)
    {
        Clear();
        return Result<T>.Failure(code,
            code == PageEditConcurrencyErrors.StaleDraft
                ? "The remote draft was preserved or changed and is now stale; a new draft was NOT started over it."
                : "Remote page content request failed: " + code);
    }

    private async Task<Result<T>> Call<T>(string operation, PageEditSessionId? session, object data,
        CancellationToken token, Owner? admitted = null) where T : class
    {
        if (!available())
        {
            return Failure<T>(SessionErrorCodes.CapabilityUnavailable);
        }

        if (connectionError() is { } error)
        {
            return Failure<T>(error);
        }

        Owner? owner = admitted;
        lock (_gate)
        {
            if (_stopping)
            {
                return Failure<T>(SessionErrorCodes.Unavailable);
            }

            if (session is { } id && owner is null)
            {
                _sessions.TryGetValue(id, out owner);
            }
        }

        if (session is not null && (owner is null || !owner.Active))
        {
            return Failure<T>(PageEditConcurrencyErrors.EndedSession);
        }

        long epoch = generation();
        try
        {
            Result<T> result = await peer.InvokeAsync<T>(PeerPageContentProtocol.Path, operation,
                new PeerPageCall(owner?.Id ?? Guid.Empty, session,
                    JsonSerializer.SerializeToElement(data, data.GetType(), CatalogPeerProtocol.Json)), token);
            if (result.IsFailure)
            {
                return Failure<T>(result.ErrorCode!);
            }

            if (epoch != generation() || connectionError() is not null)
            {
                return Failure<T>(PageEditConcurrencyErrors.StaleDraft);
            }

            if (owner?.Session is { } bound)
            {
                if (result.Value is DocumentBox box && (box.TreeRevisionId != bound.DraftRevisionId ||
                                                        box.PageId != bound.PageId || box.DocumentInstanceId !=
                                                        bound.DocumentInstanceId))
                {
                    return Failure<T>(PageEditConcurrencyErrors.StaleDraft);
                }

                if (result.Value is PeerPageBoxes boxes && boxes.Boxes.Any(box =>
                        box.TreeRevisionId != bound.DraftRevisionId || box.PageId != bound.PageId ||
                        box.DocumentInstanceId != bound.DocumentInstanceId))
                {
                    return Failure<T>(PageEditConcurrencyErrors.StaleDraft);
                }

                if (result.Value is DocumentTreeRevision revision &&
                    (revision.TreeRevisionId != bound.DraftRevisionId || revision.PageId != bound.PageId ||
                     revision.DocumentInstanceId != bound.DocumentInstanceId))
                {
                    return Failure<T>(PageEditConcurrencyErrors.StaleDraft);
                }
            }

            if (data is PeerPageLocation location)
            {
                if (result.Value is DocumentTreeRevision revision && (revision.PageId != location.PageId ||
                                                                      revision.DocumentInstanceId !=
                                                                      location.DocumentId))
                {
                    return Failure<T>(PageEditConcurrencyErrors.StaleDraft);
                }

                if (result.Value is PeerPageHistory history && history.Revisions.Any(revision =>
                        revision.PageId != location.PageId || revision.DocumentInstanceId != location.DocumentId))
                {
                    return Failure<T>(PageEditConcurrencyErrors.StaleDraft);
                }
            }

            return result;
        }
        catch
        {
            Clear();
            throw;
        }
    }

    private async Task<Result> Ack(string operation, PageEditSessionId session, object data, CancellationToken token)
    {
        Result<PeerPageAck> result = await Call<PeerPageAck>(operation, session, data, token);
        Clear();
        return result.IsSuccess ? Result.Success() : Result.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    private async Task<Result<Owner>> OpenOwner(CancellationToken token)
    {
        if (!available())
        {
            return Failure<Owner>(SessionErrorCodes.CapabilityUnavailable);
        }

        CancellationTokenSource stop = new();
        Guid id = Guid.NewGuid();
        HttpResponseMessage? response = null;
        PeerPageOwnerFrameReader? reader = null;
        bool handedToMonitor = false;
        try
        {
            using CancellationTokenSource deadline = new(PeerPageContentProtocol.LossThreshold, clock);
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token, deadline.Token);
            using HttpRequestMessage request = new(HttpMethod.Get,
                PeerPageContentProtocol.OwnerPath + "?owner=" + id + "&library=" + library());
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return Failure<Owner>(SessionErrorCodes.AuthenticationFailed);
            }

            if (!response.IsSuccessStatusCode ||
                response.Content.Headers.ContentType?.MediaType != "application/x-ndjson")
            {
                return Failure<Owner>(SessionErrorCodes.Unavailable);
            }

            reader = new PeerPageOwnerFrameReader(await response.Content.ReadAsStreamAsync(linked.Token));
            string? line = await reader.ReadLineAsync(linked.Token);
            PeerPageOwnerHello? hello = line is null
                ? null
                : JsonSerializer.Deserialize<PeerPageOwnerHello>(line, CatalogPeerProtocol.Json);
            if (hello is null || hello.OwnerId != id || hello.LibraryId != library() ||
                hello.Expires <= clock.GetUtcNow())
            {
                reader.Dispose();
                return Failure<Owner>(SessionErrorCodes.InvalidResponse);
            }

            Owner owner = new(id, stop, response, reader);
            lock (_gate)
            {
                _owners.Add(owner);
            }

            handedToMonitor = true;
            owner.Monitor = Monitor(owner);
            return Result<Owner>.Success(owner);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException
                                              or JsonException)
        {
            return Failure<Owner>(exception is OperationCanceledException
                ? SessionErrorCodes.Timeout
                : SessionErrorCodes.Disconnected);
        }
        finally
        {
            if (!handedToMonitor)
            {
                stop.Cancel();
                reader?.Dispose();
                response?.Dispose();
                stop.Dispose();
            }
        }
    }

    private async Task Monitor(Owner owner)
    {
        try
        {
            while (!owner.Stop.IsCancellationRequested)
            {
                DateTimeOffset lossAt = clock.GetUtcNow() + PeerPageContentProtocol.LossThreshold;
                Task<string?> read = owner.Reader.ReadLineAsync(owner.Stop.Token);
                Task late = Task.Delay(PeerPageContentProtocol.Heartbeat, clock, owner.Stop.Token);
                if (await Task.WhenAny(read, late) != read)
                {
                    Clear(); // A missed heartbeat invalidates hints, NOT ownership/durable rows.
                }

                TimeSpan remaining = lossAt - clock.GetUtcNow();
                if (!read.IsCompleted && remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException("Remote page owner heartbeat expired.");
                }

                string? line = await read.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromTicks(1),
                    clock, owner.Stop.Token);
                if (line is null)
                {
                    disconnected(SessionErrorCodes.Disconnected);
                    break;
                }

                using JsonDocument value = JsonDocument.Parse(line);
                if (value.RootElement.TryGetProperty("errorCode", out JsonElement code))
                {
                    if (code.GetString() == SessionErrorCodes.AuthenticationFailed)
                    {
                        disconnected(SessionErrorCodes.AuthenticationFailed);
                    }

                    break;
                }
            }
        }
        catch (TimeoutException)
        {
            disconnected(SessionErrorCodes.Timeout);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException
                                              or ObjectDisposedException or JsonException)
        {
            if (!owner.Stop.IsCancellationRequested)
            {
                disconnected(SessionErrorCodes.Disconnected);
            }
        }
        finally
        {
            owner.Active = false;
            Clear();
            owner.Stop.Cancel();
            owner.Reader.Dispose();
            owner.Response.Dispose();
        }
    }

    public Task<Result<PageEditStart>> BeginPageEditAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        return BeginPageEditCoreAsync(documentId, pageId, null, cancellationToken);
    }

    public Task<Result<PageEditStart>> BeginPageEditAtRevisionAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId expectedRevision, CancellationToken cancellationToken = default)
    {
        return BeginPageEditCoreAsync(documentId, pageId, expectedRevision, cancellationToken);
    }

    private async Task<Result<PageEditStart>> BeginPageEditCoreAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId? expectedRevision, CancellationToken cancellationToken)
    {
        Result<Owner> opened = await OpenOwner(cancellationToken);
        if (opened.IsFailure)
        {
            return Failure<PageEditStart>(opened.ErrorCode!);
        }

        Owner owner = opened.Value;
        bool published = false;
        try
        {
            Result<PageEditStart> result = await Call<PageEditStart>("begin", null,
                new PeerPageLocation(documentId, pageId, expectedRevision), cancellationToken, owner);
            if (result.IsFailure)
            {
                return result;
            }

            PageEditStart start = result.Value;
            if (start.Session.DocumentInstanceId != documentId || start.Session.PageId != pageId ||
                start.Session.SessionId.Value == Guid.Empty ||
                start.Session.DraftRevisionId != start.Baseline.RevisionId || !Valid(start.Baseline,
                    new PageContentRead(documentId, pageId, start.Session.DraftRevisionId, start.Session.SessionId)))
            {
                return Failure<PageEditStart>(SessionErrorCodes.InvalidResponse);
            }

            owner.Session = start.Session;
            Result<PeerPageAck> adopted =
                await Call<PeerPageAck>("adopt", start.Session.SessionId, new { }, cancellationToken, owner);
            if (adopted.IsFailure)
            {
                return Failure<PageEditStart>(adopted.ErrorCode!);
            }

            lock (_gate)
            {
                _sessions[start.Session.SessionId] = owner;
                _activeHints.Add(start.Session.SessionId);
                _cache[pageId] = (generation(), start.Baseline);
            }

            published = true;
            return result;
        }
        finally
        {
            if (!published)
            {
                owner.Stop.Cancel();
                await owner.Monitor.ConfigureAwait(false);
            }
        }
    }

    private static bool Valid(PageContentSnapshot value, PageContentRead request)
    {
        return value.Request == request && value.Stamp > 0 &&
               (request.RevisionId is null || value.RevisionId == request.RevisionId) && value.Boxes is not null &&
               value.Markdown is not null && value.Overlaps is not null &&
               value.Boxes.All(box =>
                   box.DocumentInstanceId == request.DocumentId && box.PageId == request.PageId &&
                   box.TreeRevisionId == value.RevisionId);
    }

    public async Task<Result<PageContentSnapshot>> ReadAsync(PageContentRead request,
        CancellationToken cancellationToken = default)
    {
        Result<PageContentSnapshot> result =
            await Call<PageContentSnapshot>("read", request.EditSessionId, request, cancellationToken);
        if (result.IsSuccess)
        {
            if (!Valid(result.Value, request))
            {
                return Failure<PageContentSnapshot>(SessionErrorCodes.InvalidResponse);
            }

            lock (_gate)
            {
                _cache[request.PageId] = (generation(), result.Value);
                if (request.EditSessionId is { } id)
                {
                    _activeHints.Add(id);
                }
            }
        }

        return result;
    }

    public Task<Result<DocumentTreeRevision>> GetCurrentRevisionAsync(DocumentInstanceId doc, PageId page,
        CancellationToken cancellationToken = default)
    {
        return Call<DocumentTreeRevision>("current", null, new PeerPageLocation(doc, page), cancellationToken);
    }

    public async Task<Result<IReadOnlyList<DocumentTreeRevision>>> ListRevisionsAsync(DocumentInstanceId doc,
        PageId page, CancellationToken cancellationToken = default)
    {
        Result<PeerPageHistory> result =
            await Call<PeerPageHistory>("history", null, new PeerPageLocation(doc, page), cancellationToken);
        return result.IsSuccess
            ? Result<IReadOnlyList<DocumentTreeRevision>>.Success(result.Value.Revisions)
            : Result<IReadOnlyList<DocumentTreeRevision>>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    public async Task<Result<DocumentTreeRevision>> CommitPageEditAsync(PageEditSessionId id,
        CancellationToken cancellationToken = default)
    {
        Result<DocumentTreeRevision>
            result = await Call<DocumentTreeRevision>("commit", id, new { }, cancellationToken);
        Clear();
        if (result.IsSuccess)
        {
            await FinishOwner(id);
        }

        return result;
    }

    public async Task<Result> DiscardPageEditAsync(PageEditSessionId id, CancellationToken cancellationToken = default)
    {
        Result result = await Ack("discard", id, new { }, cancellationToken);
        if (result.IsSuccess)
        {
            await FinishOwner(id);
        }

        return result;
    }

    public async Task<Result<DocumentTreeRevision>> RevertToRevisionAsync(DocumentInstanceId doc, PageId page,
        DocumentTreeRevisionId rev, CancellationToken cancellationToken = default)
    {
        Result<DocumentTreeRevision> result = await Call<DocumentTreeRevision>("revert", null,
            new PeerPageLocation(doc, page, rev), cancellationToken);
        Clear();
        return result;
    }

    public Task<Result<DocumentBox>> InsertLogicalPageAsync(PageEditSessionId id, DocumentBoxId? after,
        NormalizedBBox bbox, CancellationToken cancellationToken = default)
    {
        return Box("logical", id, new PeerLogicalPage(after, bbox), cancellationToken);
    }

    private async Task<Result<DocumentBox>> Box(string op, PageEditSessionId id, object data, CancellationToken token)
    {
        Result<DocumentBox> value = await Call<DocumentBox>(op, id, data, token);
        Clear();
        return value;
    }

    public Task<Result<DocumentBox>> DrawAndInsertLeafAsync(PageEditSessionId id, InsertLeafCommand cmd,
        CancellationToken cancellationToken = default)
    {
        return Box("draw", id, cmd, cancellationToken);
    }

    public Task<Result> UpdateLeafAsync(PageEditSessionId id, UpdateLeafCommand cmd,
        CancellationToken cancellationToken = default)
    {
        return Ack("leaf", id, cmd, cancellationToken);
    }

    public Task<Result> UpdateBBoxAsync(PageEditSessionId id, DocumentBoxId box, NormalizedBBox bbox,
        CancellationToken cancellationToken = default)
    {
        return Ack("bbox", id, new PeerPageBox(box, bbox), cancellationToken);
    }

    public Task<Result> MoveBoxAsync(PageEditSessionId id, MoveBoxCommand cmd,
        CancellationToken cancellationToken = default)
    {
        return Ack("move", id, cmd, cancellationToken);
    }

    public async Task<Result<IReadOnlyList<DocumentBox>>> SplitLeafAsync(PageEditSessionId id, SplitLeafCommand cmd,
        CancellationToken cancellationToken = default)
    {
        Result<PeerPageBoxes> result = await Call<PeerPageBoxes>("split", id, cmd, cancellationToken);
        Clear();
        return result.IsSuccess
            ? Result<IReadOnlyList<DocumentBox>>.Success(result.Value.Boxes)
            : Result<IReadOnlyList<DocumentBox>>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    public Task<Result<DocumentBox>> MergeLeavesAsync(PageEditSessionId id, MergeLeavesCommand cmd,
        CancellationToken cancellationToken = default)
    {
        return Box("merge", id, cmd, cancellationToken);
    }

    public Task<Result> SetSuppressedAsync(PageEditSessionId id, DocumentBoxId box, bool suppressed,
        CancellationToken cancellationToken = default)
    {
        return Ack("suppressed", id, new PeerPageBox(box, Suppressed: suppressed), cancellationToken);
    }

    public Task<Result> SetContinuationAsync(PageEditSessionId id, DocumentBoxId box, DocumentBoxId? source,
        CancellationToken cancellationToken = default)
    {
        return Ack("continuation", id, new PeerPageBox(box, SourceBoxId: source), cancellationToken);
    }

    public Task<Result> DeleteBoxAsync(PageEditSessionId id, DocumentBoxId box,
        CancellationToken cancellationToken = default)
    {
        return Ack("delete", id, new PeerPageBox(box), cancellationToken);
    }

    public Task<Result> AcceptLocalOcrCandidateAsync(PageEditSessionId id, DocumentBoxId box,
        LocalOcrCandidate candidate, CancellationToken cancellationToken = default)
    {
        return Ack("ocr", id, new PeerOcrAdoption(box, candidate), cancellationToken);
    }

    public async Task<Result<PageSourcePutTarget>> ResolveSourcePutTargetAsync(DocumentInstanceId documentId,
        int pageIndex, CancellationToken cancellationToken = default)
    {
        Result<PeerPageSourceTargetReply> result = await Call<PeerPageSourceTargetReply>("put-target", null,
            new PeerPagePutLocation(documentId, pageIndex), cancellationToken);
        if (result.IsFailure)
        {
            return Result<PageSourcePutTarget>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        if (result.Value.ErrorCode is { } code)
        {
            Clear();
            return Result<PageSourcePutTarget>.Failure(code, result.Value.ErrorMessage ?? code);
        }

        if (result.Value.Target is not { } target || target.DocumentId != documentId || target.PageIndex != pageIndex ||
            target.PageId.Value == Guid.Empty)
        {
            return Failure<PageSourcePutTarget>(SessionErrorCodes.InvalidResponse);
        }

        return Result<PageSourcePutTarget>.Success(target);
    }

    public async Task<Result> ReplaceSourceBoxesAsync(PageEditSessionId id, IReadOnlyList<PageBoxContent> boxes,
        CancellationToken cancellationToken = default)
    {
        Result<PeerPageSourceReply> result =
            await Call<PeerPageSourceReply>("source-boxes", id, boxes, cancellationToken);
        Clear();
        return result.IsFailure
            ? Result.Failure(result.ErrorCode!, result.ErrorMessage!)
            : result.Value.ErrorCode is { } code
                ? Result.Failure(code, result.Value.ErrorMessage ?? code, details: result.Value.Details)
                : Result.Success();
    }

    public async Task<Result> AbandonPagePutAsync(PageEditSessionId id, CancellationToken cancellationToken = default)
    {
        try
        {
            Result<PeerPageSourceReply> result =
                await Call<PeerPageSourceReply>("abandon-put", id, new { }, cancellationToken);
            Clear();
            return result.IsFailure
                ? Result.Failure(result.ErrorCode!, result.ErrorMessage!)
                : result.Value.ErrorCode is { } code
                    ? Result.Failure(code, result.Value.ErrorMessage ?? code)
                    : Result.Success();
        }
        finally
        {
            bool owned;
            lock (_gate)
            {
                owned = _sessions.TryGetValue(id, out Owner? owner) && owner.Active;
            }

            if (owned)
            {
                await FinishOwner(id, true).ConfigureAwait(false); // NEVER force-discard a possible native winner.
            }
        }
    }

    private async Task FinishOwner(PageEditSessionId id, bool preserve = false)
    {
        Owner owner;
        lock (_gate)
        {
            owner = _sessions[id];
            owner.Active = false;
        }

        try
        {
            await peer.InvokeAsync<PeerPageAck>(PeerPageContentProtocol.Path, preserve ? "seal-owner" : "end-owner",
                new PeerPageCall(owner.Id, id, JsonSerializer.SerializeToElement(new { })), CancellationToken.None);
        }
        finally
        {
            owner.Stop.Cancel();
            await owner.Monitor.ConfigureAwait(false);
        }
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            return _stop ??= StopCore();
        }
    }

    private async Task StopCore()
    {
        Owner[] owners;
        lock (_gate)
        {
            _stopping = true;
            _cache.Clear();
            owners = _owners.ToArray();
        }

        foreach (Owner owner in owners)
        {
            try
            {
                if (connectionError() is null && owner.Active)
                {
                    await peer.InvokeAsync<PeerPageAck>(PeerPageContentProtocol.Path, "end-owner",
                        new PeerPageCall(owner.Id, owner.Session?.SessionId,
                            JsonSerializer.SerializeToElement(new { })), CancellationToken.None);
                }
            }
            finally
            {
                owner.Stop.Cancel();
                await owner.Monitor.ConfigureAwait(false);
            }
        }
    }
}
