using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Remote;

internal sealed class RemoteCaptureUseCases(
    IPeerInteractionClient peer,
    RemoteLibraryImports uploads,
    Func<LibraryId> library,
    IWebCaptureTargetProvider targets) : IWebCaptureService
{
    public async Task<Result<WebCaptureTarget>> GetCurrentTargetAsync(CancellationToken cancellationToken = default)
    {
        return await ResolveTargetAsync(
            new WebCaptureTargetSelection(library(), await targets.GetSelectedCollectionAsync(cancellationToken)),
            cancellationToken);
    }

    public Task<Result<WebCaptureTarget>> ResolveTargetAsync(WebCaptureTargetSelection target,
        CancellationToken cancellationToken = default)
    {
        return peer.InvokeAsync<WebCaptureTarget>(PeerInteractionProtocol.CapturePath, "target", target,
            cancellationToken);
    }

    public async Task<Result<WebCaptureBatchResult>> SaveBatchAsync(WebCaptureBatch batch,
        CancellationToken cancellationToken = default)
    {
        WebCaptureTargetSelection target = batch.Target ??
                                           new WebCaptureTargetSelection(library(),
                                               await targets.GetSelectedCollectionAsync(cancellationToken));
        return await peer.InvokeAsync<WebCaptureBatchResult>(PeerInteractionProtocol.CapturePath, "save",
            batch with { Target = target }, cancellationToken);
    }

    public Task<Result<WebCaptureAttachmentResult>> SaveAttachmentAsync(WebCaptureAttachmentRequest request,
        CancellationToken cancellationToken = default)
    {
        return uploads.UploadCaptureAttachmentAsync(request, cancellationToken);
    }
}
