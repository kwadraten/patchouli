using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Extensions.Contracts;
using Patchouli.Host.Composition;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

public sealed class DeviceOcrSettingsContractTests
{
    private static readonly DeviceMinerUPresetPreferences MinerU =
        new("https://mineru.example", "pipeline", true, false, true, 120);

    [Fact]
    public async Task Preset_edits_keep_the_baseline_on_rename_and_freeze_a_new_version_on_capture()
    {
        using TemporaryAppSettingsFile file = new();
        HostServices services = await StartHostAsync(file.Path);
        try
        {
            (await services.Library.CreateLibraryAsync("OCR settings contract")).IsSuccess.Should().BeTrue();
            IDeviceOcrSettings settings = services.DeviceOcrSettings;
            DeviceOcrPresetEdit draft = new(null, null, "Preset", null, OcrEngineIds.MinerU,
                PdfTextLayerProviderIds.Disabled, false, TextLayerMissingTextPolicies.PageOcr, true);
            DeviceOcrPresetSaveResult created = await settings.SavePresetRowAsync(draft, MinerU);
            created.Result.IsSuccess.Should().BeTrue(created.Result.ErrorMessage);
            DeviceOcrPresetRow initial = created.Result.Value;
            initial.Composition.Should().Be(new DeviceOcrPresetComposition(OcrEngineIds.MinerU,
                PdfTextLayerProviderIds.Disabled, true, true, true, null));
            DeviceOcrPresetVersion initialVersion = initial.Version!;
            initialVersion.ApplyOnSuccess.Should().BeFalse();
            OcrPresetVersionId baseline = initialVersion.VersionId;
            string presetId = initial.PresetId.ToString();
            string label = $"Preset ({OcrEngineIds.MinerU})";
            (await settings.ReadPresetRowsAsync()).Value.Options.Should().ContainSingle(option =>
                option.PresetId == presetId && option.Label == label);

            DeviceOcrPresetEdit rename = draft with
            {
                PresetId = initial.PresetId,
                BaselineVersionId = baseline,
                Name = "Renamed",
                Description = "Updated notes",
                CaptureNewVersion = false
            };
            DeviceOcrPresetSaveResult renamed = await settings.SavePresetRowAsync(rename, MinerU);
            renamed.Result.IsSuccess.Should().BeTrue(renamed.Result.ErrorMessage);
            renamed.Result.Value.Name.Should().Be(rename.Name);
            renamed.Result.Value.Description.Should().Be(rename.Description);
            renamed.Result.Value.Version.Should().Be(initial.Version);

            DeviceOcrPresetSaveResult refreshed = await settings.SavePresetRowAsync(
                rename with { CaptureNewVersion = true }, MinerU with { PollingTimeoutSeconds = 150 });
            refreshed.Result.IsSuccess.Should().BeTrue(refreshed.Result.ErrorMessage);
            OcrPresetVersionId newVersionId = refreshed.Result.Value.Version!.VersionId;
            newVersionId.Should().NotBe(baseline);
            OcrPresetVersion before = (await services.OcrPresets.GetPresetVersionAsync(baseline)).Value;
            OcrPresetVersion after = (await services.OcrPresets.GetPresetVersionAsync(newVersionId)).Value;
            OcrPresetConfiguration.Read(before).ExtensionValues["polling-timeout-seconds"].Should().Be("120");
            OcrPresetConfiguration.Read(after).ExtensionValues["polling-timeout-seconds"].Should().Be("150");

            DeviceOcrPresetSaveResult stale = await settings.SavePresetRowAsync(rename with { Name = "Stale" }, MinerU);
            stale.Result.ErrorCode.Should().Be(AppErrorCodes.Conflict);
            stale.CaptureFailed.Should().BeFalse();
            DeviceOcrPresetSaveResult missingEngine = await settings.SavePresetRowAsync(rename with
            {
                BaselineVersionId = newVersionId,
                Name = "Failed",
                EngineId = "missing-engine",
                CaptureNewVersion = true
            }, MinerU);
            missingEngine.Result.IsFailure.Should().BeTrue();
            missingEngine.CaptureFailed.Should().BeTrue();

            (await settings.ArchivePresetAsync(initial.PresetId)).IsSuccess.Should().BeTrue();
            DeviceOcrPresetListing listed = (await settings.ReadPresetRowsAsync()).Value;
            DeviceOcrPresetRow archived =
                listed.Rows.Should().ContainSingle(row => row.PresetId == initial.PresetId).Subject;
            archived.Name.Should().Be(rename.Name);
            archived.Version!.VersionId.Should().Be(newVersionId);
            archived.Archived.Should().BeTrue();
            listed.Options.Should().NotContain(option => option.PresetId == presetId);
        }
        finally
        {
            await services.ShutdownAsync();
        }
    }

