using Patchouli.Core.Downloads;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Update;

namespace Patchouli.UI.Device;

public sealed record DeviceDownloadStatus(
    Guid TaskId,
    string DisplayName,
    string State,
    double Progress,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FinishedAt,
    string? ErrorCode,
    string? ErrorMessage,
    IReadOnlyList<DownloadFileProgress> Files,
    bool IsIndeterminate);

/// <summary>Observes one admitted download. Disposing a subscription leaves the worker running.</summary>
public interface IDeviceDownloadObservation
{
    Guid TaskId { get; }
    DeviceDownloadStatus? GetStatus();
    IDisposable Subscribe(Action changed);
}

/// <summary>Gives the legacy download dialog access to the same queue for its cancel command.</summary>
public interface IDeviceDownloadObservation<out TQueue> : IDeviceDownloadObservation
{
    TQueue Queue { get; }
}

public sealed record DeviceVerifiedUpdate(string FilePath, bool Sha256Verified);

public sealed record DeviceUpdateDownloadOutcome(Result<DeviceVerifiedUpdate> Download, bool IsCancelled);

public interface IDeviceUpdateDownloads
{
    Task<DeviceUpdateDownloadOutcome> DownloadAsync(string title, IDeviceUpdateChecks checks, ReleaseAssetInfo asset,
        Func<string, IDeviceDownloadObservation, Task<Result>, Task> showProgress);

    void DeleteDownload(string path);
    Task<Result> LaunchInstallerAsync(string path);
}

public enum DeviceNavigationKind
{
    Item,
    TextDocument,
    TextPage,
    CslStyle
}

public sealed record DeviceNavigationTarget(
    DeviceNavigationKind Kind,
    string CanonicalUri,
    string ResourceId,
    int? PageIndex,
    DocumentTreeRevisionId? RevisionId,
    DocumentBoxId? BoxId);

/// <summary>Resolves device navigation addresses without opening a library. Page indexes are zero-based.</summary>
public interface IDeviceNavigationUris
{
    Result<DeviceNavigationTarget> Parse(string uri);

    string BuildTextPageUri(DocumentInstanceId documentId, int pageIndex,
        DocumentTreeRevisionId? revisionId = null, DocumentBoxId? boxId = null);
}
