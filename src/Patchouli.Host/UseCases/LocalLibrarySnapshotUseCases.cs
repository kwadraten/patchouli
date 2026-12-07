using Patchouli.Core.Operations;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.UseCases.Snapshots;

namespace Patchouli.Host.UseCases;

internal sealed class LocalLibrarySnapshotUseCases(ISnapshotSyncCoordinator snapshots) : ISnapshotUseCases
{
    private readonly LocalUseCaseExecution _execution = new();
    private readonly SemaphoreSlim _reviewGate = new(1, 1);
    private IncomingReview? _incoming;

    private sealed record IncomingReview(SnapshotIncomingReview Summary, SnapshotContentResolutionPlan Plan);

    internal async Task StopAsync()
    {
        await _execution.StopAdmissionAndDrainAsync();
        _incoming = null;
    }

    public Task<Result<SnapshotPageStatus>> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<SnapshotSyncStatus> result = await snapshots.GetStatusAsync(cancellationToken);
            if (result.IsFailure)
            {
                return Result<SnapshotPageStatus>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts,
                    result.Details);
            }

            SnapshotSyncStatus status = result.Value;
            return Result<SnapshotPageStatus>.Success(new SnapshotPageStatus((SnapshotOperationState)status.State,
                status.LibraryId,
                status.SyncRootId, status.IsSyncRootAvailable,
                status.RemoteCurrent?.SnapshotId, ProjectLocalStatus(status.LocalState), status.Warnings));
        }, cancellationToken);
    }

    public Task<Result<SnapshotPublished>> PublishAsync(CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<SnapshotPublishResult> result = await snapshots.PublishAsync(cancellationToken);
            return result.IsSuccess
                ? Result<SnapshotPublished>.Success(new SnapshotPublished(result.Value.SnapshotId,
                    result.Value.LogicalGeneration,
                    result.Value.Warning))
                : Result<SnapshotPublished>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts,
                    result.Details);
        }, cancellationToken);
    }

    public Task<Result<SnapshotExported>> ExportAsync(string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<SnapshotExportResult> result =
                await snapshots.ExportAsync(new SnapshotExportRequest(destinationDirectory), cancellationToken);
            return result.IsSuccess
                ? Result<SnapshotExported>.Success(new SnapshotExported(result.Value.SnapshotId, result.Value.Warning))
                : Result<SnapshotExported>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts,
                    result.Details);
        }, cancellationToken);
    }

    public Task<Result<SnapshotIncomingReview>> InspectCurrentAsync(CancellationToken cancellationToken = default)
    {
        return InspectIncomingAsync(SnapshotIncomingRequest.CurrentSyncRoot, cancellationToken);
    }

    public Task<Result<SnapshotIncomingReview>> InspectPackageAsync(string manifestPath,
        CancellationToken cancellationToken = default)
    {
        return InspectIncomingAsync(new SnapshotIncomingRequest(SnapshotIncomingSource.ExportPackage, manifestPath),
            cancellationToken);
    }

    private Task<Result<SnapshotIncomingReview>> InspectIncomingAsync(SnapshotIncomingRequest request,
        CancellationToken cancellationToken)
    {
        return RunReviewOperationAsync(async () =>
        {
            Result<SnapshotIncomingPlan> result = await snapshots.InspectIncomingAsync(request, cancellationToken);
            if (result.IsFailure)
            {
                _incoming = null;
                return Result<SnapshotIncomingReview>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts,
                    result.Details);
            }

            SnapshotIncomingPlan incoming = result.Value;
            SnapshotIncomingReview review = new(Guid.NewGuid(), incoming.Items.Count, incoming.Documents.Count,
                incoming.Conflicts.ToArray(), incoming.Warnings.ToArray());
            _incoming = new IncomingReview(review, incoming.ContentPlan);
            return Result<SnapshotIncomingReview>.Success(review);
        }, cancellationToken);
    }

    public Task<Result<SnapshotIncomingReview>> ResolveContentConflictAsync(Guid reviewId, string conflictId,
        ConflictActionSelection selection, CancellationToken cancellationToken = default)
    {
        return WithReviewAsync(reviewId, async incoming =>
        {
            Result<SnapshotContentResolutionPlan> result =
                await snapshots.ResolveContentConflictAsync(incoming.Plan, conflictId, selection, cancellationToken);
            if (result.IsFailure)
            {
                return Result<SnapshotIncomingReview>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts,
                    result.Details);
            }

            SnapshotIncomingReview review = incoming.Summary with
            {
                ReviewId = Guid.NewGuid(),
                Conflicts = result.Value.BranchImportPlan.Conflicts.ToArray()
            };
            _incoming = new IncomingReview(review, result.Value);
            return Result<SnapshotIncomingReview>.Success(review);
        }, cancellationToken);
    }

    public Task<Result<SnapshotLocalStatus>> ApplyAsync(Guid reviewId, bool isExplicitlyConfirmed,
        CancellationToken cancellationToken = default)
    {
        return WithReviewAsync(reviewId, async incoming =>
        {
            Result<SnapshotApplyResult> result = await snapshots.ApplyAsync(
                incoming.Plan with { IsExplicitlyConfirmed = isExplicitlyConfirmed }, cancellationToken);
            if (result.IsFailure)
            {
                return Result<SnapshotLocalStatus>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts,
                    result.Details);
            }

            _incoming = null;
            return Result<SnapshotLocalStatus>.Success(ProjectLocalStatus(result.Value.LocalState));
        }, cancellationToken);
    }

    public async Task<Result> DiscardIncomingAsync(Guid reviewId, CancellationToken cancellationToken = default)
    {
        Result<bool> result = await WithReviewAsync(reviewId, async incoming =>
        {
            Result discarded = await snapshots.DiscardIncomingAsync(incoming.Plan, cancellationToken);
            if (discarded.IsFailure)
            {
                return Result<bool>.Failure(discarded.ErrorCode!, discarded.ErrorMessage!, discarded.Conflicts,
                    discarded.Details);
            }

            _incoming = null;
            return Result<bool>.Success(true);
        }, cancellationToken);

        return result.IsSuccess
            ? Result.Success()
            : Result.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts, result.Details);
    }

    public Task<Result<string>> KeepIncomingAsSeparateLibraryCopyAsync(Guid reviewId, string destinationPath,
        CancellationToken cancellationToken = default)
    {
        return WithReviewAsync(reviewId, async incoming =>
        {
            Result<string> result = await snapshots.KeepIncomingAsSeparateLibraryCopyAsync(incoming.Plan,
                destinationPath, cancellationToken);
            if (result.IsSuccess)
            {
                _incoming = null;
            }

            return result;
        }, cancellationToken);
    }

    private Task<Result<T>> WithReviewAsync<T>(Guid reviewId, Func<IncomingReview, Task<Result<T>>> operation,
        CancellationToken cancellationToken)
    {
        return RunReviewOperationAsync(
            () => _incoming is { } incoming && incoming.Summary.ReviewId == reviewId
                ? operation(incoming)
                : Task.FromResult(Result<T>.Failure("snapshot_plan_superseded",
                    "The snapshot review is no longer current. Inspect the snapshot again.")),
            cancellationToken);
    }

    private Task<Result<T>> RunReviewOperationAsync<T>(Func<Task<Result<T>>> operation,
        CancellationToken cancellationToken)
    {
        return _execution.RunAsync(async () =>
        {
            await _reviewGate.WaitAsync(cancellationToken);
            try
            {
                return await operation();
            }
            finally
            {
                _reviewGate.Release();
            }
        }, cancellationToken);
    }

    private static SnapshotLocalStatus ProjectLocalStatus(SnapshotSyncLocalState local)
    {
        return new SnapshotLocalStatus(local.LastPublishedSnapshotId, local.LastAppliedSnapshotId,
            local.LastSeenRemoteSnapshotId, local.LineageSnapshotId, (SnapshotOperationState)local.OperationState,
            local.LastError, local.UpdatedAt);
    }
}