    [Fact]
    public async Task Component_discovery_projects_registry_and_package_metadata_without_activation()
    {
        using TemporaryAppSettingsFile file = new();
        HostServices services = await StartHostAsync(file.Path);
        try
        {
            (await services.Library.CreateLibraryAsync("OCR catalog contract")).IsSuccess.Should().BeTrue();
            IExtensionManager manager = services.TranslationExtensions.Manager;
            manager.List().Should().BeEmpty();
            IDeviceOcrSettings settings = services.DeviceOcrSettings;

            IReadOnlyList<DeviceOcrComponent> engines =
                await settings.ReadComponentCatalogAsync(DeviceOcrComponentKind.Ocr);
            DeviceOcrComponent minerU = engines.Should().ContainSingle(component =>
                component.Status == DeviceOcrComponentStatus.BuiltIn).Subject;
            minerU.Id.Should().Be(OcrEngineIds.MinerU);
            minerU.ExtensionId.Should().BeNull();
            minerU.HasCredential.Should().BeFalse();
            engines.Should().Contain(component => component.ExtensionId == "ocr.rapidocr" &&
                                                  component.Status == DeviceOcrComponentStatus.Unactivated);
            engines.Should().NotContain(component => component.Id == OcrEngineIds.Mock);

            IReadOnlyList<DeviceOcrComponent> providers =
                await settings.ReadComponentCatalogAsync(DeviceOcrComponentKind.PdfTextLayer);
            providers.Should().Contain(component => component.Id == PdfTextLayerProviderIds.VisualGuided &&
                                                    component.ExtensionId != null);
            providers.Should().NotContain(component => component.Id == PdfTextLayerProviderIds.Disabled);
            settings.Configuration.ReadRegistryMetadata().TextLayerProviders.Should().Contain(option =>
                option.Id == PdfTextLayerProviderIds.VisualGuided);
            manager.List().Should().BeEmpty();
        }
        finally
        {
            await services.ShutdownAsync();
        }
    }

    [Fact]
    public async Task Row_readback_advances_the_saved_baseline_and_keeps_newer_draft_edits()
    {
        using TemporaryAppSettingsFile file = new();
        await using MainWindowViewModel main = new(settingsPath: file.Path);
        OcrProviderSettingsViewModel owner = new(main);
        OcrEngineOption[] engines = [new(OcrEngineIds.MinerU, "MinerU")];
        OcrTextLayerProviderOption[] providers = [OcrTextLayerProviderOption.Disabled];
        DeviceOcrPresetVersion version = new(OcrPresetVersionId.New(), OcrEngineIds.MinerU, true,
            TextLayerMissingTextPolicies.PageOcr);
        DeviceOcrPresetRow initial = new(OcrPresetId.New(), "Initial", null, false, version, null);
        OcrPresetCompositionRowViewModel row = new(owner, engines, providers, initial, null);
        row.Name = "Newer draft";

        DeviceOcrPresetRow saved = initial with
        {
            Name = "Saved draft",
            Version = version with { VersionId = OcrPresetVersionId.New() }
        };
        row.ApplyPersisted(saved, engines, providers, preserveEdits: true);

        row.Name.Should().Be("Newer draft");
        row.IsDirty.Should().BeTrue();
        row.BaselineVersionId.Should().Be(saved.Version!.VersionId);
        row.Name = saved.Name;
        row.IsDirty.Should().BeFalse();
    }

    private static Task<HostServices> StartHostAsync(string settingsPath)
    {
        PatchouliAppSettings settings = PatchouliAppSettings.Load(settingsPath);
        return HostServices.CreateAsync(settings.Runtime.RuntimeDatabasePath, settings, settingsPath,
            appPaths: new TestAppPaths(Path.GetDirectoryName(settingsPath)!));
    }
}
