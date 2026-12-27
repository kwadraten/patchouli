using Patchouli.Core.Bibliography;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Time;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Files;
using Patchouli.Infrastructure.Import;
using Patchouli.Ocr;

namespace Patchouli.Infrastructure.Workflows;

public sealed class PdfImportWorkflow : IPdfImportWorkflow
{
    internal const double DefaultMaxFailedPageRatio = 0.2;

    private readonly ImportBatchWriter _batchWriter;
    private readonly IPdfMetadataReader _pdfMetadataReader;
    private readonly IClock _clock;
    private readonly ILibraryIdentityService _libraryIdentityService;
    private readonly IFileFingerprintService _fingerprintService;
    private readonly IItemTypeInferenceService? _itemTypeInferenceService;
    private readonly IHostActivityTracker? _activityTracker;
    private readonly CancellationToken _hostLifetime;
    private readonly IPdfPageInfoReader? _pageInfoReader;
    private readonly double _maxFailedPageRatio;

    public PdfImportWorkflow(
        ImportBatchWriter batchWriter,
        IPdfMetadataReader pdfMetadataReader,
        IClock clock,
        ILibraryIdentityService libraryIdentityService,
        IFileFingerprintService? fingerprintService = null,
        IItemTypeInferenceService? itemTypeInferenceService = null,
        IHostActivityTracker? activityTracker = null,
        CancellationToken hostLifetime = default,
        IPdfPageInfoReader? pageInfoReader = null,
        double? maxFailedPageRatio = null)
    {
        _batchWriter = batchWriter;
        _pdfMetadataReader = pdfMetadataReader;
        _clock = clock;
        _libraryIdentityService = libraryIdentityService;
        _fingerprintService = fingerprintService ?? new FileFingerprintService();
        _itemTypeInferenceService = itemTypeInferenceService;
        _activityTracker = activityTracker;
        _hostLifetime = hostLifetime;
        _pageInfoReader = pageInfoReader;
        _maxFailedPageRatio = maxFailedPageRatio ?? DefaultMaxFailedPageRatio;
    }

    public async Task<PdfImportResult> ImportPdfAsync(
        PdfImportRequest request,
        CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource linkedCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _hostLifetime);
        cancellationToken = linkedCancellation.Token;
        if (OperatingSystem.IsMacOS())
        {
            Result<string> prepared =
                await MacOSNativeFileAccessAdapter.PrepareImportAsync(request.PdfPath, cancellationToken);
            if (prepared.IsFailure)
            {
                return new PdfImportResult(false, prepared.ErrorMessage, null, null, null, null);
            }

            request = request with { PdfPath = prepared.Value };
        }

        if (!File.Exists(request.PdfPath))
        {
            return new PdfImportResult(false, "PDF file was not found at the specified path.", null, null, null, null);
        }

        using IActivityScope? activity = _activityTracker?.BeginScope(
            "导入 PDF",
            HostActivityKind.Import,
            Path.GetFileName(request.PdfPath));

        Result<LibraryMetadata> libraryResult =
            await _libraryIdentityService.GetCurrentLibraryAsync(cancellationToken);
        if (libraryResult.IsFailure)
        {
            return new PdfImportResult(false, libraryResult.ErrorMessage, null, null, null, null);
        }

        string normalizedPath = Path.GetFullPath(request.PdfPath);
        Result<FileFingerprint> fingerprintResult =
            await _fingerprintService.GetFileMetadataAsync(normalizedPath, cancellationToken);
        if (fingerprintResult.IsFailure)
        {
            return new PdfImportResult(false, fingerprintResult.ErrorMessage, null, null, null, null);
        }

        if (string.IsNullOrWhiteSpace(fingerprintResult.Value.FullBlake3))
        {
            return new PdfImportResult(false, "Automatic import requires verified file content.", null, null, null,
                null);
        }

