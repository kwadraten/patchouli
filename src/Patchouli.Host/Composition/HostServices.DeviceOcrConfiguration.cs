using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Ocr;
using Patchouli.Host.Settings;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public IDeviceOcrConfigurationScope DeviceOcrConfiguration => new OcrConfigurationScope(OcrSelections,
        OcrPresets, OcrEngineRuntime, OcrDefaults, () => GetOcrQueueAsync());

    // Host compatibility glue for the already-resolved, path-bearing composition-row pipeline.
    // Only the path-free picker metadata leaves this projection.
    public IReadOnlyList<DeviceOcrPresetOption> ProjectOcrPresetOptions(
        IEnumerable<(OcrPreset Preset, OcrPresetVersion? Version)> resolved)
    {
        return resolved.Select(item => ProjectOcrPresetOption(item.Preset, item.Version))
            .OfType<DeviceOcrPresetOption>().ToArray();
    }

    private static DeviceOcrPresetOption? ProjectOcrPresetOption(OcrPreset preset, OcrPresetVersion? version)
    {
        return !preset.Archived && version is not null
            ? new DeviceOcrPresetOption(preset.PresetId.ToString(), $"{preset.Name} ({version.EngineId})",
                version.EngineId)
            : null;
    }

    private sealed class OcrConfigurationScope(
        OcrPresetSelectionService selections,
        IOcrPresetService presets,
        OcrExtensionEngineRuntime registry,
        OcrPresetDefaults defaults,
        Func<Task<Result<IOcrQueueScheduler>>> queue) : IDeviceOcrConfigurationScope
    {
        public Task EnsureDefaultsAsync(CancellationToken cancellationToken = default)
        {
            return defaults.EnsureDefaultsAsync(cancellationToken);
        }

        public DeviceOcrRegistryMetadata ReadRegistryMetadata()
        {
            return new DeviceOcrRegistryMetadata(
                registry.ListDefinitions().Where(definition => !definition.IsDevelopmentOnly)
                    .Select(definition => new DeviceOcrComponentOption(definition.EngineId, definition.DisplayName))
                    .ToArray(),
                registry.ListTextLayerDefinitions().Select(provider =>
                    new DeviceOcrComponentOption(provider.ProviderId, provider.DisplayName)).ToArray());
        }

        public async Task<Result<DeviceOcrSelections>> ReadSelectionsAsync(
            CancellationToken cancellationToken = default)
        {
            Result<OcrPresetSelections> stored = await selections.ReadStoredSelectionsAsync(cancellationToken);
            return stored.IsSuccess
                ? Result<DeviceOcrSelections>.Success(AppSettingsPresentationOwner.ProjectOcrSelections(stored.Value))
                : Result<DeviceOcrSelections>.Failure(stored.ErrorCode!, stored.ErrorMessage!);
        }

        // The existing service validates every id against its Library before ONE shared-file gated mutation.
        public Task<Result> SaveSelectionsAsync(IReadOnlyDictionary<OcrScope, OcrPresetId?> writes, bool? parallel,
            CancellationToken cancellationToken = default)
        {
            return selections.SaveSettingsAsync(writes, parallel, cancellationToken);
        }

        public async Task NotifySelectionsChangedAsync()
        {
            Result<IOcrQueueScheduler> ready = await queue();
            if (ready.IsSuccess)
            {
                ready.Value.WakeScheduler();
            }
        }

        public async Task<Result<IReadOnlyList<DeviceOcrPresetOption>>> ReadPresetOptionsAsync(
            CancellationToken cancellationToken = default)
        {
            Result<IReadOnlyList<OcrPreset>> list = await presets.ListPresetsAsync(true, cancellationToken);
            if (list.IsFailure)
            {
                return Result<IReadOnlyList<DeviceOcrPresetOption>>.Failure(list.ErrorCode!, list.ErrorMessage!);
            }

            List<DeviceOcrPresetOption> options = [];
            foreach (OcrPreset preset in list.Value.Where(preset => !preset.Archived))
            {
                if (preset.CurrentVersionId is not { } id)
                {
                    continue;
                }

                Result<OcrPresetVersion> version = await presets.GetPresetVersionAsync(id, cancellationToken);
                if (version.IsSuccess && ProjectOcrPresetOption(preset, version.Value) is { } option)
                {
                    options.Add(option);
                }
            }

            return Result<IReadOnlyList<DeviceOcrPresetOption>>.Success(options);
        }
    }
}
