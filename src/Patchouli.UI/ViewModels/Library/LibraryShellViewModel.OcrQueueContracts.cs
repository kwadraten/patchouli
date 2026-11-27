using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class LibraryShellViewModel
{
    public void ApplyOcrQueueRunningState(QueueTaskData task)
    {
        ApplyOcrQueueRunningState(OcrQueueTaskViewModel.ToNativeTask(task));
    }

    public void ApplyOcrQueueTerminalState(QueueTaskData task)
    {
        ApplyOcrQueueTerminalState(OcrQueueTaskViewModel.ToNativeTask(task));
    }
}
