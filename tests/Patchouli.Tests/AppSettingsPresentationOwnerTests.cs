using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Settings;
using Patchouli.Host.Settings;
using Patchouli.Llm;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class AppSettingsPresentationOwnerTests
{
    [Fact]
    public void Ui_preferences_keep_presented_and_current_separate_until_refresh()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store, () => store.Disk);
        IDeviceAppSettingsOwner device = owner;
        double presentedSize = device.PresentedUiPreferences.ReadingFontSize;

        store.Update(current => current with { Ui = current.Ui with { ReadingFontSize = 22 } }, "Ui");
        device.PresentedUiPreferences.ReadingFontSize.Should().Be(presentedSize);
        device.RefreshPresentedFromCurrent();
        device.PresentedUiPreferences.ReadingFontSize.Should().Be(22);
        device.ReloadPresentedFromDisk();
        device.PresentedUiPreferences.ReadingFontSize.Should().Be(presentedSize);
    }

    [Fact]
    public void Device_identity_is_presented_only_and_never_exposes_the_sync_edit_surface()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store);
        IDeviceAppSettingsOwner device = owner;
        string presented = device.PresentedDeviceId;
        store.Update(current => current with { Sync = current.Sync with { DeviceId = "newer-device" } }, "Sync");
        device.PresentedDeviceId.Should().Be(presented);
        device.RefreshPresentedFromCurrent();
        device.PresentedDeviceId.Should().Be("newer-device");
    }

    [Fact]
    public async Task File_scan_exclusions_read_presented_and_save_only_the_validated_list()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store);
        IDeviceAppSettingsOwner device = owner;
        IReadOnlyList<string> presented = device.PresentedFileScanningExclusionPatterns;
        store.Update(current => current with
        {
            FileScanning = new FileScanningAppSettings(["newer-current"]),
            Llm = current.Llm with { ChatModel = "other-dirty" }
        }, "Llm");
        device.PresentedFileScanningExclusionPatterns.Should().Equal(presented);
        store.Trace.Clear();

        (await device.SaveFileScanningExclusionPatternsAsync(["*.tmp", "cache/**"])).IsSuccess.Should().BeTrue();

        store.Trace.Should().Equal("update:FileScanning", "save");
        store.Current.FileScanning.ExclusionPatterns.Should().Equal("*.tmp", "cache/**");
        store.Current.Llm.ChatModel.Should().Be("other-dirty");
        device.PresentedFileScanningExclusionPatterns.Should().Equal("*.tmp", "cache/**");
    }

    [Fact]
    public void MinerU_preset_snapshot_captures_all_six_presented_fields_without_a_credential()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store);
        IDeviceAppSettingsOwner device = owner;
        MinerUAppSettings original = owner.PresentedSnapshot.MinerU;
        store.Update(current => current with { MinerU = current.MinerU with { ModelVersion = "pipeline" } }, "MinerU");

        DeviceMinerUPresetPreferences captured = device.PresentedMinerUPresetPreferences;
        captured.Should().Be(new DeviceMinerUPresetPreferences(original.BaseUrl, original.ModelVersion,
            original.IsOcr, original.EnableTable, original.EnableFormula, original.PollingTimeoutSeconds));
        device.RefreshPresentedFromCurrent();
        device.PresentedMinerUPresetPreferences.ModelVersion.Should().Be("pipeline");
    }

    [Fact]
    public async Task Proxy_preferences_read_presented_and_save_without_writing_a_password()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store);
        IDeviceAppSettingsOwner device = owner;
        NetworkAppSettings presented = device.PresentedNetworkPreferences;
        store.Update(current => current with
        {
            Network = current.Network with { ProxyMode = NetworkProxyModes.None },
            Llm = current.Llm with { ChatModel = "other-dirty" }
        }, "Llm");
        device.PresentedNetworkPreferences.Should().Be(presented);
        store.Trace.Clear();

        NetworkAppSettings draft = presented with
        {
            ProxyMode = NetworkProxyModes.Manual,
            ProxyAddress = "http://127.0.0.1:8080", HasProxyPassword = true
        };
        (await device.SaveNetworkPreferencesAsync(draft)).IsSuccess.Should().BeTrue();

        store.Trace.Should().Equal("update:Network", "save");
        store.Current.Network.Should().Be(draft);
        store.Current.Llm.ChatModel.Should().Be("other-dirty");
        device.PresentedNetworkPreferences.Should().Be(draft);
    }

    [Fact]
    public void Deferred_ui_update_merges_current_only_without_saving_or_changing_other_categories()
    {
        FakeStore store = new();
        int presentations = 0;
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => presentations++);
        IDeviceAppSettingsOwner device = owner;
        MetadataLookupAppSettings originalLookup = store.Current.MetadataLookup;
        store.Update(current => current with
        {
            Ui = current.Ui with { ReadingFontSize = 22 },
            Llm = current.Llm with { ChatModel = "newer-model" }
        }, "Llm");
        store.Trace.Clear();
        device.UpdateUiPreferencesDeferred(ui => ui with { ParseVirtualLinksInSearchBar = false });

        store.Trace.Should().Equal("update:Ui");
        presentations.Should().Be(1);
        store.Current.Ui.ReadingFontSize.Should().Be(22);
        store.Current.Ui.ParseVirtualLinksInSearchBar.Should().BeFalse();
        store.Current.Llm.ChatModel.Should().Be("newer-model");
        store.Current.MetadataLookup.Should().Be(originalLookup);
        store.Disk.Ui.ParseVirtualLinksInSearchBar.Should().BeTrue();
        device.PresentedUiPreferences.ParseVirtualLinksInSearchBar.Should().BeFalse();
    }

    [Fact]
    public async Task Fake_store_Current_is_authoritative_and_reload_view_diverges_until_explicit_refresh()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store, () => store.Disk);
        IDeviceAppSettingsOwner device = owner;
        string diskModel = store.Disk.Llm.ChatModel;
        owner.UpdatePresented(current => current with { Llm = current.Llm with { ChatModel = "pending" } }, "Llm");
        device.DeviceSettings.Llm.ChatModel.Should().Be("pending");
        device.PresentedSettings.Llm.ChatModel.Should().Be("pending");
        device.ReloadPresentedFromDisk();
        device.PresentedSettings.Llm.ChatModel.Should().Be(diskModel);
        device.DeviceSettings.Llm.ChatModel.Should().Be("pending");
        store.IsDirty.Should().BeTrue();
        await owner.SaveImmediatelyAsync();
        store.Disk.Llm.ChatModel.Should().Be("pending");
        device.PresentedSettings.Llm.ChatModel.Should()
            .Be(diskModel, "a store-only save must not refresh the presented read view");
        device.RefreshPresentedFromCurrent();
        device.PresentedSettings.Llm.ChatModel.Should().Be("pending");
    }

    [Fact]
    public async Task Failed_save_refreshes_presented_Current_and_preserves_dirty_draft_with_no_DTO_cache()
    {
        FakeStore store = new() { FailSave = true };
        AppSettingsPresentationOwner owner = new(store);
        IDeviceAppSettingsOwner device = owner;
        SettingsSaveResult failed =
            await device.SaveLlmAsync(device.DeviceSettings.Llm with { ChatModel = "failed-draft" });
        failed.IsSuccess.Should().BeFalse();
        device.PresentedSettings.Llm.ChatModel.Should().Be("failed-draft");
        store.IsDirty.Should().BeTrue();
        store.Update(current => current with { Llm = current.Llm with { ChatModel = "external-current" } }, "Llm");
        device.DeviceSettings.Llm.ChatModel.Should().Be("external-current");
        device.PresentedSettings.Llm.ChatModel.Should().Be("failed-draft");
        store.SavedSources.Should().ContainSingle().Which.Llm.ChatModel.Should().Be("failed-draft");
    }

    [Fact]
    public async Task Credential_signal_precedes_save_and_uses_the_presented_view_not_dirty_Current()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store, () => store.Disk,
            () => store.Trace.Add("presented-refresh"));
        owner.LlmRuntimeSnapshotChanged += (_, change) =>
            store.Trace.Add("credential-notify:" + change.Snapshot.ChatModel);
        IDeviceAppSettingsOwner device = owner;
        string shown = device.PresentedSettings.Llm.ChatModel;
        store.Update(current => current with { Llm = current.Llm with { ChatModel = "hidden" } }, "Llm");
        store.Trace.Clear();
        store.Trace.Add("credential-stored-by-id");
        device.NotifyLlmCredentialsChanged();
        await device.SaveLlmAsync(device.DeviceSettings.Llm with { ChatModel = "save-after-credential" });
        store.Trace.Should().Equal("credential-stored-by-id", "credential-notify:" + shown, "update:Llm", "save",
            "presented-refresh");
    }

    [Fact]
    public async Task Credential_notification_publishes_one_fresh_equal_snapshot_and_never_echoes_a_commit()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store);
        IDeviceAppSettingsOwner device = owner;
        List<LlmAppSettings> published = [];
        int commits = 0;
        owner.LlmRuntimeSnapshotChanged += (_, change) => published.Add(change.Snapshot);
        owner.SettingsCommitted += (_, _) => commits++;
        LlmAppSettings presented = owner.PresentedSnapshot.Llm;

        // A dirty/committed Current never replaces the presented values this notification carries.
        store.Update(current => current with { Llm = current.Llm with { ChatModel = "newer-current" } }, "Llm");
        device.NotifyLlmCredentialsChanged();

        published.Should().ContainSingle();
        published[0].Should().NotBeSameAs(presented,
            "cached clients re-resolve credentials when the snapshot instance changes");
        published[0].Should().Be(presented);
        commits.Should().Be(0, "a credential change is not a settings commit");

        device.NotifyLlmCredentialsChanged();
        published.Should().HaveCount(2);
        ReferenceEquals(published[0], published[1]).Should().BeFalse(
            "each notification publishes a fresh instance");
        commits.Should().Be(0);

        await device.SaveLlmAsync(device.DeviceSettings.Llm with { ChatModel = "saved" });
        commits.Should().Be(1);
        published.Should().HaveCount(2, "a settings commit must not re-publish the credential snapshot");
    }

    [Fact]
    public async Task Scoped_overlay_is_read_only_valid_only_for_its_Library_and_never_written_to_disk()
    {
        using TemporaryAppSettingsFile file = new();
        AppSettingsStore store = new(file.Path, PatchouliAppSettings.Load(file.Path), TimeSpan.FromDays(1));
        string settingsPath = file.Path;
        await using AppSettingsPresentationOwner owner = new(store, () => PatchouliAppSettings.Load(settingsPath));
        IDeviceAppSettingsOwner device = owner;
        LibraryId library = new(Guid.NewGuid());
        DeviceSettingsReadScope scope = new(library, 7);
        const string marker = "overlay-must-not-persist";
        DeviceMetadataLookupOverlay overlay = new(library, 7,
            new MetadataLookupAppSettings([new MetadataSourcePreference(marker, true)]));
        device.GetEffectiveSettings(scope, overlay).MetadataLookup.Sources.Should()
            .ContainSingle(source => source.SourceId == marker);
        device.GetEffectiveSettings(new DeviceSettingsReadScope(new LibraryId(Guid.NewGuid()), 7), overlay)
            .MetadataLookup.Sources.Should().NotContain(source => source.SourceId == marker);
        device.GetEffectiveSettings(new DeviceSettingsReadScope(library, 8), overlay).MetadataLookup.Sources.Should()
            .NotContain(source => source.SourceId == marker);
        device.DeviceSettings.MetadataLookup.Sources.Should().NotContain(source => source.SourceId == marker);
        device.PresentedSettings.MetadataLookup.Sources.Should().NotContain(source => source.SourceId == marker);
        store.IsDirty.Should().BeFalse("effective-read projection must not edit the device store");
        PatchouliAppSettings effective = owner.GetEffectivePresented(scope, overlay);
        (await owner.UpdateAndSavePresentedAsync(
                effective with { Llm = effective.Llm with { ChatModel = "device-write" } }, null, scope, overlay))
            .IsSuccess
            .Should().BeTrue();
        (await File.ReadAllTextAsync(file.Path)).Should().NotContain(marker);
        PatchouliAppSettings.Load(file.Path).MetadataLookup.Sources.Should()
            .NotContain(source => source.SourceId == marker);
        device.DeviceSettings.Llm.ChatModel.Should().Be("device-write");
        owner.UpdatePresented(_ => effective with { Llm = effective.Llm with { ChatModel = "closure-write" } }, null,
            scope, overlay);
        (await owner.SaveImmediatelyAsync()).IsSuccess.Should().BeTrue();
        (await File.ReadAllTextAsync(file.Path)).Should().NotContain(marker,
            "a legacy deferred closure may capture an effective view but must not turn its overlay into a device edit");
        store.Current.MetadataLookup.Sources.Should().NotContain(source => source.SourceId == marker);
        device.UpdateUiPreferencesDeferred(ui => ui with { ExpandFullTextSearchResults = false });
        (await owner.FlushAsync()).IsSuccess.Should().BeTrue();
        (await File.ReadAllTextAsync(file.Path)).Should().NotContain(marker,
            "a Ui-only deferred write must never capture the Library metadata overlay");
    }

    [Fact]
    public async Task Category_merge_preserves_concurrent_unrelated_edits_and_device_owned_sync_fields()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store);
        PatchouliAppSettings stale = store.Current;
        store.Update(
            current => current with
            {
                Llm = current.Llm with { ChatModel = "newer-llm" },
                Sync = current.Sync with { DeviceName = "newer-device" }
            }, "Llm");
        await owner.UpdateAndSavePresentedAsync(stale with { Ui = stale.Ui with { PaletteId = "gruvbox" } }, "Ui",
            new DeviceSettingsReadScope(null, 0), null);
        store.Current.Llm.ChatModel.Should().Be("newer-llm");
        store.Current.Sync.DeviceName.Should().Be("newer-device");
        store.Current.Ui.PaletteId.Should().Be("gruvbox");
        DeviceRootBindingAppSettings binding = new("library", "sync_root", "root", "device", "", "local", true);
        store.Update(current => current with
        {
            Sync = current.Sync with
            {
                DeviceBindings = [binding],
                SnapshotState = Infrastructure.Snapshots.SnapshotSyncLocalState.NotConfigured,
                SyncedSettingKeys = ["device-owned-key"]
            }
        }, "Sync");
        SyncAppSettings deviceOwned = store.Current.Sync;
        owner.UpdatePresented(stale with { Sync = stale.Sync with { DeviceName = "explicit-sync-name" } }, "Sync",
            new DeviceSettingsReadScope(null, 0), null);
        store.Current.Sync.DeviceBindings.Should().Equal(deviceOwned.DeviceBindings);
        store.Current.Sync.SnapshotState.Should().Be(deviceOwned.SnapshotState);
        store.Current.Sync.SyncedSettingKeys.Should().Equal(deviceOwned.SyncedSettingKeys);
    }

    [Fact]
    public void Public_device_projection_has_no_Host_types_peer_paths_or_secret_fields()
    {
        FakeStore store = new();
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(store);
        JsonSerializer.Serialize(owner.DeviceSettings).Should().NotContain("RuntimeDatabasePath").And
            .NotContain("SettingsPath").And.NotContain("ApiKey").And.NotContain("Secret");
        typeof(IDeviceAppSettingsOwner).Assembly.GetReferencedAssemblies()
            .Where(assembly => assembly.Name!.StartsWith("Patchouli.")).Select(assembly => assembly.Name).Should()
            .Equal("Patchouli.Core");
    }

    [Fact]
    public void Captured_presented_edit_before_reload_does_not_rebind_to_the_newer_view()
    {
        FakeStore store = new();
        AppSettingsPresentationOwner owner = new(store, () => store.Disk);
        owner.UpdatePresented(
            current => current with { Llm = current.Llm with { ChatModel = "captured-before-reload" } }, "Llm");
        PatchouliAppSettings captured = owner.PresentedSnapshot;
        Func<PatchouliAppSettings, PatchouliAppSettings> edit = current => current with { Llm = captured.Llm };
        owner.ReloadPresentedFromDisk();
        owner.PresentedSnapshot.Llm.ChatModel.Should().Be(store.Disk.Llm.ChatModel);
        store.Update(current => current with { Llm = current.Llm with { ChatModel = "newer-current" } }, "Llm");
        owner.UpdatePresented(edit, "Llm");
        store.Current.Llm.ChatModel.Should().Be("captured-before-reload");
        owner.PresentedSnapshot.Llm.ChatModel.Should().Be("captured-before-reload");
    }

    [Fact]
    public async Task Committed_notification_sequence_precedes_post_save_presentation_refresh()
    {
        FakeStore store = new();
        List<string> order = [];
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => order.Add("refresh"));
        owner.SettingsCommitted += (_, change) =>
            order.Add("commit:" + change.CommitSequence + ":" + change.Snapshot.Llm.ChatModel);
        IDeviceAppSettingsOwner device = owner;
        await device.SaveLlmAsync(device.DeviceSettings.Llm with { ChatModel = "first" });
        await device.SaveLlmAsync(device.DeviceSettings.Llm with { ChatModel = "second" });
        order.Should().Equal("commit:1:first", "refresh", "commit:2:second", "refresh");
        store.SavedSources.Select(source => source.Llm.ChatModel).Should().Equal("first", "second");
    }

    private sealed class FakeStore : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = PatchouliAppSettings.Default();
        public PatchouliAppSettings Disk { get; private set; } = PatchouliAppSettings.Default();
        public bool IsDirty { get; private set; }
        public bool FailSave { get; init; }
        public List<string> Trace { get; } = [];
        public List<PatchouliAppSettings> SavedSources { get; } = [];

        private long _commitSequence;
        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted;

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> update, string? category = null)
        {
            Current = update(Current);
            IsDirty = true;
            Trace.Add("update:" + category);
        }

        public Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            Trace.Add("save");
            SavedSources.Add(Current);
            if (FailSave)
            {
                return Task.FromResult(new SettingsSaveResult(false, "injected_failure", "injected save failure",
                    "user_settings", true));
            }

            Disk = Current;
            IsDirty = false;
            long sequence = ++_commitSequence;
            SettingsCommitted?.Invoke(this,
                new AppSettingsCommittedEventArgs(Disk, ["Llm"], new Dictionary<string, long> { ["Llm"] = sequence },
                    sequence));
            return Task.FromResult(SettingsSaveResult.Success);
        }

        public Task<SettingsSaveResult> FlushAsync(CancellationToken token = default)
        {
            return SaveImmediatelyAsync(token);
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAndMetadataLookupAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, MetadataLookupAppSettings lookup, CancellationToken token = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
