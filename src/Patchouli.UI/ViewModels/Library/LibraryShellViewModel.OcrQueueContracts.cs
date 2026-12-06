using Patchouli.Core.Library;
using Patchouli.UI.Diagnostics;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class LibraryShellViewModel
{
    public void ApplyOcrQueueRunningState(QueueTaskData task)
    {
        LibraryItemViewModel? item = Items.FirstOrDefault(candidate =>
            string.Equals(candidate.DocumentInstanceId, task.DocumentInstanceId.ToString(),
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
