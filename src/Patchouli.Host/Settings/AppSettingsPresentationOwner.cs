using System.Text.Json;
using Patchouli.Llm;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Host.Settings;

/// <summary>One authoritative store and one explicitly presented legacy read view. Only Current may be saved.</summary>
public sealed partial class AppSettingsPresentationOwner : IAppSettingsStore, IDeviceAppSettingsOwner
{
    private readonly IAppSettingsStore _store;
    private readonly Func<PatchouliAppSettings> _readDisk;
    private readonly Action? _presentationChanged;
    private PatchouliAppSettings _presented;

    public AppSettingsPresentationOwner(IAppSettingsStore store, Func<PatchouliAppSettings>? readDisk = null,
        Action? presentationChanged = null, PatchouliAppSettings? initialPresented = null)
    {
        _store = store;
        _readDisk = readDisk ?? (() => throw new InvalidOperationException("No persisted read source was supplied."));
        _presentationChanged = presentationChanged;
        _presented = initialPresented ?? store.Current;
    }

    public PatchouliAppSettings Current => _store.Current;
    public PatchouliAppSettings PresentedSnapshot => _presented;
    public UiPreferences PresentedUiPreferences => _presented.Ui;
    public string PresentedDeviceId => _presented.Sync.DeviceId;
    public IReadOnlyList<string> PresentedFileScanningExclusionPatterns => _presented.FileScanning.ExclusionPatterns;

    public Core.Settings.NetworkAppSettings PresentedNetworkPreferences => _presented.Network;

