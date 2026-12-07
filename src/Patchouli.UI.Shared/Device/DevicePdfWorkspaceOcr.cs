using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Core.Search;

namespace Patchouli.UI.Device;

public sealed record DevicePdfRegionOcrCandidate(
    PageId PageId,
    NormalizedBBox BBox,
    string BoxType,
    DocumentBoxPayload Payload,
    int? HeadingLevel,
    double? Confidence);

public sealed record DevicePdfPageEditOcrResult(
    DocumentTreeRevisionId WorkingTreeRevisionId,
    int RunCount,
    bool UsedLogicalPages);

public sealed record DevicePdfPageTranslation(
    string Markdown,
    IReadOnlyList<MarkdownSourceMapEntry> SourceMap,
    MarkdownDocumentModel Document);

/// <summary>In-process operations bound to the local Host that supplied the PDF workspace.</summary>
public interface IDevicePdfWorkspace
{
    /// <summary>The region stays in the unrotated page basis. Rotation is the captured viewport angle.</summary>
    Task<Result<DevicePdfRegionOcrCandidate>> RecognizeRegionAsync(
        DocumentInstanceId documentId, OcrPresetId presetId, PageId pageId, NormalizedBBox region,
        int rotationDegrees, CancellationToken cancellationToken);

    Task<Result<DevicePdfPageEditOcrResult>> RunPageEditOcrAsync(
        OcrPresetId presetId, PageEditSessionId sessionId, int rotationDegrees, CancellationToken cancellationToken);

    Task ReleaseDocumentSessionAsync(DocumentInstanceId documentId);

    Task<string?> ReadChangedSourceWarningAsync(DocumentInstanceId documentId, CancellationToken cancellationToken);

    Task<Result<int>> UpdateUserRotationAsync(PageId pageId, int rotationDegrees, CancellationToken cancellationToken);

    Task<Result<SearchResultPage>> SearchBookAsync(SearchRequest request, CancellationToken cancellationToken);

    Task<DevicePdfPageTranslation?> ReadPageTranslationAsync(DocumentInstanceId documentId, PageId pageId);
}
