using Patchouli.Core.Ids;
using Patchouli.Host.Downloads;
using Patchouli.Ocr;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class OcrQueueTaskViewModel
{
    // Legacy callers can still pass native rows. Formatting and commands use the queue DTOs.
    public OcrQueueTaskViewModel(OcrQueueTask task, string title, OcrQueueViewModel queueViewModel,
        OcrQueueProgress? pageProgress, OcrTaskProgressReport? stage, DateTimeOffset? finishedAt, DateTimeOffset now,
        OcrQueueOutcome? outcome = null, IReadOnlyDictionary<PageId, string>? pageLabels = null)
        : this(ToTaskData(task), title, queueViewModel, ToProgressData(pageProgress), ToStageData(stage), finishedAt,
            now, ToOutcomeData(outcome), pageLabels)
    {
    }

    public void Update(OcrQueueTask task, string title, OcrQueueProgress? pageProgress, OcrTaskProgressReport? stage,
        DateTimeOffset? finishedAt, DateTimeOffset now, OcrQueueOutcome? outcome = null)
    {
        Update(ToTaskData(task), title, ToProgressData(pageProgress), ToStageData(stage), finishedAt, now,
            ToOutcomeData(outcome));
    }

    public OcrQueueTaskViewModel(DownloadTaskStatus status, Func<Task> cancel, Func<Task> retry)
        : this(OcrQueueViewModel.DownloadQueueRowData.FromStatus(status), cancel, retry)
    {
    }

    public void UpdateDownload(DownloadTaskStatus status)
    {
        UpdateDownload(OcrQueueViewModel.DownloadQueueRowData.FromStatus(status));
    }

    // LibraryShellViewModel still applies notifications through its native task overloads.
    internal static OcrQueueTask ToNativeTask(QueueTaskData task)
    {
        return new OcrQueueTask(task.TaskId, task.LibraryId, task.DocumentInstanceId, task.PresetId, task.PageIds,
            task.TaskKind, task.EngineId, task.AdapterKind, task.ProviderId, task.Priority, task.CreatedAt,
            task.UpdatedAt, task.State, task.AttemptCount,
            task.MaxAttempts, task.RetryOfTaskId, task.LastErrorCode, task.LastErrorMessage, task.ScheduledAfter,
            task.RunId, task.CompletedPageCount,
            task.FailedPageCount, task.RegionBBox, task.CommitOnCompletion, task.PresetVersionId, task.Source,
            task.RotationDegrees);
    }

    private static QueueTaskData ToTaskData(OcrQueueTask task)
    {
        return new QueueTaskData(task.TaskId, task.LibraryId, task.DocumentInstanceId, task.PresetId, task.PageIds,
            task.TaskKind, task.EngineId, task.AdapterKind, task.ProviderId, task.Priority, task.CreatedAt,
            task.UpdatedAt, task.State, task.AttemptCount, task.MaxAttempts, task.RetryOfTaskId, task.LastErrorCode,
            task.LastErrorMessage, task.ScheduledAfter, task.RunId, task.CompletedPageCount, task.FailedPageCount,
            task.RegionBBox, task.CommitOnCompletion, task.PresetVersionId, task.Source, task.RotationDegrees);
    }

    private static QueueProgressData? ToProgressData(OcrQueueProgress? progress)
    {
        return progress is null
            ? null
            : new QueueProgressData(progress.Succeeded, progress.Failed, progress.Processing, progress.Total);
    }

    private static QueueOutcomeData? ToOutcomeData(OcrQueueOutcome? outcome)
    {
        return outcome is null
            ? null
            : new QueueOutcomeData(outcome.RecognitionState, outcome.Committed, outcome.CommittedPageCount,
                outcome.IndexState);
    }

    private static QueueStageData? ToStageData(OcrTaskProgressReport? stage)
    {
        return stage is null
            ? null
            : new QueueStageData(stage.TaskId, stage.Stage, stage.Fraction, stage.Detail, stage.Attempt);
    }
}
