using Patchouli.Core.Conflicts;
using Patchouli.Core.Operations;
using Patchouli.Core.Results;
using Patchouli.UseCases.Snapshots;

namespace Patchouli.UI.Services;

/// <summary>
/// Connects the shared conflict dialog to the snapshot use cases and keeps the current review for confirmation.
/// </summary>
public sealed class SnapshotContentConflictActionExecutor : IConflictActionExecutor
{
    private readonly ISnapshotUseCases _snapshots;

    public SnapshotContentConflictActionExecutor(
        ISnapshotUseCases snapshots,
        SnapshotIncomingReview review,
        string conflictCode)
    {
        _snapshots = snapshots;
        Review = review;
        ConflictCode = conflictCode;
    }

    public string ConflictCode { get; }
    public SnapshotIncomingReview Review { get; private set; }

    public async Task<Result<ConflictExecutionResult>> ExecuteAsync(
        ConflictDescriptor conflict,
        ConflictActionSelection selection,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conflict.ConflictId))
        {
            return Result<ConflictExecutionResult>.Failure(
                "conflict_not_actionable",
                "The snapshot conflict has no stable plan identifier.",
                [conflict]);
        }

        Result<SnapshotIncomingReview> updated = await _snapshots.ResolveContentConflictAsync(
            Review.ReviewId,
            conflict.ConflictId,
            selection,
            cancellationToken);
        if (updated.IsFailure)
        {
            return Result<ConflictExecutionResult>.Failure(updated.ErrorCode!, updated.ErrorMessage!,
                updated.Conflicts, updated.Details);
        }

        ConflictDescriptor? resolved = updated.Value.Conflicts.SingleOrDefault(candidate =>
            string.Equals(candidate.ConflictId, conflict.ConflictId, StringComparison.Ordinal));
        if (resolved is null)
        {
            return Result<ConflictExecutionResult>.Failure(
                "conflict_not_found",
                "The resolved conflict was not present in the updated snapshot plan.",
                [conflict]);
        }

        Review = updated.Value;
        return Result<ConflictExecutionResult>.Success(new ConflictExecutionResult(resolved));
    }
}