        DateTimeOffset now = _clock.UtcNow.ToUniversalTime();
        FileFingerprint fingerprint = fingerprintResult.Value;
        FileAsset fileAsset = new(
            FileAssetService.CreateFileAssetId(fingerprint.FullBlake3),
            libraryResult.Value.LibraryId,
            normalizedPath,
            fingerprint.FileName,
            fingerprint.SizeBytes,
            fingerprint.MtimeUtc,
            fingerprint.QuickHash,
            fingerprint.FullBlake3,
            null,
            null,
            FileAssetStatus.Available,
            now,
            now);

        // Operation-aware imports reach the SAME commit transaction even on reuse, so the receipt
        // cannot lag the item/document/revision. Legacy callers keep their existing optimistic path.
        Result<FileImportOwner?> existing = request.Operation is null
            ? await _batchWriter.TryReuseAsync(fileAsset, normalizedPath, now, cancellationToken)
            : Result<FileImportOwner?>.Success(null);
        if (existing.IsFailure)
        {
            return new PdfImportResult(false, existing.ErrorMessage, null, null, null, null);
        }

        if (existing.Value is { } owner)
        {
            return AlreadyImported(owner);
        }

        int? pageCount;
        IReadOnlyList<PdfPageInfoResult>? pageInfoResults;
        try
        {
            pageCount = request.PageCount ??
                        await _pdfMetadataReader.GetPageCountAsync(normalizedPath, cancellationToken);
            if (pageCount is null or <= 0)
            {
                return new PdfImportResult(false, "Could not determine page count for this PDF.", null, null, null,
                    null);
            }

            pageInfoResults = _pageInfoReader is null
                ? null
                : await _pageInfoReader.GetPageInfosAsync(normalizedPath, cancellationToken);
        }
        catch (PdfiumDocumentException exception)
        {
            return new PdfImportResult(false, DescribePdfiumFailure(exception), null, null, null, null);
        }

        DocumentInstanceId documentInstanceId = DocumentInstanceId.New();
        List<PdfImportPageFailure> failures = [];
        List<PdfImportPagePlaceholder> placeholders = [];
        List<Page> pages = new(pageCount.Value);
        for (int pageIndex = 0; pageIndex < pageCount.Value; pageIndex++)
        {
            PdfPageInfoResult? infoResult = pageInfoResults is { Count: > 0 } && pageIndex < pageInfoResults.Count
                ? pageInfoResults[pageIndex]
                : null;
            if (infoResult is { Success: true, Info: { } info })
            {
                pages.Add(CreatePage(documentInstanceId, pageIndex, info.Width, info.Height, info.Rotation, now));
                continue;
            }

            pages.Add(CreatePage(documentInstanceId, pageIndex, null, null, 0, now));
            if (infoResult is { Success: false })
            {
                string reason = string.IsNullOrWhiteSpace(infoResult.ErrorMessage)
                    ? "Page info could not be read."
                    : infoResult.ErrorMessage;
                failures.Add(new PdfImportPageFailure(pageIndex, reason));
                placeholders.Add(new PdfImportPagePlaceholder(
                    pageIndex, DocumentBoxDiagnosticCodes.ImportPagePlaceholder, reason));
            }
        }

        int failedCount = failures.Count;
        if (failedCount > 0 && (double)failedCount / pageCount.Value > _maxFailedPageRatio)
        {
            double ratio = (double)failedCount / pageCount.Value;
            return new PdfImportResult(
                false,
                $"Import failed: {failedCount} of {pageCount.Value} pages failed " +
                $"(failure ratio {ratio:0.###} exceeds the maximum failed page ratio {_maxFailedPageRatio:0.###}).",
                null, null, null, null,
                pageCount.Value, failedCount, failures);
        }

        string title = !string.IsNullOrWhiteSpace(request.Title)
            ? request.Title.Trim()
            : Path.GetFileNameWithoutExtension(request.PdfPath);

        string? creatorsJson = !string.IsNullOrWhiteSpace(request.Authors)
            ? $@"[{{""name"":""{request.Authors.Trim()}""}}]"
            : null;

        (ItemMetadata item, IReadOnlyList<ItemCreatorInput> creators, IReadOnlyList<ItemDateInput> dates) =
            ItemService.CreateItemMetadata(
                libraryResult.Value.LibraryId,
                new CreateItemRequest("general", title, CreatorsJson: creatorsJson),
                now);

