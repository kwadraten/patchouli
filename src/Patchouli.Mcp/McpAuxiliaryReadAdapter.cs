using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases.Documents;

namespace Patchouli.Mcp;

internal sealed class McpTranslationReadAdapter(ITranslationReadUseCases read)
{
    internal async Task<Result<McpDocumentOutlineResponse>> GetDocumentOutlineAsync(DocumentInstanceId document,
        CancellationToken token)
    {
        return McpDocumentPageReadAdapter.ToOutline(await read.GetPagesAsync(document, token));
    }

    internal async Task<Result<McpPageXmlResponse>> ReadXmlAsync(McpPageXmlRequest request, CancellationToken token)
    {
        Result<TranslationXmlReadResult> result = await read.ReadXmlAsync(
            new CommittedPageTextRequest(request.DocumentId, request.PageId, request.PageIndex, request.Revision,
                request.BoxId), token);
        return result.IsSuccess
            ? Result<McpPageXmlResponse>.Success(new McpPageXmlResponse(result.Value.Xml, result.Value.SourceRevision,
                result.Value.TranslationVersion,
                result.Value.Status is { } status
                    ? new McpTranslationStatusProjection(status.TranslatedBoxCount, status.TotalBoxCount,
                        status.StaleBoxIds, status.SourceTreeRevisionId, status.IsCurrent)
                    : null))
            : Result<McpPageXmlResponse>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    internal async Task<Result<McpPageTranslationResponse>> ReadMarkdownAsync(DocumentInstanceId documentId,
        PageId pageId, CancellationToken token)
    {
        Result<TranslationPageReadResult> result = await read.ReadMarkdownAsync(documentId, pageId, token);
        return result.IsSuccess
            ? Result<McpPageTranslationResponse>.Success(new McpPageTranslationResponse(result.Value.PageId,
                result.Value.DocumentId, result.Value.PageLabel, result.Value.PageIndex, result.Value.Markdown,
                result.Value.RevisionId,
                new McpTranslationStatusProjection(result.Value.Status.TranslatedBoxCount,
                    result.Value.Status.TotalBoxCount, result.Value.Status.StaleBoxIds,
                    result.Value.Status.SourceTreeRevisionId, result.Value.Status.IsCurrent)))
            : Result<McpPageTranslationResponse>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }
}
