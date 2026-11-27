using System.Text.Json;
using System.Text.Json.Serialization;
using Patchouli.Core.Ids;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Remote;

/// <summary>Versioned, path-free Catalog transport only. No administration or token issuance routes.</summary>
public static class CatalogPeerProtocol
{
    public const int Version = 1;
    public const string SessionPath = "/peer/catalog/v1/session";
    public const string BrowsePath = "/peer/catalog/v1/browse";
    public const string ChangesPath = "/peer/catalog/v1/changes";
    public const int MaxRequestBytes = 64 * 1024;
    public const int MaxResponseBytes = 2 * 1024 * 1024;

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
    LibrarySessionCapabilities Capabilities);

public sealed record CatalogPeerBrowse(LibraryId LibraryId, LibraryCatalogBrowseRequest Request);

public sealed record CatalogPeerReply<T>(T? Value, string? ErrorCode) where T : class;
