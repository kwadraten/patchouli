using Microsoft.AspNetCore.Http;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Ocr;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    // InteractAsync supplies the authenticated Library lease and the linked invalidation token.
    private async Task OcrInteractionAsync(HttpContext context, ILibraryUseCases useCases,
        PeerInteractionRequest request, CatalogPeerCredentials.Grant grant, CancellationToken token)
    {
        bool queue = context.Request.Path == PeerOcrProtocol.QueuePath;
        bool read = queue ? request.Operation is "read" or "list" : request.Operation is "list" or "selections";
        // A preset resolve may materialize a default, so it uses the same grant as a preset write.
        if (!await RequireScopeAsync(context, grant, read ? CatalogPeerScope.Read : CatalogPeerScope.All))
        {
            return;
        }

        if (queue ? !useCases.Capabilities.OcrQueue : !useCases.Capabilities.OcrPresets)
        {
            await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
            return;
        }

        if (queue)
        {
            await OcrQueueInteractionAsync(context, useCases.OcrQueue, request, token);
        }
        else
        {
            await OcrPresetInteractionAsync(context, useCases.OcrPresets, request, token);
        }
    }

    private async Task OcrQueueInteractionAsync(HttpContext context, ILibraryOcrQueueUseCases queue,
        PeerInteractionRequest request, CancellationToken token)
    {
        switch (request.Operation)
        {
            case "read":
                await OcrReplyAsync(context, await queue.ReadAsync(token), SnapshotForPeer);
                break;
            case "list":
                await OcrReplyAsync(context, await queue.ListTasksAsync(token),
                    tasks => tasks.Select(TaskForPeer).ToArray());
                break;
            case "enqueue-document":
                await InteractionReply(context,
                    await queue.EnqueueDocumentOcrAsync(Decode<DocumentOcrEnqueueRequest>(request.Payload), token));
                break;
            case "start":
                // The admitted start belongs to the Library scheduler and survives the HTTP request.
                token.ThrowIfCancellationRequested();
                await OcrAckAsync(context, await queue.StartAsync());
                break;
            case "stop":
                await OcrAckAsync(context, await queue.StopAsync(token));
                break;
            case "pause":
            case "resume":
            {
                PeerOcrPause pause = Decode<PeerOcrPause>(request.Payload);
                string? target = null;
                if (pause.Scope == OcrPauseScope.Task && Guid.TryParse(pause.Target, out Guid id) && id != Guid.Empty)
                {
                    target = new OcrQueueTaskId(id).ToString();
                }
                else if (pause.Scope != OcrPauseScope.Global || pause.Target is not null)
                {
                    await ErrorAsync(context, 400, AppErrorCodes.InvalidArgument);
                    return;
                }

                Result result = request.Operation == "pause"
                    ? await queue.PauseAsync(pause.Scope, target, token)
                    : await queue.ResumeAsync(pause.Scope, target, token);
                await OcrAckAsync(context, result);
                break;
            }
            case "cancel":
            case "retry":
            {
                OcrQueueTaskId taskId = Decode<PeerOcrTask>(request.Payload).TaskId;
                if (taskId.Value == Guid.Empty)
                {
                    await ErrorAsync(context, 400, AppErrorCodes.InvalidArgument);
                    return;
                }

                if (request.Operation == "cancel")
                {
                    await OcrAckAsync(context, await queue.CancelTaskAsync(taskId, token));
                }
                else
                {
                    await OcrReplyAsync(context, await queue.RetryTaskAsync(taskId, token), TaskForPeer);
                }

                break;
            }
            case "clear-finished":
                await OcrAckAsync(context, await queue.ClearFinishedAsync(token));
                break;
            default:
                await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
                break;
        }
    }

    private async Task OcrPresetInteractionAsync(HttpContext context, ILibraryOcrPresetUseCases presets,
        PeerInteractionRequest request, CancellationToken token)
    {
        switch (request.Operation)
        {
            case "list":
                await InteractionReply(context, await presets.ListActivePresetsAsync(token));
                break;
            case "selections":
                await InteractionReply(context, await presets.ReadSelectionsAsync(token));
                break;
            case "ensure-defaults":
                await OcrAckAsync(context, await presets.EnsureDefaultsAsync(token));
                break;
            case "save-selection":
            {
                PeerOcrPresetSelection selection = Decode<PeerOcrPresetSelection>(request.Payload);
                if (!Enum.IsDefined(selection.Scope) ||
                    (selection.PresetId is { } id && id.Value == Guid.Empty))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.InvalidArgument);
                    return;
                }

                await OcrAckAsync(context,
                    await presets.SaveSelectionAsync(selection.Scope, selection.PresetId, token));
                break;
            }
            case "resolve":
            {
                OcrPresetScope scope = Decode<PeerOcrPresetScope>(request.Payload).Scope;
                if (!Enum.IsDefined(scope))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.InvalidArgument);
                    return;
                }

                await OcrReplyAsync(context, await presets.ResolvePresetForScopeAsync(scope, token),
                    id => new PeerOcrPreset(id));
                break;
            }
            default:
                await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
                break;
        }
    }

    private Task OcrAckAsync(HttpContext context, Result result)
    {
        return InteractionReply(context, result.IsSuccess
            ? Result<PeerOcrAck>.Success(new PeerOcrAck(true))
            : Result<PeerOcrAck>.Failure(result.ErrorCode!, result.ErrorMessage!));
    }

    private Task OcrReplyAsync<T, TReply>(HttpContext context, Result<T> result, Func<T, TReply> project)
        where TReply : class
    {
        return InteractionReply(context, result.IsSuccess
            ? Result<TReply>.Success(project(result.Value))
            : Result<TReply>.Failure(result.ErrorCode!, result.ErrorMessage!));
    }

    private static QueueTaskData TaskForPeer(QueueTaskData task)
    {
        return task with { AdapterKind = "", ProviderId = null, LastErrorMessage = null };
    }

    private static PeerOcrQueueSnapshot SnapshotForPeer(QueueReadData read)
    {
        QueueStatusData? status = read.Status is { } value
            ? value with
            {
                PausedScopes = value.PausedScopes.Where(scope => scope == "global:" ||
                                                                 (scope.StartsWith("task:", StringComparison.Ordinal) &&
                                                                  Guid.TryParse(scope.AsSpan(5), out _)))
                    .ToArray()
            }
            : null;
        return new PeerOcrQueueSnapshot(status, read.StatusError is null ? null : SessionErrorCodes.Unavailable,
            read.Rows?.Select(row => row with { Task = TaskForPeer(row.Task) }).ToArray(),
            read.RowsError is null ? null : SessionErrorCodes.Unavailable,
            read.Stages.Values.Select(stage => stage with { Detail = null }).ToArray(),
            read.FinishedAt.Select(entry => new PeerOcrTaskFinished(entry.Key, entry.Value)).ToArray());
    }
}
