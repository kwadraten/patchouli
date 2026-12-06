using Patchouli.Core.Downloads;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Update;
using Patchouli.Host.Downloads;
using Patchouli.Infrastructure.Update;
using Patchouli.Mcp;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public static IDeviceNavigationUris DeviceNavigationUris { get; } = new NavigationUris();

    public static IDeviceUpdateDownloads CreateDeviceUpdateDownloads(HostServices? library)
    {
        return new UpdateDownloads(library?.DownloadTasks);
    }

    public static IDeviceDownloadObservation ObserveDeviceDownload(IDownloadTaskRunner queue, Guid taskId)
    {
        if (queue is not DownloadTaskService downloads)
        {
            throw new ArgumentException("Observation requires the device download queue.", nameof(queue));
        }

        return new DownloadObservation(downloads, taskId);
    }

    private sealed class DownloadObservation(DownloadTaskService queue, Guid taskId)
        : IDeviceDownloadObservation<DownloadTaskService>
    {
        public DownloadTaskService Queue { get; } = queue;
        public Guid TaskId { get; } = taskId;

        public DeviceDownloadStatus? GetStatus()
        {
            DownloadTaskStatus? status = Queue.List().FirstOrDefault(task => task.TaskId == TaskId);
            return status is null
                ? null
                : new DeviceDownloadStatus(status.TaskId, status.DisplayName,
                    status.State, status.Progress, status.CreatedAt, status.UpdatedAt, status.FinishedAt,
                    status.ErrorCode, status.ErrorMessage, status.Files, status.IsIndeterminate);
        }

        public IDisposable Subscribe(Action changed)
        {
            return new DownloadSubscription(Queue, changed);
        }
    }

    private sealed class DownloadSubscription : IDisposable
    {
        private readonly DownloadTaskService _queue;
        private readonly EventHandler _handler;

        public DownloadSubscription(DownloadTaskService queue, Action changed)
        {
            _queue = queue;
            _handler = (_, _) => changed();
            _queue.Changed += _handler;
        }

        public void Dispose()
        {
            _queue.Changed -= _handler;
        }
    }

    private sealed class UpdateDownloads(DownloadTaskService? libraryQueue) : IDeviceUpdateDownloads
    {
        public async Task<DeviceUpdateDownloadOutcome> DownloadAsync(string title, IDeviceUpdateChecks checks,
            ReleaseAssetInfo asset, Func<string, IDeviceDownloadObservation, Task<Result>, Task> showProgress)
        {
            await using DownloadTaskService? standaloneQueue = libraryQueue is null ? new DownloadTaskService() : null;
            DownloadTaskService queue = libraryQueue ?? standaloneQueue!;
            TaskCompletionSource<DeviceVerifiedUpdate> verification = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
            DownloadTaskHandle handle = queue.Start(title,
                (progress, token) => DownloadUpdateAsync(checks, asset, progress as IDownloadProgress, verification,
                    token), canRetry: false);

            Result outcome;
            try
            {
                await showProgress(title, ObserveDeviceDownload(queue, handle.TaskId), handle.Completion)
                    .ConfigureAwait(false);
            }
            finally
            {
                outcome = await handle.Completion.ConfigureAwait(false);
            }

            Result<DeviceVerifiedUpdate> download = outcome.IsSuccess && verification.Task.IsCompletedSuccessfully
                ? Result<DeviceVerifiedUpdate>.Success(await verification.Task.ConfigureAwait(false))
                : Result<DeviceVerifiedUpdate>.Failure(outcome.ErrorCode ?? DownloadTaskService.FailedErrorCode,
                    outcome.ErrorMessage ?? "下载更新失败。");
            return new DeviceUpdateDownloadOutcome(download,
                outcome.ErrorCode == DownloadTaskService.CancelledErrorCode);
        }

        public void DeleteDownload(string path)
        {
            DeviceUpdateFiles.DeleteDownload(path);
        }

        public Task<Result> LaunchInstallerAsync(string path)
        {
            return LaunchDeviceUpdateInstallerAsync(path);
        }
    }

    private static async Task<Result> DownloadUpdateAsync(IDeviceUpdateChecks checks, ReleaseAssetInfo asset,
        IDownloadProgress? progress, TaskCompletionSource<DeviceVerifiedUpdate> verification,
        CancellationToken cancellationToken)
    {
        UpdateFileProgress file = new(asset.Name, progress);
        file.ReportCurrent();
        Result<VerifiedDownload> download;
        try
        {
            download = await DownloadDeviceUpdateAsync(checks, asset, file, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            file.Finish(DownloadTaskService.CancelledState);
            throw;
        }

        if (download.IsFailure)
        {
            file.Finish(DownloadTaskService.FailedState, download.ErrorMessage);
            return Result.Failure(download.ErrorCode!, download.ErrorMessage!);
        }

        file.Finish(DownloadTaskService.SucceededState);
        verification.SetResult(new DeviceVerifiedUpdate(download.Value.FilePath, download.Value.Sha256Verified));
        return Result.Success();
    }

    private sealed class UpdateFileProgress(string name, IDownloadProgress? progress)
        : IProgress<UpdateDownloadProgress>
    {
        private DownloadFileProgress _file = new(name, DownloadTaskService.RunningState, 0, null);

        public void ReportCurrent()
        {
            progress?.ReportFile(_file);
        }

        public void Report(UpdateDownloadProgress value)
        {
            _file = _file with { DownloadedBytes = value.BytesReceived, TotalBytes = value.TotalBytes };
            ReportCurrent();
        }

        public void Finish(string state, string? message = null)
        {
            progress?.ReportFile(_file with { State = state, ErrorMessage = message });
        }
    }

    private sealed class NavigationUris : IDeviceNavigationUris
    {
        public Result<DeviceNavigationTarget> Parse(string uri)
        {
            Result<McpUriParseResult> parsed = McpResourceUris.Parse(uri);
            if (parsed.IsFailure)
            {
                return Result<DeviceNavigationTarget>.Failure(parsed.ErrorCode!, parsed.ErrorMessage!,
                    parsed.Conflicts, parsed.Details);
            }

            McpUriParseResult value = parsed.Value;
            DeviceNavigationKind? kind = value.Kind switch
            {
                McpUriKind.Item => DeviceNavigationKind.Item,
                McpUriKind.Document => DeviceNavigationKind.TextDocument,
                McpUriKind.Page or McpUriKind.Evidence or McpUriKind.TranslationPage => DeviceNavigationKind.TextPage,
                McpUriKind.Style => DeviceNavigationKind.CslStyle,
                _ => null
            };
            if (kind is null)
            {
                return Result<DeviceNavigationTarget>.Failure(AppErrorCodes.ValidationFailed,
                    "Unsupported navigation resource.");
            }

            string id = value.ItemId?.ToString() ?? value.DocumentId?.ToString() ?? value.StyleId!;
            return Result<DeviceNavigationTarget>.Success(new DeviceNavigationTarget(kind.Value, value.CanonicalUri,
                id, value.PageIndex - 1, value.TreeRevisionId, value.BoxId));
        }

        public string BuildTextPageUri(DocumentInstanceId documentId, int pageIndex,
            DocumentTreeRevisionId? revisionId, DocumentBoxId? boxId)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
            return McpResourceUris.EvidencePageUri(documentId, pageIndex + 1, revisionId, boxId);
        }
    }
}
