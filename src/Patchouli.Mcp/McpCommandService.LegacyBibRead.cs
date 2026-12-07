using Patchouli.Core.Results;
using Patchouli.UseCases.Resources;

namespace Patchouli.Mcp;

public sealed partial class McpCommandService
{
    private static bool IsLegacyBibFetchUri(string uri)
    {
        Result<McpUriParseResult> parsed = McpResourceUris.Parse(uri);
        return parsed.IsSuccess && parsed.Value.Kind == McpUriKind.Item && parsed.Value.IsLegacy;
    }

    private async Task<McpFetchResult> FetchDeliveredBibAsync(McpUriParseResult target, string? range, int limitBytes,
        McpLibraryStateResponse state, CancellationToken token)
    {
        string uri = McpResourceUris.ItemUri(target.ItemId!.Value);
        Result<LegacyBibReadResult> exported =
            await _legacyBibRead!.ReadAsync(target.ItemId.Value, _exposeLibraryTags, token);
        if (exported.IsFailure)
        {
            return FailedFetch(uri,
                McpToolError.From(McpErrorMappings.ToReadError(exported.ErrorCode),
                    exported.ErrorMessage ?? "BibLaTeX export failed."), limitBytes);
        }

        string? rangeError = ValidateRange(range, "lines");
        if (rangeError is not null)
        {
            return FailedFetch(uri, McpToolError.From(McpErrorCode.InvalidArgument, rangeError), limitBytes);
        }

        return FitTextEntry(uri, "item_bib", uri, ApplyLines(exported.Value.Biblatex, range, "lines"), limitBytes,
            state.LibraryRevision);
    }
}
