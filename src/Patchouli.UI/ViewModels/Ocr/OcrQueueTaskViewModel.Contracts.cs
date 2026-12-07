using Patchouli.Host.Downloads;

namespace Patchouli.UI.ViewModels;

public sealed partial class OcrQueueTaskViewModel
{
    public OcrQueueTaskViewModel(DownloadTaskStatus status, Func<Task> cancel, Func<Task> retry)
        : this(OcrQueueViewModel.DownloadQueueRowData.FromStatus(status), cancel, retry)
    {
    }

    public void UpdateDownload(DownloadTaskStatus status)
    {
        UpdateDownload(OcrQueueViewModel.DownloadQueueRowData.FromStatus(status));
    }
}
