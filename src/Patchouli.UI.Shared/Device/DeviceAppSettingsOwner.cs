using Patchouli.Core.Ids;

namespace Patchouli.UI.Device;

/// <summary>Caller scope, not a Library session or service reference.</summary>
public sealed record DeviceSettingsReadScope(LibraryId? LibraryId, int Generation);

public sealed record DeviceMetadataLookupOverlay(
    LibraryId LibraryId,
    int Generation,
    MetadataLookupAppSettings Settings);

/// <summary>Path-free configuration projection. API keys remain in the existing credential store.</summary>
public sealed record DeviceLlmProviderSettings(
    string ProviderId,
    string DisplayName,
    string BaseUrl,
    string Model,
    string Subscription,
    string Deployment,
    string ApiVersion,
    string AuthenticationMode)
{
    public bool IsAdded { get; init; }
}

public sealed record DeviceTranslationSettings(
    string TargetLanguage,
    int BatchSize,
    int MaxBatchCharacters,
    int? MaxBatchTokens,
    int Concurrency,
    int RequestIntervalSeconds,
    int RequestTimeoutSeconds,
    int MaxRetries,
    int WindowRadius,
    bool BackfillPreviousWindowTranslation,
    string? ProviderId,
    string? Model,
    string EngineId,
    string SourceLanguage);

public sealed record DeviceLlmSettings(
    IReadOnlyList<DeviceLlmProviderSettings> Providers,
    string OcrProviderId,
    string OcrModel,
    string ChatProviderId,
    string ChatModel,
    bool OcrUseLocalLayout,
    string OcrLayoutModel,
    string OcrReasoningEffort,
    int OcrConcurrency,
    DeviceTranslationSettings Translation);

// Agent executable overrides describe THIS device, never a Library peer's filesystem.
public sealed record DeviceAppSettingsProjection(
    DeviceLlmSettings Llm,
    MetadataLookupAppSettings MetadataLookup,
    Core.Agents.AgentIntegrationAppSettings Agents,
    DeviceRenderCachePreferences RenderCache,
    CitationInteropAppSettings CitationInterop,
    ImportAppSettings Import);

public sealed record DeviceRenderCachePreferences(long DiskLimitBytes, int PngQuality);

/// <summary>Device-local model/polling preferences; credentials remain in their existing store.</summary>
public sealed record DeviceMinerUModelPreferences(string ModelVersion, int PollingTimeoutSeconds);

/// <summary>Credential-free device configuration captured before freezing a MinerU preset version.</summary>
public sealed record DeviceMinerUPresetPreferences(
    string BaseUrl,
    string ModelVersion,
    bool IsOcr,
    bool EnableTable,
    bool EnableFormula,
    int PollingTimeoutSeconds);

/// <summary>
/// Device-local runtime startup preferences (the JSON "Patchouli" section): database location,
/// sync/staging/log/search roots and the remember-last database selection. The paths describe THIS
/// device only and are allowed only in this device contract; they never enter a Library, session or
/// peer contract.
/// </summary>
public sealed record DeviceRuntimePreferences(
    string RuntimeDatabasePath,
    string DefaultSyncRoot,
    string DefaultStagingRoot,
    string LogDirectory,
    string FileSearchRoot,
    bool RememberLastDatabase = true);

public sealed record DeviceLlmProviderReadiness(
    string ProviderId,
    string DisplayName,
    bool HasCredential,
    bool HasModel,
    bool IsConfigured,
    string Diagnostic,
    bool SupportsVision);

public sealed record DeviceLlmValidationBounds(
    int MinRequestIntervalSeconds,
    int MaxRequestIntervalSeconds,
    int MinRequestTimeoutSeconds,
    int MaxRequestTimeoutSeconds);

public interface IDeviceAppSettingsOwner
{
    /// <summary>The device's presented UI preferences; reads do not project unrelated settings.</summary>
    UiPreferences PresentedUiPreferences { get; }

    /// <summary>Presented device identity used to attribute Library settings, not a Sync edit surface.</summary>
    string PresentedDeviceId { get; }

    /// <summary>Presented device file-scan exclusions; search-root discovery remains a separate operation.</summary>
    IReadOnlyList<string> PresentedFileScanningExclusionPatterns { get; }

    /// <summary>Persists the validated exclusion list on the existing unfiltered immediate save path.</summary>
    Task<SettingsSaveResult> SaveFileScanningExclusionPatternsAsync(IReadOnlyList<string> patterns,
        CancellationToken cancellationToken = default);

    /// <summary>Presented device proxy preferences; the password itself remains in the credential store.</summary>
    Core.Settings.NetworkAppSettings PresentedNetworkPreferences { get; }

    /// <summary>Saves network preferences using the existing unfiltered immediate settings path.</summary>
    Task<SettingsSaveResult> SaveNetworkPreferencesAsync(Core.Settings.NetworkAppSettings settings,
        CancellationToken cancellationToken = default);

    /// <summary>Updates only the Ui category through the existing deferred writer and presentation path.</summary>
    void UpdateUiPreferencesDeferred(Func<UiPreferences, UiPreferences> update);

    /// <summary>Authoritative dirty-capable device settings, projected directly from the backing store.</summary>
    DeviceAppSettingsProjection DeviceSettings { get; }

    /// <summary>The explicitly retained legacy read view; it is never an independent save source.</summary>
    DeviceAppSettingsProjection PresentedSettings { get; }

    DeviceAppSettingsProjection GetEffectiveSettings(DeviceSettingsReadScope scope,
        DeviceMetadataLookupOverlay? overlay);

