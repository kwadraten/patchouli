using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Host.UseCases;

internal sealed partial class LocalPageContentUseCases
{
    private sealed record RemoteDraft(EditState Edit, Guid OwnerToken, string Credential, bool Detached = false);

    private readonly Dictionary<PageState, RemoteDraft> _remoteDrafts = [];

    internal async Task<Result<PageEditStart>> BeginRemotePageEditAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId? expectedRevision, PageEditSessionId? recoverSessionId, Guid ownerToken,
        string credential, bool canRecover, CancellationToken token)
    {
        // A revision-guarded begin also serves source PUT. That caller requires a fresh draft.
        if (canRecover && (recoverSessionId is not null || expectedRevision is null))
        {
            Result<PageEditStart> recovered = await _execution.RunAsync(
                () => TryRecoverRemoteDraftAsync(documentId, pageId, expectedRevision, recoverSessionId,
                    ownerToken, credential, token), token).ConfigureAwait(false);
            if (recovered.ErrorCode != AppErrorCodes.NotFound || recoverSessionId is not null)
            {
                return recovered;
            }
        }

        Result<PageEditStart> begun = await BeginPageEditCoreAsync(documentId, pageId, expectedRevision, token)
            .ConfigureAwait(false);
        if (begun.IsSuccess)
        {
            lock (_state)
            {
                EditState edit = _edits[begun.Value.Session.SessionId];
                _remoteDrafts[edit.Page] = new RemoteDraft(edit, ownerToken, credential);
            }
        }

        return begun;
    }

    private async Task<Result<PageEditStart>> TryRecoverRemoteDraftAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId? expectedRevision, PageEditSessionId? recoverSessionId, Guid ownerToken,
        string credential, CancellationToken token)
    {
        PageState page = Page(documentId, pageId);
        await page.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RemoteDraft? draft;
            lock (_state)
            {
                _remoteDrafts.TryGetValue(page, out draft);
            }

            if (draft is null ||
                (recoverSessionId is { } id ? draft.Edit.Session.SessionId != id : draft.Credential != credential))
            {
                return Result<PageEditStart>.Failure(AppErrorCodes.NotFound, "No matching remote draft was found.");
            }

            if (!draft.Detached)
            {
                return Result<PageEditStart>.Failure(PageEditConcurrencyErrors.StaleDraft,
                    "The remote draft still has an owner.");
            }

            EditState edit = draft.Edit;
            PageEditSession session = edit.Session;
            Result<PageEditSession> stored = await trees.GetPageEditAsync(session.SessionId, token)
                .ConfigureAwait(false);
            if (stored.ErrorCode == AppErrorCodes.NotFound || (stored.IsSuccess && stored.Value != session))
            {
                return Result<PageEditStart>.Failure(PageEditConcurrencyErrors.StaleDraft,
                    "The preserved edit is no longer the working draft for this page.");
            }

            if (stored.IsFailure)
            {
                return Result<PageEditStart>.Failure(stored.ErrorCode!, stored.ErrorMessage!);
            }

            bool restored = false;
            edit.Ended = false;
            try
            {
                PageContentRead request = new(documentId, pageId, session.DraftRevisionId, session.SessionId);
                Result<PageContentSnapshot> baseline = await ReadCoreAsync(request, page, token)
                    .ConfigureAwait(false);
                if (baseline.IsFailure)
                {
                    return Result<PageEditStart>.Failure(
                        baseline.ErrorCode == AppErrorCodes.NotFound
                            ? PageEditConcurrencyErrors.StaleDraft
                            : baseline.ErrorCode!,
                        baseline.ErrorMessage!);
                }

                if (expectedRevision is { } revision)
                {
                    Result<DocumentTreeRevision> current =
                        await trees.GetCurrentRevisionAsync(documentId, pageId, token).ConfigureAwait(false);
                    if (current.IsFailure && current.ErrorCode != AppErrorCodes.NotFound)
                    {
                        return Result<PageEditStart>.Failure(current.ErrorCode!, current.ErrorMessage!);
                    }

                    if (current.IsFailure || current.Value.TreeRevisionId != revision)
                    {
                        return Result<PageEditStart>.Failure(AppErrorCodes.Conflict,
                            "The current page revision changed. Reload before recovering the draft.");
                    }
                }

                token.ThrowIfCancellationRequested();
                lock (_state)
                {
                    if (_stopping)
                    {
                        return Result<PageEditStart>.Failure(SessionErrorCodes.Unavailable,
                            "The Library session is closing or closed.");
                    }

                    _remoteDrafts[page] = new RemoteDraft(edit, ownerToken, credential);
                    edit.RemoteDetached = false;
                    restored = true;
                }

                return Result<PageEditStart>.Success(new PageEditStart(session, baseline.Value));
            }
            finally
            {
                if (!restored)
                {
                    edit.Ended = true;
                    Invalidate(pageId);
                }
            }
        }
        finally
        {
            page.Gate.Release();
        }
    }

    internal async Task<Result> EndRemoteOwnershipAsync(PageEditSessionId sessionId, Guid ownerToken,
        bool preserveAdopted)
    {
        EditState? edit;
        lock (_state)
        {
            _edits.TryGetValue(sessionId, out edit);
        }

        if (edit is null)
        {
            return Result.Success();
        }

        await edit.Page.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            RemoteDraft? draft;
            lock (_state)
            {
                _remoteDrafts.TryGetValue(edit.Page, out draft);
            }

            if (draft is null || draft.Edit != edit || draft.OwnerToken != ownerToken)
            {
                return Result.Success();
            }

            if (preserveAdopted && edit.Adopted && (!edit.Ended || edit.RemoteDetached))
            {
                edit.RemoteDetached = true;
                edit.Ended = true;
                lock (_state)
                {
                    _remoteDrafts[edit.Page] = draft with { Detached = true };
                }

                Invalidate(edit.Session.PageId);
                return Result.Success();
            }

            bool wasDetached = edit.RemoteDetached;
            if (wasDetached)
            {
                edit.Ended = false;
                edit.RemoteDetached = false;
            }

            try
            {
                Result result = edit.Ended ? Result.Success() : await DiscardCoreAsync(edit).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    lock (_state)
                    {
                        if (_remoteDrafts.TryGetValue(edit.Page, out RemoteDraft? current) && current == draft)
                        {
                            _remoteDrafts.Remove(edit.Page);
                        }
                    }
                }

                return result;
            }
            finally
            {
                if (wasDetached && !edit.Ended)
                {
                    edit.RemoteDetached = true;
                    edit.Ended = true;
                }
            }
        }
        finally
        {
            edit.Page.Gate.Release();
        }
    }
}
