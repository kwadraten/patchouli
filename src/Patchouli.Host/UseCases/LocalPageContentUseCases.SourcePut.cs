using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Documents;
using Patchouli.Mcp;
using Patchouli.UseCases.Documents;

namespace Patchouli.Host.UseCases;

internal sealed partial class LocalPageContentUseCases
{
    public Task<Result<Patchouli.UseCases.Documents.PageSourcePutTarget>> ResolveSourcePutTargetAsync(
        DocumentInstanceId documentId, int pageIndex, CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            if (sourceProjection is null || sourceItems is null)
            {
                return Result<Patchouli.UseCases.Documents.PageSourcePutTarget>.Failure(
                    Patchouli.UseCases.SessionErrorCodes.CapabilityUnavailable,
                    "Source-page write resolution is unavailable.");
            }

            Result<McpDocumentOutlineResponse> outline = await sourceProjection
                .GetDocumentOutlineAsync(documentId, cancellationToken)
                .ConfigureAwait(false);
            if (outline.IsFailure)
            {
                return Result<Patchouli.UseCases.Documents.PageSourcePutTarget>.Failure(outline.ErrorCode!,
                    outline.ErrorMessage!);
            }

            McpDocumentPageRef? page = outline.Value.Pages.FirstOrDefault(row => row.PageIndex + 1 == pageIndex);
            if (page is null)
            {
                return Result<Patchouli.UseCases.Documents.PageSourcePutTarget>.Failure(AppErrorCodes.NotFound,
                    $"Page '{pageIndex}' does not exist in document '{documentId}'.");
            }

            Result lifecycle = await ValidateSourceOwnerAsync(documentId, cancellationToken).ConfigureAwait(false);
            return lifecycle.IsFailure
                ? Result<Patchouli.UseCases.Documents.PageSourcePutTarget>.Failure(lifecycle.ErrorCode!,
                    lifecycle.ErrorMessage!)
                : Result<Patchouli.UseCases.Documents.PageSourcePutTarget>.Success(new PageSourcePutTarget(documentId,
                    page.PageId,
                    pageIndex));
        }, cancellationToken);
    }

    private async Task<Result> ValidateSourceOwnerAsync(DocumentInstanceId documentId, CancellationToken token)
    {
        if (sourceProjection is null || sourceItems is null)
        {
            return Result.Failure(Patchouli.UseCases.SessionErrorCodes.CapabilityUnavailable,
                "Source-page lifecycle validation is unavailable.");
        }

        Result<McpDocumentOutlineResponse> outline =
            await sourceProjection.GetDocumentOutlineAsync(documentId, token).ConfigureAwait(false);
        if (outline.IsFailure)
        {
            return Result.Failure(outline.ErrorCode!, outline.ErrorMessage!);
        }

        return outline.Value.ItemId is { } itemId
            ? await Core.Bibliography.ItemWriteLifecycleGuard.ValidateAsync(sourceItems, itemId, token)
                .ConfigureAwait(false)
            : Result.Success();
    }

    public async Task<Result> ReplaceSourceBoxesAsync(PageEditSessionId sessionId, IReadOnlyList<PageBoxContent> boxes,
        CancellationToken cancellationToken = default)
    {
        Result<IReadOnlyList<DocumentBox>> result = await MutateAsync(sessionId, async () =>
        {
            EditState edit;
            lock (_state)
            {
                edit = _edits[sessionId]; // MutateAsync already admitted/locked this owner.
            }

            Result<IReadOnlyDictionary<DocumentBoxId, DocumentBoxPayload>> decoded =
                PageBoxPayloadDecoder.Decode(edit.Expected, boxes, false);
            if (decoded.IsFailure)
            {
                return Result<IReadOnlyList<DocumentBox>>.Failure(decoded.ErrorCode!, decoded.ErrorMessage!,
                    decoded.Conflicts, decoded.Details);
            }

            return await editor.ReplaceWorkingBoxPayloadsAsync(sessionId, decoded.Value, cancellationToken)
                .ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? Result.Success()
            : Result.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts, result.Details);
    }

    public async Task<Result> AbandonPagePutAsync(PageEditSessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        Result<bool> result = await _execution.RunAsync(async () =>
        {
            EditState? edit;
            lock (_state)
            {
                _edits.TryGetValue(sessionId, out edit);
            }

            if (edit is null)
            {
                return Result<bool>.Failure(AppErrorCodes.NotFound, "Page edit session was not found.");
            }

            await edit.Page.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (edit.Ended)
                {
                    return edit.RemoteDetached ? Superseded() : Result<bool>.Success(true);
                }

                using IPageEditExpectationLease expected = expectations.ExpectDraft(edit.Session, edit.Expected);
                Result discarded = await trees.DiscardPageEditAsync(sessionId, cancellationToken).ConfigureAwait(false);
                if (discarded.ErrorCode == PageEditConcurrencyErrors.StaleDraft)
                {
                    // Native rows won the SAME Core draft. Detach only; never delete/rewrite those durable rows.
                    edit.Adopted = true;
                    edit.Ended = true;
                    edit.RemoteDetached = true;
                    Invalidate(edit.Session.PageId);
                    return Superseded();
                }

                if (discarded.IsFailure)
                {
                    return Result<bool>.Failure(discarded.ErrorCode!, discarded.ErrorMessage!, discarded.Conflicts,
                        discarded.Details);
                }

                edit.Discarded = true;
                edit.Ended = true;
                Invalidate(edit.Session.PageId);
                return Result<bool>.Success(true);
            }
            finally
            {
                edit.Page.Gate.Release();
            }
        }, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? Result.Success()
            : Result.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts, result.Details);
    }

    private static Result<bool> Superseded()
    {
        return Result<bool>.Failure(PageEditConcurrencyErrors.SupersededDraft,
            "page_edit_superseded_draft: The native writer superseded this put's draft. Its durable rows were preserved and ownership sealed; the draft was NOT abandoned.");
    }
}
