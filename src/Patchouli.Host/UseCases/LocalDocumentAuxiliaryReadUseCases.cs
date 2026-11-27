using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.UseCases.Documents;

namespace Patchouli.Host.UseCases;

internal sealed class LocalDocumentMapReadUseCases(IMcpReadApi read) : IDocumentMapReadUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    public Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(
            () => LocalDocumentPageReadUseCases.ReadNavigationAsync(read, documentId, cancellationToken),
            cancellationToken);
    }

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<DocumentMapReadResult>> ReadAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<string> result = await read.GetDocumentMapYamlAsync(documentId, cancellationToken);
            return result.IsSuccess
                ? Result<DocumentMapReadResult>.Success(new DocumentMapReadResult(result.Value))
                : Result<DocumentMapReadResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }, cancellationToken);
    }
}

internal sealed class LocalTranslationReadUseCases(IMcpReadApi read) : ITranslationReadUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    public Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(
            () => LocalDocumentPageReadUseCases.ReadNavigationAsync(read, documentId, cancellationToken),
            cancellationToken);
    }

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<TranslationDocumentReadResult>> GetStatusAsync(DocumentInstanceId documentId,
        string? query = null, CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<McpTranslationOutlineResponse> result =
                await read.GetTranslationOutlineAsync(documentId, query, cancellationToken);
            return result.IsSuccess
                ? Result<TranslationDocumentReadResult>.Success(new TranslationDocumentReadResult(
                    result.Value.DocumentInstanceId, result.Value.Title,
                    result.Value.Pages.Select(page => new TranslationPageStatusRow(page.PageId, page.PageLabel,
                        page.PageIndex, page.TranslatedBoxCount, page.TotalBoxCount, page.Status, page.Uri)).ToArray(),
                    result.Value.ItemId))
                : Result<TranslationDocumentReadResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }, cancellationToken);
    }

    public Task<Result<TranslationXmlReadResult>> ReadXmlAsync(CommittedPageTextRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<McpPageXmlResponse> result = await read.GetTranslationXmlReadOnlyAsync(
                new McpPageXmlRequest(request.DocumentId, request.PageId, request.PageIndex, true, request.Revision,
                    request.BoxId),
                cancellationToken);
            return result.IsSuccess
                ? Result<TranslationXmlReadResult>.Success(new TranslationXmlReadResult(result.Value.Xml,
                    result.Value.SourceRevision,
                    result.Value.TranslationVersion,
                    result.Value.Translation is { } status
                        ? new TranslationPageReadStatus(status.TranslatedBoxCount, status.TotalBoxCount,
                            status.StaleBoxIds,
                            status.SourceTreeRevisionId, status.IsCurrent)
                        : null))
                : Result<TranslationXmlReadResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }, cancellationToken);
    }

    public Task<Result<TranslationPageReadResult>> ReadMarkdownAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<McpPageTranslationResponse> result =
                await read.GetTranslationMarkdownReadOnlyAsync(new McpPageTranslationRequest(documentId, pageId),
                    cancellationToken);
            return result.IsSuccess
                ? Result<TranslationPageReadResult>.Success(new TranslationPageReadResult(result.Value.PageId,
                    result.Value.DocumentInstanceId,
                    result.Value.PageLabel, result.Value.PageIndex,
                    result.Value.Markdown, result.Value.TreeRevisionId,
                    new TranslationPageReadStatus(result.Value.Status.TranslatedBoxCount,
                        result.Value.Status.TotalBoxCount,
                        result.Value.Status.StaleBoxIds, result.Value.Status.SourceTreeRevisionId,
                        result.Value.Status.IsCurrent)))
                : Result<TranslationPageReadResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }, cancellationToken);
    }
}
