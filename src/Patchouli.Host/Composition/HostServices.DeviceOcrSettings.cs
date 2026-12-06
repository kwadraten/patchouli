using Patchouli.Core.Credentials;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Extensions.Contracts;
using Patchouli.Ocr;
using Patchouli.UI.Device;
using Patchouli.UI.Diagnostics;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public IDeviceOcrSettings DeviceOcrSettings => new OcrSettingsScope(this);

    public static string? ReadDeviceOcrMissingTextPolicy(string? parametersJson)
    {
        Result<OcrPresetConfiguration> read = OcrPresetConfiguration.TryReadJson(parametersJson);
        return read is { IsSuccess: true, Value.IsValid: true } ? read.Value.TextLayerMissingTextPolicy : null;
    }

    private sealed class OcrSettingsScope(HostServices services) : IDeviceOcrSettings
    {
        public IDeviceOcrConfigurationScope Configuration => services.DeviceOcrConfiguration;

        public async Task<Result<DeviceOcrPresetListing>> ReadPresetRowsAsync(CancellationToken cancellationToken)
        {
            Result<IReadOnlyList<OcrPreset>> presets =
                await services.OcrPresets.ListPresetsAsync(true, cancellationToken);
            if (presets.IsFailure)
            {
                return Result<DeviceOcrPresetListing>.Failure(presets.ErrorCode!, presets.ErrorMessage!);
            }

            OcrPresetCompositionService composition = services.CreateOcrPresetCompositionService();
            List<DeviceOcrPresetRow> rows = new(presets.Value.Count);
            List<DeviceOcrPresetOption> options = [];
            foreach (OcrPreset preset in presets.Value)
            {
                (DeviceOcrPresetRow row, DeviceOcrPresetOption? option) =
                    await ReadPresetRowAsync(preset, composition, cancellationToken);
                rows.Add(row);
                if (option is not null)
                {
                    options.Add(option);
                }
            }

            return Result<DeviceOcrPresetListing>.Success(new DeviceOcrPresetListing(rows, options));
        }

        public async Task<DeviceOcrPresetSaveResult> SavePresetRowAsync(DeviceOcrPresetEdit edit,
            DeviceMinerUPresetPreferences minerU, CancellationToken cancellationToken)
        {
            OcrPresetCompositionService composition = services.CreateOcrPresetCompositionService(minerU);
            OcrPresetVersionWrite? write = null;
            if (edit.PresetId is null || edit.CaptureNewVersion)
            {
                OcrPresetVersion? baseline = null;
                if (edit.BaselineVersionId is { } versionId)
                {
                    Result<OcrPresetVersion> loaded =
                        await services.OcrPresets.GetPresetVersionAsync(versionId, cancellationToken);
                    if (loaded.IsFailure)
                    {
                        return CaptureFailure(loaded.ErrorCode!, loaded.ErrorMessage!);
                    }

                    baseline = loaded.Value;
                    if (baseline.PresetId != edit.PresetId)
                    {
                        return CaptureFailure(AppErrorCodes.ValidationFailed,
                            "Baseline version belongs to another preset.");
                    }
                }

                Result<OcrPresetVersionWrite> captured = await composition.CaptureVersionAsync(edit.EngineId,
                    edit.TextLayerProviderId, baseline, edit.ApplyOnSuccess, edit.MissingTextPolicy, cancellationToken);
                if (captured.IsFailure)
                {
                    return CaptureFailure(captured.ErrorCode!, captured.ErrorMessage!);
                }

                write = captured.Value;
            }

            Result<OcrPreset> saved = edit.PresetId is { } presetId
                ? await services.OcrPresets.SaveCompositionAsync(presetId, edit.Name, edit.Description,
                    edit.BaselineVersionId, write, cancellationToken)
                : await services.OcrPresets.CreatePresetAsync(edit.Name, edit.Description, write!.EngineId,
                    write.ModelId, write.ModelPath, write.ParametersJson, write.ApplyOnSuccess, cancellationToken);
            if (saved.IsFailure)
            {
                return new DeviceOcrPresetSaveResult(
                    Result<DeviceOcrPresetRow>.Failure(saved.ErrorCode!, saved.ErrorMessage!));
            }

            (DeviceOcrPresetRow row, _) = await ReadPresetRowAsync(saved.Value, composition, cancellationToken);
            return new DeviceOcrPresetSaveResult(Result<DeviceOcrPresetRow>.Success(row));
        }

        public Task<Result> ArchivePresetAsync(OcrPresetId presetId, CancellationToken cancellationToken)
        {
            return services.OcrPresets.ArchivePresetAsync(presetId, cancellationToken);
        }

        private static DeviceOcrPresetSaveResult CaptureFailure(string code, string message)
        {
            return new DeviceOcrPresetSaveResult(Result<DeviceOcrPresetRow>.Failure(code, message), true);
        }

        private async Task<(DeviceOcrPresetRow Row, DeviceOcrPresetOption? Option)> ReadPresetRowAsync(OcrPreset preset,
            OcrPresetCompositionService composition, CancellationToken cancellationToken)
        {
            OcrPresetVersion? version = null;
            DeviceOcrPresetVersion? versionMetadata = null;
            DeviceOcrPresetComposition? readback = null;
            string? versionError = null;
            if (preset.CurrentVersionId is { } versionId)
            {
                Result<OcrPresetVersion> current =
                    await services.OcrPresets.GetPresetVersionAsync(versionId, cancellationToken);
                if (current.IsSuccess)
                {
                    version = current.Value;
                    versionMetadata = new DeviceOcrPresetVersion(version.PresetVersionId, version.EngineId,
                        version.ApplyOnSuccess, ReadDeviceOcrMissingTextPolicy(version.ParametersJson));
                    Result<OcrPresetComposition> resolved =
                        await composition.ReadCompositionAsync(version, cancellationToken);
                    if (resolved.IsSuccess)
                    {
                        OcrPresetComposition value = resolved.Value;
                        readback = new DeviceOcrPresetComposition(value.EngineId, value.TextLayerProviderId,
                            value.EngineAvailable, value.ProviderAvailable, value.IsValid, value.ParseError);
                    }
                }
                else
                {
                    versionError = current.ErrorMessage ?? "";
                }
            }

            return (new DeviceOcrPresetRow(preset.PresetId, preset.Name, preset.Description, preset.Archived,
                versionMetadata, readback, versionError), ProjectOcrPresetOption(preset, version));
        }

        public async Task<IReadOnlyList<DeviceOcrComponent>> ReadComponentCatalogAsync(DeviceOcrComponentKind kind,
            CancellationToken cancellationToken)
        {
            ExtensionKind extensionKind = kind switch
            {
                DeviceOcrComponentKind.LayoutRecognition => ExtensionKind.LayoutRecognition,
                DeviceOcrComponentKind.Ocr => ExtensionKind.Ocr,
                DeviceOcrComponentKind.PdfTextLayer => ExtensionKind.PdfTextLayer,
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
            };
            IExtensionManager manager = services.TranslationExtensions.Manager;
            IReadOnlyList<ExtensionPackageSnapshot> bundled = services.TranslationExtensions.BundledPackageSnapshots;
            IReadOnlyList<ExtensionGenerationInfo> generations = manager.List();
            HashSet<string> mappedPackages = new(StringComparer.Ordinal);
            List<DeviceOcrComponent> rows = [];
            if (extensionKind == ExtensionKind.Ocr)
            {
                bool? minerUCredential = null;
                foreach (OcrEngineDefinition definition in services.OcrEngineRuntime.ListDefinitions())
                {
                    string? packageId = services.OcrEngineRuntime.GetExtensionId(definition.EngineId);
                    if (packageId is null &&
                        string.Equals(definition.EngineId, OcrEngineIds.MinerU, StringComparison.OrdinalIgnoreCase))
                    {
                        minerUCredential ??= await HasMinerUCredentialAsync(cancellationToken);
                        rows.Add(new DeviceOcrComponent(definition.EngineId, definition.DisplayName, definition.Notes,
                            null, null, DeviceOcrComponentStatus.BuiltIn, false, minerUCredential.Value));
                        continue;
                    }

                    await AddRegistryRowAsync(definition.EngineId, definition.DisplayName, definition.Notes, packageId);
                }
            }
            else if (extensionKind == ExtensionKind.PdfTextLayer)
            {
                foreach (PdfTextLayerDefinition provider in services.OcrEngineRuntime.ListTextLayerDefinitions())
                {
                    if (!string.Equals(provider.ProviderId, PdfTextLayerProviderIds.Disabled,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        await AddRegistryRowAsync(provider.ProviderId, provider.DisplayName, provider.Notes,
                            services.OcrEngineRuntime.GetTextLayerExtensionId(provider.ProviderId));
                    }
                }
            }

            // Keep components without a registry mapping accessible through their declared package kind.
            List<ExtensionPackageSnapshot> unmapped = bundled.Where(package => !mappedPackages.Contains(package.Id))
                .ToList();
            foreach (string id in services.TranslationExtensions.ListWorkingPackages()
                         .Where(id => !mappedPackages.Contains(id) && unmapped.All(package => package.Id != id)))
            {
                try
                {
                    unmapped.Add(await manager.ReadSourceAsync(id, cancellationToken));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    await AddBrokenActiveRowAsync(id, null);
                }
            }

            foreach (ExtensionPackageSnapshot package in unmapped)
            {
                try
                {
                    ExtensionEntryMetadata metadata = ExtensionEntryMetadata.Parse(package);
                    if (metadata.Kind == extensionKind)
                    {
                        rows.Add(await ReadPackageRowAsync(metadata.Id, metadata.Name, metadata.Summary, package.Id,
                            manager, bundled, generations, bundled.All(item => item.Id != package.Id),
                            cancellationToken));
                    }
                }
                catch (ExtensionMetadataException)
                {
                    await AddBrokenActiveRowAsync(package.Id, package);
                }
            }

            return rows;

            async Task AddRegistryRowAsync(string id, string name, string? notes, string? packageId)
            {
                if (packageId is null)
                {
                    rows.Add(new DeviceOcrComponent(id, name, notes ?? "", null, null,
                        DeviceOcrComponentStatus.MissingPackage, false));
                    return;
                }

                mappedPackages.Add(packageId);
                rows.Add(await ReadPackageRowAsync(id, name, notes, packageId, manager, bundled, generations,
                    bundled.All(package => package.Id != packageId), cancellationToken));
            }

            // An already-active lease can identify the kind of a package with broken working metadata.
            async Task AddBrokenActiveRowAsync(string packageId, ExtensionPackageSnapshot? package)
            {
                if (!generations.Any(info => info.Id == packageId && info.IsActive))
                {
                    return;
                }

                try
                {
                    await using IExtensionLease? lease = await manager.AcquireAsync(packageId, cancellationToken);
                    if (lease?.Descriptor is { } descriptor && descriptor.Kind == extensionKind)
                    {
                        rows.Add(await ReadPackageRowAsync(descriptor.Id, descriptor.Name, descriptor.Description,
                            packageId, manager, package is null ? [] : [package], generations, true,
                            cancellationToken));
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    UnexpectedExceptions.Sink.Report(exception, "ocr-component-catalog",
                        nameof(AddBrokenActiveRowAsync));
                }
            }
        }

        private static async Task<DeviceOcrComponent> ReadPackageRowAsync(string id, string name, string? notes,
            string packageId, IExtensionManager manager, IReadOnlyList<ExtensionPackageSnapshot> bundled,
            IReadOnlyList<ExtensionGenerationInfo> generations, bool isCustom, CancellationToken cancellationToken)
        {
            ExtensionPackageSnapshot source;
            try
            {
                source = await ReadCatalogSourceAsync(manager, bundled, packageId, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new DeviceOcrComponent(id, name, "", null, packageId, DeviceOcrComponentStatus.SourceInvalid,
                    isCustom, SourceReadError: exception.Message);
            }

            ExtensionGenerationInfo? active = generations.FirstOrDefault(info => info.Id == packageId && info.IsActive);
            ExtensionEntryMetadata? metadata = null;
            string? metadataError = null;
            try
            {
                metadata = ExtensionEntryMetadata.Parse(source);
            }
            catch (ExtensionMetadataException exception)
            {
                metadataError = exception.Message;
            }

            bool generationFailed = active?.Diagnostics.Any(diagnostic =>
                diagnostic.Severity == ExtensionDiagnosticSeverity.Error) == true;
            DeviceOcrComponentStatus status = metadata is null || generationFailed
                ? DeviceOcrComponentStatus.SourceInvalid
                : active is null
                    ? DeviceOcrComponentStatus.Unactivated
                    : string.Equals(active.Fingerprint, source.Fingerprint, StringComparison.Ordinal)
                        ? DeviceOcrComponentStatus.Active
                        : DeviceOcrComponentStatus.ActiveSourceChanged;
            string summary = !string.IsNullOrWhiteSpace(notes) ? notes : metadata?.Summary ?? "";
            if (metadataError is not null)
            {
                summary = string.IsNullOrWhiteSpace(summary) ? metadataError : summary + " · " + metadataError;
            }

            return new DeviceOcrComponent(id, metadata?.Name ?? name, summary, metadata?.Version,
                packageId, status, isCustom);
        }

        private static async Task<ExtensionPackageSnapshot> ReadCatalogSourceAsync(IExtensionManager manager,
            IReadOnlyList<ExtensionPackageSnapshot> bundled, string id, CancellationToken cancellationToken)
        {
            ExtensionPackageSnapshot? bundledSource = bundled.FirstOrDefault(package => package.Id == id);
            try
            {
                ExtensionPackageSnapshot source = await manager.ReadSourceAsync(id, cancellationToken);
                return source.Sources.Count == 0 && source.BinaryFiles.Count == 0 ? bundledSource ?? source : source;
            }
            catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException)
            {
                return bundledSource ?? throw new DirectoryNotFoundException($"找不到扩展源码：{id}", exception);
            }
        }

        private async Task<bool> HasMinerUCredentialAsync(CancellationToken cancellationToken)
        {
            Result<IReadOnlyList<ProviderCredentialMetadata>> credentials =
                await services.Credentials.ListAsync(cancellationToken);
            return credentials.IsSuccess && credentials.Value.Any(item =>
                item.ProviderId == ProviderIds.MinerU && item.Status == ProviderCredentialStatus.Active);
        }
    }
}
