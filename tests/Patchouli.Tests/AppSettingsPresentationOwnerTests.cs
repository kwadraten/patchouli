using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class AppSettingsPresentationOwnerTests
{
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
            settings => store.Trace.Add("credential-notify:" + settings.ChatModel),
            () => store.Trace.Add("presented-refresh"));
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
