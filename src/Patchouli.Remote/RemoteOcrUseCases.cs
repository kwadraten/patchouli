using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Remote;

public static class PeerOcrProtocol
{
    public const string QueuePath = "/peer/library/v1/ocr-queue";
    public const string PresetsPath = "/peer/library/v1/ocr-presets";

    public static bool IsPath(string path)
    {
        return path is QueuePath or PresetsPath;
    }
}

public sealed record PeerOcrTask(OcrQueueTaskId TaskId);

public sealed record PeerOcrPause(string Scope, string? Target);

public sealed record PeerOcrPresetScope(OcrPresetScope Scope);

public sealed record PeerOcrPresetSelection(OcrPresetScope Scope, OcrPresetId? PresetId);

public sealed record PeerOcrPreset(OcrPresetId PresetId);

public sealed record PeerOcrAck(bool Accepted);

public sealed record PeerOcrTaskFinished(OcrQueueTaskId TaskId, DateTimeOffset FinishedAt);

// The wire uses entries because the peer's JSON options do not encode typed IDs as object keys.
public sealed record PeerOcrQueueSnapshot(
    QueueStatusData? Status,
    string? StatusError,
    IReadOnlyList<QueueRowData>? Rows,
    string? RowsError,
    IReadOnlyList<QueueStageData> Stages,
    IReadOnlyList<PeerOcrTaskFinished> FinishedAt);

internal sealed class RemoteOcrQueueUseCases(
    IPeerInteractionClient peer,
    Func<bool> available,
    Func<LibraryId> library) : ILibraryOcrQueueUseCases
{
    // Remote observation uses the existing queue page's snapshot polling.
    public event EventHandler<QueueChangedData>? Changed
    {
        add { }
        remove { }
    }

    public async Task<Result<QueueReadData>> ReadAsync(CancellationToken cancellationToken = default)
    {
        Result<PeerOcrQueueSnapshot> result =
            await InvokeAsync<PeerOcrQueueSnapshot>("read", new { }, cancellationToken);
        if (result.IsFailure)
        {
            return Result<QueueReadData>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        PeerOcrQueueSnapshot snapshot = result.Value;
        if (snapshot.Stages is null || snapshot.FinishedAt is null ||
            snapshot.Status is { PausedScopes: null } ||
            snapshot.Rows?.Any(row => row is null || !ValidTask(row.Task) || row.TaskId != row.Task.TaskId) == true)
        {
            return InvalidResponse<QueueReadData>();
        }

        Dictionary<OcrQueueTaskId, QueueStageData> stages = new();
        foreach (QueueStageData stage in snapshot.Stages)
        {
            if (stage is null || stage.TaskId.Value == Guid.Empty || stage.Detail is not null ||
                !stages.TryAdd(stage.TaskId, stage))
            {
                return InvalidResponse<QueueReadData>();
            }
        }

        Dictionary<OcrQueueTaskId, DateTimeOffset> finished = new();
        foreach (PeerOcrTaskFinished entry in snapshot.FinishedAt)
        {
            if (entry is null || entry.TaskId.Value == Guid.Empty || !finished.TryAdd(entry.TaskId, entry.FinishedAt))
            {
                return InvalidResponse<QueueReadData>();
            }
        }

        return Result<QueueReadData>.Success(new QueueReadData(snapshot.Status, snapshot.StatusError, snapshot.Rows,
            snapshot.RowsError, stages, finished));
    }

    public async Task<Result<IReadOnlyList<QueueTaskData>>> ListTasksAsync(
        CancellationToken cancellationToken = default)
    {
        Result<IReadOnlyList<QueueTaskData>> result =
            await InvokeAsync<IReadOnlyList<QueueTaskData>>("list", new { }, cancellationToken);
        return result.IsSuccess && result.Value.Any(task => !ValidTask(task))
            ? InvalidResponse<IReadOnlyList<QueueTaskData>>()
            : result;
    }

    public Task<Result<QueueTaskData>> EnqueueTestPagesAsync(DocumentInstanceId documentId, OcrPresetId presetId,
        IReadOnlyList<PageId> pageIds, string priority, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<QueueTaskData>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Simulated OCR tasks are unavailable on this peer."));
    }

    public async Task<Result<DocumentOcrEnqueueResult>> EnqueueDocumentOcrAsync(DocumentOcrEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return Result<DocumentOcrEnqueueResult>.Failure(AppErrorCodes.InvalidArgument,
                "A document OCR enqueue request is required.");
        }

        Result<DocumentOcrEnqueueResult> result =
            await InvokeAsync<DocumentOcrEnqueueResult>("enqueue-document", request, cancellationToken);
        if (result.IsFailure)
        {
            return result;
        }

        DocumentOcrEnqueueResult accepted = result.Value;
        bool valid = accepted.TaskId.Value != Guid.Empty && accepted.PresetId.Value != Guid.Empty &&
                     accepted.DocumentId == request.DocumentId &&
                     (request.PresetId is null || accepted.PresetId == request.PresetId) &&
                     accepted.PageCount > 0 && (request.PageRange is not { } range ||
                                                accepted.PageCount ==
                                                (long)range.LastPageIndex - range.FirstPageIndex + 1);
        return valid ? result : InvalidResponse<DocumentOcrEnqueueResult>();
    }

    public Task<Result> StartAsync(CancellationToken cancellationToken = default)
    {
        return CommandAsync("start", new { }, cancellationToken);
    }

    public Task<Result> StopAsync(CancellationToken cancellationToken = default)
    {
        return CommandAsync("stop", new { }, cancellationToken);
    }

    public Task<Result> PauseAsync(string scope, string? target = null, CancellationToken cancellationToken = default)
    {
        return CommandAsync("pause", new PeerOcrPause(scope, target), cancellationToken);
    }

    public Task<Result> ResumeAsync(string scope, string? target = null, CancellationToken cancellationToken = default)
    {
        return CommandAsync("resume", new PeerOcrPause(scope, target), cancellationToken);
    }

    public Task<Result> CancelTaskAsync(OcrQueueTaskId taskId, CancellationToken cancellationToken = default)
    {
        return CommandAsync("cancel", new PeerOcrTask(taskId), cancellationToken);
    }

    public async Task<Result<QueueTaskData>> RetryTaskAsync(OcrQueueTaskId taskId,
        CancellationToken cancellationToken = default)
    {
        Result<QueueTaskData> result =
            await InvokeAsync<QueueTaskData>("retry", new PeerOcrTask(taskId), cancellationToken);
        return result.IsSuccess && (!ValidTask(result.Value) || result.Value.RetryOfTaskId != taskId)
            ? InvalidResponse<QueueTaskData>()
            : result;
    }

    public Task<Result> ClearFinishedAsync(CancellationToken cancellationToken = default)
    {
        return CommandAsync("clear-finished", new { }, cancellationToken);
    }

    private Task<Result<T>> InvokeAsync<T>(string operation, object payload, CancellationToken cancellationToken)
        where T : class
    {
        return RemoteOcrCall.InvokeAsync<T>(peer, available(), PeerOcrProtocol.QueuePath, operation, payload,
            cancellationToken);
    }

    private async Task<Result> CommandAsync(string operation, object payload, CancellationToken cancellationToken)
    {
        return RemoteOcrCall.Acknowledge(await InvokeAsync<PeerOcrAck>(operation, payload, cancellationToken));
    }

    private bool ValidTask(QueueTaskData? task)
    {
        return task is { AdapterKind: "", ProviderId: null, LastErrorMessage: null, PageIds: not null } &&
               task.TaskId.Value != Guid.Empty && task.LibraryId == library();
    }

    private static Result<T> InvalidResponse<T>()
    {
        return Result<T>.Failure(SessionErrorCodes.InvalidResponse, "Invalid OCR queue response.");
    }
}

