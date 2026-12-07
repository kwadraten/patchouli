using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Patchouli.Llm;
using Patchouli.UI;

namespace Patchouli.Host.Settings;

public interface IAppSettingsStore : IAsyncDisposable
{
    PatchouliAppSettings Current { get; }

    bool IsDirty { get; }

    // Host-only compatibility surface; public device projections are IDeviceAppSettingsOwner.
    PatchouliAppSettings PresentedSnapshot => Current;

    PatchouliAppSettings GetEffectivePresented(UI.Device.DeviceSettingsReadScope scope,
        UI.Device.DeviceMetadataLookupOverlay? overlay)
    {
        return PresentedSnapshot;
    }

    void UpdatePresented(Func<PatchouliAppSettings, PatchouliAppSettings> update, string? category,
        UI.Device.DeviceSettingsReadScope? scope = null, UI.Device.DeviceMetadataLookupOverlay? overlay = null)
    {
        throw new NotSupportedException("Compose the presentation owner first.");
    }

    void UpdatePresented(PatchouliAppSettings update, string? category, UI.Device.DeviceSettingsReadScope scope,
        UI.Device.DeviceMetadataLookupOverlay? overlay)
    {
        throw new NotSupportedException("Compose the presentation owner first.");
    }

    Task<SettingsSaveResult> UpdateAndSavePresentedAsync(PatchouliAppSettings update, string? category,
        UI.Device.DeviceSettingsReadScope scope, UI.Device.DeviceMetadataLookupOverlay? overlay,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("Compose the presentation owner first.");
    }

    void InitializePresentedDeviceIdentity()
    {
        throw new NotSupportedException("Compose the presentation owner first.");
    }

    void ReloadPresentedFromDisk()
    {
        throw new NotSupportedException("Compose the presentation owner first.");
    }

    void NotifyLlmCredentialsChanged()
    {
        throw new NotSupportedException("Compose the presentation owner first.");
    }

    event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted;

    /// <summary>
    /// Published after a credential-only change. The payload is a fresh LLM settings instance with
    /// the same values, so cached runtime clients re-resolve credentials without rewriting
    /// configuration and without a synthetic settings commit. A composition without that
    /// notification keeps this no-op implementation.
    /// </summary>
    event EventHandler<LlmRuntimeSnapshotChangedEventArgs>? LlmRuntimeSnapshotChanged
    {
        add { }
        remove { }
    }

    void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null);

    Task<SettingsSaveResult> UpdateSyncBindingAsync(
        SyncAppSettings settings,
        DeviceRootBindingAppSettings binding,
        CancellationToken cancellationToken = default);

    Task<SettingsSaveResult> UpdateSyncBindingAndMetadataLookupAsync(
        SyncAppSettings settings,
        DeviceRootBindingAppSettings binding,
        MetadataLookupAppSettings materializedMetadataLookup,
        CancellationToken cancellationToken = default);

    Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken cancellationToken = default);

    /// <summary>Null selects all dirty fields; a subset leaves unrelated dirty revisions and debounce intact.</summary>
    Task<SettingsSaveResult> SaveCategoriesImmediatelyAsync(IReadOnlySet<string>? categories,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("This store does not implement category-filtered persistence.");
    }

    Task<SettingsSaveResult> FlushAsync(CancellationToken cancellationToken = default);
}

public sealed class AppSettingsCommittedEventArgs(
    PatchouliAppSettings snapshot,
    IReadOnlyCollection<string> categories,
    IReadOnlyDictionary<string, long> categoryRevisions,
    long commitSequence) : EventArgs
{
    public PatchouliAppSettings Snapshot { get; } = snapshot;
    public IReadOnlyCollection<string> Categories { get; } = categories;
    public IReadOnlyDictionary<string, long> CategoryRevisions { get; } = categoryRevisions;
    public long CommitSequence { get; } = commitSequence;
}

/// <summary>
/// A fresh, value-equal LLM runtime snapshot published for a credential-only change. Consumers
/// replace their cached snapshot instance but keep the same committed values and sequences.
/// </summary>
public sealed class LlmRuntimeSnapshotChangedEventArgs(LlmAppSettings snapshot) : EventArgs
{
    public LlmAppSettings Snapshot { get; } = snapshot;
}
