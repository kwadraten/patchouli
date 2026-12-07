using System.Reactive.Linq;
using Patchouli.Core.Bibliography.MetadataLookup;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Downloads;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using Patchouli.Host.Composition;
using Patchouli.Host.Downloads;
using Patchouli.UI.Services;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class OcrQueueViewModel
{
    private DownloadTaskService? _subscribedDownloads;
    private DownloadTaskService? _downloadService;

    /// <summary>Explicitly blocked NON-OCR/device lanes, still on the current path; never a Library/peer contract.</summary>
    public interface IDeviceQueueContext
    {
        DownloadTaskService? DownloadTasks { get; }
        IReadOnlyList<DownloadTaskStatus> ListDownloads();
        ITranslationRunService TranslationRuns { get; }
        IMetadataRunService MetadataRuns { get; }
        ILibraryItemQueryService LibraryItems { get; }
        IPageService Pages { get; }
    }

    public interface IQueuePageOwner
    {
        IHostActivityTracker ActivityTracker { get; }
        IDialogService Dialogs { get; }
        int LibraryGeneration { get; }
        bool HasOpenRuntimeDatabase { get; }
        Task<IDeviceQueueContext> ServicesAsync();
        bool IsCurrentLibraryContext(IDeviceQueueContext context, int generation);
        bool IsCurrentLibraryContext(ILibraryUseCases useCases, int generation);
        void Report(string message);
        void ReportError(string message);
        string? DocumentTitle(string documentId);
        string? ItemTitle(string itemId);
        void ApplyOcrQueueTerminalState(QueueTaskData task);
        void ApplyOcrQueueRunningState(QueueTaskData task);
        Task ApplyDocumentChangeSetAsync(IReadOnlyList<DocumentInstanceId> documentIds);
    }

    internal sealed record DownloadQueueRowData(
        Guid TaskId,
        string DisplayName,
        string State,
        double Progress,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? FinishedAt,
        string? ErrorCode,
        string? ErrorMessage,
        Guid? RetryTaskId,
        IReadOnlyList<DownloadFileProgress> Files,
        bool IsIndeterminate,
        bool CanRetry)
    {
        internal static DownloadQueueRowData FromStatus(DownloadTaskStatus status)
        {
            return new DownloadQueueRowData(status.TaskId, status.DisplayName, status.State, status.Progress,
                status.CreatedAt, status.UpdatedAt, status.FinishedAt, status.ErrorCode, status.ErrorMessage,
                status.RetryTaskId, status.Files, status.IsIndeterminate, status.CanRetry);
        }
    }

    public async Task ShowDownloadDetailsAsync(OcrQueueTaskViewModel row)
    {
        if (!row.IsDownload || _downloadService is null ||
            !Guid.TryParse(row.TaskId, out Guid taskId))
        {
            return;
        }

        await new DownloadOperationRunner(_owner.Dialogs)
            .ShowAsync(row.DocumentTitle, _downloadService, taskId);
    }

    internal void UpdateDownloads(IReadOnlyList<DownloadTaskStatus> tasks, DownloadTaskService? service)
    {
        ApplyDownloads(tasks.Select(DownloadQueueRowData.FromStatus).ToArray(), service);
    }

    private static IReadOnlyList<DownloadQueueRowData> ReadDownloads(IDeviceQueueContext services)
    {
        return services.ListDownloads().Select(DownloadQueueRowData.FromStatus).ToArray();
    }

    private void ApplyDownloads(IReadOnlyList<DownloadQueueRowData> tasks, IDeviceQueueContext services)
    {
        ApplyDownloads(tasks, services.DownloadTasks);
    }

    private void ApplyDownloads(IReadOnlyList<DownloadQueueRowData> tasks, DownloadTaskService? service)
    {
        if (_isDetached || _queueDisposed)
        {
            return;
        }

        if (_downloadService is not null && !ReferenceEquals(_downloadService, service))
        {
            _downloads.Clear();
            _retryingDownloads.Clear();
        }

        _downloadService = service;
        if (service is null)
        {
            _downloads.Clear();
            ApplyTaskFilter();
            return;
        }

        HashSet<Guid> incoming = tasks.Select(task => task.TaskId).ToHashSet();
        foreach (Guid id in _downloads.Keys.Where(id => !incoming.Contains(id)).ToArray())
        {
            _downloads.Remove(id);
        }

        foreach (DownloadQueueRowData task in tasks)
        {
            if (!_downloads.TryGetValue(task.TaskId, out OcrQueueTaskViewModel? row))
            {
                int generation = _owner.LibraryGeneration;
                row = new OcrQueueTaskViewModel(task,
                    () => CancelDownloadAsync(task.TaskId, generation, service),
                    () => RetryDownloadAsync(task.TaskId, generation, service));
                _downloads.Add(task.TaskId, row);
            }

            row.UpdateDownload(task);
        }

        ApplyTaskFilter();
    }

    private bool IsCurrentDownload(Guid taskId, int generation, DownloadTaskService service)
    {
        return !_isDetached && !_queueDisposed && _owner.LibraryGeneration == generation &&
               ReferenceEquals(_downloadService, service) && _downloads.ContainsKey(taskId);
    }

    private async Task CancelDownloadAsync(Guid taskId, int generation, DownloadTaskService service)
    {
        if (!IsCurrentDownload(taskId, generation, service))
        {
            return;
        }

        Result result = await Task.Run(() => service.Cancel(taskId));
        if (!IsCurrentDownload(taskId, generation, service))
        {
            return;
        }

        if (result.IsFailure)
        {
            _owner.ReportError($"取消下载失败：{result.ErrorMessage}");
        }

        await RefreshAfterControlAsync();
    }

    private async Task RetryDownloadAsync(Guid taskId, int generation, DownloadTaskService service)
    {
        if (!IsCurrentDownload(taskId, generation, service) || !_downloads[taskId].CanRetry ||
            !_retryingDownloads.Add(taskId))
        {
            return;
        }

        try
        {
            Result<DownloadTaskHandle> result = await Task.Run(() => service.Retry(taskId));
            if (!IsCurrentDownload(taskId, generation, service))
            {
                return;
            }

            if (result.IsSuccess)
            {
                _downloads[taskId].RetryStarted = true;
            }
            else
            {
                _owner.ReportError($"重试下载失败：{result.ErrorMessage}");
            }

            ApplyTaskFilter();
            await RefreshAfterControlAsync();
        }
        finally
        {
            _retryingDownloads.Remove(taskId);
        }
    }

    private Task RetryDownloadAsync(Guid taskId, int generation, IDeviceQueueContext services)
    {
        return services.DownloadTasks is { } downloads
            ? RetryDownloadAsync(taskId, generation, downloads)
            : Task.CompletedTask;
    }

    private async Task<bool> ClearFinishedDownloadsAsync(IDeviceQueueContext services, int generation)
    {
        if (services.DownloadTasks is { } downloadService)
        {
            await Task.Run(downloadService.ClearFinished);
        }

        IReadOnlyList<DownloadQueueRowData> downloads = await Task.Run(() => ReadDownloads(services));
        if (!_owner.IsCurrentLibraryContext(services, generation))
        {
            return false;
        }

        ApplyDownloads(downloads, services);
        return true;
    }

    private void SubscribeDownloads(IDeviceQueueContext services, int generation)
    {
        DownloadTaskService? downloads = services.DownloadTasks;
        if (downloads is null)
        {
            return;
        }

        if (ReferenceEquals(_subscribedDownloads, downloads))
        {
            return;
        }

        _subscribedDownloads = downloads;
        _downloadSubscription.Disposable = Observable.FromEventPattern(
                h => downloads.Changed += h,
                h => downloads.Changed -= h)
            .Subscribe(_ =>
            {
                lock (_refreshGate)
                {
                    if (_queueDisposed || _isDetached || !ReferenceEquals(_subscribedDownloads, downloads) ||
                        !_owner.IsCurrentLibraryContext(services, generation))
                    {
                        return;
                    }

                    RequestRefresh();
                }
            });
    }

    private sealed class NativeDeviceContext(HostServices services) : IDeviceQueueContext
    {
        internal HostServices Services => services;
        public DownloadTaskService? DownloadTasks => services.DownloadTasks;

        public IReadOnlyList<DownloadTaskStatus> ListDownloads()
        {
            return services.DownloadTasks.List();
        }

        public ITranslationRunService TranslationRuns => services.TranslationRuns;
        public IMetadataRunService MetadataRuns => services.MetadataRuns;
        public ILibraryItemQueryService LibraryItems => services.LibraryItems;
        public IPageService Pages => services.Pages;
    }

    private sealed class NativePageOwner(MainWindowViewModel main) : IQueuePageOwner
    {
        public IHostActivityTracker ActivityTracker => main.ActivityTracker;
        public IDialogService Dialogs => main.Dialogs;
        public int LibraryGeneration => main.LibraryGeneration;
        public bool HasOpenRuntimeDatabase => main.HasOpenRuntimeDatabase;

        public async Task<IDeviceQueueContext> ServicesAsync()
        {
            return new NativeDeviceContext(await main.ServicesAsync());
        }

        public bool IsCurrentLibraryContext(IDeviceQueueContext context, int generation)
        {
            return context is NativeDeviceContext native && main.IsCurrentLibraryContext(native.Services, generation);
        }

        public bool IsCurrentLibraryContext(ILibraryUseCases useCases, int generation)
        {
            return main.IsCurrentSnapshotUseCases(useCases, generation);
        }

        public void Report(string message)
        {
            main.Report(message);
        }

        public void ReportError(string message)
        {
            main.ReportError(message);
        }

        public string? DocumentTitle(string documentId)
        {
            return main.Shell.Items.FirstOrDefault(item => item.DocumentInstanceId == documentId)?.Title;
        }

        public string? ItemTitle(string itemId)
        {
            return main.Shell.Items.FirstOrDefault(item => item.ItemId == itemId)?.Title;
        }

        public void ApplyOcrQueueTerminalState(QueueTaskData task)
        {
            main.Shell.ApplyOcrQueueTerminalState(task);
        }

        public void ApplyOcrQueueRunningState(QueueTaskData task)
        {
            main.Shell.ApplyOcrQueueRunningState(task);
        }

        public Task ApplyDocumentChangeSetAsync(IReadOnlyList<DocumentInstanceId> documentIds)
        {
            return main.Shell.ApplyDocumentChangeSetAsync(documentIds);
        }
    }
}