internal sealed class RemoteOcrPresetUseCases(IPeerInteractionClient peer, Func<bool> available)
    : ILibraryOcrPresetUseCases
{
    public async Task<Result> EnsureDefaultsAsync(CancellationToken cancellationToken = default)
    {
        return RemoteOcrCall.Acknowledge(
            await InvokeAsync<PeerOcrAck>("ensure-defaults", new { }, cancellationToken));
    }

    public Task<Result<IReadOnlyList<OcrPresetOptionData>>> ListActivePresetsAsync(
        CancellationToken cancellationToken = default)
    {
        return InvokeAsync<IReadOnlyList<OcrPresetOptionData>>("list", new { }, cancellationToken);
    }

    public Task<Result<OcrPresetSelectionData>> ReadSelectionsAsync(CancellationToken cancellationToken = default)
    {
        return InvokeAsync<OcrPresetSelectionData>("selections", new { }, cancellationToken);
    }

    public async Task<Result> SaveSelectionAsync(OcrPresetScope scope, OcrPresetId? presetId,
        CancellationToken cancellationToken = default)
    {
        return RemoteOcrCall.Acknowledge(await InvokeAsync<PeerOcrAck>("save-selection",
            new PeerOcrPresetSelection(scope, presetId), cancellationToken));
    }

    public async Task<Result<OcrPresetId>> ResolvePresetForScopeAsync(OcrPresetScope scope,
        CancellationToken cancellationToken = default)
    {
        Result<PeerOcrPreset> result =
            await InvokeAsync<PeerOcrPreset>("resolve", new PeerOcrPresetScope(scope), cancellationToken);
        if (result.IsFailure)
        {
            return Result<OcrPresetId>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        OcrPresetId presetId = result.Value.PresetId;
        return presetId.Value != Guid.Empty
            ? Result<OcrPresetId>.Success(presetId)
            : Result<OcrPresetId>.Failure(SessionErrorCodes.InvalidResponse, "Invalid OCR preset response.");
    }

    private Task<Result<T>> InvokeAsync<T>(string operation, object payload, CancellationToken cancellationToken)
        where T : class
    {
        return RemoteOcrCall.InvokeAsync<T>(peer, available(), PeerOcrProtocol.PresetsPath, operation, payload,
            cancellationToken);
    }
}

internal static class RemoteOcrCall
{
    internal static Task<Result<T>> InvokeAsync<T>(IPeerInteractionClient peer, bool available, string path,
        string operation, object payload, CancellationToken cancellationToken) where T : class
    {
        return available
            ? peer.InvokeAsync<T>(path, operation, payload, cancellationToken)
            : Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
                "This OCR operation is unavailable on this peer."));
    }

    internal static Result Acknowledge(Result<PeerOcrAck> result)
    {
        if (result.IsFailure)
        {
            return Result.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        return result.Value.Accepted
            ? Result.Success()
            : Result.Failure(SessionErrorCodes.InvalidResponse, "Invalid OCR operation acknowledgement.");
    }
}
