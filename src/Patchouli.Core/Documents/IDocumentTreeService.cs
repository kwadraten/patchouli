using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Core.Documents;

/// <summary>
/// Working-copy and immutable revision service for document page box trees.
/// All mutations observe the in-place commit rule: a working revision is promoted to
/// committed current by updating status, is_current and committed_at in the same row;
/// the <see cref="DocumentTreeRevisionId"/> and all <see cref="DocumentBoxId"/> values remain
/// stable across promotion. History is append-only; revert creates a new commit rather than
/// moving the current pointer backward.
/// </summary>
public interface IDocumentTreeService
{
    Task<Result> ValidateStoredTreesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new working revision for <paramref name="pageId"/> populated with
    /// <paramref name="boxes"/>. Used by OCR import and by any other bulk creation path.
    /// The revision is not yet current and does not feed search, evidence or MCP reads
    /// until it is committed with <see cref="CommitWorkingRevisionAsync"/>.
    /// </summary>
    Task<Result<DocumentTreeRevision>> BeginWorkingRevisionAsync(
        DocumentInstanceId documentInstanceId,
        PageId pageId,
        IReadOnlyList<DocumentBoxSeed> boxes,
        string source,
        DocumentTreeRevisionId? parentTreeRevisionId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates the boxes of <paramref name="workingRevisionId"/> and promotes it in place
    /// to the current committed revision for its page. If <paramref name="commitId"/> is
    /// provided, the revision is also linked into that document commit via
    /// <c>document_commit_pages</c>. The working revision's <see cref="DocumentTreeRevisionId"/>
    /// becomes a committed revision id and remains valid in versioned URIs.
    /// </summary>
    Task<Result<DocumentTreeRevision>> CommitWorkingRevisionAsync(
        DocumentTreeRevisionId workingRevisionId,
        DocumentCommitId? commitId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new document-wide commit row for <paramref name="documentInstanceId"/>.
    /// The commit's parent is the latest existing document commit for the document, or null
    /// for the first commit. Pages are linked to this commit by passing the returned
    /// <see cref="DocumentCommitId"/> into <see cref="CommitWorkingRevisionAsync"/> as each
    /// page revision is committed. This is the simplest correct shape: create the commit first,
    /// then link page revisions as they are promoted.
    /// </summary>
    Task<Result<DocumentCommit>> CreateDocumentCommitAsync(
        DocumentInstanceId documentInstanceId,
        string source,
        string? message = null,
        CancellationToken cancellationToken = default);

    Task<Result<PageEditSession>> BeginPageEditAsync(
        DocumentInstanceId documentInstanceId,
        PageId pageId,
        CancellationToken cancellationToken = default);

    Task<Result<PageEditSession>> BeginPageEditAtRevisionAsync(DocumentInstanceId documentInstanceId, PageId pageId,
        DocumentTreeRevisionId expectedRevision, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<PageEditSession>.Failure(AppErrorCodes.UnsupportedOperation,
            "Revision-guarded page edits are unavailable."));
    }

    Task<Result<PageEditSession>> GetPageEditAsync(PageEditSessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<PageEditSession>.Failure(AppErrorCodes.UnsupportedOperation,
            "Page edit lookup is not supported by this service."));
    }

