using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Ocr;
using Patchouli.UI.Diagnostics;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class LibraryShellViewModel
{
    public void ApplyOcrQueueRunningState(QueueTaskData task)
    {
        ApplyOcrQueueRunningState(task.DocumentInstanceId);
    }

    // Compatibility for the library row state test that still passes a native task.
    internal void ApplyOcrQueueRunningState(OcrQueueTask task)
    {
        ApplyOcrQueueRunningState(task.DocumentInstanceId);
    }

    private void ApplyOcrQueueRunningState(DocumentInstanceId documentId)
    {
        LibraryItemViewModel? item = Items.FirstOrDefault(candidate =>
            string.Equals(candidate.DocumentInstanceId, documentId.ToString(),
                StringComparison.Ordinal));
        if (item is null)
        {
            return;
        }

        item.ApplyPrimaryDocumentOcrIndexState(
            PrimaryDocumentOcrIndexState.Resolve(true, "running", null, false, false));
        Raise(nameof(InspectorStatus));
    }

    public void ApplyOcrQueueTerminalState(QueueTaskData task)
    {
        if (!Items.Any(candidate =>
                string.Equals(candidate.DocumentInstanceId, task.DocumentInstanceId.ToString(),
                    StringComparison.Ordinal)))
        {
            return;
        }

        ApplyDocumentChangeSetAsync([task.DocumentInstanceId])
            .Observe("library-shell-ocr", "refresh-terminal-ocr-state");
    }
}
