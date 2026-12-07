namespace Patchouli.Core.Import;

/// <summary>
/// Seam over the atomic PDF import workflow so the shared file import service stays
/// testable without a database. The implementation keeps per-page failure tolerance
/// and threshold rules; callers never bypass them.
/// </summary>
public interface IPdfImportWorkflow
{
    Task<PdfImportResult> ImportPdfAsync(
        PdfImportRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Issue #59 M3: the same atomic import pipeline in attachment mode — FileAsset registration,
    /// the document instance, every page and the placeholder revisions commit in one transaction
    /// against an EXISTING item (the first document of the item becomes its primary document).
    /// Content already attached to the target item is idempotent
    /// (<see cref="PdfAttachmentImportStatuses.AlreadyAttached"/>); the same content attached to
    /// a different item fails with <see cref="PdfAttachmentImportStatuses.Conflict"/> and writes
    /// nothing.
    /// </summary>
    Task<PdfAttachmentResult> AttachPdfAsync(
        PdfAttachmentRequest request,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("This PDF import workflow does not implement attachment mode.");
    }
}