    Task<Result<DocumentTreeRevision>> GetCurrentRevisionAsync(
        DocumentInstanceId documentInstanceId,
        PageId pageId,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<DocumentBox>>> ListBoxesAsync(
        DocumentTreeRevisionId treeRevisionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns every committed revision for <paramref name="pageId"/>, newest first.
    /// Working revisions and legacy status rows are excluded.
    /// </summary>
    Task<Result<IReadOnlyList<DocumentTreeRevision>>> ListRevisionsAsync(
        DocumentInstanceId documentInstanceId,
        PageId pageId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns every document-wide commit for <paramref name="documentInstanceId"/>, newest first,
    /// each with the page-to-revision mapping stored in <c>document_commit_pages</c>.
    /// </summary>
    Task<Result<IReadOnlyList<DocumentCommitDetail>>> ListDocumentCommitsAsync(
        DocumentInstanceId documentInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reverts <paramref name="pageId"/> to <paramref name="targetRevisionId"/> by creating a
    /// new working revision whose boxes are copied from the target revision, then committing it
    /// in place with <see cref="DocumentTreeRevisionSource.Revert"/>,
    /// <see cref="DocumentTreeRevision.RevertedFromTreeRevisionId"/> set to the target, and
    /// parent equal to the previous HEAD revision. Returns the newly created committed revision.
    /// </summary>
    Task<Result<DocumentTreeRevision>> RevertToRevisionAsync(
        DocumentInstanceId documentInstanceId,
        PageId pageId,
        DocumentTreeRevisionId targetRevisionId,
        CancellationToken cancellationToken = default);

    Task<Result<DocumentTreeRevision>> CommitPageEditAsync(
        PageEditSessionId sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces payloads on existing leaf boxes by creating and committing one new page revision.
    /// The current revision must match <paramref name="expectedRevision"/>; box identity and
    /// structural metadata are retained from the current revision.
    /// </summary>
    Task<Result<DocumentTreeRevision>> ReplaceBoxPayloadsAsync(
        DocumentInstanceId documentInstanceId,
        PageId pageId,
        DocumentTreeRevisionId expectedRevision,
        IReadOnlyDictionary<DocumentBoxId, DocumentBoxPayload> replacements,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentTreeRevision>.Failure(AppErrorCodes.UnsupportedOperation,
            "Committed box payload replacement is not supported by this service."));
    }

    Task<Result> DiscardPageEditAsync(
        PageEditSessionId sessionId,
        CancellationToken cancellationToken = default);
}

public interface IDocumentTreeEditor
{
    /// <summary>Replaces the captured draft atomically; rejects OCR output if the draft changed meanwhile.</summary>
    Task<Result> ApplyPageOcrAsync(PageEditSession session, IReadOnlyList<DocumentBox> expectedBoxes,
        IReadOnlyList<DocumentBox> replacementBoxes, CancellationToken cancellationToken = default);

    Task<Result<DocumentBox>> InsertLogicalPageAsync(
        PageEditSessionId sessionId,
        DocumentBoxId? insertAfterBoxId,
        Layout.NormalizedBBox bbox,
        CancellationToken cancellationToken = default);

    Task<Result<DocumentBox>> DrawAndInsertLeafAsync(
        PageEditSessionId sessionId,
        InsertLeafCommand command,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<DocumentBox>>> ReplaceWorkingBoxPayloadsAsync(PageEditSessionId sessionId,
        IReadOnlyDictionary<DocumentBoxId, DocumentBoxPayload> replacements,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<IReadOnlyList<DocumentBox>>.Failure(AppErrorCodes.UnsupportedOperation,
            "Atomic page leaf replacement is unavailable."));
    }

    Task<Result> UpdateLeafAsync(
        PageEditSessionId sessionId,
        UpdateLeafCommand command,
        CancellationToken cancellationToken = default);

    Task<Result> UpdateBBoxAsync(
        PageEditSessionId sessionId,
        DocumentBoxId boxId,
        Layout.NormalizedBBox bbox,
        CancellationToken cancellationToken = default);

    Task<Result> MoveBoxAsync(
        PageEditSessionId sessionId,
        MoveBoxCommand command,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<DocumentBox>>> SplitLeafAsync(
        PageEditSessionId sessionId,
        SplitLeafCommand command,
        CancellationToken cancellationToken = default);

    Task<Result<DocumentBox>> MergeLeavesAsync(
        PageEditSessionId sessionId,
        MergeLeavesCommand command,
        CancellationToken cancellationToken = default);

    Task<Result> SetSuppressedAsync(
        PageEditSessionId sessionId,
        DocumentBoxId boxId,
        bool suppressed,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 建立、纠正或解除一个框的接续（<c>continues_prev</c>）关系。<paramref name="sourceBoxId"/>
    /// 为 null 表示解除。源框可以位于本文档的其他物理页（跨页接续）。校验与导入共用
    /// <see cref="DocumentContinuationRules"/>：同类型正文框、自引用禁止、接续链不得成环、
    /// 源框必须属于同一文档的当前树。建立或解除关系不搬移、不清空、不复制任何框的文字。
    /// </summary>
    Task<Result> SetContinuationAsync(
        PageEditSessionId sessionId,
        DocumentBoxId boxId,
        DocumentBoxId? sourceBoxId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(AppErrorCodes.UnsupportedOperation,
            "Continuation editing is not supported by this service."));
    }

    Task<Result> DeleteBoxAsync(
        PageEditSessionId sessionId,
        DocumentBoxId boxId,
        CancellationToken cancellationToken = default);

    Task<Result> AcceptLocalOcrCandidateAsync(
        PageEditSessionId sessionId,
        DocumentBoxId boxId,
        LocalOcrCandidate candidate,
        CancellationToken cancellationToken = default);
}
