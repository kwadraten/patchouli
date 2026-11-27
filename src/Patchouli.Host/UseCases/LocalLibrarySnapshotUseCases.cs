using Patchouli.Core.Results;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.UseCases.Snapshots;

namespace Patchouli.Host.UseCases;

internal sealed class LocalLibrarySnapshotUseCases(ISnapshotSyncCoordinator snapshots) : ILibrarySnapshotUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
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
            SnapshotSyncLocalState local = status.LocalState;
            return Result<SnapshotPageStatus>.Success(new SnapshotPageStatus((SnapshotOperationState)status.State,
                status.LibraryId,
                status.SyncRootId, status.IsSyncRootAvailable,
                status.RemoteCurrent?.SnapshotId, new SnapshotLocalStatus(local.LastPublishedSnapshotId,
                    local.LastAppliedSnapshotId,
                    local.LastSeenRemoteSnapshotId, local.LineageSnapshotId,
                    (SnapshotOperationState)local.OperationState, local.LastError, local.UpdatedAt), status.Warnings));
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
}
