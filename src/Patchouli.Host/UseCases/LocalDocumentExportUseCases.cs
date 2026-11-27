using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Translation;
using Patchouli.UseCases.Documents;

namespace Patchouli.Host.UseCases;

internal sealed class LocalDocumentExportUseCases(
    IDocumentInstanceService documents,
    TranslationDocumentExporter exporter)
    : IDocumentExportUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    public Task<Result<DocumentExportPayload>> ExportMarkdownAsync(DocumentInstanceId documentId,
        DocumentExportMode mode,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            if (documentId.Value == Guid.Empty)
            {
                return Result<DocumentExportPayload>.Failure(DocumentExportErrors.NoDocument,
                    "No document was selected for export.");
            }

            if (!Enum.IsDefined(mode))
            {
                return Result<DocumentExportPayload>.Failure(AppErrorCodes.ValidationFailed,
                    "Unknown document export mode.");
            }

            try
            {
                Result<DocumentInstance> document = await documents
                    .GetDocumentInstanceAsync(documentId, cancellationToken)
                    .ConfigureAwait(false);
                if (document.IsFailure)
                {
                    return Result<DocumentExportPayload>.Failure(document.ErrorCode == AppErrorCodes.NotFound
                        ? DocumentExportErrors.UnknownDocument
                        : DocumentExportErrors.ExportFailed, document.ErrorMessage!);
                }

                TranslationExportMode legacyMode = mode switch
                {
                    DocumentExportMode.Source => TranslationExportMode.Source,
                    DocumentExportMode.Translation => TranslationExportMode.Translation,
                    _ => TranslationExportMode.Bilingual
                };
                Result<string> rendered = await exporter.ExportMarkdownAsync(documentId, legacyMode, cancellationToken)
                    .ConfigureAwait(false);
                if (rendered.IsFailure)
                {
                    return Result<DocumentExportPayload>.Failure(DocumentExportErrors.ExportFailed,
                        rendered.ErrorMessage!);
                }

                if (string.IsNullOrWhiteSpace(rendered.Value))
                {
                    return Result<DocumentExportPayload>.Failure(DocumentExportErrors.NoContent,
                        "Document has no committed content to export.");
                }

                return Result<DocumentExportPayload>.Success(new DocumentExportPayload(rendered.Value));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return Result<DocumentExportPayload>.Failure(DocumentExportErrors.ExportFailed, error.Message);
            }
        }, cancellationToken);
    }

    public Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }
}
