using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Search;

namespace Patchouli.Remote;

/// <summary>Versioned, path-free Catalog transport only. No administration or token issuance routes.</summary>
public static class CatalogPeerProtocol
{
    public const int Version = 1;

    public const string SessionPath = "/peer/catalog/v1/session";

    // Clients sending this header can read the optional Host identity fields in the v1 descriptor.
    public const string ClientSessionIdHeader = "X-Patchouli-Client-Session-Id";
    public const string HostInstanceIdHeader = "X-Patchouli-Host-Instance-Id";
    public const string HostEpochHeader = "X-Patchouli-Host-Epoch";
    public const string RecoverPageDraftOperation = "recover-draft";
    public const string BrowsePath = "/peer/catalog/v1/browse";
    public const string ChangesPath = "/peer/catalog/v1/changes";
    public const string DocumentPageCountPath = "/peer/catalog/v1/media/page-count";
    public const string DocumentPageGeometryPath = "/peer/catalog/v1/media/page-geometry";
    public const string DocumentPageImagePath = "/peer/catalog/v1/media/page-image";
    public const string FullTextSearchPath = "/peer/catalog/v1/search/full-text";
    public const string SearchContextPath = "/peer/catalog/v1/search/context";
    public const string SearchEvidencePath = "/peer/catalog/v1/search/evidence";
    public const int MaxRequestBytes = 64 * 1024;
    public const int MaxResponseBytes = 2 * 1024 * 1024;
    public const string PageImageContentType = "application/octet-stream";
    public const string PageImageMetadataHeader = "X-Patchouli-Page-Image";
    public const int MaxPageImageMetadataChars = 2048;

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        TypeInfoResolver = PeerPageContentProtocol.PayloadTypes()
    };

    public const string Unauthorized = "peer_unauthorized";
    public const string InvalidRequest = "peer_invalid_request";
    public const string InternalError = "peer_internal_error";
    public const string ResponseTooLarge = "peer_response_too_large";

    public static bool IsMediaSearchPath(string? path)
    {
        return IsDocumentMediaPath(path) || path is FullTextSearchPath or SearchContextPath or SearchEvidencePath;
    }

    internal static bool IsDocumentMediaPath(string? path)
    {
        return path is DocumentPageCountPath or DocumentPageGeometryPath or DocumentPageImagePath;
    }

    public static HttpStatusCode? MediaSearchErrorStatus(string? code)
    {
        return code switch
        {
            AppErrorCodes.InvalidArgument or AppErrorCodes.ValidationFailed => HttpStatusCode.BadRequest,
            AppErrorCodes.NotFound => HttpStatusCode.NotFound,
            DocumentMediaErrorCodes.ImageTooLarge => HttpStatusCode.RequestEntityTooLarge,
            AppErrorCodes.InvalidState or AppErrorCodes.DatabaseError or AppErrorCodes.MappingRequired or
                LibrarySearchErrorCodes.IndexUnavailable or SessionErrorCodes.Unavailable or
                SessionErrorCodes.CapabilityUnavailable or "render_failed" or "renderer_timeout" =>
                HttpStatusCode.ServiceUnavailable,
            _ => null
        };
    }

    public static bool ValidBrowse(LibraryCatalogBrowseRequest? request)
    {
        return request is { Limit: > 0 and <= CatalogLimits.MaxPageSize } &&
               (request.After is null || (request.After.ItemId.Value != Guid.Empty &&
                                          DateTimeOffset.TryParse(request.After.CreatedAt, out _))) &&
               (request.RequiredTags is null || (request.RequiredTags.Count <= 32 &&
                                                 request.RequiredTags.All(tag => tag is { Length: > 0 and <= 256 }))) &&
               (request.RequiredCollection is null || request.RequiredCollection.Value.Value != Guid.Empty) &&
               (request.Search is null || request.Search.Query is null or { Length: <= 1024 }) &&
               (request.Search is null || (request.Search.Filters is { Count: <= 32 } &&
                                           request.Search.Filters.All(filter => filter is
                                               { Key.Length: > 0 and <= 128, Value.Length: <= 1024 }) &&
                                           request.Search.Limit is > 0 and <= CatalogLimits.MaxPageSize));
    }
}

public sealed record CatalogPeerSession(
    int Version,
    LibraryCatalogIdentity Identity,
    LibrarySessionCapabilities Capabilities,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    string? HostInstanceId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    long HostEpoch = 0);

/// <summary>Recovers an identified detached draft using an authenticated PageEdit connection.</summary>
public interface IPeerPageDraftRecovery
{
    Task<Result<PageEditStart>> RecoverPageEditAsync(DocumentInstanceId documentId, PageId pageId,
        PageEditSessionId draftSessionId, DocumentTreeRevisionId? expectedRevision = null,
        CancellationToken cancellationToken = default);
}

public sealed record CatalogPeerBrowse(LibraryId LibraryId, LibraryCatalogBrowseRequest Request);

public sealed record CatalogPeerReply<T>(T? Value, string? ErrorCode) where T : class;

public sealed record CatalogPeerReadRequest<T>(LibraryId LibraryId, T Request) where T : class;

public sealed record CatalogPeerPageCountRequest(DocumentInstanceId DocumentId);

public sealed record CatalogPeerPageCount([property: JsonRequired] int PageCount);

public sealed record CatalogPeerPageGeometryRequest(DocumentInstanceId DocumentId, PageId PageId);

public sealed record CatalogPeerSearchContext(IReadOnlyList<SearchMatchedUnit> Units);

/// <summary>One base64-encoded JSON header accompanies the raw premultiplied BGRA32 body.</summary>
public sealed record CatalogPeerPageImageMetadata(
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
    string CoordinateBasis)
{
    public bool Matches(DocumentPageImageRequest request, long length)
    {
        return DocumentId == request.DocumentId && PageId == request.PageId && Dpi == request.Dpi &&
               length is > 0 and <= DocumentMediaValidation.MaxImageBytes &&
               WidthPixels > 0 && HeightPixels > 0 && Stride >= (long)WidthPixels * 4 &&
               (long)HeightPixels * Stride == length && LeftPixels >= 0 && TopPixels >= 0 &&
               (long)LeftPixels + WidthPixels <= PageWidthPixels &&
               (long)TopPixels + HeightPixels <= PageHeightPixels &&
               (request.Region is not null || (LeftPixels == 0 && TopPixels == 0 &&
                                               WidthPixels == PageWidthPixels && HeightPixels == PageHeightPixels)) &&
               CoordinateBasis is { Length: > 0 and <= 128 };
    }
}
