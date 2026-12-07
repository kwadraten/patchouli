using Patchouli.Core.Results;
using Patchouli.UseCases.Resources;

namespace Patchouli.Mcp;

public sealed partial class McpCommandService
{
    private static bool IsStyleFetchUri(string uri)
    {
        Result<McpUriParseResult> parsed = McpResourceUris.Parse(uri);
        return parsed.IsSuccess && parsed.Value.Kind == McpUriKind.Style;
    }

    private static bool IsLibraryFetchUri(string uri)
    {
        Result<McpUriParseResult> parsed = McpResourceUris.Parse(uri);
        return parsed.IsSuccess && parsed.Value.Kind == McpUriKind.Library;
    }

    private async Task<Result<McpCslStyleResponse>> ReadDeliveredStyleAsync(string styleId, CancellationToken token)
    {
        Result<StyleResourceReadResult> result = await _styleRead!.ReadAsync(styleId, token);
        return result.IsSuccess
            ? Result<McpCslStyleResponse>.Success(new McpCslStyleResponse(result.Value.StyleId,
                result.Value.DisplayName, result.Value.Locale, result.Value.Enabled, result.Value.SourceUrl,
                result.Value.ContentHash, result.Value.ContentXml))
            : Result<McpCslStyleResponse>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    private async Task<Result<McpLibraryProjection>> ReadDeliveredAggregateAsync(CancellationToken token)
    {
        Result<LibraryAggregateReadResult> result =
            await _libraryAggregateRead!.ReadAsync(_exposeLibraryTags, _exposeLibraryCollections, token);
        return result.IsSuccess
            ? Result<McpLibraryProjection>.Success(new McpLibraryProjection(result.Value.LibraryId,
                result.Value.DisplayName,
                result.Value.Tags?.Select(tag => new McpLibraryTag(tag.Tag, tag.ItemCount)).ToArray(),
                result.Value.Collections?.Select(collection =>
                        new McpLibraryCollection(collection.CollectionId, collection.Name, collection.ItemCount))
                    .ToArray()))
            : Result<McpLibraryProjection>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }
}
