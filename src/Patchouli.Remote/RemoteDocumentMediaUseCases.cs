using System.Net;
using System.Text.Json;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases.Media;

namespace Patchouli.Remote;

internal sealed class RemoteDocumentMediaUseCases(RemoteLibrarySession session) : IDocumentMediaUseCases
{
    private static readonly JsonSerializerOptions ImageMetadataJson = new(CatalogPeerProtocol.Json)
    {
        RespectRequiredConstructorParameters = true
    };

    public async Task<Result<int>> GetPageCountAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        Result validation = DocumentMediaValidation.ValidateDocument(documentId);
        if (validation.IsFailure)
        {
            return Result<int>.Failure(validation.ErrorCode!, validation.ErrorMessage!);
        }

        Result<CatalogPeerPageCount> result = await session
            .InvokeMediaSearchAsync<CatalogPeerPageCountRequest, CatalogPeerPageCount>(
                CatalogPeerProtocol.DocumentPageCountPath, new CatalogPeerPageCountRequest(documentId),
                cancellationToken, count => count.PageCount >= 0).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<int>.Success(result.Value.PageCount)
            : Result<int>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    public Task<Result<DocumentPageGeometry>> GetPageGeometryAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        Result validation = DocumentMediaValidation.ValidatePage(documentId, pageId);
        return validation.IsSuccess
            ? session.InvokeMediaSearchAsync<CatalogPeerPageGeometryRequest, DocumentPageGeometry>(
                CatalogPeerProtocol.DocumentPageGeometryPath, new CatalogPeerPageGeometryRequest(documentId, pageId),
                cancellationToken, geometry => geometry.DocumentId == documentId && geometry.PageId == pageId &&
                                               geometry.PageIndex >= 0 && geometry.CoordinateBasis is not null)
            : Task.FromResult(Result<DocumentPageGeometry>.Failure(validation.ErrorCode!, validation.ErrorMessage!));
    }

    public Task<Result<DocumentPageImage>> RenderPageAsync(DocumentPageImageRequest request,
        CancellationToken cancellationToken = default)
    {
        Result validation = DocumentMediaValidation.ValidateImage(request);
        return validation.IsSuccess
            ? session.InvokeMediaSearchAsync<DocumentPageImageRequest, DocumentPageImage>(
                CatalogPeerProtocol.DocumentPageImagePath, request, cancellationToken,
                readSuccess: (response, token) => ReadImageAsync(response, request, token))
            : Task.FromResult(Result<DocumentPageImage>.Failure(validation.ErrorCode!, validation.ErrorMessage!));
    }

    private static async Task<DocumentPageImage> ReadImageAsync(HttpResponseMessage response,
        DocumentPageImageRequest request, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentType?.MediaType != CatalogPeerProtocol.PageImageContentType ||
            response.Content.Headers.ContentEncoding.Count != 0 ||
            response.Content.Headers.ContentLength is not long length ||
            length is <= 0 or > DocumentMediaValidation.MaxImageBytes ||
            !response.Headers.TryGetValues(CatalogPeerProtocol.PageImageMetadataHeader,
                out IEnumerable<string>? values))
        {
            throw new InvalidDataException("Invalid page image response headers.");
        }

        using IEnumerator<string> headers = values.GetEnumerator();
        if (!headers.MoveNext() || headers.Current is not
                {
                    Length: > 0 and <= CatalogPeerProtocol.MaxPageImageMetadataChars
                }
                header || headers.MoveNext())
        {
            throw new InvalidDataException("Invalid page image metadata header.");
        }

        byte[] encodedMetadata = new byte[header.Length];
        if (!Convert.TryFromBase64String(header, encodedMetadata, out int written))
        {
            throw new InvalidDataException("Invalid page image metadata encoding.");
        }

        CatalogPeerPageImageMetadata? image = JsonSerializer.Deserialize<CatalogPeerPageImageMetadata>(
            encodedMetadata.AsSpan(0, written), ImageMetadataJson);
        if (image is null || !image.Matches(request, length))
        {
            throw new InvalidDataException("Page image metadata does not match the request or body length.");
        }

        byte[] pixels = new byte[(int)length];
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        int offset = 0;
        while (offset < pixels.Length)
        {
            int count = await stream.ReadAsync(pixels.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                throw new InvalidDataException("Page image body ended early.");
            }

            offset += count;
        }

        if (await stream.ReadAsync(encodedMetadata.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new InvalidDataException("Page image body exceeds the declared length.");
        }

        return new DocumentPageImage(image.DocumentId, image.PageId, image.Dpi, image.WidthPixels, image.HeightPixels,
            image.Stride, image.LeftPixels, image.TopPixels, image.PageWidthPixels, image.PageHeightPixels,
            image.RotationDegrees, image.UserRotationDegrees, image.CoordinateBasis, pixels);
    }
}
