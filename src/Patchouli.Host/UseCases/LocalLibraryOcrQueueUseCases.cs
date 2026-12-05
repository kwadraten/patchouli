using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Host.UseCases;

internal sealed class LocalLibraryOcrQueueUseCases : ILibraryOcrQueueUseCases
{
    private readonly IOcrQueueScheduler _queue;
    private readonly Func<CancellationToken, Task<Result<IOcrQueueRowService>>> _rows;
    private readonly HostServices? _services;
    private readonly LocalUseCaseExecution _execution = new();

    internal LocalLibraryOcrQueueUseCases(HostServices services)
        : this(((QueuedOcrRunCoordinator)services.Ocr).Queue, services.GetOcrQueueRowsAsync)
    {
        _services = services;
    }

    internal LocalLibraryOcrQueueUseCases(IOcrQueueScheduler queue,
        Func<CancellationToken, Task<Result<IOcrQueueRowService>>> rows)
    {
        _queue = queue;
        _rows = rows;
        _queue.Changed += OnChanged;
    }

    public event EventHandler<QueueChangedData>? Changed;

    private void OnChanged(object? sender, OcrQueueChangedEventArgs e)
    {
        Changed?.Invoke(this, new QueueChangedData(e.Task is null ? null : Map(e.Task), e.ChangeKind));
    }

