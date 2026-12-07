using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Ocr;
using Patchouli.UI.Device;
using Patchouli.UseCases.Media;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public IDevicePdfWorkspace DevicePdfWorkspace => new PdfWorkspaceAdapter(this);

    /// <summary>Converts the existing test renderer's lease to the managed media result.</summary>
    public static Task<Result<DocumentPageImage>> AdaptPdfWorkspacePreviewAsync(
        Func<PageRenderRequest, CancellationToken, Task<Result<PdfPagePixelBufferLease>>> handler,
        DocumentPageImageRequest request, CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            Result<PdfPagePixelBufferLease> rendered = await handler(
                new PageRenderRequest(request.DocumentId, request.PageId, Dpi: request.Dpi,
                    Purpose: PageRenderPurpose.Preview), cancellationToken).ConfigureAwait(false);
            if (rendered.IsFailure)
            {
                return Result<DocumentPageImage>.Failure(rendered.ErrorCode!, rendered.ErrorMessage!,
                    rendered.Conflicts, rendered.Details);
            }

            using PdfPagePixelBufferLease raster = rendered.Value;
            ReadOnlyMemory<byte> bytes = raster.BgraBytes;
            int length = checked(raster.Stride * raster.HeightPixels);
            if (bytes.Length < length)
            {
                // Older test fixtures can specify dimensions larger than their sample pixels.
                byte[] padded = new byte[length];
                bytes.CopyTo(padded);
                bytes = padded;
            }

            return Result<DocumentPageImage>.Success(new DocumentPageImage(request.DocumentId, request.PageId,
                request.Dpi, raster.WidthPixels, raster.HeightPixels, raster.Stride, 0, 0, raster.WidthPixels,
                raster.HeightPixels, raster.Rotation, 0, raster.CoordinateBasis, bytes));
        }, cancellationToken);
    }

    private sealed class PdfWorkspaceAdapter(HostServices services) : IDevicePdfWorkspace
    {
        public async Task<Result<DevicePdfRegionOcrCandidate>> RecognizeRegionAsync(
            DocumentInstanceId documentId, OcrPresetId presetId, PageId pageId, NormalizedBBox region,
            int rotationDegrees, CancellationToken cancellationToken)
        {
            Result<OcrRegionCandidate> recognized = await services.Ocr.RecognizeRegionCandidateAsync(
                documentId, presetId, pageId, region, cancellationToken, rotationDegrees).ConfigureAwait(false);
            return ProjectDeviceResult(recognized, static candidate => new DevicePdfRegionOcrCandidate(
                candidate.PageId, candidate.BBox, candidate.BoxType, candidate.Payload, candidate.HeadingLevel,
                candidate.Confidence));
        }

        public async Task<Result<DevicePdfPageEditOcrResult>> RunPageEditOcrAsync(
            OcrPresetId presetId, PageEditSessionId sessionId, int rotationDegrees, CancellationToken cancellationToken)
        {
            Result<PhysicalPageOcrResult> result = await services.LogicalPageOcr.RunPageEditAsync(
                presetId, sessionId, cancellationToken, rotationDegrees).ConfigureAwait(false);
            return ProjectDeviceResult(result, static page => new DevicePdfPageEditOcrResult(
                page.WorkingTreeRevisionId, page.RunIds.Count, page.UsedLogicalPages));
        }

        public Task ReleaseDocumentSessionAsync(DocumentInstanceId documentId)
        {
            return Task.Run(() => services.PageRenders.ReleaseDocumentSessionAsync(documentId));
        }

        public Task<string?> ReadChangedSourceWarningAsync(DocumentInstanceId documentId,
            CancellationToken cancellationToken)
        {
            // Recover the local source-change warning from a media validation failure without rendering again.
            return Task.Run(async () =>
            {
                Result<FileAssetId> asset = await services.Pages.GetFileAssetIdAsync(documentId, cancellationToken)
                    .ConfigureAwait(false);
                if (asset.IsFailure)
                {
                    return null;
                }

                Result<FileResolutionResult> source = await services.FileResolution.ResolveFileAsync(asset.Value,
                    ResolveFilePurpose.RenderPage, cancellationToken).ConfigureAwait(false);
                return source.IsSuccess && source.Value.Status == FileAssetStatus.Changed
                    ? "source_changed: existing bbox values may be bbox_basis_stale."
                    : null;
            }, cancellationToken);
        }

        public Task<Result<int>> UpdateUserRotationAsync(PageId pageId, int rotationDegrees,
            CancellationToken cancellationToken)
        {
            // Once admitted, let the write and its readback finish together.
            return Task.Run(async () =>
            {
                Result<Page> updated = await services.Pages.UpdateUserRotationAsync(pageId, rotationDegrees)
                    .ConfigureAwait(false);
                return ProjectDeviceResult(updated, static page => page.UserRotation);
            }, cancellationToken);
        }

        public Task<Result<SearchResultPage>> SearchBookAsync(SearchRequest request,
            CancellationToken cancellationToken)
        {
            return Task.Run(() => services.Search.SearchLibraryAsync(request, cancellationToken), cancellationToken);
        }

        public async Task<DevicePdfPageTranslation?> ReadPageTranslationAsync(DocumentInstanceId documentId,
            PageId pageId)
        {
            TranslatedPageMarkdown? translated = await services.PageTranslations.GetPageTranslationAsync(documentId,
                pageId).ConfigureAwait(false);
            return translated is null
                ? null
                : new DevicePdfPageTranslation(translated.Markdown, translated.SourceMap,
                    services.Markdown.Parse(translated.Markdown));
        }
    }
}
