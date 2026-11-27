using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Documents;

public enum DocumentExportMode
{
    Source,
    Translation,
    Bilingual
}

public sealed record DocumentExportPayload(string Markdown);

public static class DocumentExportErrors
{
    public const string NoDocument = "document_export_no_document";
    public const string UnknownDocument = "document_export_unknown_document";
    public const string ExportFailed = "document_export_failed";
    public const string NoContent = "document_export_no_content";
}

/// <summary>Committed text only: no edit session, page snapshot, media/native handle or destination path.</summary>
public interface IDocumentExportUseCases
{
    Task<Result<DocumentExportPayload>> ExportMarkdownAsync(DocumentInstanceId documentId, DocumentExportMode mode,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableDocumentExport : IDocumentExportUseCases
{
    public static UnavailableDocumentExport Instance { get; } = new();

    public Task<Result<DocumentExportPayload>> ExportMarkdownAsync(DocumentInstanceId documentId,
        DocumentExportMode mode,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentExportPayload>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Document export is unavailable in this Library session."));
    }
}