    internal async Task StopAdmissionAsync()
    {
        _queue.Changed -= OnChanged;
        await _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<QueueReadData>> ReadAsync(CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            // Existing scheduler PURE status projection and existing SELECT-only row service; never start/enqueue/cancel on a read.
            Result<OcrQueueStatus> status = await _queue.GetQueueStatusAsync(cancellationToken);
            Result<IOcrQueueRowService> rowService = await _rows(cancellationToken);
            Result<IReadOnlyList<OcrQueueRow>> rows = rowService.IsSuccess
                ? await rowService.Value.ListRowsAsync(true, cancellationToken)
                : Result<IReadOnlyList<OcrQueueRow>>.Failure(rowService.ErrorCode!, rowService.ErrorMessage!);
            Dictionary<OcrQueueTaskId, QueueStageData> stages = new();
            Dictionary<OcrQueueTaskId, DateTimeOffset> finished = new();
            if (rows.IsSuccess)
            {
                foreach (OcrQueueTaskId id in rows.Value.Select(row => row.TaskId).Distinct())
                {
                    if (_queue.GetTaskProgress(id) is { } stage)
                    {
                        stages[id] = new QueueStageData(stage.TaskId, stage.Stage, stage.Fraction, stage.Detail,
                            stage.Attempt);
                    }

                    if (_queue.GetTaskFinishedAt(id) is { } at)
                    {
                        finished[id] = at;
                    }
                }
            }

            return Result<QueueReadData>.Success(new QueueReadData(status.IsSuccess ? Map(status.Value) : null,
                status.ErrorMessage,
                rows.IsSuccess ? rows.Value.Select(Map).ToArray() : null,
                status.IsFailure ? status.ErrorMessage : rows.ErrorMessage, stages, finished));
        }, cancellationToken);
    }

    public Task<Result<IReadOnlyList<QueueTaskData>>> ListTasksAsync(CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<IReadOnlyList<OcrQueueTask>> result =
                await _queue.ListTasksAsync(new OcrQueueTaskFilter(), cancellationToken);
            return result.IsSuccess
                ? Result<IReadOnlyList<QueueTaskData>>.Success(result.Value.Select(Map).ToArray())
                : Result<IReadOnlyList<QueueTaskData>>.Failure(result.ErrorCode!, result.ErrorMessage!,
                    result.Conflicts, result.Details);
        }, cancellationToken);
    }

    private Task<Result<QueueTaskData>> TaskCommand(Func<Task<Result<OcrQueueTask>>> command, CancellationToken token)
    {
        return _execution.RunAsync(async () =>
        {
            Result<OcrQueueTask> result = await command();
            return result.IsSuccess
                ? Result<QueueTaskData>.Success(Map(result.Value))
                : Result<QueueTaskData>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts,
                    result.Details);
        }, token);
    }

    public Task<Result<QueueTaskData>> EnqueueTestPagesAsync(DocumentInstanceId documentId, OcrPresetId presetId,
        IReadOnlyList<PageId> pageIds, string priority, CancellationToken cancellationToken = default)
    {
        return TaskCommand(
            () => _queue.EnqueueTestPagesAsync(documentId, presetId, pageIds, priority, cancellationToken),
            cancellationToken);
    }

    public Task<Result<DocumentOcrEnqueueResult>> EnqueueDocumentOcrAsync(DocumentOcrEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => EnqueueDocumentCoreAsync(request, cancellationToken), cancellationToken);
    }

    private async Task<Result<DocumentOcrEnqueueResult>> EnqueueDocumentCoreAsync(DocumentOcrEnqueueRequest request,
        CancellationToken token)
    {
        if (request is null || request.DocumentId.Value == Guid.Empty ||
            (request.PresetId is { } requestedPreset && requestedPreset.Value == Guid.Empty))
        {
            return Result<DocumentOcrEnqueueResult>.Failure(AppErrorCodes.InvalidArgument,
                "A document ID and a valid explicit OCR preset ID, if supplied, are required.");
        }

        string? priority = request.Priority switch
        {
            DocumentOcrPriority.UserStartedDocument => OcrQueuePriority.UserStartedDocument,
            DocumentOcrPriority.BatchCollection => OcrQueuePriority.BatchCollection,
            _ => null
        };
        DocumentOcrPageRange? range = request.PageRange;
        if (priority is null || (range is not null &&
                                 (range.FirstPageIndex < 0 || range.LastPageIndex < range.FirstPageIndex)))
        {
            return Result<DocumentOcrEnqueueResult>.Failure(AppErrorCodes.InvalidArgument,
                "The document OCR priority or physical page range is invalid.");
        }

        if (_services is not { } services)
        {
            return await UnavailableOcrQueue.Instance.EnqueueDocumentOcrAsync(request, token);
        }

        Result<IReadOnlyList<Page>> pages = await services.Pages.ListPagesAsync(request.DocumentId, token);
        if (pages.IsFailure)
        {
            return Result<DocumentOcrEnqueueResult>.Failure(pages.ErrorCode!, pages.ErrorMessage!, pages.Conflicts,
                pages.Details);
        }

        PageId[] pageIds = pages.Value.Where(page => range is null ||
                                                     (page.PageIndex >= range.FirstPageIndex &&
                                                      page.PageIndex <= range.LastPageIndex))
            .Select(page => page.PageId).ToArray();
        if (pageIds.Length == 0 || (range is not null &&
                                    pageIds.Length != (long)range.LastPageIndex - range.FirstPageIndex + 1))
        {
            return Result<DocumentOcrEnqueueResult>.Failure(AppErrorCodes.ValidationFailed,
                range is null ? "Document instance has no pages to OCR." : "The physical page range is unavailable.");
        }

        OcrPresetId presetId;
        if (request.PresetId is { } explicitId)
        {
            Result<OcrPreset> selected = await services.OcrPresets.ResolveSelectionAsync(explicitId, token);
            if (selected.IsFailure)
            {
                return Result<DocumentOcrEnqueueResult>.Failure(selected.ErrorCode!, selected.ErrorMessage!,
                    selected.Conflicts, selected.Details);
            }

            presetId = selected.Value.PresetId;
        }
        else
        {
            Result<OcrPresetId> selected = await services.OcrSelections.ResolveForScopeAsync(OcrScope.Document,
                ct => services.OcrDefaults.EnsurePresetAsync(services.OcrEngineSettings.EngineFor(OcrScope.Document),
                    ct),
                token);
            if (selected.IsFailure)
            {
                return Result<DocumentOcrEnqueueResult>.Failure(selected.ErrorCode!, selected.ErrorMessage!,
                    selected.Conflicts, selected.Details);
            }

            presetId = selected.Value;
        }

        Result<OcrPresetVersion> version = await services.OcrPresets.GetCurrentVersionAsync(presetId, token);
        if (version.IsFailure)
        {
            return Result<DocumentOcrEnqueueResult>.Failure(version.ErrorCode!, version.ErrorMessage!,
                version.Conflicts, version.Details);
        }

        string adapterKind = services.OcrDefaults.QueueRoutingFor(version.Value.EngineId).AdapterKind;
        // Submission also starts the Library scheduler. Its lifetime belongs to the Host after acceptance.
        // The coordinator derives the provider from the frozen version and the Host's runtime catalog.
        token.ThrowIfCancellationRequested();
        Result<OcrQueueTask> queued = await services.Ocr.QueueDocumentOcrAsync(request.DocumentId, presetId, pageIds,
            version.Value.EngineId, adapterKind, null, priority, CancellationToken.None);
        return queued.IsSuccess
            ? Result<DocumentOcrEnqueueResult>.Success(new DocumentOcrEnqueueResult(queued.Value.TaskId,
                queued.Value.DocumentInstanceId, queued.Value.PresetId, queued.Value.PageIds.Count))
            : Result<DocumentOcrEnqueueResult>.Failure(queued.ErrorCode!, queued.ErrorMessage!, queued.Conflicts,
                queued.Details);
    }

    public Task<Result<QueueTaskData>> RetryTaskAsync(OcrQueueTaskId taskId,
        CancellationToken cancellationToken = default)
    {
        return TaskCommand(() => _queue.RetryTaskAsync(taskId, cancellationToken), cancellationToken);
    }

    private async Task<Result> Command(Func<Task<Result>> command, CancellationToken token)
    {
        Result<bool> result = await _execution.RunAsync(async () =>
        {
            Result outcome = await command();
            return outcome.IsSuccess
                ? Result<bool>.Success(true)
                : Result<bool>.Failure(outcome.ErrorCode!, outcome.ErrorMessage!, outcome.Conflicts, outcome.Details);
        }, token);
        return result.IsSuccess
            ? Result.Success()
            : Result.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts, result.Details);
    }

    public Task<Result> StartAsync(CancellationToken cancellationToken = default)
    {
        return Command(async () =>
        {
            await _queue.StartAsync(cancellationToken);
            return Result.Success();
        }, cancellationToken);
    }

    public Task<Result> StopAsync(CancellationToken cancellationToken = default)
    {
        return Command(async () =>
        {
            await _queue.StopAsync(cancellationToken);
            return Result.Success();
        }, cancellationToken);
    }

    public Task<Result> PauseAsync(string scope, string? target = null, CancellationToken cancellationToken = default)
    {
        return Command(() => _queue.PauseAsync(scope, target, cancellationToken), cancellationToken);
    }

    public Task<Result> ResumeAsync(string scope, string? target = null, CancellationToken cancellationToken = default)
    {
        return Command(() => _queue.ResumeAsync(scope, target, cancellationToken), cancellationToken);
    }

    public Task<Result> CancelTaskAsync(OcrQueueTaskId taskId, CancellationToken cancellationToken = default)
    {
        return Command(() => _queue.CancelTaskAsync(taskId, cancellationToken), cancellationToken);
    }

    public Task<Result> ClearFinishedAsync(CancellationToken cancellationToken = default)
    {
        return Command(() =>
        {
            _queue.ClearFinishedTasks();
            return Task.FromResult(Result.Success());
        }, cancellationToken);
    }

    internal static QueueTaskData Map(OcrQueueTask task)
    {
        return new QueueTaskData(task.TaskId, task.LibraryId, task.DocumentInstanceId, task.PresetId, task.PageIds,
            task.TaskKind,
            task.EngineId, task.AdapterKind, task.ProviderId,
            task.Priority, task.CreatedAt, task.UpdatedAt, task.State, task.AttemptCount, task.MaxAttempts,
            task.RetryOfTaskId, task.LastErrorCode, task.LastErrorMessage,
            task.ScheduledAfter, task.RunId, task.CompletedPageCount, task.FailedPageCount, task.RegionBBox,
            task.CommitOnCompletion, task.PresetVersionId, task.Source, task.RotationDegrees);
    }

    internal static QueueRowData Map(OcrQueueRow row)
    {
        return new QueueRowData(row.TaskId, row.ItemTitle, row.TaskKind, row.State, row.Priority, row.EngineId,
            row.PageCount,
            row.LastErrorCode, Map(row.Task),
            row.PageProgress is { } progress
                ? new QueueProgressData(progress.Succeeded, progress.Failed, progress.Processing, progress.Total)
                : null,
            row.Outcome is { } outcome
                ? new QueueOutcomeData(outcome.RecognitionState, outcome.Committed, outcome.CommittedPageCount,
                    outcome.IndexState)
                : null);
    }

    internal static QueueStatusData Map(OcrQueueStatus status)
    {
        return new QueueStatusData(status.IsRunning, status.Queued, status.Running, status.Succeeded, status.Failed,
            status.Cancelled,
            status.Blocked, status.PausedScopes);
    }
}
