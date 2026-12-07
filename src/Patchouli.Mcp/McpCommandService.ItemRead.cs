using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Mcp;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.ItemRead;

namespace Patchouli.Mcp;

public sealed partial class McpCommandService
{
    private static McpCommandResult<McpFetchMeta, McpFetchResult> RejectedDataFetch(string detail)
    {
        McpEnvelope<McpFetchMeta, McpFetchResult> envelope = McpEnvelope<McpFetchMeta, McpFetchResult>.Create(
            new McpFetchMeta("lib:0"), [],
            message: new McpMessage(McpToolError.From(McpErrorCode.Unavailable, detail).ToTerminalLine(), []));
        return McpCommandResult<McpFetchMeta, McpFetchResult>.ErrorWithContent(envelope, McpErrorCode.Unavailable,
            detail);
    }

    private async Task<Result<McpLibraryStateResponse>> ReadDeliveredLibraryStateAsync(CancellationToken ct)
    {
        Result<LibraryCatalogIdentity> identity = await _catalog!.GetIdentityAsync(ct);
        return identity.IsFailure
            ? Result<McpLibraryStateResponse>.Failure(identity.ErrorCode!, identity.ErrorMessage!)
            : Result<McpLibraryStateResponse>.Success(new McpLibraryStateResponse(identity.Value.LibraryId.ToString(),
                "lib:" + identity.Value.LibraryRevision.ToString(CultureInfo.InvariantCulture)));
    }

    private async Task<McpFetchResult> FetchDeliveredItemAsync(McpUriParseResult target, string? range, int limitBytes,
        McpLibraryStateResponse state, CancellationToken ct)
    {
        string uri = McpResourceUris.ItemUri(target.ItemId!.Value);
        Result<LibraryItemReadResult> read =
            await _itemRead!.ReadAsync(new LibraryItemReadRequest(target.ItemId.Value), ct);
        if (read.IsFailure)
        {
            return FailedFetch(uri,
                McpToolError.From(
                    read.ErrorCode == "item_read_too_large"
                        ? McpErrorCode.ResponseTruncated
                        : McpErrorMappings.ToReadError(read.ErrorCode), read.ErrorMessage), limitBytes);
        }

        LibraryItemReadResult value = read.Value;
        switch (value.State)
        {
            case LibraryItemReadState.NotFound:
                return FailedFetch(uri, McpToolError.From(McpErrorCode.NotFound, "Item was not found."), limitBytes);
            case LibraryItemReadState.Trash:
                return FailedFetch(uri,
                    McpToolError.From(McpErrorCode.ItemInTrash,
                        $"Item {target.ItemId.Value} is in trash (deleted_at: {value.DeletedAt:O})."), limitBytes);
            case LibraryItemReadState.Merged:
                return FailedFetch(uri,
                    McpToolError.From(McpErrorCode.ItemMerged,
                        $"Item {target.ItemId.Value} is merged into {value.MergedIntoItemId}."), limitBytes);
            case LibraryItemReadState.Purged:
                return FailedFetch(uri,
                    McpToolError.From(McpErrorCode.NotFound,
                        $"Item {target.ItemId.Value} was purged (purged_at: {value.PurgedAt:O})."), limitBytes);
        }

        JsonObject root = new();
        foreach (LibraryItemField field in value.Fields)
        {
            root.Add(field.Name, JsonSerializer.SerializeToNode(field.Value));
        }

        McpItemDocumentLink[] links = value.Documents
            .Select(link => new McpItemDocumentLink(link.DocumentInstanceId, link.Title, link.IsPrimary)).ToArray();
        McpServerSettings? permissions = await PermissionSettingsAsync(ct);
        DecorateItemProjection(root, _exposeLibraryCollections ? value.Collections : null, links, permissions);
        string? rangeError = ValidateRange(range, "lines");
        if (rangeError is not null)
        {
            return FailedFetch(uri, McpToolError.From(McpErrorCode.InvalidArgument, rangeError), limitBytes);
        }

        return FitTextEntry(uri, "item_yaml", uri, ApplyLines(McpYamlCodec.Encode(root), range, "lines"), limitBytes,
            state.LibraryRevision);
    }

    /// <summary>Single existing MCP decoration/policy path for legacy and delivered canonical items.</summary>
    private void DecorateItemProjection(JsonObject root, IReadOnlyList<CollectionId>? membership,
        IReadOnlyList<McpItemDocumentLink>? links, McpServerSettings? permissions)
    {
        JsonObject extensions = root["extensions"] as JsonObject ?? new JsonObject();
        JsonObject patchouli = extensions["patchouli"] as JsonObject ?? new JsonObject();
        if (extensions["patchouli"] is null)
        {
            extensions["patchouli"] = patchouli;
        }

        if (root["extensions"] is null)
        {
            root["extensions"] = extensions;
        }

        if (!_exposeLibraryTags)
        {
            patchouli.Remove("tags");
        }

        if (membership is not null)
        {
            patchouli["collections"] =
                new JsonArray(membership.Select(id => (JsonNode?)JsonValue.Create(id.ToString())).ToArray());
        }

        if (links is not null)
        {
            patchouli["documents"] = BuildDocumentLinkEntries(links, permissions);
        }
    }
}
