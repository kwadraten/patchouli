using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Documents;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Host.UseCases;

internal sealed partial class LocalPageContentUseCases(
    IDocumentTreeService trees,
    IDocumentTreeEditor editor,
    IPageEditExpectationProvider expectations,
    IDocumentMarkdownCompiler markdown,
    IMarkdownEngine markdownEngine,
    IOverlapProjectionService overlaps,
    Patchouli.Mcp.IMcpReadApi? sourceProjection = null,
    Core.Bibliography.IItemService? sourceItems = null) : IPageContentUseCases
{
    private IDocumentTreeEditor Editor => editor;
    private readonly LocalUseCaseExecution _execution = new();
    private readonly object _state = new();
    private readonly Dictionary<(DocumentInstanceId, PageId), PageState> _pages = [];
    private readonly Dictionary<PageEditSessionId, EditState> _edits = [];
    private bool _stopping;
    private bool _preserveOnStop;
    private Task? _stop;

    private sealed class PageState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public long Stamp;
    }

    private sealed class EditState(PageEditSession session, PageState page)
    {
        public PageEditSession Session { get; } = session;
        public PageState Page { get; } = page;
        public IReadOnlyList<DocumentBox> Expected { get; set; } = [];
        public volatile bool Ended;
        public bool Discarded;
        public bool Adopted;
        public bool RemoteDetached;
    }

    private PageState Page(DocumentInstanceId document, PageId page)
    {
        lock (_state)
        {
            if (!_pages.TryGetValue((document, page), out PageState? value))
            {
                _pages[(document, page)] = value = new PageState();
            }

            return value;
        }
    }

    public bool IsSessionActive(PageEditSessionId sessionId)
    {
        lock (_state)
        {
            return !_stopping && _edits.TryGetValue(sessionId, out EditState? edit) && !edit.Ended;
        }
    }

    public Result AdoptPageEdit(PageEditSessionId sessionId)
    {
        lock (_state)
        {
            if (_stopping)
            {
                return Result.Failure(SessionErrorCodes.Unavailable, "The Library session is closing or closed.");
            }

            if (!_edits.TryGetValue(sessionId, out EditState? edit))
            {
                return Result.Failure(AppErrorCodes.NotFound, "Page edit session was not found.");
            }

            if (edit.Ended)
            {
                return Result.Failure(PageEditConcurrencyErrors.EndedSession, "Page edit session has ended.");
            }

            edit.Adopted = true;
            return Result.Success();
        }
    }

    public bool IsCurrent(PageContentSnapshot snapshot)
    {
        lock (_state)
        {
            return !_stopping && _pages.TryGetValue((snapshot.Request.DocumentId, snapshot.Request.PageId),
                                  out PageState? page)
                              && Interlocked.Read(ref page.Stamp) == snapshot.Stamp
                              && (snapshot.Request.EditSessionId is not { } id ||
                                  (_edits.TryGetValue(id, out EditState? edit) && !edit.Ended));
        }
    }

    public Task<Result<PageContentSnapshot>> ReadAsync(PageContentRead request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            PageState page = Page(request.DocumentId, request.PageId);
            await page.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await ReadCoreAsync(request, page, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                page.Gate.Release();
            }
        }, cancellationToken);
    }

    private async Task<Result<PageContentSnapshot>> ReadCoreAsync(PageContentRead request, PageState page,
        CancellationToken token)
    {
        DocumentTreeRevisionId revision;
        EditState? edit = null;
        if (request.EditSessionId is { } sessionId)
        {
            lock (_state)
            {
                _edits.TryGetValue(sessionId, out edit);
            }

            if (edit is null)
            {
                return Result<PageContentSnapshot>.Failure(AppErrorCodes.NotFound, "Page edit session was not found.");
            }

            if (edit.Ended)
            {
                return Result<PageContentSnapshot>.Failure(PageEditConcurrencyErrors.EndedSession,
                    "Page edit session has ended.");
            }

            if (edit.Session.DocumentInstanceId != request.DocumentId || edit.Session.PageId != request.PageId ||
                (request.RevisionId is { } expected && expected != edit.Session.DraftRevisionId))
            {
                return Result<PageContentSnapshot>.Failure(PageEditConcurrencyErrors.StaleDraft,
                    "Page revision does not belong to this edit session.");
            }

            revision = edit.Session.DraftRevisionId;
        }
        else
        {
            Result<DocumentTreeRevision> current = await trees
                .GetCurrentRevisionAsync(request.DocumentId, request.PageId, token).ConfigureAwait(false);
            if (current.IsFailure)
            {
                return Result<PageContentSnapshot>.Failure(current.ErrorCode!, current.ErrorMessage!);
            }

            revision = request.RevisionId ?? current.Value.TreeRevisionId;
            if (revision != current.Value.TreeRevisionId)
            {
                if (!request.AllowHistory)
                {
                    Invalidate(request.PageId);
                    return Result<PageContentSnapshot>.Failure(PageEditConcurrencyErrors.StaleDraft,
                        "The current page revision changed while content was requested.");
                }

                Result<IReadOnlyList<DocumentTreeRevision>> history =
                    await trees.ListRevisionsAsync(request.DocumentId, request.PageId, token).ConfigureAwait(false);
                if (history.IsFailure)
                {
                    return Result<PageContentSnapshot>.Failure(history.ErrorCode!, history.ErrorMessage!);
                }

                if (!history.Value.Any(row => row.TreeRevisionId == revision))
                {
                    return Result<PageContentSnapshot>.Failure(AppErrorCodes.NotFound, "Page revision was not found.");
                }
            }
        }

        Result<IReadOnlyList<DocumentBox>> boxes = await trees.ListBoxesAsync(revision, token).ConfigureAwait(false);
        if (boxes.IsFailure)
        {
            return Result<PageContentSnapshot>.Failure(boxes.ErrorCode!, boxes.ErrorMessage!);
        }

        Result<CompiledMarkdown> compiled =
            await markdown.CompilePageMarkdownAsync(revision, false, token).ConfigureAwait(false);
        if (compiled.IsFailure)
        {
            return Result<PageContentSnapshot>.Failure(compiled.ErrorCode!, compiled.ErrorMessage!);
        }

        if (edit is not null)
        {
            overlaps.Invalidate(request.PageId);
        }

        Result<IReadOnlyList<DocumentBoxOverlap>> warnings = await overlaps.GetOrCreateAsync(revision, request.PageId,
            DocumentBoxOverlapDetector.PolicyBasis,
            _ => Task.FromResult(boxes), token).ConfigureAwait(false);
        if (warnings.IsFailure)
        {
            return Result<PageContentSnapshot>.Failure(warnings.ErrorCode!, warnings.ErrorMessage!);
        }

        // Draft ids are stable while native OCR can replace the rows. Never publish mixed-version derived state.
        if (edit is not null)
        {
            Result<IReadOnlyList<DocumentBox>>
                after = await trees.ListBoxesAsync(revision, token).ConfigureAwait(false);
            if (after.IsFailure)
            {
                return Result<PageContentSnapshot>.Failure(after.ErrorCode!, after.ErrorMessage!);
            }

            if (!after.Value.SequenceEqual(boxes.Value))
            {
                Invalidate(request.PageId);
                return Result<PageContentSnapshot>.Failure(PageEditConcurrencyErrors.StaleDraft,
                    "Page draft changed while content was being read.");
            }

            edit.Expected = boxes.Value;
        }

        if (edit is null && !request.AllowHistory)
        {
            Result<DocumentTreeRevision> after = await trees
                .GetCurrentRevisionAsync(request.DocumentId, request.PageId, token).ConfigureAwait(false);
            if (after.IsFailure)
            {
                return Result<PageContentSnapshot>.Failure(after.ErrorCode!, after.ErrorMessage!);
            }

            if (after.Value.TreeRevisionId != revision)
            {
                Invalidate(request.PageId);
                return Result<PageContentSnapshot>.Failure(PageEditConcurrencyErrors.StaleDraft,
                    "The current page revision changed while content was being read.");
            }
        }

        CompiledMarkdown parsed = compiled.Value.Document is null
            ? compiled.Value with { Document = markdownEngine.Parse(compiled.Value.Markdown) }
            : compiled.Value;
        return Result<PageContentSnapshot>.Success(new PageContentSnapshot(request, revision,
            Interlocked.Increment(ref page.Stamp), boxes.Value, parsed, warnings.Value));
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

    private Task<Result<PageEditStart>> BeginPageEditCoreAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId? expectedRevision, CancellationToken cancellationToken)
    {
        return _execution.RunAsync(async () =>
        {
            PageState page = Page(documentId, pageId);
            await page.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            EditState? admitted = null;
            bool adopted = false;
            try
            {
                if (expectedRevision is not null)
                {
                    Result lifecycle =
                        await ValidateSourceOwnerAsync(documentId, cancellationToken).ConfigureAwait(false);
                    if (lifecycle.IsFailure)
                    {
                        return Result<PageEditStart>.Failure(lifecycle.ErrorCode!, lifecycle.ErrorMessage!);
                    }
                }

                Result<PageEditSession> begun = expectedRevision is { } revision
                    ? await trees.BeginPageEditAtRevisionAsync(documentId, pageId, revision, cancellationToken)
                        .ConfigureAwait(false)
                    : await trees.BeginPageEditAsync(documentId, pageId, cancellationToken).ConfigureAwait(false);
                if (begun.IsFailure)
                {
                    return Result<PageEditStart>.Failure(begun.ErrorCode!, begun.ErrorMessage!);
                }

                lock (_state)
                {
                    _edits[begun.Value.SessionId] = admitted = new EditState(begun.Value, page);
                }

                Result<PageContentSnapshot> baseline =
                    await ReadCoreAsync(
                        new PageContentRead(documentId, pageId, begun.Value.DraftRevisionId, begun.Value.SessionId),
                        page, cancellationToken).ConfigureAwait(false);
                if (baseline.IsFailure)
                {
                    return Result<PageEditStart>.Failure(baseline.ErrorCode!, baseline.ErrorMessage!);
                }

                lock (_state)
                {
                    adopted = !_stopping;
                }

                if (!adopted)
                {
                    return Result<PageEditStart>.Failure(SessionErrorCodes.Unavailable,
                        "The Library session is closing or closed.");
                }

                return Result<PageEditStart>.Success(new PageEditStart(begun.Value, baseline.Value));
            }
            finally
            {
                try
                {
                    if (!adopted && admitted is not null)
                    {
                        Result cleaned = await DiscardCoreAsync(admitted).ConfigureAwait(false);
                        if (cleaned.IsFailure)
                        {
                            throw new InvalidOperationException(
                                $"Orphan page edit cleanup failed: {cleaned.ErrorMessage}");
                        }
                    }
                }
                finally
                {
                    page.Gate.Release();
                }
            }
        }, cancellationToken);
    }

    public Task<Result<DocumentTreeRevision>> GetCurrentRevisionAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => trees.GetCurrentRevisionAsync(documentId, pageId, cancellationToken),
            cancellationToken);
    }

    public Task<Result<IReadOnlyList<DocumentTreeRevision>>> ListRevisionsAsync(DocumentInstanceId documentId,
        PageId pageId, CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => trees.ListRevisionsAsync(documentId, pageId, cancellationToken),
            cancellationToken);
    }

    public void Invalidate(PageId pageId)
    {
        overlaps.Invalidate(pageId);
        lock (_state)
        {
            foreach (KeyValuePair<(DocumentInstanceId, PageId), PageState> pair in _pages)
            {
                if (pair.Key.Item2 == pageId)
                {
                    Interlocked.Increment(ref pair.Value.Stamp);
                }
            }
        }
    }

    private Task<Result<T>> MutateAsync<T>(PageEditSessionId sessionId, Func<Task<Result<T>>> mutate,
        CancellationToken token, bool commit = false)
    {
        return _execution.RunAsync(async () =>
        {
            EditState? edit;
            lock (_state)
            {
                _edits.TryGetValue(sessionId, out edit);
            }

            if (edit is null)
            {
                return Result<T>.Failure(AppErrorCodes.NotFound, "Page edit session was not found.");
            }

            await edit.Page.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (edit.Ended)
                {
                    return Result<T>.Failure(PageEditConcurrencyErrors.EndedSession, "Page edit session has ended.");
                }

                using IPageEditExpectationLease expected = expectations.ExpectDraft(edit.Session, edit.Expected);
                Result<T> result = await mutate().ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    edit.Adopted = true;
                    if (expected.WrittenBoxes is { } written)
                    {
                        edit.Expected = written;
                    }

                    if (commit)
                    {
                        edit.Ended = true;
                    }

                    Invalidate(edit.Session.PageId);
                }
                else if (result.ErrorCode == PageEditConcurrencyErrors.StaleDraft)
                {
                    // A native writer won. Invalidate responses based on the now-known old snapshot as well.
                    Invalidate(edit.Session.PageId);
                }

                return result;
            }
            finally
            {
                edit.Page.Gate.Release();
            }
        }, token);
    }

    private async Task<Result> MutateAsync(PageEditSessionId sessionId, Func<Task<Result>> mutate,
        CancellationToken token)
    {
        Result<bool> result = await MutateAsync(sessionId, async () =>
        {
            Result applied = await mutate().ConfigureAwait(false);
            return applied.IsSuccess
                ? Result<bool>.Success(true)
                : Result<bool>.Failure(applied.ErrorCode!, applied.ErrorMessage!, applied.Conflicts);
        }, token).ConfigureAwait(false);
        return result.IsSuccess
            ? Result.Success()
            : Result.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts);
    }

    public Task<Result<DocumentTreeRevision>> CommitPageEditAsync(PageEditSessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => trees.CommitPageEditAsync(sessionId, cancellationToken), cancellationToken,
            true);
    }

    public async Task<Result> DiscardPageEditAsync(PageEditSessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        EditState? edit;
        lock (_state)
        {
            _edits.TryGetValue(sessionId, out edit);
        }

        if (edit is null)
        {
            return Result.Failure(AppErrorCodes.NotFound, "Page edit session was not found.");
        }

        await edit.Page.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await DiscardCoreAsync(edit).ConfigureAwait(false);
        }
        finally
        {
            edit.Page.Gate.Release();
        }
    }

    private async Task<Result> DiscardCoreAsync(EditState edit)
    {
        if (edit.Ended)
        {
            return edit.Discarded
                ? Result.Success()
                : Result.Failure(PageEditConcurrencyErrors.EndedSession, "Page edit session has ended.");
        }

        // Cleanup can be requested by a stale/closing UI after ordinary admission stopped; it still owns its worker boundary.
        Result discarded = await Task
            .Run(() => trees.DiscardPageEditAsync(edit.Session.SessionId, CancellationToken.None))
            .ConfigureAwait(false);
        if (discarded.IsSuccess)
        {
            edit.Ended = true;
            edit.Discarded = true;
            Invalidate(edit.Session.PageId);
        }

        return discarded;
    }

    public Task<Result<DocumentTreeRevision>> RevertToRevisionAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId targetRevisionId, CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            PageState page = Page(documentId, pageId);
            await page.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Result<DocumentTreeRevision> result = await trees
                    .RevertToRevisionAsync(documentId, pageId, targetRevisionId, cancellationToken)
                    .ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    Invalidate(pageId);
                }

                return result;
            }
            finally
            {
                page.Gate.Release();
            }
        }, cancellationToken);
    }

    public Task StopAsync(bool preserveManualDrafts = false)
    {
        lock (_state)
        {
            if (_stop is not null)
            {
                return _stop;
            }

            _stopping = true;
            _preserveOnStop = preserveManualDrafts;
            return _stop = Task.Run(StopCoreAsync);
        }
    }

    private async Task StopCoreAsync()
    {
        await _execution.StopAdmissionAndDrainAsync().ConfigureAwait(false);
        EditState[] edits;
        lock (_state)
        {
            edits = _edits.Values.ToArray();
        }

        foreach (EditState edit in edits)
        {
            await edit.Page.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_preserveOnStop && edit.RemoteDetached)
                {
                    edit.Ended = false;
                    edit.RemoteDetached = false;
                }

                if (_preserveOnStop && edit.Adopted && !edit.Ended)
                {
                    // App shutdown seals the owner, NOT the durable working rows. Switch/orphan cleanup still discards.
                    edit.Ended = true;
                    Invalidate(edit.Session.PageId);
                    continue;
                }

                Result discarded = await DiscardCoreAsync(edit).ConfigureAwait(false);
                if (discarded.IsFailure && !edit.Ended)
                {
                    throw new InvalidOperationException(discarded.ErrorMessage);
                }
            }
            finally
            {
                edit.Page.Gate.Release();
            }
        }
    }
}
