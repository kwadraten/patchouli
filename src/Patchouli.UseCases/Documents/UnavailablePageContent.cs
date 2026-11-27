using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Documents;

public sealed class UnavailablePageContent : IPageContentUseCases
{
    public static UnavailablePageContent Instance { get; } = new();

    public bool IsCurrent(PageContentSnapshot snapshot)
    {
        return false;
    }

    public bool IsSessionActive(PageEditSessionId sessionId)
    {
        return false;
    }

    public Result AdoptPageEdit(PageEditSessionId sessionId)
    {
        return Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session.");
    }

    public void Invalidate(PageId pageId)
    {
    }

    public Task<Result<PageContentSnapshot>> ReadAsync(PageContentRead request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<PageContentSnapshot>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<PageEditStart>> BeginPageEditAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<PageEditStart>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<DocumentTreeRevision>> GetCurrentRevisionAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentTreeRevision>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<IReadOnlyList<DocumentTreeRevision>>> ListRevisionsAsync(DocumentInstanceId documentId,
        PageId pageId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<IReadOnlyList<DocumentTreeRevision>>.Failure(
            SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<DocumentTreeRevision>> CommitPageEditAsync(PageEditSessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentTreeRevision>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result> DiscardPageEditAsync(PageEditSessionId sessionId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<DocumentTreeRevision>> RevertToRevisionAsync(DocumentInstanceId documentId, PageId pageId,
        DocumentTreeRevisionId targetRevisionId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentTreeRevision>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<DocumentBox>> InsertLogicalPageAsync(PageEditSessionId sessionId,
        DocumentBoxId? insertAfterBoxId, NormalizedBBox bbox, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentBox>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<DocumentBox>> DrawAndInsertLeafAsync(PageEditSessionId sessionId, InsertLeafCommand command,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentBox>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result> UpdateLeafAsync(PageEditSessionId sessionId, UpdateLeafCommand command,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result> UpdateBBoxAsync(PageEditSessionId sessionId, DocumentBoxId boxId, NormalizedBBox bbox,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result> MoveBoxAsync(PageEditSessionId sessionId, MoveBoxCommand command,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<IReadOnlyList<DocumentBox>>> SplitLeafAsync(PageEditSessionId sessionId,
        SplitLeafCommand command, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<IReadOnlyList<DocumentBox>>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result<DocumentBox>> MergeLeavesAsync(PageEditSessionId sessionId, MergeLeavesCommand command,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentBox>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result> SetSuppressedAsync(PageEditSessionId sessionId, DocumentBoxId boxId, bool suppressed,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result> SetContinuationAsync(PageEditSessionId sessionId, DocumentBoxId boxId,
        DocumentBoxId? sourceBoxId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result> DeleteBoxAsync(PageEditSessionId sessionId, DocumentBoxId boxId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }

    public Task<Result> AcceptLocalOcrCandidateAsync(PageEditSessionId sessionId, DocumentBoxId boxId,
        LocalOcrCandidate candidate, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Manual page content/edit is unavailable in this Library session."));
    }
}