    public Task<SettingsSaveResult> SaveNetworkPreferencesAsync(Core.Settings.NetworkAppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return UpdateAndSavePresentedAsync(Current with { Network = settings }, "Network",
            new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }

    public Task<SettingsSaveResult> SaveFileScanningExclusionPatternsAsync(IReadOnlyList<string> patterns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        return UpdateAndSavePresentedAsync(
            Current with { FileScanning = new FileScanningAppSettings(patterns.ToArray()) },
            "FileScanning", new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }

    public bool IsDirty => _store.IsDirty;

    public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
    {
        add => _store.SettingsCommitted += value;
        remove => _store.SettingsCommitted -= value;
    }

    public event EventHandler<LlmRuntimeSnapshotChangedEventArgs>? LlmRuntimeSnapshotChanged;

    DeviceAppSettingsProjection IDeviceAppSettingsOwner.DeviceSettings => Project(Current);
    DeviceAppSettingsProjection IDeviceAppSettingsOwner.PresentedSettings => Project(_presented);

    public DeviceAppSettingsProjection GetEffectiveSettings(DeviceSettingsReadScope scope,
        DeviceMetadataLookupOverlay? overlay)
    {
        return Project(GetEffectivePresented(scope, overlay));
    }

    public PatchouliAppSettings GetEffectivePresented(DeviceSettingsReadScope scope,
        DeviceMetadataLookupOverlay? overlay)
    {
        return Matches(scope, overlay) ? _presented with { MetadataLookup = overlay!.Settings } : _presented;
    }

    private static bool Matches(DeviceSettingsReadScope scope, DeviceMetadataLookupOverlay? overlay)
    {
        return overlay is not null && scope.LibraryId == overlay.LibraryId && scope.Generation == overlay.Generation;
    }

    private static DeviceAppSettingsProjection Project(PatchouliAppSettings settings)
    {
        return new DeviceAppSettingsProjection(
            JsonSerializer.SerializeToElement(settings.Llm).Deserialize<DeviceLlmSettings>()!,
            settings.MetadataLookup, settings.Agents,
            new DeviceRenderCachePreferences(settings.RenderCache.DiskLimitBytes, settings.RenderCache.PngQuality),
            settings.CitationInterop, settings.Import);
    }

    public void RefreshPresentedFromCurrent()
    {
        _presented = Current;
        _presentationChanged?.Invoke();
    }

    private void CaptureCurrent()
    {
        _presented = Current;
    }

    public void ReloadPresentedFromDisk()
    {
        _presented = _readDisk();
        _presentationChanged?.Invoke();
    }

    public void NotifyLlmCredentialsChanged()
    {
        // Credentials live outside the settings file: publish the presented LLM values as a fresh
        // instance so cached clients re-resolve credentials, without faking a settings commit.
        LlmRuntimeSnapshotChanged?.Invoke(this, new LlmRuntimeSnapshotChangedEventArgs(_presented.Llm with { }));
    }

    public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null)
    {
        _store.Update(updater, fieldCategory);
    }

    public void UpdatePresented(Func<PatchouliAppSettings, PatchouliAppSettings> update, string? category,
        DeviceSettingsReadScope? scope = null, DeviceMetadataLookupOverlay? overlay = null)
    {
        _store.Update(current => DeviceEdit(current, update(current), overlay), category);
        RefreshPresentedFromCurrent();
    }

    public void UpdateUiPreferencesDeferred(Func<UiPreferences, UiPreferences> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        UpdatePresented(current => current with { Ui = update(current.Ui) }, "Ui");
    }

    private static PatchouliAppSettings DeviceEdit(PatchouliAppSettings current, PatchouliAppSettings update,
        DeviceMetadataLookupOverlay? overlay)
    {
        // Effective projections are not device edits, including legacy closures capturing AppOptions.
        return overlay is not null && ReferenceEquals(update.MetadataLookup, overlay.Settings)
            ? update with { MetadataLookup = current.MetadataLookup }
            : update;
    }

    private void UpdateDevice(PatchouliAppSettings update, string? category, DeviceSettingsReadScope scope,
        DeviceMetadataLookupOverlay? overlay)
    {
        _store.Update(current => MergeSettingsCategory(current, DeviceEdit(current, update, overlay), category),
            category);
        CaptureCurrent();
    }

    public void UpdatePresented(PatchouliAppSettings update, string? category, DeviceSettingsReadScope scope,
        DeviceMetadataLookupOverlay? overlay)
    {
        UpdateDevice(update, category, scope, overlay);
        _presentationChanged?.Invoke();
    }

    public Task<SettingsSaveResult> UpdateAndSavePresentedAsync(PatchouliAppSettings update, string? category,
        DeviceSettingsReadScope scope, DeviceMetadataLookupOverlay? overlay,
        CancellationToken cancellationToken = default)
    {
        return UpdateAndSaveDeviceAsync(update, category, scope, overlay, null, cancellationToken);
    }

    private async Task<SettingsSaveResult> UpdateAndSaveDeviceAsync(PatchouliAppSettings update, string? category,
        DeviceSettingsReadScope scope, DeviceMetadataLookupOverlay? overlay, IReadOnlySet<string>? persistCategories,
        CancellationToken cancellationToken)
    {
        UpdateDevice(update, category, scope, overlay);
        SettingsSaveResult result = persistCategories is null
            ? await _store.SaveImmediatelyAsync(cancellationToken)
            : await _store.SaveCategoriesImmediatelyAsync(persistCategories, cancellationToken);
        RefreshPresentedFromCurrent();
        return result;
    }

    public DeviceMinerUModelPreferences PresentedMinerUModelPreferences =>
        new(_presented.MinerU.ModelVersion, _presented.MinerU.PollingTimeoutSeconds);

    public DeviceMinerUPresetPreferences PresentedMinerUPresetPreferences =>
        new(_presented.MinerU.BaseUrl, _presented.MinerU.ModelVersion, _presented.MinerU.IsOcr,
            _presented.MinerU.EnableTable, _presented.MinerU.EnableFormula, _presented.MinerU.PollingTimeoutSeconds);

    public Core.Import.MinerUConfiguration CreateMinerUConfiguration(string token)
    {
        return _presented.MinerU.ToConfiguration(token);
    }

    public Task<SettingsSaveResult> SaveMinerUModelPreferencesAsync(DeviceMinerUModelPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        // Only the chosen pair comes from the caller; newer device endpoint/flags remain authoritative in Current.
        PatchouliAppSettings current = Current;
        return UpdateAndSavePresentedAsync(current with
        {
            MinerU = current.MinerU with
            {
                ModelVersion = preferences.ModelVersion, PollingTimeoutSeconds = preferences.PollingTimeoutSeconds
            }
        }, "MinerU", new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }

    public DeviceRuntimePreferences PresentedRuntimePreferences =>
        new(_presented.Runtime.RuntimeDatabasePath,
            _presented.Runtime.DefaultSyncRoot,
            _presented.Runtime.DefaultStagingRoot,
            _presented.Runtime.LogDirectory,
            _presented.Runtime.FileSearchRoot,
            _presented.Runtime.RememberLastDatabase);

    public string DefaultRuntimeDatabasePath(IAppPaths? appPaths = null)
    {
        // Single default-path materialization for the UI; the owner keeps the native location policy.
        return AppRuntimeOptions.Default(appPaths).RuntimeDatabasePath;
    }

    public Task<SettingsSaveResult> SaveRuntimeDatabasePathAsync(string runtimeDatabasePath,
        CancellationToken cancellationToken = default)
    {
        // Field-level patch: only the database path changes; a newer Current remember choice and the
        // sync/staging/log/search roots survive on the same Runtime-category save path.
        PatchouliAppSettings current = Current;
        return UpdateAndSavePresentedAsync(current with
        {
            Runtime = current.Runtime with { RuntimeDatabasePath = runtimeDatabasePath }
        }, "Runtime", new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }

    public Task<SettingsSaveResult> SaveStartupRuntimePreferencesAsync(bool rememberLastDatabase,
        string? runtimeDatabasePath = null, CancellationToken cancellationToken = default)
    {
        // Field-level patch: the remember-last choice and, when supplied, the verified database path;
        // newer Current roots and every other category survive.
        PatchouliAppSettings current = Current;
        AppRuntimeOptions runtime = current.Runtime with { RememberLastDatabase = rememberLastDatabase };
        if (runtimeDatabasePath is not null)
        {
            runtime = runtime with { RuntimeDatabasePath = runtimeDatabasePath };
        }

        return UpdateAndSavePresentedAsync(current with { Runtime = runtime }, "Runtime",
            new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }

    public string? PresentedTranslationEngineId => _presented.Llm.Translation.EngineId;

    public Task<SettingsSaveResult> SaveTranslationEngineAsync(string engineId,
        CancellationToken cancellationToken = default)
    {
        // Same field-level Current snapshot and existing Llm category save path as the menu used directly.
        PatchouliAppSettings current = Current;
        return UpdateAndSavePresentedAsync(current with
        {
            Llm = current.Llm with { Translation = current.Llm.Translation with { EngineId = engineId } }
        }, "Llm", new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }

    public Task<SettingsSaveResult> SaveCitationInteropAsync(bool enabled, int port, bool zoteroConnectorEnabled,
        CancellationToken cancellationToken = default)
    {
        // Field-level Current snapshot: only the fields this page edits change, so newer Current values
        // and every other category survive on the existing unfiltered CitationInterop save path.
        PatchouliAppSettings current = Current;
        return UpdateAndSavePresentedAsync(current with
        {
            CitationInterop = current.CitationInterop with
            {
                Enabled = enabled, Port = port, ZoteroConnectorEnabled = zoteroConnectorEnabled
            }
        }, "CitationInterop", new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }

    public Task<SettingsSaveResult> SaveLlmAsync(DeviceLlmSettings settings,
        CancellationToken cancellationToken = default)
    {
        return UpdateAndSavePresentedAsync(
            Current with { Llm = JsonSerializer.SerializeToElement(settings).Deserialize<LlmAppSettings>()! }, "Llm",
            new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }

    public Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken cancellationToken = default)
    {
        return _store.SaveImmediatelyAsync(cancellationToken);
    }

    public Task<SettingsSaveResult> SaveCategoriesImmediatelyAsync(IReadOnlySet<string>? categories,
        CancellationToken cancellationToken = default)
    {
        return _store.SaveCategoriesImmediatelyAsync(categories, cancellationToken);
    }

    public Task<SettingsSaveResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        return _store.FlushAsync(cancellationToken);
    }

    public async Task<SettingsSaveResult> UpdateSyncBindingAsync(SyncAppSettings settings,
        DeviceRootBindingAppSettings binding, CancellationToken cancellationToken = default)
    {
        SettingsSaveResult result = await _store.UpdateSyncBindingAsync(settings, binding, cancellationToken);
        RefreshPresentedFromCurrent();
        return result;
    }

    public async Task<SettingsSaveResult> UpdateSyncBindingAndMetadataLookupAsync(SyncAppSettings settings,
        DeviceRootBindingAppSettings binding, MetadataLookupAppSettings materializedMetadataLookup,
        CancellationToken cancellationToken = default)
    {
        SettingsSaveResult result =
            await _store.UpdateSyncBindingAndMetadataLookupAsync(settings, binding, materializedMetadataLookup,
                cancellationToken);
        RefreshPresentedFromCurrent();
        return result;
    }

    public ValueTask DisposeAsync()
    {
        return _store.DisposeAsync();
    }

    private static PatchouliAppSettings MergeSettingsCategory(PatchouliAppSettings current,
        PatchouliAppSettings updated, string? fieldCategory)
    {
        return fieldCategory?.ToUpperInvariant() switch
        {
            "RUNTIME" => current with { Runtime = updated.Runtime },
            "MINERU" => current with { MinerU = updated.MinerU },
            "MCP" => current with { Mcp = updated.Mcp },
            "UI" => current with { Ui = updated.Ui },
            "CREDENTIALS" => current with { Credentials = updated.Credentials },
            "SYNC" => current with { Sync = MergeSyncFields(current.Sync, updated.Sync) },
            "METADATALOOKUP" => current with { MetadataLookup = updated.MetadataLookup },
            "FILESCANNING" => current with { FileScanning = updated.FileScanning },
            "OCRENGINES" => current with { OcrEngines = updated.OcrEngines },
            "IMPORT" => current with { Import = updated.Import },
            "CITATIONINTEROP" => current with { CitationInterop = updated.CitationInterop },
            "LLM" => current with { Llm = updated.Llm },
            "AGENTS" => current with { Agents = updated.Agents },
            "RENDERCACHE" => current with { RenderCache = updated.RenderCache },
            "NETWORK" => current with { Network = updated.Network },
            _ => updated with { Sync = MergeSyncFields(current.Sync, updated.Sync) }
        };
    }

    private static SyncAppSettings MergeSyncFields(SyncAppSettings current, SyncAppSettings updated)
    {
        return updated with
        {
            DeviceBindings = current.DeviceBindings,
            SnapshotState = current.SnapshotState,
            SyncedSettingKeys = current.SyncedSettingKeys
        };
    }

    public void InitializePresentedDeviceIdentity()
    {
        if (string.IsNullOrWhiteSpace(_presented.Sync.DeviceId) ||
            string.IsNullOrWhiteSpace(_presented.Sync.SyncRootId))
        {
            PatchouliAppSettings initialized = _presented with
            {
                Sync = _presented.Sync with
                {
                    DeviceId = string.IsNullOrWhiteSpace(_presented.Sync.DeviceId)
                        ? Guid.NewGuid().ToString("D")
                        : _presented.Sync.DeviceId,
                    SyncRootId = string.IsNullOrWhiteSpace(_presented.Sync.SyncRootId)
                        ? Guid.NewGuid().ToString("D")
                        : _presented.Sync.SyncRootId
                }
            };
            _presented = initialized;
            _store.Update(_ => initialized, "Sync");
        }
    }
}

public sealed partial class AppSettingsStore
{
    /// <summary>Host-only path-bearing composition; the public device port never exposes these snapshots or delegates.</summary>
    public static IAppSettingsStore CreatePresentationOwner(string? settingsPath, IAppSettingsStore? suppliedStore,
        Action<SettingsLoadFailure> failure, Action presentationChanged)
    {
        PatchouliAppSettings loaded = PatchouliAppSettings.Load(settingsPath, failure);
        AppSettingsPresentationOwner owner = new(suppliedStore ?? new AppSettingsStore(settingsPath, loaded),
            () => PatchouliAppSettings.Load(settingsPath), presentationChanged, loaded);
        return owner;
    }
}
