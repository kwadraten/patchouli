using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Ocr;
using Patchouli.UseCases.Media;

namespace Patchouli.Host.UseCases;

internal sealed class LocalDocumentMediaUseCases(IPageService pages, IPageRenderService renders)
    : IDocumentMediaUseCases
{
    private const int BytesPerPixel = 4;
    private readonly LocalUseCaseExecution _execution = new();

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<int>> GetPageCountAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result validation = DocumentMediaValidation.ValidateDocument(documentId);
            if (validation.IsFailure)
            {
                return Result<int>.Failure(validation.ErrorCode!, validation.ErrorMessage!);
            }

            Result<IReadOnlyList<Page>> result = await pages.ListPagesAsync(documentId, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result.IsSuccess
                ? Result<int>.Success(result.Value.Count)
                : Result<int>.Failure(result.ErrorCode!, "Document page count could not be read.");
        }, cancellationToken);
    }

    public Task<Result<DocumentPageGeometry>> GetPageGeometryAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result validation = DocumentMediaValidation.ValidatePage(documentId, pageId);
            if (validation.IsFailure)
            {
                return Result<DocumentPageGeometry>.Failure(validation.ErrorCode!, validation.ErrorMessage!);
            }

            Result<Page> result = await ReadDocumentPageAsync(documentId, pageId, cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
            {
                return Result<DocumentPageGeometry>.Failure(result.ErrorCode!, result.ErrorMessage!);
            }

            Page page = result.Value;
            return Result<DocumentPageGeometry>.Success(new DocumentPageGeometry(documentId, pageId, page.PageIndex,
                page.Width, page.Height, page.Rotation, page.UserRotation, page.CoordinateBasis, page.BasisWidth,
                page.BasisHeight));
        }, cancellationToken);
    }

    public Task<Result<DocumentPageImage>> RenderPageAsync(DocumentPageImageRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result validation = DocumentMediaValidation.ValidateImage(request);
            if (validation.IsFailure)
            {
                return Result<DocumentPageImage>.Failure(validation.ErrorCode!, validation.ErrorMessage!);
            }

            Result<Page> page = await ReadDocumentPageAsync(request.DocumentId, request.PageId, cancellationToken)
                .ConfigureAwait(false);
            if (page.IsFailure)
            {
                return Result<DocumentPageImage>.Failure(page.ErrorCode!, page.ErrorMessage!);
            }

            Result<PdfPagePixelBufferLease> rendered = await renders.RenderPreviewAsync(
                new PageRenderRequest(request.DocumentId, request.PageId, Dpi: request.Dpi,
                    Purpose: PageRenderPurpose.Preview), cancellationToken).ConfigureAwait(false);
            if (rendered.IsFailure)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Result<DocumentPageImage>.Failure(rendered.ErrorCode!, "Document page could not be rendered.");
            }

            using PdfPagePixelBufferLease raster = rendered.Value;
            cancellationToken.ThrowIfCancellationRequested();
            return CreateImage(request, page.Value.UserRotation, raster, cancellationToken);
        }, cancellationToken);
    }

    private async Task<Result<Page>> ReadDocumentPageAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken)
    {
        // Preview resolves the asset by document and the physical index by page. Check the binding
        // before invoking it so a page from a different document cannot select an index in the asset.
        Result<Page> page = await pages.GetPageAsync(pageId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (page.IsFailure)
        {
            return Result<Page>.Failure(page.ErrorCode!, "Document page could not be read.");
        }

        return page.Value.DocumentInstanceId == documentId
            ? page
            : Result<Page>.Failure(AppErrorCodes.NotFound, "Page was not found in the requested document.");
    }

    private static Result<DocumentPageImage> CreateImage(DocumentPageImageRequest request, int userRotation,
        PdfPagePixelBufferLease raster, CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> source = raster.BgraBytes;
        long sourceSize = (long)raster.Stride * raster.HeightPixels;
        if (raster.WidthPixels <= 0 || raster.HeightPixels <= 0 ||
            raster.Stride < (long)raster.WidthPixels * BytesPerPixel || sourceSize > source.Length)
        {
            return Result<DocumentPageImage>.Failure(AppErrorCodes.InvalidState, "Renderer returned invalid pixels.");
        }

        RegionPixelRect rect = request.Region is { } region
            ? RegionImageCrop.ComputePixelRect(region, raster.WidthPixels, raster.HeightPixels)
            : new RegionPixelRect(0, 0, raster.WidthPixels, raster.HeightPixels);
        bool fullPage = rect.Width == raster.WidthPixels && rect.Height == raster.HeightPixels;
        int stride = fullPage ? raster.Stride : rect.Width * BytesPerPixel;
        long imageSize = (long)stride * rect.Height;
        if (imageSize > DocumentMediaValidation.MaxImageBytes)
        {
            return Result<DocumentPageImage>.Failure(DocumentMediaErrorCodes.ImageTooLarge,
                "Rendered image exceeds the size limit. Request a lower DPI or a smaller region.");
        }

        // The preview cache owns a managed array. The lease only keeps it pinned, so the full
        // raster can survive disposal as read-only memory. Pack crops to exclude adjacent pixels.
        ReadOnlyMemory<byte> image = fullPage
            ? source[..(int)imageSize]
            : CopyRegion(source.Span, raster.Stride, rect, stride, (int)imageSize, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return Result<DocumentPageImage>.Success(new DocumentPageImage(request.DocumentId, request.PageId, request.Dpi,
            rect.Width, rect.Height, stride, rect.Left, rect.Top, raster.WidthPixels, raster.HeightPixels,
            raster.Rotation, userRotation, raster.CoordinateBasis, image));
    }

    private static byte[] CopyRegion(ReadOnlySpan<byte> source, int sourceStride, RegionPixelRect rect,
        int stride, int length, CancellationToken cancellationToken)
    {
        byte[] image = new byte[length];
        for (int row = 0; row < rect.Height; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int offset = (rect.Top + row) * sourceStride + rect.Left * BytesPerPixel;
            source.Slice(offset, stride).CopyTo(image.AsSpan(row * stride, stride));
        }

        return image;
    }
}
