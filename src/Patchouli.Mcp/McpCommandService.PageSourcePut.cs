using System.Text;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases.Documents;

namespace Patchouli.Mcp;

public sealed partial class McpCommandService
{
    private static bool IsSourcePagePutUri(string uri)
    {
        Result<McpUriParseResult> parsed = McpResourceUris.Parse(uri);
        return parsed.IsSuccess && !parsed.Value.IsLegacy && parsed.Value.Kind == McpUriKind.Page;
    }

    private async Task<Result<PageId>> ResolvePagePutAsync(McpUriParseResult target, CancellationToken token)
    {
        DocumentInstanceId documentId = target.DocumentId!.Value;
        int pageIndex = target.PageIndex!.Value;
        if (target.Kind == McpUriKind.Page && _pageContent is not null)
        {
            Result<PageSourcePutTarget> resolved =
                await _pageContent.ResolveSourcePutTargetAsync(documentId, pageIndex, token);
            return resolved.IsSuccess
                ? Result<PageId>.Success(resolved.Value.PageId)
                : Result<PageId>.Failure(resolved.ErrorCode!, resolved.ErrorMessage!);
        }

        Result<McpDocumentOutlineResponse> outline = await _read.GetDocumentOutlineAsync(documentId, token);
        if (outline.IsFailure)
        {
            return Result<PageId>.Failure(outline.ErrorCode!, outline.ErrorMessage!);
        }

        McpDocumentPageRef? page = outline.Value.Pages.FirstOrDefault(row => row.PageIndex + 1 == pageIndex);
        if (page is null)
        {
            return Result<PageId>.Failure(AppErrorCodes.NotFound,
                $"Page '{pageIndex}' does not exist in document '{documentId}'.");
        }

        if (target.Kind == McpUriKind.Page && _legacyItems is not null && outline.Value.ItemId is { } itemId)
        {
            Result lifecycle = await ItemWriteLifecycleGuard.ValidateAsync(_items, itemId, token);
            if (lifecycle.IsFailure)
            {
                return Result<PageId>.Failure(lifecycle.ErrorCode!, lifecycle.ErrorMessage!);
            }
        }

        return Result<PageId>.Success(page.PageId);
    }

    private async Task<Result<McpPutResponse>> PutDeliveredSourceAsync(McpPutRequest request,
        DocumentInstanceId documentId, PageId pageId, CancellationToken token)
    {
        if (request.Boxes is null)
        {
            return Result<McpPutResponse>.Failure(AppErrorCodes.UnsupportedOperation,
                "Source XML supports box batches only.");
        }

        if (request.Boxes.Count is < 1 or > 100 || !Guid.TryParseExact(request.SourceRevision, "D", out Guid guid))
        {
            return Result<McpPutResponse>.Failure(AppErrorCodes.InvalidArgument,
                "Box writes require source_revision and translations require translation_version.");
        }

        DocumentTreeRevisionId expectedRevision = new(guid);
        Result<DocumentTreeRevision> current = await _pageContent!.GetCurrentRevisionAsync(documentId, pageId, token);
        if (current.IsFailure)
        {
            return Result<McpPutResponse>.Failure(current.ErrorCode!, current.ErrorMessage!);
        }

        if (current.Value.TreeRevisionId != expectedRevision)
        {
            return Result<McpPutResponse>.Failure(AppErrorCodes.Conflict,
                "The source page changed; fetch it again before writing.");
        }

        Result<PageEditStart> begun =
            await _pageContent.BeginPageEditAtRevisionAsync(documentId, pageId, expectedRevision, token);
        if (begun.IsFailure)
        {
            return Result<McpPutResponse>.Failure(
                begun.ErrorCode is AppErrorCodes.InvalidState or PageEditConcurrencyErrors.StaleDraft
                    ? PageEditConcurrencyErrors.StaleDraft
                    : begun.ErrorCode!,
                begun.ErrorCode is AppErrorCodes.InvalidState or PageEditConcurrencyErrors.StaleDraft
                    ? "page_edit_stale_draft: The page has an active or preserved edit session; it was left untouched."
                    : begun.ErrorMessage!);
        }

        PageEditSessionId id = begun.Value.Session.SessionId;
        Result<McpPutResponse> outcome;
        bool committed = false;
        try
        {
            Result applied = await _pageContent.ReplaceSourceBoxesAsync(id,
                request.Boxes.Select(box => new PageBoxContent(box.BoxId, box.Content)).ToArray(), token);
            if (applied.IsFailure)
            {
                outcome = Result<McpPutResponse>.Failure(applied.ErrorCode!, applied.ErrorMessage!, applied.Conflicts,
                    applied.Details);
            }
            else
            {
                Result<DocumentTreeRevision> commit = await _pageContent.CommitPageEditAsync(id, token);
                committed = commit.IsSuccess;
                outcome = commit.IsFailure
                    ? Result<McpPutResponse>.Failure(commit.ErrorCode!, commit.ErrorMessage!, commit.Conflicts,
                        commit.Details)
                    : Result<McpPutResponse>.Success(new McpPutResponse(McpResourceUris.Normalize(request.Uri),
                        "text_page", true,
                        request.Boxes.Sum(box => Encoding.UTF8.GetByteCount(box.Content)),
                        SourceRevision: commit.Value.TreeRevisionId.ToString(),
                        ModifiedBoxIds: request.Boxes.Select(box => Guid.Parse(box.BoxId).ToString("D")).ToArray()));
            }
        }
        catch
        {
            await _pageContent.AbandonPagePutAsync(id, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (!committed)
        {
            Result cleanup = await _pageContent.AbandonPagePutAsync(id, CancellationToken.None).ConfigureAwait(false);
            if (cleanup.IsFailure)
            {
                outcome = Result<McpPutResponse>.Failure(cleanup.ErrorCode!, cleanup.ErrorMessage!, cleanup.Conflicts,
                    cleanup.Details);
            }
        }

        return outcome;
    }
}
