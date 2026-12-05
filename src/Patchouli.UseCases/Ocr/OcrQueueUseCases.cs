using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Ocr;

public sealed record QueueTaskData(
    OcrQueueTaskId TaskId,
    LibraryId LibraryId,
    DocumentInstanceId DocumentInstanceId,
    OcrPresetId PresetId,
    IReadOnlyList<PageId> PageIds,
    string TaskKind,
    string EngineId,
    string AdapterKind,
    string? ProviderId,
    string Priority,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string State,
    int AttemptCount,
    int MaxAttempts,
    OcrQueueTaskId? RetryOfTaskId,
    string? LastErrorCode,
    string? LastErrorMessage,
    DateTimeOffset? ScheduledAfter,
    OcrRunId? RunId,
    int CompletedPageCount,
    int FailedPageCount,
    NormalizedBBox? RegionBBox,
    bool CommitOnCompletion,
    OcrPresetVersionId? PresetVersionId,
    string Source,
    int? RotationDegrees);

public sealed record QueueProgressData(int Succeeded, int Failed, int Processing, int Total);

public sealed record QueueOutcomeData(
    string? RecognitionState,
    bool Committed,
    int CommittedPageCount,
    string? IndexState);

public sealed record QueueStageData(
    OcrQueueTaskId TaskId,
    string Stage,
    double? Fraction,
    string? Detail,
    int? Attempt);

public sealed record QueueRowData(
    OcrQueueTaskId TaskId,
    string ItemTitle,
    string TaskKind,
    string State,
    string Priority,
    string EngineId,
    int PageCount,
    string? LastErrorCode,
    QueueTaskData Task,
    QueueProgressData? PageProgress,
    QueueOutcomeData? Outcome);

public sealed record QueueStatusData(
    bool IsRunning,
    int Queued,
    int Running,
    int Succeeded,
    int Failed,
    int Cancelled,
    int Blocked,
    IReadOnlyList<string> PausedScopes);

public sealed record QueueReadData(
    QueueStatusData? Status,
    string? StatusError,
    IReadOnlyList<QueueRowData>? Rows,
    string? RowsError,
    IReadOnlyDictionary<OcrQueueTaskId, QueueStageData> Stages,
    IReadOnlyDictionary<OcrQueueTaskId, DateTimeOffset> FinishedAt);

public sealed record QueueChangedData(QueueTaskData? Task, string ChangeKind);

public enum DocumentOcrPriority
{
    UserStartedDocument,
    BatchCollection
}

/// <summary>Inclusive, zero-based physical page indices in the Library document.</summary>
public sealed record DocumentOcrPageRange(int FirstPageIndex, int LastPageIndex);

/// <summary>A null preset uses the Library's document selection or its Host's implicit default.</summary>
public sealed record DocumentOcrEnqueueRequest(
    DocumentInstanceId DocumentId,
    OcrPresetId? PresetId = null,
    DocumentOcrPriority Priority = DocumentOcrPriority.UserStartedDocument,
    DocumentOcrPageRange? PageRange = null);

public sealed record DocumentOcrEnqueueResult(
    OcrQueueTaskId TaskId,
    DocumentInstanceId DocumentId,
    OcrPresetId PresetId,
    int PageCount);

/// <summary>OCR lane only. No engine/model configuration, file path, download, translation or metadata-run transport.</summary>
public interface ILibraryOcrQueueUseCases
{
    event EventHandler<QueueChangedData>? Changed;
    Task<Result<QueueReadData>> ReadAsync(CancellationToken cancellationToken = default);
    Task<Result<IReadOnlyList<QueueTaskData>>> ListTasksAsync(CancellationToken cancellationToken = default);

    Task<Result<QueueTaskData>> EnqueueTestPagesAsync(DocumentInstanceId documentId, OcrPresetId presetId,
        IReadOnlyList<PageId> pageIds, string priority, CancellationToken cancellationToken = default);

    /// <summary>Queues the whole document when <c>PageRange</c> is null.</summary>
    Task<Result<DocumentOcrEnqueueResult>> EnqueueDocumentOcrAsync(DocumentOcrEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        return UnavailableOcrQueue.Instance.EnqueueDocumentOcrAsync(request, cancellationToken);
    }

    Task<Result> StartAsync(CancellationToken cancellationToken = default);
    Task<Result> StopAsync(CancellationToken cancellationToken = default);
    Task<Result> PauseAsync(string scope, string? target = null, CancellationToken cancellationToken = default);
    Task<Result> ResumeAsync(string scope, string? target = null, CancellationToken cancellationToken = default);
    Task<Result> CancelTaskAsync(OcrQueueTaskId taskId, CancellationToken cancellationToken = default);
    Task<Result<QueueTaskData>> RetryTaskAsync(OcrQueueTaskId taskId, CancellationToken cancellationToken = default);
    Task<Result> ClearFinishedAsync(CancellationToken cancellationToken = default);
}

public sealed class UnavailableOcrQueue : ILibraryOcrQueueUseCases
{
    public static UnavailableOcrQueue Instance { get; } = new();

    public event EventHandler<QueueChangedData>? Changed
    {
        add { }
        remove { }
    }

    private static Task<Result<T>> Fail<T>()
    {
        return Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "OCR queue operations are not delivered by this session."));
    }

    private static Task<Result> Fail()
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "OCR queue operations are not delivered by this session."));
    }

    public Task<Result<QueueReadData>> ReadAsync(CancellationToken cancellationToken = default)
    {
        return Fail<QueueReadData>();
    }

    public Task<Result<IReadOnlyList<QueueTaskData>>> ListTasksAsync(CancellationToken cancellationToken = default)
    {
        return Fail<IReadOnlyList<QueueTaskData>>();
    }

    public Task<Result<QueueTaskData>> EnqueueTestPagesAsync(DocumentInstanceId documentId, OcrPresetId presetId,
        IReadOnlyList<PageId> pageIds, string priority, CancellationToken cancellationToken = default)
    {
        return Fail<QueueTaskData>();
    }

    public Task<Result<DocumentOcrEnqueueResult>> EnqueueDocumentOcrAsync(DocumentOcrEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        return Fail<DocumentOcrEnqueueResult>();
    }

    public Task<Result> StartAsync(CancellationToken cancellationToken = default)
    {
        return Fail();
    }

    public Task<Result> StopAsync(CancellationToken cancellationToken = default)
    {
        return Fail();
    }

    public Task<Result> PauseAsync(string scope, string? target = null, CancellationToken cancellationToken = default)
    {
        return Fail();
    }

    public Task<Result> ResumeAsync(string scope, string? target = null, CancellationToken cancellationToken = default)
    {
        return Fail();
    }

    public Task<Result> CancelTaskAsync(OcrQueueTaskId taskId, CancellationToken cancellationToken = default)
    {
        return Fail();
    }

    public Task<Result<QueueTaskData>> RetryTaskAsync(OcrQueueTaskId taskId,
        CancellationToken cancellationToken = default)
    {
        return Fail<QueueTaskData>();
    }

    public Task<Result> ClearFinishedAsync(CancellationToken cancellationToken = default)
    {
        return Fail();
    }
}
