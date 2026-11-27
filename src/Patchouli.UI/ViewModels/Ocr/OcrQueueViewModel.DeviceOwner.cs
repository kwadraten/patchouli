using Patchouli.Core.Bibliography.MetadataLookup;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Translation;
using Patchouli.Host.Composition;
using Patchouli.Host.Downloads;
using Patchouli.UI.Services;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class OcrQueueViewModel
{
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
