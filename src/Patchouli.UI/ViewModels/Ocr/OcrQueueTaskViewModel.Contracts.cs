using Patchouli.Core.Ids;
using Patchouli.Ocr;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class OcrQueueTaskViewModel
{
    // Compatibility at the existing row presenter only: reuse its EXACT formatting/status derivation.
    // The page consumes Core-only DTOs; no copied state machine or status renderer.
    public OcrQueueTaskViewModel(QueueTaskData task, string title, OcrQueueViewModel queueViewModel,
        QueueProgressData? pageProgress, QueueStageData? stage, DateTimeOffset? finishedAt, DateTimeOffset now,
        QueueOutcomeData? outcome = null, IReadOnlyDictionary<PageId, string>? pageLabels = null)
        : this(ToNativeTask(task), title, queueViewModel, Native(pageProgress), Native(stage), finishedAt, now,
            Native(outcome), pageLabels)
    {
    }

    public void Update(QueueTaskData task, string title, QueueProgressData? pageProgress, QueueStageData? stage,
        DateTimeOffset? finishedAt, DateTimeOffset now, QueueOutcomeData? outcome = null)
    {
        Update(ToNativeTask(task), title, Native(pageProgress), Native(stage), finishedAt, now, Native(outcome));
    }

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

    private static OcrQueueProgress? Native(QueueProgressData? progress)
    {
        return progress is null
            ? null
            : new OcrQueueProgress(progress.Succeeded, progress.Failed, progress.Processing, progress.Total);
    }

    private static OcrQueueOutcome? Native(QueueOutcomeData? outcome)
    {
        return outcome is null
            ? null
            : new OcrQueueOutcome(outcome.RecognitionState, outcome.Committed, outcome.CommittedPageCount,
                outcome.IndexState);
    }

    private static OcrTaskProgressReport? Native(QueueStageData? stage)
    {
        return stage is null
            ? null
            : new OcrTaskProgressReport(stage.TaskId, stage.Stage, stage.Fraction, stage.Detail, stage.Attempt);
    }
}
