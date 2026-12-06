using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

public sealed record DeviceOcrPresetVersion(
    OcrPresetVersionId VersionId,
    string EngineId,
    bool ApplyOnSuccess,
    string? MissingTextPolicy);

public sealed record DeviceOcrPresetComposition(
    string EngineId,
    string? TextLayerProviderId,
    bool EngineAvailable,
    bool ProviderAvailable,
    bool IsValid,
    string? ParseError);

public sealed record DeviceOcrPresetRow(
    OcrPresetId PresetId,
    string Name,
    string? Description,
    bool Archived,
    DeviceOcrPresetVersion? Version,
    DeviceOcrPresetComposition? Composition,
    string? VersionReadError = null);

public sealed record DeviceOcrPresetListing(
    IReadOnlyList<DeviceOcrPresetRow> Rows,
    IReadOnlyList<DeviceOcrPresetOption> Options);

public sealed record DeviceOcrPresetEdit(
    OcrPresetId? PresetId,
    OcrPresetVersionId? BaselineVersionId,
    string Name,
    string? Description,
    string EngineId,
    string? TextLayerProviderId,
    bool ApplyOnSuccess,
    string MissingTextPolicy,
    bool CaptureNewVersion);

public sealed record DeviceOcrPresetSaveResult(Result<DeviceOcrPresetRow> Result, bool CaptureFailed = false);

public enum DeviceOcrComponentKind
{
    LayoutRecognition,
    Ocr,
    PdfTextLayer
}

public enum DeviceOcrComponentStatus
{
    BuiltIn,
    Active,
    ActiveSourceChanged,
    Unactivated,
    SourceInvalid,
    MissingPackage
}

public sealed record DeviceOcrComponent(
    string Id,
    string Name,
    string Summary,
    string? Version,
    string? ExtensionId,
    DeviceOcrComponentStatus Status,
    bool IsCustom,
    bool HasCredential = false,
    string? SourceReadError = null);

/// <summary>OCR settings for one Library session. The Host owns frozen version payloads and package sources.</summary>
public interface IDeviceOcrSettings
{
    IDeviceOcrConfigurationScope Configuration { get; }

    Task<Result<DeviceOcrPresetListing>> ReadPresetRowsAsync(CancellationToken cancellationToken = default);

    Task<DeviceOcrPresetSaveResult> SavePresetRowAsync(DeviceOcrPresetEdit edit,
        DeviceMinerUPresetPreferences minerU, CancellationToken cancellationToken = default);

    Task<Result> ArchivePresetAsync(OcrPresetId presetId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DeviceOcrComponent>> ReadComponentCatalogAsync(DeviceOcrComponentKind kind,
        CancellationToken cancellationToken = default);
}
