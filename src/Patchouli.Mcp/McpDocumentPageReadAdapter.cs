using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases.Documents;

namespace Patchouli.Mcp;

/// <summary>Protocol-shape adapter only: no extraction, rendering, edit or Host service fallback.</summary>
internal sealed class McpDocumentPageReadAdapter(IDocumentPageReadUseCases pages)
{
    public async Task<Result<McpDocumentOutlineResponse>> GetDocumentOutlineAsync(DocumentInstanceId document,
        CancellationToken token)
    {
        return ToOutline(await pages.GetPagesAsync(document, token).ConfigureAwait(false));
    }

    internal static Result<McpDocumentOutlineResponse> ToOutline(Result<DocumentPageNavigation> result)
    {
        return result.IsFailure
            ? Result<McpDocumentOutlineResponse>.Failure(result.ErrorCode!, result.ErrorMessage!)
            : Result<McpDocumentOutlineResponse>.Success(new McpDocumentOutlineResponse(result.Value.DocumentId,
                result.Value.Title, result.Value.Revision,
                result.Value.Pages.Select(page => new McpDocumentPageRef(page.PageId, page.Label, page.Index, page.Uri))
                    .ToArray(), result.Value.ItemId));
    }

    public async Task<Result<McpPageXmlResponse>> GetPageXmlAsync(McpPageXmlRequest request, CancellationToken token)
    {
        Result<CommittedPageText> result = await pages
            .ReadTextAsync(
                new CommittedPageTextRequest(request.DocumentId, request.PageId, request.PageIndex, request.Revision,
                    request.BoxId), token).ConfigureAwait(false);
        return result.IsFailure
            ? Result<McpPageXmlResponse>.Failure(result.ErrorCode!, result.ErrorMessage!)
            : Result<McpPageXmlResponse>.Success(new McpPageXmlResponse(result.Value.Xml, result.Value.SourceRevision));
    }
}