        DocumentInstance documentInstance = new(
            documentInstanceId,
            item.ItemId,
            fileAsset.FileAssetId,
            title,
            DocumentInstanceType.PrimaryScan,
            true,
            DocumentInstanceStatus.Active,
            now,
            now);

        PdfImportBatch batch = new(
            now,
            fileAsset,
            normalizedPath,
            item,
            creators,
            dates,
            documentInstance,
            pages,
            placeholders, request.Operation);

        Result<PdfImportCommitResult> commitResult = await _batchWriter.CommitAsync(batch, cancellationToken);
        if (commitResult.IsFailure)
        {
            return new PdfImportResult(
                false, commitResult.ErrorMessage, null, null, null, null,
                pageCount.Value, failedCount, failures, ErrorCode: commitResult.ErrorCode);
        }

        if (commitResult.Value.Receipt is { } receipt && (receipt.Reused || receipt.ItemId != item.ItemId))
        {
            return new PdfImportResult(true, null, receipt.ImportStatus, receipt.ItemId.ToString(),
                commitResult.Value.FileAssetId.ToString(), receipt.DocumentInstanceId.ToString(),
                receipt.PageCount, Receipt: receipt);
        }

        if (commitResult.Value.ExistingOwner is { } committedOwner)
        {
            return AlreadyImported(committedOwner);
        }

        if (_itemTypeInferenceService is not null)
        {
            (string SuggestedType, double Confidence, string EvidenceSummary)? inferredType =
                InferTypeFromFileName(request.PdfPath);
            if (inferredType is not null)
            {
                await _itemTypeInferenceService.SuggestAsync(
                    item.ItemId,
                    inferredType.Value.SuggestedType,
                    inferredType.Value.Confidence,
                    ItemTypeInferenceSources.FileNameHeuristic,
                    inferredType.Value.EvidenceSummary,
                    cancellationToken);
            }
        }

