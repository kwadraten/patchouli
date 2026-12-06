using Patchouli.Core.Conflicts;
using Patchouli.Core.Operations;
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

public sealed record SnapshotExported(string SnapshotId, string? Warning);

/// <summary>A device-local review. Its ID identifies one version of a plan held by the current session.</summary>
public sealed record SnapshotIncomingReview(
    Guid ReviewId,
    int ItemCount,
    int DocumentCount,
    IReadOnlyList<ConflictDescriptor> Conflicts,
    IReadOnlyList<string> Warnings);

/// <summary>Extended operations for the device-local Sync Center, including user-selected package locations.</summary>
public interface ISnapshotUseCases : ILibrarySnapshotUseCases
{
    Task<Result<SnapshotExported>> ExportAsync(string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        return UnavailableLibrarySnapshots.UnavailableAsync<SnapshotExported>();
    }

    Task<Result<SnapshotIncomingReview>> InspectCurrentAsync(CancellationToken cancellationToken = default)
    {
        return UnavailableLibrarySnapshots.UnavailableAsync<SnapshotIncomingReview>();
    }

    Task<Result<SnapshotIncomingReview>> InspectPackageAsync(string manifestPath,
        CancellationToken cancellationToken = default)
    {
        return UnavailableLibrarySnapshots.UnavailableAsync<SnapshotIncomingReview>();
    }

    Task<Result<SnapshotIncomingReview>> ResolveContentConflictAsync(Guid reviewId, string conflictId,
        ConflictActionSelection selection, CancellationToken cancellationToken = default)
    {
        return UnavailableLibrarySnapshots.UnavailableAsync<SnapshotIncomingReview>();
    }

    Task<Result<SnapshotLocalStatus>> ApplyAsync(Guid reviewId, bool isExplicitlyConfirmed,
        CancellationToken cancellationToken = default)
    {
        return UnavailableLibrarySnapshots.UnavailableAsync<SnapshotLocalStatus>();
    }

    Task<Result> DiscardIncomingAsync(Guid reviewId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            UnavailableLibrarySnapshots.Message));
    }

    Task<Result<string>> KeepIncomingAsSeparateLibraryCopyAsync(Guid reviewId, string destinationPath,
        CancellationToken cancellationToken = default)
    {
        return UnavailableLibrarySnapshots.UnavailableAsync<string>();
    }
}

public sealed class UnavailableLibrarySnapshots : ISnapshotUseCases
{
    internal const string Message = "Snapshot operations are not delivered by this session.";

    public static UnavailableLibrarySnapshots Instance { get; } = new();

    public Task<Result<SnapshotPageStatus>> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        return UnavailableAsync<SnapshotPageStatus>();
    }

    public Task<Result<SnapshotPublished>> PublishAsync(CancellationToken cancellationToken = default)
    {
        return UnavailableAsync<SnapshotPublished>();
    }

    internal static Task<Result<T>> UnavailableAsync<T>()
    {
        return Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable, Message));
    }
}
