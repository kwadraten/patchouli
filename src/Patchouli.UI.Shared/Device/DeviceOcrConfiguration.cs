using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

public sealed record DeviceOcrSelections(
    string? DocumentPresetId,
    string? PagePresetId,
    string? RegionPresetId,
    bool EnableDifferentOcrPresetsParallel);

public sealed record DeviceOcrComponentOption(string Id, string DisplayName);

public sealed record DeviceOcrRegistryMetadata(
    IReadOnlyList<DeviceOcrComponentOption> Engines,
    IReadOnlyList<DeviceOcrComponentOption> TextLayerProviders);

public sealed record DeviceOcrPresetOption(string PresetId, string Label, string EngineId);

/// <summary>Caller-supplied current-Library configuration capability. No versions, frozen payloads or locations.</summary>
public interface IDeviceOcrConfigurationScope
{
    DeviceOcrRegistryMetadata ReadRegistryMetadata();
    Task EnsureDefaultsAsync(CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<DeviceOcrPresetOption>>> ReadPresetOptionsAsync(
        CancellationToken cancellationToken = default);

    Task<Result<DeviceOcrSelections>> ReadSelectionsAsync(CancellationToken cancellationToken = default);

    Task<Result> SaveSelectionsAsync(IReadOnlyDictionary<OcrScope, OcrPresetId?> writes, bool? parallel,
        CancellationToken cancellationToken = default);

    Task NotifySelectionsChangedAsync();
}