    void RefreshPresentedFromCurrent();
    void ReloadPresentedFromDisk();
    void NotifyLlmCredentialsChanged();
    Task<SettingsSaveResult> SaveLlmAsync(DeviceLlmSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Legacy presented read, not a new authoritative save source; normalization stays with the menu.</summary>
    string? PresentedTranslationEngineId { get; }

    /// <summary>Changes ONLY the engine id using Current at merge time, then the existing immediate save/presentation order.</summary>
    Task<SettingsSaveResult> SaveTranslationEngineAsync(string engineId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Patches only the page-edited CAYW fields onto Current, preserving newer unedited fields and every
    /// other category, then uses the existing unfiltered CitationInterop save/presentation order.
    /// </summary>
    Task<SettingsSaveResult> SaveCitationInteropAsync(bool enabled, int port, bool zoteroConnectorEnabled,
        CancellationToken cancellationToken = default);

    DeviceMinerUModelPreferences PresentedMinerUModelPreferences { get; }
    DeviceMinerUPresetPreferences PresentedMinerUPresetPreferences { get; }
    Core.Import.MinerUConfiguration CreateMinerUConfiguration(string token);

    Task<SettingsSaveResult> SaveMinerUModelPreferencesAsync(DeviceMinerUModelPreferences preferences,
        CancellationToken cancellationToken = default);

    /// <summary>The presented runtime startup preferences of this device (read view, never a second save source).</summary>
    DeviceRuntimePreferences PresentedRuntimePreferences { get; }

    /// <summary>
    /// Device default database path used when remember-last is disabled. The owner materializes it from
    /// the caller's injected paths; the UI never computes the default location itself.
    /// </summary>
    string DefaultRuntimeDatabasePath(IAppPaths? appPaths = null);

    /// <summary>
    /// Patches ONLY the runtime database path into Current; a newer Current remember-last choice and the
    /// sync/staging/log/search roots survive, then the same immediate save and presentation order.
    /// </summary>
    Task<SettingsSaveResult> SaveRuntimeDatabasePathAsync(string runtimeDatabasePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Patches the remember-last startup choice and, when a verified path is supplied, the runtime
    /// database path; newer Current roots and every other category survive. The caller decides whether
    /// a remembered selection carries a path; a null path leaves the stored path untouched.
    /// </summary>
    Task<SettingsSaveResult> SaveStartupRuntimePreferencesAsync(bool rememberLastDatabase,
        string? runtimeDatabasePath = null, CancellationToken cancellationToken = default);

    Core.Agents.AgentIntegrationAppSettings NormalizeAgentPreferences(Core.Agents.AgentIntegrationAppSettings settings);

    Core.Agents.AgentIntegrationAppSettings WithAgentCustomPath(Core.Agents.AgentIntegrationAppSettings settings,
        string agentId, string? path);

    Task<SettingsSaveResult> SaveAgentPreferencesAsync(Core.Agents.AgentIntegrationAppSettings settings,
        CancellationToken cancellationToken = default);

    /// <summary>Switches the selected Agent through the existing unfiltered immediate save path.</summary>
    Task<SettingsSaveResult> SaveSelectedAgentAsync(string agentId, CancellationToken cancellationToken = default);

    DeviceRenderCachePreferences NormalizeRenderCachePreferences(DeviceRenderCachePreferences settings);
    void QueueRenderCachePreferences(double limitMiB, double pngQuality);
    DeviceOcrSelections EmptyOcrSelections { get; }
    DeviceOcrRegistryMetadata ReadOcrRegistry(IDeviceOcrConfigurationScope scope);
    Task EnsureOcrDefaultsAsync(IDeviceOcrConfigurationScope scope, CancellationToken cancellationToken = default);

    Task<Core.Results.Result<IReadOnlyList<DeviceOcrPresetOption>>> ReadOcrPresetOptionsAsync(
        IDeviceOcrConfigurationScope scope, CancellationToken cancellationToken = default);

    Task<Core.Results.Result<DeviceOcrSelections>> ReadOcrSelectionsAsync(IDeviceOcrConfigurationScope scope,
        CancellationToken cancellationToken = default);

    Task<Core.Results.Result> SaveOcrSelectionsAsync(IDeviceOcrConfigurationScope scope,
        IReadOnlyDictionary<OcrScope, OcrPresetId?> writes, bool? parallel,
        CancellationToken cancellationToken = default);

    Task NotifyOcrSelectionsChangedAsync(IDeviceOcrConfigurationScope scope);
    DeviceLlmValidationBounds LlmValidationBounds { get; }
    DeviceLlmSettings NormalizeLlm(DeviceLlmSettings settings);
    DeviceTranslationSettings NormalizeTranslation(DeviceTranslationSettings settings);
    DeviceLlmProviderSettings? FindLlmProvider(DeviceLlmSettings settings, string? providerId);
    DeviceLlmSettings WithLlmProvider(DeviceLlmSettings settings, DeviceLlmProviderSettings provider);
    DeviceLlmSettings WithoutLlmProvider(DeviceLlmSettings settings, string providerId);
    bool IsLlmProviderImplicitlyEmpty(DeviceLlmProviderSettings provider);
    DeviceLlmProviderSettings DefaultLlmProvider(DeviceLlmProvider provider);

    DeviceLlmProviderReadiness EvaluateLlmProvider(DeviceLlmProvider provider, DeviceLlmProviderSettings settings,
        bool hasCredential);

    (string ProviderId, string Model) LlmChatSelection(DeviceLlmSettings settings);
    (string ProviderId, string Model) LlmOcrSelection(DeviceLlmSettings settings);

    Task<IReadOnlyList<DeviceLlmProviderReadiness>> InspectLlmAsync(DeviceLlmSettings settings,
        Core.Credentials.ICredentialStore credentialStore, CancellationToken cancellationToken = default);
}
