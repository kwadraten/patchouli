using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Documents;

public sealed record PageContentRead(
    DocumentInstanceId DocumentId,
    PageId PageId,
    DocumentTreeRevisionId? RevisionId = null,
    PageEditSessionId? EditSessionId = null,
    bool AllowHistory = false);

public sealed record PageContentSnapshot(
    PageContentRead Request,
    DocumentTreeRevisionId RevisionId,
    long Stamp,
    IReadOnlyList<DocumentBox> Boxes,
    CompiledMarkdown Markdown,
    IReadOnlyList<DocumentBoxOverlap> Overlaps);

public sealed record PageEditStart(PageEditSession Session, PageContentSnapshot Baseline);

/// <summary>One manual PAGE content/edit unit. No document-wide operations, OCR execution, rendering or native handles.</summary>
public sealed record PageSourcePutTarget(DocumentInstanceId DocumentId, PageId PageId, int PageIndex);

public interface IPageContentUseCases
{
    Task<Result<PageSourcePutTarget>> ResolveSourcePutTargetAsync(DocumentInstanceId documentId, int pageIndex,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<PageSourcePutTarget>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Source-page write resolution is unavailable."));
    }

    bool IsCurrent(PageContentSnapshot snapshot);
    bool IsSessionActive(PageEditSessionId sessionId);
    Result AdoptPageEdit(PageEditSessionId sessionId);
    Task<Result<PageContentSnapshot>> ReadAsync(PageContentRead request, CancellationToken cancellationToken = default);

    Task<Result<PageEditStart>> BeginPageEditAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default);

    Task<Result<PageEditStart>> BeginPageEditAtRevisionAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId expectedRevision, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<PageEditStart>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Revision-guarded page edits are unavailable."));
    }

    Task<Result> ReplaceSourceBoxesAsync(PageEditSessionId sessionId, IReadOnlyList<PageBoxContent> boxes,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Atomic source-box replacement is unavailable."));
    }

    /// <summary>Discard only this owner's unchanged draft. A native winner is preserved/sealed and reported as superseded.</summary>
    Task<Result> AbandonPagePutAsync(PageEditSessionId sessionId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Conditional page-put cleanup is unavailable."));
    }

    Task<Result<DocumentTreeRevision>> GetCurrentRevisionAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<DocumentTreeRevision>>> ListRevisionsAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default);

    Task<Result<DocumentTreeRevision>> CommitPageEditAsync(PageEditSessionId sessionId,
        CancellationToken cancellationToken = default);

    Task<Result> DiscardPageEditAsync(PageEditSessionId sessionId, CancellationToken cancellationToken = default);

    Task<Result<DocumentTreeRevision>> RevertToRevisionAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId targetRevisionId, CancellationToken cancellationToken = default);

    void Invalidate(PageId pageId);

    Task<Result<DocumentBox>> InsertLogicalPageAsync(PageEditSessionId sessionId, DocumentBoxId? insertAfterBoxId,
        NormalizedBBox bbox, CancellationToken cancellationToken = default);

    Task<Result<DocumentBox>> DrawAndInsertLeafAsync(PageEditSessionId sessionId, InsertLeafCommand command,
        CancellationToken cancellationToken = default);

    Task<Result> UpdateLeafAsync(PageEditSessionId sessionId, UpdateLeafCommand command,
        CancellationToken cancellationToken = default);

    Task<Result> UpdateBBoxAsync(PageEditSessionId sessionId, DocumentBoxId boxId, NormalizedBBox bbox,
        CancellationToken cancellationToken = default);

    Task<Result> MoveBoxAsync(PageEditSessionId sessionId, MoveBoxCommand command,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<DocumentBox>>> SplitLeafAsync(PageEditSessionId sessionId, SplitLeafCommand command,
        CancellationToken cancellationToken = default);

    Task<Result<DocumentBox>> MergeLeavesAsync(PageEditSessionId sessionId, MergeLeavesCommand command,
        CancellationToken cancellationToken = default);

    Task<Result> SetSuppressedAsync(PageEditSessionId sessionId, DocumentBoxId boxId, bool suppressed,
        CancellationToken cancellationToken = default);

    Task<Result> SetContinuationAsync(PageEditSessionId sessionId, DocumentBoxId boxId, DocumentBoxId? sourceBoxId,
        CancellationToken cancellationToken = default);

    Task<Result> DeleteBoxAsync(PageEditSessionId sessionId, DocumentBoxId boxId,
        CancellationToken cancellationToken = default);

    Task<Result> AcceptLocalOcrCandidateAsync(PageEditSessionId sessionId, DocumentBoxId boxId,
        LocalOcrCandidate candidate, CancellationToken cancellationToken = default);
}
