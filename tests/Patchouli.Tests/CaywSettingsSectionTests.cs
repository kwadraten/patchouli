using FluentAssertions;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

/// <summary>
/// CAYW section device-contract regressions: it reads the authoritative Current projection, keeps the
/// port-validation/no-save rule, and reports the existing exact success/failure statuses without a
/// fabricated commit or restart on failure. Every MainWindow is acquired and asynchronously released
/// inside the shared live headless dispatch.
/// </summary>
[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class CaywSettingsSectionTests(AvaloniaSharedSessionFixture headless)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Section_reads_Current_and_saves_the_edited_fields_with_the_existing_status()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            RecordingStore store = new(SeedDeviceIdentity(file) with
            {
                CitationInterop = new CitationInteropAppSettings(true, 24601) { ZoteroConnectorEnabled = true }
            });
            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store);
            CaywSettingsViewModel section = main.Settings.CaywSettings;

            section.Enabled.Should().BeTrue("the page reads Current, not the presented disk view");
            section.Port.Should().Be(24601);
            section.ZoteroConnectorEnabled.Should().BeTrue();
            store.Update(current => current with
            {
                Llm = current.Llm with { ChatModel = "newer-unrelated-edit" }
            }, "Llm");
            store.Categories.Clear();
            section.Port = 24602;
            await section.PendingSave.WaitAsync(Deadline);

            store.Categories.Should().Equal("CitationInterop");
            store.Current.CitationInterop.Should().Be(new CitationInteropAppSettings(true, 24602)
                { ZoteroConnectorEnabled = true });
            store.Current.Llm.ChatModel.Should().Be("newer-unrelated-edit",
                "the field patch must not restore another category from a stale view");
            section.SaveState.Should().Be(SettingsSaveState.Saved);
            section.LastError.Should().BeNull();
            section.Status.Should().Be("已保存，但服务未运行：等待运行数据库打开。");
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Invalid_port_rejects_before_any_save_with_the_exact_error()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            RecordingStore store = new(SeedDeviceIdentity(file));
            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store);
            CaywSettingsViewModel section = main.Settings.CaywSettings;

            section.Port = 0;
            await section.PendingSave.WaitAsync(Deadline);

            section.ValidationState.Should().Be(SettingsValidationState.Invalid);
            section.LastError.Should().Be("端口必须在 1–65535 之间。");
            section.Status.Should().Be("保存失败：端口必须在 1–65535 之间。");
            store.SaveCount.Should().Be(0, "validation owns the rejection; the owner must not receive a save");
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Failed_save_keeps_the_exact_error_and_does_not_report_success_or_restart()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            RecordingStore store = new(SeedDeviceIdentity(file))
            {
                Failure = new SettingsSaveResult(false, "injected", "injected CAYW failure", "user_settings", true)
            };
            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store);
            CaywSettingsViewModel section = main.Settings.CaywSettings;
            string statusBefore = main.CitationInteropStatusText;

            section.Port = 24603;
            await section.PendingSave.WaitAsync(Deadline);

            section.SaveState.Should().Be(SettingsSaveState.Failed);
            section.LastError.Should().Be("injected CAYW failure");
            section.Status.Should().Be("保存失败：injected CAYW failure");
            main.CitationInteropStatusText.Should().Be(statusBefore,
                "a failed save returns before the restart call");
            store.Current.CitationInterop.Port.Should().Be(24603,
                "the owner keeps the attempted Current edit for the retry surface");
            return 0;
        }, CancellationToken.None);
    }

    private static PatchouliAppSettings SeedDeviceIdentity(TemporaryAppSettingsFile file)
    {
        PatchouliAppSettings seed = PatchouliAppSettings.Load(file.Path);
        seed = seed with { Sync = seed.Sync with { DeviceId = "row6a-device", SyncRootId = "row6a-sync-root" } };
        seed.Save(file.Path).IsSuccess.Should().BeTrue();
        return seed;
    }

    private sealed class RecordingStore(PatchouliAppSettings initial) : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = initial;
        public PatchouliAppSettings Disk { get; private set; } = initial;
        public bool IsDirty { get; private set; }
        public SettingsSaveResult? Failure { get; init; }
        public int SaveCount { get; private set; }
        public List<string> Categories { get; } = [];

        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
        {
            add { }
            remove { }
        }

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null)
        {
            Current = updater(Current);
            IsDirty = true;
            if (fieldCategory is not null)
            {
                Categories.Add(fieldCategory);
            }
        }

        public Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            SaveCount++;
            SettingsSaveResult result = Failure ?? SettingsSaveResult.Success;
            if (result.IsSuccess)
            {
                Disk = Current;
                IsDirty = false;
            }

            return Task.FromResult(result);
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
