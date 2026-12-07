using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

/// <summary>
/// Row6a device projection: CitationInterop and Import stay on the authoritative Current/presented
/// projections, and the CAYW field save keeps the existing current-based CitationInterop category
/// behaviour (including the real store's zero commit notification for that category).
/// </summary>
public sealed class CitationInteropAndImportAppSettingsContractTests
{
    [Fact]
    public void Current_and_presented_projections_stay_distinct_after_reloading_from_disk()
    {
        PatchouliAppSettings current = PatchouliAppSettings.Default() with
        {
            CitationInterop = new CitationInteropAppSettings(true, 24601) { ZoteroConnectorEnabled = true },
            Import = new ImportAppSettings(0.65),
            Llm = PatchouliAppSettings.Default().Llm with { ChatModel = "current-model" }
        };
        PatchouliAppSettings presented = PatchouliAppSettings.Default() with
        {
            CitationInterop = new CitationInteropAppSettings(false, 23120),
            Import = new ImportAppSettings(0.25),
            Llm = PatchouliAppSettings.Default().Llm with { ChatModel = "presented-model" }
        };
        FakeStore store = new(current) { Disk = presented };
        IDeviceAppSettingsOwner device = new AppSettingsPresentationOwner(store, () => store.Disk,
            initialPresented: presented);

        AssertProjection(device.DeviceSettings, current);
        AssertProjection(device.PresentedSettings, presented);

        store.Disk = PatchouliAppSettings.Default() with
        {
            CitationInterop = new CitationInteropAppSettings(false, 23121),
            Import = new ImportAppSettings(0.35)
        };
        device.ReloadPresentedFromDisk();

        device.DeviceSettings.CitationInterop.Should().Be(current.CitationInterop,
            "a disk reload refreshes only the presented read view");
        device.DeviceSettings.Import.Should().Be(current.Import);
        device.PresentedSettings.CitationInterop.Should().Be(store.Disk.CitationInterop);
        device.PresentedSettings.Import.Should().Be(store.Disk.Import);
    }

    [Fact]
    public async Task
        CitationInterop_save_patches_only_the_edited_fields_from_Current_and_keeps_the_existing_save_order()
    {
        PatchouliAppSettings current = PatchouliAppSettings.Default() with
        {
            CitationInterop = new CitationInteropAppSettings(false, 23119) { ZoteroConnectorEnabled = false },
            Import = new ImportAppSettings(0.45),
            Llm = PatchouliAppSettings.Default().Llm with { ChatModel = "current-before-save" }
        };
        FakeStore store = new(current)
        {
            SaveGate = new TaskCompletionSource<SettingsSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => store.Trace.Add("refresh"),
            initialPresented: PatchouliAppSettings.Default());
        IDeviceAppSettingsOwner device = owner;
        int commits = 0;
        owner.SettingsCommitted += (_, _) => commits++;

        Task<SettingsSaveResult> save = device.SaveCitationInteropAsync(true, 24602, true);
        save.IsCompleted.Should().BeFalse();
        store.Trace.Should().Equal("update:CitationInterop", "save");
        store.Current.CitationInterop.Should().Be(new CitationInteropAppSettings(true, 24602)
            { ZoteroConnectorEnabled = true });
        device.PresentedSettings.CitationInterop.Should().Be(store.Current.CitationInterop,
            "the existing pre-save capture makes the attempted fields visible before persistence completes");
        store.Current.Import.Should().Be(current.Import, "a CitationInterop save must not restore a stale Import view");
        store.Current.Llm.ChatModel.Should().Be("current-before-save");

        PatchouliAppSettings duringSave = store.Current with
        {
            Llm = store.Current.Llm with { ChatModel = "edited-during-save" },
            Import = new ImportAppSettings(0.55)
        };
        store.Update(_ => duringSave, "Llm");
        store.SaveGate.TrySetResult(SettingsSaveResult.Success);

        (await save).IsSuccess.Should().BeTrue();
        store.Trace.Should().Equal("update:CitationInterop", "save", "update:Llm", "refresh");
        commits.Should().Be(0, "the real store has no CitationInterop commit category to publish");
        store.Saved.Single().CitationInterop.Should().Be(store.Current.CitationInterop);
        owner.PresentedSnapshot.Should().BeSameAs(store.Current);
        owner.PresentedSnapshot.Llm.ChatModel.Should().Be("edited-during-save");
        owner.PresentedSnapshot.Import.Should().Be(duringSave.Import);
    }

