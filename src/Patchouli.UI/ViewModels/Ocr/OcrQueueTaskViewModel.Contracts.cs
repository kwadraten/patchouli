using Patchouli.Host.Downloads;
using Patchouli.Ocr;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class OcrQueueTaskViewModel
{
    // Compatibility for tests that still construct a row from a native queue task.
    internal OcrQueueTaskViewModel(OcrQueueTask task, string title, OcrQueueViewModel queueViewModel,
        QueueProgressData? pageProgress, OcrTaskProgressReport? stage, DateTimeOffset? finishedAt, DateTimeOffset now)
        : this(ToTaskData(task), title, queueViewModel, pageProgress,
            stage is null
                ? null
                : new QueueStageData(stage.TaskId, stage.Stage, stage.Fraction, stage.Detail,
                    stage.Attempt),
            finishedAt, now)
    {
    }

    internal void Update(OcrQueueTask task, string title, QueueProgressData? pageProgress, QueueStageData? stage,
        DateTimeOffset? finishedAt, DateTimeOffset now)
    {
        Update(ToTaskData(task), title, pageProgress, stage, finishedAt, now);
    }

    public OcrQueueTaskViewModel(DownloadTaskStatus status, Func<Task> cancel, Func<Task> retry)
        : this(OcrQueueViewModel.DownloadQueueRowData.FromStatus(status), cancel, retry)
    {
    }

    public void UpdateDownload(DownloadTaskStatus status)
    {
        UpdateDownload(OcrQueueViewModel.DownloadQueueRowData.FromStatus(status));
    }

    private static QueueTaskData ToTaskData(OcrQueueTask task)
    {
        return new QueueTaskData(task.TaskId, task.LibraryId, task.DocumentInstanceId, task.PresetId, task.PageIds,
            task.TaskKind, task.EngineId, task.AdapterKind, task.ProviderId, task.Priority, task.CreatedAt,
            task.UpdatedAt, task.State, task.AttemptCount, task.MaxAttempts, task.RetryOfTaskId, task.LastErrorCode,
            task.LastErrorMessage, task.ScheduledAfter, task.RunId, task.CompletedPageCount, task.FailedPageCount,
            task.RegionBBox, task.CommitOnCompletion, task.PresetVersionId, task.Source, task.RotationDegrees);
    }
}
