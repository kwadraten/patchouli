using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;

namespace Patchouli.Host.UseCases;

internal sealed partial class LocalPageContentUseCases
{
    public Task<Result<DocumentBox>> InsertLogicalPageAsync(PageEditSessionId sessionId,
        DocumentBoxId? insertAfterBoxId, NormalizedBBox bbox, CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId,
            () => Editor.InsertLogicalPageAsync(sessionId, insertAfterBoxId, bbox, cancellationToken),
            cancellationToken);
    }

    public Task<Result<DocumentBox>> DrawAndInsertLeafAsync(PageEditSessionId sessionId, InsertLeafCommand command,
        CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => Editor.DrawAndInsertLeafAsync(sessionId, command, cancellationToken),
            cancellationToken);
    }

    public Task<Result> UpdateLeafAsync(PageEditSessionId sessionId, UpdateLeafCommand command,
        CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => Editor.UpdateLeafAsync(sessionId, command, cancellationToken),
            cancellationToken);
    }

    public Task<Result> UpdateBBoxAsync(PageEditSessionId sessionId, DocumentBoxId boxId, NormalizedBBox bbox,
        CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => Editor.UpdateBBoxAsync(sessionId, boxId, bbox, cancellationToken),
            cancellationToken);
    }

    public Task<Result> MoveBoxAsync(PageEditSessionId sessionId, MoveBoxCommand command,
        CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => Editor.MoveBoxAsync(sessionId, command, cancellationToken),
            cancellationToken);
    }

    public Task<Result<IReadOnlyList<DocumentBox>>> SplitLeafAsync(PageEditSessionId sessionId,
        SplitLeafCommand command, CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => Editor.SplitLeafAsync(sessionId, command, cancellationToken),
            cancellationToken);
    }

    public Task<Result<DocumentBox>> MergeLeavesAsync(PageEditSessionId sessionId, MergeLeavesCommand command,
        CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => Editor.MergeLeavesAsync(sessionId, command, cancellationToken),
            cancellationToken);
    }

    public Task<Result> SetSuppressedAsync(PageEditSessionId sessionId, DocumentBoxId boxId, bool suppressed,
        CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => Editor.SetSuppressedAsync(sessionId, boxId, suppressed, cancellationToken),
            cancellationToken);
    }

    public Task<Result> SetContinuationAsync(PageEditSessionId sessionId, DocumentBoxId boxId,
        DocumentBoxId? sourceBoxId, CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId,
            () => Editor.SetContinuationAsync(sessionId, boxId, sourceBoxId, cancellationToken), cancellationToken);
    }

    public Task<Result> DeleteBoxAsync(PageEditSessionId sessionId, DocumentBoxId boxId,
        CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId, () => Editor.DeleteBoxAsync(sessionId, boxId, cancellationToken),
            cancellationToken);
    }

    public Task<Result> AcceptLocalOcrCandidateAsync(PageEditSessionId sessionId, DocumentBoxId boxId,
        LocalOcrCandidate candidate, CancellationToken cancellationToken = default)
    {
        return MutateAsync(sessionId,
            () => Editor.AcceptLocalOcrCandidateAsync(sessionId, boxId, candidate, cancellationToken),
            cancellationToken);
    }
}
