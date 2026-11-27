using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;

namespace Patchouli.Core.Import;

public sealed record PdfScanResult(
    IReadOnlyList<PdfCandidate> Candidates,
    int TotalCount,
    string ScanRoot,
    IReadOnlyList<FileSearchRootIssue>? SkippedDirectories = null,
    IReadOnlyList<FileSearchRootIssue>? SkippedFiles = null,
    IReadOnlyList<FileSearchRootExcludedEntry>? ExcludedEntries = null,
    string RootStatus = FileSearchRootStatuses.Available,
    string ScanStatus = FileSearchRootScanStatuses.Complete);

public sealed record PdfImportRequest(
    string PdfPath,
    string? Title,
    string? Authors,
    int? PageCount,
    PeerImportOperation? Operation = null);

public sealed record PdfImportPageFailure(int PageIndex, string ErrorMessage);

public sealed record PdfImportResult(
    bool Success,
    string? ErrorMessage,
    string? Status,
    string? CreatedItemId,
    string? CreatedFileAssetId,
    string? CreatedDocumentInstanceId,
    int PageCount = 0,
    int FailedPageCount = 0,
    IReadOnlyList<PdfImportPageFailure>? PageFailures = null,
    PeerImportReceipt? Receipt = null,
    string? ErrorCode = null)
{
    public bool IsDuplicate => Status is "already_imported" or "already_imported_deleted";
}

/// <summary>Issue #59 M3: attach the PDF as a document of an existing item (not a new item).</summary>
public sealed record PdfAttachmentRequest(
    ItemId ItemId,
    string PdfPath,
    string? Title = null);

/// <summary>Attachment-mode outcome of <c>AttachPdfAsync</c>.</summary>
/// <param name="Status"><see cref="PdfAttachmentImportStatuses.Attached"/> or
/// <see cref="PdfAttachmentImportStatuses.AlreadyAttached"/> on success; on failure
/// <see cref="PdfAttachmentImportStatuses.Conflict"/> for content owned by another item,
/// otherwise null.</param>
public sealed record PdfAttachmentResult(
    bool Success,
    string? ErrorMessage,
    string? Status,
    DocumentInstanceId? DocumentInstanceId,
    int PageCount = 0,
    int FailedPageCount = 0,
    IReadOnlyList<PdfImportPageFailure>? PageFailures = null);

public static class PdfAttachmentImportStatuses
{
    public const string Attached = "attached";
    public const string AlreadyAttached = "already_attached";

    /// <summary>
    /// Upstream-compatible stable code (issue #59 M3): the same content is already attached to a
    /// different item. Surfaced unchanged through the capture error vocabulary.
    /// </summary>
    public const string Conflict = "FILE_ALREADY_OWNED";
}
