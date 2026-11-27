using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Mcp;

public sealed partial class McpCommandService
{
    private static bool IsItemWriteUri(string? uri)
    {
        if (uri is null)
        {
            return false;
        }

        Result<McpUriParseResult> target = McpResourceUris.Parse(uri);
        return target.IsSuccess && !target.Value.IsLegacy && target.Value.Kind == McpUriKind.Item;
    }

    private async Task<Result<McpPutResponse>> PutDeliveredItemAsync(McpPutRequest request, ItemId itemId,
        CancellationToken token)
    {
        Result<DateTimeOffset> expected = ItemWritePreconditions.Parse(request.ExpectedUpdatedAt);
        if (expected.IsFailure)
        {
            return Result<McpPutResponse>.Failure(expected.ErrorCode!, expected.ErrorMessage!);
        }

        Result<LibraryItemWriteResult> written = await _itemWrite!
            .WriteAsync(
                new LibraryItemWriteRequest(itemId, expected.Value, request.Content!, request.PreserveTags,
                    request.PreserveCollections), token).ConfigureAwait(false);
        return written.IsFailure
            ? Result<McpPutResponse>.Failure(written.ErrorCode!, written.ErrorMessage!)
            : Result<McpPutResponse>.Success(new McpPutResponse(McpResourceUris.ItemUri(itemId), "item_yaml",
                written.Value.Committed,
                written.Value.ContentBytes, written.Value.Warnings, Summary: written.Value.Summary));
    }
}
