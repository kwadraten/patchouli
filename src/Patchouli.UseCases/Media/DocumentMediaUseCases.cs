using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Media;

/// <summary>Stored geometry of one physical page. Dimensions may be unknown in older Library data.</summary>
public sealed record DocumentPageGeometry(
    DocumentInstanceId DocumentId,
    PageId PageId,
    int PageIndex,
    double? Width,
    double? Height,
    int RotationDegrees,
    int UserRotationDegrees,
    string CoordinateBasis,
    double? BasisWidth,
    double? BasisHeight);

/// <summary>The optional region uses top-left normalized coordinates before the user rotation is applied.</summary>
public sealed record DocumentPageImageRequest(
    DocumentInstanceId DocumentId,
    PageId PageId,
    int Dpi = 120,
    NormalizedBBox? Region = null);

/// <summary>
/// Read-only, premultiplied BGRA32 pixels valid independently of the renderer. Left and top are
/// pixel offsets in the full raster. Rotation describes the raster basis. User rotation is a
/// clockwise display transform for the caller to apply.
/// </summary>
public sealed record DocumentPageImage(
    DocumentInstanceId DocumentId,
    PageId PageId,
    int Dpi,
    int WidthPixels,
    int HeightPixels,
    int Stride,
    int LeftPixels,
    int TopPixels,
    int PageWidthPixels,
    int PageHeightPixels,
    int RotationDegrees,
    int UserRotationDegrees,
    string CoordinateBasis,
    ReadOnlyMemory<byte> BgraBytes);

/// <summary>Media reads in the active Library. The Host resolves the source from the document identity.</summary>
public interface IDocumentMediaUseCases
{
    Task<Result<int>> GetPageCountAsync(DocumentInstanceId documentId, CancellationToken cancellationToken = default);

    Task<Result<DocumentPageGeometry>> GetPageGeometryAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default);

    Task<Result<DocumentPageImage>> RenderPageAsync(DocumentPageImageRequest request,
        CancellationToken cancellationToken = default);
}

public static class DocumentMediaErrorCodes
{
    public const string ImageTooLarge = "document_media_image_too_large";
}

public static class DocumentMediaValidation
{
    public const int MinDpi = 50;
    public const int MaxDpi = 600;
    public const int MaxImageBytes = 64 * 1024 * 1024;

    public static Result ValidateDocument(DocumentInstanceId documentId)
    {
        return documentId.Value != Guid.Empty
            ? Result.Success()
            : Result.Failure(AppErrorCodes.ValidationFailed, "A document identity is required.");
    }

    public static Result ValidatePage(DocumentInstanceId documentId, PageId pageId)
    {
        return documentId.Value != Guid.Empty && pageId.Value != Guid.Empty
            ? Result.Success()
            : Result.Failure(AppErrorCodes.ValidationFailed, "Document and page identities are required.");
    }

    public static Result ValidateImage(DocumentPageImageRequest? request)
    {
        if (request is null)
        {
            return Result.Failure(AppErrorCodes.ValidationFailed, "An image request is required.");
        }

        Result identity = ValidatePage(request.DocumentId, request.PageId);
        if (identity.IsFailure)
        {
            return identity;
        }

        if (request.Dpi is < MinDpi or > MaxDpi)
        {
            return Result.Failure(AppErrorCodes.ValidationFailed, $"Render DPI must be between {MinDpi} and {MaxDpi}.");
        }

        if (request.Region is not { } region)
        {
            return Result.Success();
        }

        return double.IsFinite(region.X) && double.IsFinite(region.Y) &&
               double.IsFinite(region.Width) && double.IsFinite(region.Height)
            ? region.Validate()
            : Result.Failure(AppErrorCodes.ValidationFailed, "Region coordinates must be finite.");
    }
}

public sealed class UnavailableDocumentMediaUseCases : IDocumentMediaUseCases
{
    public static UnavailableDocumentMediaUseCases Instance { get; } = new();

    public Task<Result<int>> GetPageCountAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<int>();
    }

    public Task<Result<DocumentPageGeometry>> GetPageGeometryAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<DocumentPageGeometry>();
    }

    public Task<Result<DocumentPageImage>> RenderPageAsync(DocumentPageImageRequest request,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<DocumentPageImage>();
    }

    private static Task<Result<T>> Unavailable<T>()
    {
        return Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Document media is unavailable in this Library session."));
    }
}
