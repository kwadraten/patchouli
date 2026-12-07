using Patchouli.Core.Capture;
using Patchouli.Core.Results;

namespace Patchouli.Host.TranslationServer;

/// <summary>One Host-owned external-server adapter and the existing shared metadata write pipeline.</summary>
public sealed class TranslationCaptureService(TranslationServerClient client, IWebCaptureService capture)
    : ITranslationCaptureService
{
    public async Task<Result<TranslationCaptureResult>> CaptureWebAsync(string url,
        CancellationToken cancellationToken = default,
        WebCaptureTargetSelection? target = null)
    {
        if (await ValidateTarget(target, cancellationToken) is { } failure)
        {
            return failure;
        }

        return await ImportAsync(await client.WebAsync(url, cancellationToken, target), cancellationToken);
    }

    public async Task<Result<TranslationCaptureResult>> SearchAsync(string identifier,
        CancellationToken cancellationToken = default,
        WebCaptureTargetSelection? target = null)
    {
        if (await ValidateTarget(target, cancellationToken) is { } failure)
        {
            return failure;
        }

        return await ImportAsync(await client.SearchAsync(identifier, cancellationToken, target), cancellationToken);
    }

    public async Task<Result<TranslationCaptureResult>> SelectWebAsync(string selectionId, IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        if (await ValidateTarget(client.GetSelectionTarget(selectionId), cancellationToken) is { } failure)
        {
            return failure;
        }

        return await ImportAsync(await client.SelectWebAsync(selectionId, keys, cancellationToken), cancellationToken);
    }

    public async Task<Result<TranslationCaptureResult>> SelectSearchAsync(string selectionId, string identifier,
        CancellationToken cancellationToken = default)
    {
        if (await ValidateTarget(client.GetSelectionTarget(selectionId), cancellationToken) is { } failure)
        {
            return failure;
        }

        return await ImportAsync(await client.SelectSearchAsync(selectionId, identifier, cancellationToken),
            cancellationToken);
    }

    private async Task<Result<TranslationCaptureResult>?> ValidateTarget(WebCaptureTargetSelection? target,
        CancellationToken token)
    {
        if (target is null)
        {
            return null;
        }

        Result<WebCaptureTarget> result = await capture.ResolveTargetAsync(target, token);
        return result.IsFailure
            ? Result<TranslationCaptureResult>.Failure(result.ErrorCode!, result.ErrorMessage!)
            : null;
    }

    private async Task<Result<TranslationCaptureResult>> ImportAsync(Result<TranslationServerResponse> response,
        CancellationToken cancellationToken)
    {
        if (response.IsFailure)
        {
            return Result<TranslationCaptureResult>.Failure(response.ErrorCode!, response.ErrorMessage!,
                details: response.Details);
        }

        if (response.Value.Selection is { } selection)
        {
            return Result<TranslationCaptureResult>.Success(new TranslationCaptureResult(null, selection));
        }

        WebCaptureBatch batch = new("zotero-translation-server", WebCaptureItemFormat.ZoteroApiItem,
            "translation-" + Guid.NewGuid().ToString("N"), response.Value.SourceUri, response.Value.Items!,
            response.Value.Target);
        Result<WebCaptureBatchResult> saved = await capture.SaveBatchAsync(batch, cancellationToken);
        return saved.IsFailure
            ? Result<TranslationCaptureResult>.Failure(saved.ErrorCode!, saved.ErrorMessage!, details: saved.Details)
            : Result<TranslationCaptureResult>.Success(new TranslationCaptureResult(saved.Value, null));
    }
}
