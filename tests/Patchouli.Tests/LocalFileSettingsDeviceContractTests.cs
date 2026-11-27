using System.Collections;
using FluentAssertions;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

public sealed class LocalFileSettingsDeviceContractTests
{
    [Fact]
    public async Task Contract_only_construction_and_load_do_not_scan_probe_download_or_shell()
    {
        Store store = new();
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(store);
        LocalFileManagementSettingsViewModel page = new(owner);
        await page.LoadAsync();
        page.Locations.Should().BeEmpty();
        page.HasPageRenderCache.Should().BeFalse();
        page.PageRenderCacheDirectory.Should().BeEmpty();
        typeof(LocalFileManagementSettingsViewModel).GetField("_main",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)
            .Should()
            .BeNull();
        IDictionary admitted =
            (IDictionary)typeof(LocalFileManagementSettingsViewModel).GetField("_admittedDownloads",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)!;
        admitted.Count.Should().Be(0);
        store.Updates.Should().Be(0);
        store.Saves.Should().Be(0);
        page.RenderCacheLimitMiB.Should()
            .Be(Math.Round(owner.NormalizeRenderCachePreferences(owner.PresentedSettings.RenderCache).DiskLimitBytes /
                           (1024d * 1024)));
    }

    [Theory]
    [InlineData(-10d, -2d)]
    [InlineData(31.5d, 0.5d)]
    [InlineData(512.5d, 81.5d)]
    [InlineData(20000d, 200d)]
    public void Spinner_normalization_is_existing_Host_policy_and_save_is_deferred(double limit, double quality)
    {
        Store store = new();
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(store);
        LocalFileManagementSettingsViewModel page = new(owner);
        page.RenderCacheLimitMiB = limit;
        page.RenderCachePngQuality = quality;
        store.Current.RenderCache.Should().Be(RenderCacheAppSettings.FromPreferenceValues(limit, quality));
        store.Saves.Should().Be(0, "spinner edits must never jump ahead to immediate persistence");
        store.Categories.Should().OnlyContain(category => category == "RenderCache");
    }

    [Fact]
    public void Compare_against_presented_is_preserved_even_when_Current_has_an_uncommitted_different_value()
    {
        Store store = new();
        AppSettingsPresentationOwner owner = new(store);
        DeviceRenderCachePreferences shown = ((IDeviceAppSettingsOwner)owner).PresentedSettings.RenderCache;
        store.Update(
            current => current with { RenderCache = current.RenderCache with { DiskLimitBytes = 256L * 1024 * 1024 } },
            "RenderCache");
        int updates = store.Updates;
        owner.QueueRenderCachePreferences(shown.DiskLimitBytes / (1024d * 1024), shown.PngQuality);
        store.Updates.Should().Be(updates);
        store.Current.RenderCache.DiskLimitBytes.Should().Be(256L * 1024 * 1024);
        owner.QueueRenderCachePreferences(double.NaN, shown.PngQuality);
        store.Updates.Should().Be(updates);
    }

    [Fact]
    public async Task Deferred_edits_do_not_notify_before_commit_and_pending_other_category_keeps_its_order()
    {
        using TemporaryAppSettingsFile file = new();
        PatchouliAppSettings initial = PatchouliAppSettings.Load(file.Path);
        AppSettingsStore store = new(file.Path, initial, TimeSpan.FromDays(1));
        await using AppSettingsPresentationOwner owner = new(store);
        LocalFileManagementSettingsViewModel page = new(owner);
        List<AppSettingsCommittedEventArgs> committed = [];
        string settingsPath = file.Path;
        store.SettingsCommitted += (_, change) =>
        {
            PatchouliAppSettings disk = PatchouliAppSettings.Load(settingsPath);
            disk.RenderCache.Should().Be(change.Snapshot.RenderCache,
                "the observer runs only after the atomic file commit");
            committed.Add(change);
        };
        store.Update(current => current with { Llm = current.Llm with { ChatModel = "pending-before-spinner" } },
            "Llm");
        page.RenderCacheLimitMiB = 128;
        page.RenderCachePngQuality = 71;
        committed.Should().BeEmpty();
        PatchouliAppSettings.Load(file.Path).RenderCache.Should().Be(initial.RenderCache);
        store.Current.Llm.ChatModel.Should().Be("pending-before-spinner");
        (await store.FlushAsync()).IsSuccess.Should().BeTrue();
        committed.Should().ContainSingle();
        committed[0].Categories.Should().BeEquivalentTo(["Llm", "RenderCache"]);
        PatchouliAppSettings.Load(file.Path).RenderCache.Should()
            .Be(RenderCacheAppSettings.FromPreferenceValues(128, 71));
    }

    private sealed class Store : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = PatchouliAppSettings.Default();
        public bool IsDirty => Updates > 0;
        public int Updates { get; private set; }
        public int Saves { get; private set; }
        public List<string> Categories { get; } = [];

        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
        {
            add { }
            remove { }
        }

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> update, string? category = null)
        {
            Current = update(Current);
            Updates++;
            Categories.Add(category!);
        }

        public Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            Saves++;
            throw new InvalidOperationException("Preferences must remain deferred.");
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
