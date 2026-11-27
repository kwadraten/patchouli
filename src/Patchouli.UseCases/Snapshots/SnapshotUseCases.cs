using Patchouli.Core.Results;

namespace Patchouli.UseCases.Snapshots;

public enum SnapshotOperationState
{
    NotConfigured,
    Ready,
    Validating,
    Publishing,
    Published,
    Exporting,
    CheckingIncoming,
    InspectingBranch,
    AwaitingContentConflicts,
    Applying,
    Applied,
    Cancelled,
    Failed
}

public sealed record SnapshotLocalStatus(
    string? LastPublishedSnapshotId,
    string? LastAppliedSnapshotId,
    string? LastSeenRemoteSnapshotId,
    string? LineageSnapshotId,
    SnapshotOperationState OperationState,
    string? LastError,
    DateTimeOffset UpdatedAt);

public sealed record SnapshotPageStatus(
    SnapshotOperationState State,
    string? LibraryId,
    string? SyncRootId,
    bool IsSyncRootAvailable,
    string? RemoteSnapshotId,
    SnapshotLocalStatus LocalState,
    IReadOnlyList<string> Warnings);

public sealed record SnapshotPublished(string SnapshotId, long LogicalGeneration, string? Warning);

/// <summary>Library operations against the device-owned configured binding. No root/package/staging paths or import-plan handles cross this contract.</summary>
public interface ILibrarySnapshotUseCases
{
    Task<Result<SnapshotPageStatus>> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<Result<SnapshotPublished>> PublishAsync(CancellationToken cancellationToken = default);
}

public sealed class UnavailableLibrarySnapshots : ILibrarySnapshotUseCases
{
    public static UnavailableLibrarySnapshots Instance { get; } = new();

    public Task<Result<SnapshotPageStatus>> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<SnapshotPageStatus>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Snapshot operations are not delivered by this session."));
    }

    public Task<Result<SnapshotPublished>> PublishAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<SnapshotPublished>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Snapshot operations are not delivered by this session."));
    }
}
