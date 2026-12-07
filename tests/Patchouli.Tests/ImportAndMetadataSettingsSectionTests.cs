using FluentAssertions;
using Patchouli.Host.Composition;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

/// <summary>
/// Row6a section reads: Import stays on the presented/effective device view and Metadata reads the
/// current Library overlay. Every MainWindow is created and asynchronously released inside the shared
/// live headless dispatch, with named await bounds for the asynchronous workflow.
/// </summary>
[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class ImportAndMetadataSettingsSectionTests(AvaloniaSharedSessionFixture headless)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Import_section_reads_presented_preference_while_a_newer_Current_edit_stays_unapplied()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            PatchouliAppSettings seed = PatchouliAppSettings.Load(file.Path);
            seed = seed with
            {
                Sync = seed.Sync with { DeviceId = "row6a-device", SyncRootId = "row6a-sync-root" },
                Import = new ImportAppSettings(0.4)
            };
            seed.Save(file.Path).IsSuccess.Should().BeTrue();
            (await seed.SaveFieldLevelAsync(file.Path, new HashSet<string> { "Import" }).WaitAsync(Deadline))
                .IsSuccess.Should().BeTrue();
            AppSettingsStore store = new(file.Path, PatchouliAppSettings.Load(file.Path), TimeSpan.FromDays(1));
            store.Update(current => current with { Import = new ImportAppSettings(0.6) }, "Import");

            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store);
            ImportSettingsViewModel section = main.Settings.ImportSettings;

            section.MaxFailedPageRatioPercent.Should().Be(40,
                "the 导入 section reads the presented/effective view, not a newer dirty Current edit");
            main.DeviceSettingsOwner.DeviceSettings.Import.MaxFailedPageRatio.Should().Be(0.6);
            main.DeviceSettingsOwner.PresentedSettings.Import.MaxFailedPageRatio.Should().Be(0.4);
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Metadata_section_constructor_and_discard_read_the_current_library_overlay_without_persisting_it()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            string root = Path.Combine(Path.GetTempPath(), $"patchouli-metadata-overlay-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            string settingsPath = Path.Combine(root, "appsettings.json");
            string databasePath = Path.Combine(root, "runtime.sqlite");
            try
            {
                PatchouliAppSettings settings = PatchouliAppSettings.Default() with
                {
                    Runtime = PatchouliAppSettings.Default().Runtime with { RuntimeDatabasePath = databasePath }
                };
                settings.Save(settingsPath).IsSuccess.Should().BeTrue();

                await using MainWindowViewModel main = new(settingsPath: settingsPath)
                    { RuntimeDatabasePath = databasePath };
                HostServices services = await main.ServicesAsync().WaitAsync(Deadline);
                (await services.Library.CreateLibraryAsync("Overlay library").WaitAsync(Deadline)).IsSuccess.Should()
                    .BeTrue();

                SyncSettingsViewModel sync = main.Settings.SyncSettings;
                await sync.LoadAsync().WaitAsync(Deadline);
                sync.SyncRoot = Path.Combine(root, "sync");
                sync.SyncMetadataLookup = true;
                await sync.SaveAsync().WaitAsync(Deadline);
                sync.LastError.Should().BeNull();

                MetadataLookupAppSettings overlay = new(
                [
                    new MetadataSourcePreference("calis", false),
                    new MetadataSourcePreference("crossref", true)
                ]);
                (await services.SaveSyncedMetadataLookupAsync(overlay, main.AppOptions.Sync.DeviceId)
                        .WaitAsync(Deadline))
                    .IsSuccess.Should().BeTrue();
                await main.RefreshSyncedMetadataLookupAsync().WaitAsync(Deadline);

                using MetadataLookupSettingsViewModel fresh = new(main);
                fresh.Sources.Single(source => source.SourceId == "calis").Enabled.Should().BeFalse(
                    "the section constructor reads the effective presented view with the current Library overlay");

                MetadataLookupSettingsViewModel section = main.Settings.MetadataLookupSettings;
                section.Sources.Single(source => source.SourceId == "calis").Enabled = true;
                section.IsDirty.Should().BeTrue();
                await section.DiscardAsync().WaitAsync(Deadline);
                section.Sources.Single(source => source.SourceId == "calis").Enabled.Should().BeFalse(
                    "discard reads the same effective overlay instead of the plain device presented value");

                PatchouliAppSettings persisted = PatchouliAppSettings.Load(settingsPath);
                persisted.MetadataLookup.Sources.Single(source => source.SourceId == "calis").Enabled.Should().BeTrue(
                    "the Library overlay is a read overlay and must never be written into device settings");
                return 0;
            }
            finally
            {
                SqliteTestCleanup.ReleasePools(databasePath);
                TestTempFileCleanup.DeleteDirectoryWithRetry(root);
            }
        }, CancellationToken.None);
    }
}