        return new PdfImportResult(
            true, null,
            failedCount > 0 ? "imported_with_page_failures" : "imported",
            item.ItemId.ToString(),
            commitResult.Value.FileAssetId.ToString(),
            documentInstance.DocumentInstanceId.ToString(),
            pageCount.Value, failedCount, failures, commitResult.Value.Receipt);
    }

    /// <summary>
    /// Issue #59 M3: the atomic import pipeline in attachment mode. The FileAsset, the document
    /// instance of the EXISTING parent item, every page and the placeholder revisions commit in
    /// one transaction; the parent item's first document becomes its primary document. Content
    /// already attached to the same item is idempotent; the same content attached to another
    /// item fails with <see cref="PdfAttachmentImportStatuses.Conflict"/> without writing.
    /// </summary>
    public async Task<PdfAttachmentResult> AttachPdfAsync(
        PdfAttachmentRequest request,
        CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource linkedCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _hostLifetime);
        cancellationToken = linkedCancellation.Token;
        if (OperatingSystem.IsMacOS())
        {
            Result<string> prepared =
                await MacOSNativeFileAccessAdapter.PrepareImportAsync(request.PdfPath, cancellationToken);
            if (prepared.IsFailure)
            {
                return new PdfAttachmentResult(false, prepared.ErrorMessage, null, null);
            }

            request = request with { PdfPath = prepared.Value };
        }

        if (!File.Exists(request.PdfPath))
        {
            return new PdfAttachmentResult(false, "PDF file was not found at the specified path.", null, null);
        }

        using IActivityScope? activity = _activityTracker?.BeginScope(
            "导入附件",
            HostActivityKind.Import,
            Path.GetFileName(request.PdfPath));

        Result<LibraryMetadata> libraryResult =
            await _libraryIdentityService.GetCurrentLibraryAsync(cancellationToken);
        if (libraryResult.IsFailure)
        {
            return new PdfAttachmentResult(false, libraryResult.ErrorMessage, null, null);
        }

        string normalizedPath = Path.GetFullPath(request.PdfPath);
        Result<FileFingerprint> fingerprintResult =
            await _fingerprintService.GetFileMetadataAsync(normalizedPath, cancellationToken);
        if (fingerprintResult.IsFailure)
        {
            return new PdfAttachmentResult(false, fingerprintResult.ErrorMessage, null, null);
        }

        if (string.IsNullOrWhiteSpace(fingerprintResult.Value.FullBlake3))
        {
            return new PdfAttachmentResult(false, "Attachment import requires verified file content.", null, null);
        }

        DateTimeOffset now = _clock.UtcNow.ToUniversalTime();
        FileFingerprint fingerprint = fingerprintResult.Value;
        FileAsset fileAsset = new(
            FileAssetService.CreateFileAssetId(fingerprint.FullBlake3),
            libraryResult.Value.LibraryId,
            normalizedPath,
            fingerprint.FileName,
            fingerprint.SizeBytes,
            fingerprint.MtimeUtc,
            fingerprint.QuickHash,
            fingerprint.FullBlake3,
            null,
            null,
            FileAssetStatus.Available,
            now,
            now);

        // Read-only owner probe before any heavy work: content owned by another item fails
        // fast, and content already on the target item skips page extraction entirely. The
        // commit re-checks inside its own transaction, so concurrent races stay covered.
        FileImportOwner? owner = await _batchWriter.ProbeOwnerAsync(fileAsset, cancellationToken);
        if (owner is not null &&
            !string.Equals(owner.ItemId, request.ItemId.ToString(), StringComparison.Ordinal))
        {
            return new PdfAttachmentResult(
                false, "The same file content is already attached to another item.",
                PdfAttachmentImportStatuses.Conflict, null);
        }

        List<PdfImportPageFailure> failures = [];
        List<PdfImportPagePlaceholder> placeholders = [];
        List<Page> pages = [];
        if (owner is null)
        {
            int? pageCount;
            IReadOnlyList<PdfPageInfoResult>? pageInfoResults;
            try
            {
                pageCount = await _pdfMetadataReader.GetPageCountAsync(normalizedPath, cancellationToken);
                if (pageCount is null or <= 0)
                {
                    return new PdfAttachmentResult(false, "Could not determine page count for this PDF.", null, null);
                }

                pageInfoResults = _pageInfoReader is null
                    ? null
                    : await _pageInfoReader.GetPageInfosAsync(normalizedPath, cancellationToken);
            }
            catch (PdfiumDocumentException exception)
            {
                return new PdfAttachmentResult(false, DescribePdfiumFailure(exception), null, null);
            }

            DocumentInstanceId documentInstanceId = DocumentInstanceId.New();
            for (int pageIndex = 0; pageIndex < pageCount.Value; pageIndex++)
            {
                PdfPageInfoResult? infoResult = pageInfoResults is { Count: > 0 } && pageIndex < pageInfoResults.Count
                    ? pageInfoResults[pageIndex]
                    : null;
                if (infoResult is { Success: true, Info: { } info })
                {
                    pages.Add(CreatePage(documentInstanceId, pageIndex, info.Width, info.Height, info.Rotation, now));
                    continue;
                }

                pages.Add(CreatePage(documentInstanceId, pageIndex, null, null, 0, now));
                if (infoResult is { Success: false })
                {
                    string reason = string.IsNullOrWhiteSpace(infoResult.ErrorMessage)
                        ? "Page info could not be read."
                        : infoResult.ErrorMessage;
                    failures.Add(new PdfImportPageFailure(pageIndex, reason));
                    placeholders.Add(new PdfImportPagePlaceholder(
                        pageIndex, DocumentBoxDiagnosticCodes.ImportPagePlaceholder, reason));
                }
            }

            int failedCount = failures.Count;
            if (failedCount > 0 && (double)failedCount / pageCount.Value > _maxFailedPageRatio)
            {
                double ratio = (double)failedCount / pageCount.Value;
                return new PdfAttachmentResult(
                    false,
                    $"Attachment import failed: {failedCount} of {pageCount.Value} pages failed " +
                    $"(failure ratio {ratio:0.###} exceeds the maximum failed page ratio {_maxFailedPageRatio:0.###}).",
                    null, null, pageCount.Value, failedCount, failures);
            }
        }

        string title = !string.IsNullOrWhiteSpace(request.Title)
            ? request.Title.Trim()
            : Path.GetFileNameWithoutExtension(request.PdfPath);
        DocumentInstance documentInstance = new(
            pages.Count > 0 ? pages[0].DocumentInstanceId : DocumentInstanceId.New(),
            request.ItemId,
            fileAsset.FileAssetId,
            title,
            DocumentInstanceType.PrimaryScan,
            // The writer decides primary semantics inside the commit transaction from the
            // parent's existing documents; this flag is provisional and overwritten there.
            false,
            DocumentInstanceStatus.Active,
            now,
            now);

        AttachmentImportBatch batch = new(
            now,
            fileAsset,
            normalizedPath,
            request.ItemId,
            documentInstance,
            pages,
            placeholders);

        Result<PdfAttachmentCommitResult> commitResult =
            await _batchWriter.CommitAttachmentAsync(batch, cancellationToken);
        if (commitResult.IsFailure)
        {
            return new PdfAttachmentResult(
                false, commitResult.ErrorMessage,
                commitResult.ErrorCode == PdfAttachmentImportStatuses.Conflict
                    ? PdfAttachmentImportStatuses.Conflict
                    : null,
                null,
                pages.Count, failures.Count, failures);
        }

        return new PdfAttachmentResult(
            true, null,
            commitResult.Value.AlreadyPresent
                ? PdfAttachmentImportStatuses.AlreadyAttached
                : PdfAttachmentImportStatuses.Attached,
            commitResult.Value.DocumentInstanceId,
            pages.Count, failures.Count, failures);
    }

    // Issue #31: page-count failures carry the native PDFium error code, so the import
    // message can name the actual cause. Code 3 is a format error (corrupt / not a PDF),
    // not a lock or busy condition.
    private static string DescribePdfiumFailure(PdfiumDocumentException exception)
    {
        return exception.Code switch
        {
            PdfiumErrorCodes.Password =>
                "This PDF is password-protected and cannot be imported without its password.",
            PdfiumErrorCodes.Format =>
                "This PDF appears to be corrupted or is not a valid PDF file (PDFium format error).",
            PdfiumErrorCodes.File =>
                "This PDF file could not be read (missing, locked by another process, or inaccessible).",
            { } code => $"PDFium could not read this PDF (PDFium error {code}).",
            _ => $"PDFium could not read this PDF: {exception.Message}"
        };
    }

    private static PdfImportResult AlreadyImported(FileImportOwner owner)
    {
        return new PdfImportResult(true, null,
            owner.IsDeleted ? "already_imported_deleted" : "already_imported",
            owner.ItemId, owner.FileAssetId, owner.DocumentInstanceId);
    }

    private static Page CreatePage(
        DocumentInstanceId documentInstanceId,
        int pageIndex,
        double? width,
        double? height,
        int rotation,
        DateTimeOffset now)
    {
        return new Page(
            PageId.New(),
            documentInstanceId,
            pageIndex,
            $"Page {pageIndex + 1}",
            width,
            height,
            rotation,
            0,
            CoordinateBasis.NormalizedPage,
            null,
            null,
            "import",
            null,
            now,
            now);
    }

    private static (string SuggestedType, double Confidence, string EvidenceSummary)? InferTypeFromFileName(
        string pdfPath)
    {
        string fileName = Path.GetFileNameWithoutExtension(pdfPath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string normalized = fileName.Trim().ToLowerInvariant();
        if (normalized.Contains("thesis", StringComparison.Ordinal))
        {
            return ("thesis", 0.92, "Filename contains 'thesis'.");
        }

        if (normalized.Contains("patent", StringComparison.Ordinal))
        {
            return ("patent", 0.92, "Filename contains 'patent'.");
        }

        if (normalized.Contains("proceeding", StringComparison.Ordinal)
            || normalized.Contains("conference", StringComparison.Ordinal))
        {
            return ("paper-conference", 0.8, "Filename suggests conference proceedings.");
        }

        return null;
    }
}
