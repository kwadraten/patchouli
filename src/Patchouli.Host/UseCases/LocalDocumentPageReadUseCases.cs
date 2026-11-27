using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Host.UseCases;

internal sealed class LocalDocumentPageReadUseCases(McpReadApi projection, IPageContentUseCases content)
    : IDocumentPageReadUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    public Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => ReadNavigationAsync(projection, documentId, cancellationToken),
            cancellationToken);
    }

    internal static async Task<Result<DocumentPageNavigation>> ReadNavigationAsync(IMcpReadApi projection,
        DocumentInstanceId documentId, CancellationToken token)
    {
        // One adapter of the EXISTING outline, shared by source/map/translation navigation.
        Result<McpDocumentOutlineResponse> outline =
            await projection.GetDocumentOutlineAsync(documentId, token).ConfigureAwait(false);
        return outline.IsFailure
            ? Result<DocumentPageNavigation>.Failure(outline.ErrorCode!, outline.ErrorMessage!)
            : Result<DocumentPageNavigation>.Success(new DocumentPageNavigation(outline.Value.DocumentInstanceId,
                outline.Value.Title, outline.Value.Revision,
                outline.Value.Pages.Select(page =>
                    new DocumentPageNavigationEntry(page.PageId, page.PageLabel, page.PageIndex, page.Uri)).ToArray(),
                outline.Value.ItemId));
    }

    public Task<Result<CommittedPageText>> ReadTextAsync(CommittedPageTextRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            // Match the old historical-selection error contract before using the delivered read.
            if (request.Revision is { } historical)
            {
                Result<DocumentTreeRevision> current = await content
                    .GetCurrentRevisionAsync(request.DocumentId, request.PageId, cancellationToken)
                    .ConfigureAwait(false);
                if (current.IsFailure)
                {
                    return Result<CommittedPageText>.Failure(current.ErrorCode!, current.ErrorMessage!);
                }

                Result<IReadOnlyList<DocumentTreeRevision>> history = await content
                    .ListRevisionsAsync(request.DocumentId, request.PageId, cancellationToken)
                    .ConfigureAwait(false);
                if (history.IsFailure || !history.Value.Any(row => row.TreeRevisionId == historical))
                {
                    return Result<CommittedPageText>.Failure(AppErrorCodes.NotFound,
                        "Revision does not belong to this page.");
                }
            }

            Result<PageContentSnapshot> read = await content
                .ReadAsync(
                    new PageContentRead(request.DocumentId, request.PageId, request.Revision,
                        AllowHistory: request.Revision is not null), cancellationToken).ConfigureAwait(false);
            if (read.IsFailure)
            {
                return Result<CommittedPageText>.Failure(read.ErrorCode!, read.ErrorMessage!);
            }

            // MCP consumes this immutable committed snapshot, not the UI's latest-publication cursor.
            // An independent read of the same revision must not invalidate another fetch.
            Result<McpPageXmlResponse> xml = await projection.ProjectCommittedPageXmlAsync(new McpPageXmlRequest(
                    request.DocumentId, request.PageId,
                    request.PageIndex,
                    Revision: request.Revision, BoxId: request.BoxId), read.Value.RevisionId, read.Value.Boxes,
                cancellationToken).ConfigureAwait(false);
            return xml.IsFailure
                ? Result<CommittedPageText>.Failure(xml.ErrorCode!, xml.ErrorMessage!)
                : Result<CommittedPageText>.Success(new CommittedPageText(xml.Value.Xml, xml.Value.SourceRevision));
        }, cancellationToken);
    }
}
