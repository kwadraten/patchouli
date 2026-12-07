using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Remote;

internal sealed class RemoteTranslationUseCases(
    IPeerInteractionClient peer,
    Func<LibraryId> library,
    IWebCaptureTargetProvider targets) : ITranslationCaptureService
{
    public async Task<Result<TranslationCaptureResult>> CaptureWebAsync(string url,
        CancellationToken cancellationToken = default,
        WebCaptureTargetSelection? target = null)
    {
        return await peer.InvokeAsync<TranslationCaptureResult>(PeerInteractionProtocol.CapturePath,
            "translation-web",
            new PeerTranslationInput(url,
                target ?? new WebCaptureTargetSelection(library(),
                    await targets.GetSelectedCollectionAsync(cancellationToken))),
            cancellationToken);
    }

    public async Task<Result<TranslationCaptureResult>> SearchAsync(string identifier,
        CancellationToken cancellationToken = default,
        WebCaptureTargetSelection? target = null)
    {
        return await peer.InvokeAsync<TranslationCaptureResult>(PeerInteractionProtocol.CapturePath,
            "translation-search",
            new PeerTranslationInput(identifier,
                target ?? new WebCaptureTargetSelection(library(),
                    await targets.GetSelectedCollectionAsync(cancellationToken))),
            cancellationToken);
    }

    public Task<Result<TranslationCaptureResult>> SelectWebAsync(string selectionId, IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        return peer.InvokeAsync<TranslationCaptureResult>(PeerInteractionProtocol.CapturePath, "translation-select-web",
            new PeerTranslationSelect(selectionId, keys), cancellationToken);
    }

    public Task<Result<TranslationCaptureResult>> SelectSearchAsync(string selectionId, string identifier,
        CancellationToken cancellationToken = default)
    {
        return peer.InvokeAsync<TranslationCaptureResult>(PeerInteractionProtocol.CapturePath,
            "translation-select-search", new PeerTranslationSelect(selectionId, Identifier: identifier),
            cancellationToken);
    }
}
