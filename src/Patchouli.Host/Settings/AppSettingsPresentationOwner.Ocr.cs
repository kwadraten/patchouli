using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Host.Settings;

public sealed partial class AppSettingsPresentationOwner
{
    public DeviceOcrSelections EmptyOcrSelections => ProjectOcrSelections(OcrPresetSelections.Empty);

    internal static DeviceOcrSelections ProjectOcrSelections(OcrPresetSelections value)
    {
        return new DeviceOcrSelections(value.DocumentPresetId, value.PagePresetId, value.RegionPresetId,
            value.EnableDifferentOcrPresetsParallel);
    }

    public DeviceOcrRegistryMetadata ReadOcrRegistry(IDeviceOcrConfigurationScope scope)
    {
        return scope.ReadRegistryMetadata();
    }

    public Task EnsureOcrDefaultsAsync(IDeviceOcrConfigurationScope scope,
        CancellationToken cancellationToken = default)
    {
        return scope.EnsureDefaultsAsync(cancellationToken);
    }

    public Task<Result<IReadOnlyList<DeviceOcrPresetOption>>> ReadOcrPresetOptionsAsync(
        IDeviceOcrConfigurationScope scope, CancellationToken cancellationToken = default)
    {
        return scope.ReadPresetOptionsAsync(cancellationToken);
    }

    public Task<Result<DeviceOcrSelections>> ReadOcrSelectionsAsync(IDeviceOcrConfigurationScope scope,
        CancellationToken cancellationToken = default)
    {
        return scope.ReadSelectionsAsync(cancellationToken);
    }

    public Task<Result> SaveOcrSelectionsAsync(IDeviceOcrConfigurationScope scope,
        IReadOnlyDictionary<OcrScope, OcrPresetId?> writes, bool? parallel,
        CancellationToken cancellationToken = default)
    {
        return scope.SaveSelectionsAsync(writes, parallel, cancellationToken);
    }

    // Kept separate: the page updates its successful persisted baseline before waking the queue, as before.
    public Task NotifyOcrSelectionsChangedAsync(IDeviceOcrConfigurationScope scope)
    {
        return scope.NotifySelectionsChangedAsync();
    }
}