    [Fact]
    public async Task CitationInterop_save_through_the_real_store_persists_all_edited_fields_without_a_commit_echo()
    {
        using TemporaryAppSettingsFile file = new();
        string settingsPath = file.Path;
        PatchouliAppSettings initial = PatchouliAppSettings.Default() with
        {
            Mcp = PatchouliAppSettings.Default().Mcp with { Port = 4537 }
        };
        initial.Save(settingsPath).IsSuccess.Should().BeTrue();
        AppSettingsStore store = new(settingsPath, PatchouliAppSettings.Load(settingsPath), TimeSpan.FromDays(1));
        await using AppSettingsPresentationOwner owner = new(store, () => PatchouliAppSettings.Load(settingsPath));
        IDeviceAppSettingsOwner device = owner;
        int commits = 0;
        owner.SettingsCommitted += (_, _) => commits++;

        (await device.SaveCitationInteropAsync(true, 24603, true)).IsSuccess.Should().BeTrue();

        commits.Should().Be(0, "a CitationInterop-only save publishes no settings commit");
        PatchouliAppSettings persisted = PatchouliAppSettings.Load(settingsPath);
        persisted.CitationInterop.Should().Be(new CitationInteropAppSettings(true, 24603)
            { ZoteroConnectorEnabled = true });
        persisted.Mcp.Port.Should().Be(4537, "the category save preserves unrelated sections");
        device.DeviceSettings.CitationInterop.Should().Be(persisted.CitationInterop);
        device.PresentedSettings.CitationInterop.Should().Be(persisted.CitationInterop);
    }

    [Fact]
    public async Task CitationInterop_failure_returns_the_exact_result_keeps_dirty_Current_and_never_echoes_a_commit()
    {
        PatchouliAppSettings original = PatchouliAppSettings.Default();
        SettingsSaveResult failure = new(false, "injected_failure", "original save message", "user_settings", true);
        FakeStore store = new(original) { SaveResult = failure };
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => store.Trace.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        int commits = 0;
        owner.SettingsCommitted += (_, _) => commits++;

        SettingsSaveResult result = await device.SaveCitationInteropAsync(true, 24604, true);

        result.Should().BeSameAs(failure);
        commits.Should().Be(0);
        store.IsDirty.Should().BeTrue();
        store.Disk.Should().BeSameAs(original);
        device.PresentedSettings.CitationInterop.Should().Be(new CitationInteropAppSettings(true, 24604)
            { ZoteroConnectorEnabled = true }, "the failed attempted fields stay visible in the presented view");
        store.Trace.Should().Equal("update:CitationInterop", "save", "refresh");
    }

    [Fact]
    public void Effective_projection_uses_a_matching_library_overlay_and_falls_back_to_presented_when_stale()
    {
        PatchouliAppSettings current = PatchouliAppSettings.Default() with
        {
            MetadataLookup = new MetadataLookupAppSettings([new MetadataSourcePreference("current", true)])
        };
        PatchouliAppSettings presented = PatchouliAppSettings.Default() with
        {
            MetadataLookup = new MetadataLookupAppSettings([new MetadataSourcePreference("presented", true)])
        };
        FakeStore store = new(current);
        IDeviceAppSettingsOwner device = new AppSettingsPresentationOwner(store, initialPresented: presented);
        LibraryId library = new(Guid.NewGuid());
        DeviceMetadataLookupOverlay overlay = new(library, 7,
            new MetadataLookupAppSettings([new MetadataSourcePreference("overlay", true)]));

        device.GetEffectiveSettings(new DeviceSettingsReadScope(library, 7), overlay).MetadataLookup.Sources.Should()
            .ContainSingle(source => source.SourceId == "overlay");
        foreach (DeviceSettingsReadScope stale in new[]
                 {
                     new DeviceSettingsReadScope(library, 6),
                     new DeviceSettingsReadScope(new LibraryId(Guid.NewGuid()), 7),
                     new DeviceSettingsReadScope(null, 7)
                 })
        {
            device.GetEffectiveSettings(stale, overlay).MetadataLookup.Sources.Should()
                .ContainSingle(source => source.SourceId == "presented",
                    "a stale overlay falls back to the presented device view, never to dirty Current");
        }
    }

    private static void AssertProjection(DeviceAppSettingsProjection projection, PatchouliAppSettings expected)
    {
        projection.CitationInterop.Should().Be(expected.CitationInterop);
        projection.Import.Should().Be(expected.Import);
        JsonSerializer.Serialize(projection.Llm).Should()
            .Be(JsonSerializer.Serialize(JsonSerializer.SerializeToElement(expected.Llm)
                .Deserialize<DeviceLlmSettings>()));
    }

    private sealed class FakeStore(PatchouliAppSettings initial) : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = initial;
        public PatchouliAppSettings Disk { get; set; } = initial;
        public bool IsDirty { get; private set; }
        public List<string> Trace { get; } = [];
        public List<PatchouliAppSettings> Saved { get; } = [];
        public TaskCompletionSource<SettingsSaveResult>? SaveGate;
        public SettingsSaveResult SaveResult { get; init; } = SettingsSaveResult.Success;

        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
        {
            add { }
            remove { }
        }

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null)
        {
            Current = updater(Current);
            IsDirty = true;
            Trace.Add("update:" + fieldCategory);
        }

        public async Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            Trace.Add("save");
            PatchouliAppSettings snapshot = Current;
            Saved.Add(snapshot);
            SettingsSaveResult result = SaveGate is null ? SaveResult : await SaveGate.Task.WaitAsync(token);
            if (result.IsSuccess)
            {
                Disk = snapshot;
                IsDirty = !ReferenceEquals(Current, snapshot);
            }

            return result;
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
