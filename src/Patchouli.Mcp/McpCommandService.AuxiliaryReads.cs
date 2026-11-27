using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases.Documents;

namespace Patchouli.Mcp;

public sealed partial class McpCommandService
{
    private static bool IsMapFetchUri(string uri)
    {
        Result<McpUriParseResult> parsed = McpResourceUris.Parse(uri);
        return parsed.IsSuccess && parsed.Value.Kind == McpUriKind.DocumentMap;
    }

    private static bool IsTranslationFetchUri(string uri)
    {
        Result<McpUriParseResult> parsed = McpResourceUris.Parse(uri);
        return parsed.IsSuccess && parsed.Value.Kind is McpUriKind.TranslationDocument or McpUriKind.TranslationPage;
    }

    private async Task<Result<McpDocumentOutlineResponse>> ReadDeliveredMapOutlineAsync(DocumentInstanceId document,
        CancellationToken token)
    {
        return McpDocumentPageReadAdapter.ToOutline(await _documentMapRead!.GetPagesAsync(document, token));
    }

    private async Task<Result<string>> ReadDeliveredMapAsync(DocumentInstanceId document, CancellationToken token)
    {
        Result<DocumentMapReadResult> result = await _documentMapRead!.ReadAsync(document, token);
        return result.IsSuccess
            ? Result<string>.Success(result.Value.Yaml)
            : Result<string>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }
}
