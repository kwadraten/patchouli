using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

/// <summary>
/// Row2 (AppRuntimeOptions) UI regressions through the real MainWindow producer: injected device paths
/// for the remember-off default, path-persist failure ordering after a database opens, and the startup
/// section's draft retention and Runtime-only save. Every MainWindow is created and asynchronously
/// disposed inside one live headless dispatch.
/// </summary>
[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class StartupSettingsSectionTests(AvaloniaSharedSessionFixture headless)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Remember_off_startup_uses_the_injected_device_default_without_opening_a_library()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            string root = Path.GetDirectoryName(file.Path)!;
            string remembered = PatchouliAppSettings.Load(file.Path).Runtime.RuntimeDatabasePath;
            SeedRuntime(file.Path, runtime => runtime with { RememberLastDatabase = false });
            string injectedDefault = Path.Combine(root, "data", "patchouli-runtime.sqlite");

            await using MainWindowViewModel main = new(settingsPath: file.Path,
                appPaths: new TestAppPaths(root));

            main.RuntimeDatabasePath.Should().Be(injectedDefault,
                "remember-off must start from the injected device paths, never the platform profile");
            main.RuntimeDatabasePath.Should().NotBe(AppRuntimeOptions.Default().RuntimeDatabasePath);
            main.HasOpenRuntimeDatabase.Should().BeFalse("reading the default must not acquire a Library");
            File.Exists(injectedDefault).Should().BeFalse();

            StartupSettingsViewModel section = main.Settings.StartupSettings;
            section.RememberLastDatabase.Should().BeFalse();
            section.RuntimeDatabasePath.Should().Be(injectedDefault,
                "the startup card shows the database the next launch opens");

            List<string?> raised = [];
            section.PropertyChanged += (_, change) => raised.Add(change.PropertyName);
            section.RememberLastDatabase = true;
            raised.Should().Contain(nameof(StartupSettingsViewModel.RuntimeDatabasePath));
            section.RuntimeDatabasePath.Should().Be(remembered,
                "with remember-last on, the next launch reopens the persisted choice");
            section.IsDirty.Should().BeTrue();
            PatchouliAppSettings.Load(file.Path).Runtime.RememberLastDatabase.Should().BeFalse();
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Path_persist_failure_after_the_database_opens_remains_the_final_error_status()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            string remembered = PatchouliAppSettings.Load(file.Path).Runtime.RuntimeDatabasePath;
            string opened = file.CreateDatabasePath("opened");
            const string failure = "injected runtime path persist failure";
            GatedSettingsStore store = new(file.Path)
            {
                FailWhen = settings => SamePath(settings.Runtime.RuntimeDatabasePath, opened),
                Failure = new SettingsSaveResult(false, "settings_io_failed", failure, "user_settings", true)
            };

            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store,
                appPaths: new TestAppPaths(Path.GetDirectoryName(file.Path)!));
            main.RuntimeDatabasePath = opened;
            await main.OpenDatabaseCommand.ExecuteAsync().WaitAsync(Deadline);

            main.HasOpenRuntimeDatabase.Should().BeTrue();
            store.FailedSaves.Should().Be(1, "the opened path is persisted exactly once");
            main.Status.Should().Be(failure,
                "the ready message must not overwrite the remember-last persist failure");
            main.StatusIsError.Should().BeTrue();
            store.IsDirty.Should().BeTrue("the failed Runtime edit stays pending for a retry");
            PatchouliAppSettings.Load(file.Path).Runtime.RuntimeDatabasePath.Should().Be(remembered);
            return 0;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Successful_open_reports_ready_and_persists_the_path_only_when_remembered(bool remember)
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            string remembered = PatchouliAppSettings.Load(file.Path).Runtime.RuntimeDatabasePath;
            SeedRuntime(file.Path, runtime => runtime with { RememberLastDatabase = remember });
            string opened = file.CreateDatabasePath("opened");
            GatedSettingsStore store = new(file.Path)
            {
                Observe = settings => SamePath(settings.Runtime.RuntimeDatabasePath, opened)
            };

            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store,
                appPaths: new TestAppPaths(Path.GetDirectoryName(file.Path)!));
            main.RuntimeDatabasePath = opened;
            await main.OpenDatabaseCommand.ExecuteAsync().WaitAsync(Deadline);

            main.HasOpenRuntimeDatabase.Should().BeTrue();
            main.Status.Should().Be($"数据库已就绪：{opened}");
            main.StatusIsError.Should().BeFalse();
            store.ObservedSaves.Should().Be(remember ? 1 : 0);
            PatchouliAppSettings.Load(file.Path).Runtime.RuntimeDatabasePath.Should()
                .Be(remember ? Path.GetFullPath(opened) : remembered);
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Failed_compatibility_open_after_a_successful_open_keeps_the_remembered_path()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            SeedRuntime(file.Path, runtime => runtime with { RememberLastDatabase = true });
            string opened = file.CreateDatabasePath("opened");
            string incompatible = file.CreateDatabasePath("incompatible");
            await using (SqliteConnection connection = new($"Data Source={incompatible};Pooling=False"))
            {
                await connection.OpenAsync();
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "create table library_metadata(schema_version integer, min_host_version text);" +
                                      "insert into library_metadata values(2, '99.0.0');";
                await command.ExecuteNonQueryAsync();
            }

            GatedSettingsStore store = new(file.Path)
            {
                Observe = settings => SamePath(settings.Runtime.RuntimeDatabasePath, incompatible)
            };

            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store,
                appPaths: new TestAppPaths(Path.GetDirectoryName(file.Path)!));
            main.RuntimeDatabasePath = opened;
            await main.OpenDatabaseCommand.ExecuteAsync().WaitAsync(Deadline);
            main.HasOpenRuntimeDatabase.Should().BeTrue();
            PatchouliAppSettings.Load(file.Path).Runtime.RuntimeDatabasePath.Should().Be(Path.GetFullPath(opened));

            main.RuntimeDatabasePath = incompatible;
            await main.OpenDatabaseCommand.ExecuteAsync().WaitAsync(Deadline);

            main.StatusIsError.Should().BeTrue();
            main.Status.Should().Contain("请升级应用");
            main.IsStartupLoadingVisible.Should().BeFalse();
            SamePath(main.NextLaunchRuntimeDatabasePath, opened).Should().BeTrue(
                "a failed compatibility open must never become the next-launch database");
            main.Settings.StartupSettings.RuntimeDatabasePath.Should().Be(main.NextLaunchRuntimeDatabasePath);
            store.ObservedSaves.Should().Be(0, "the incompatible path is never persisted");
            store.Current.Runtime.RuntimeDatabasePath.Should().Be(Path.GetFullPath(opened));
            PatchouliAppSettings.Load(file.Path).Runtime.RuntimeDatabasePath.Should().Be(Path.GetFullPath(opened));
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Failed_startup_save_keeps_the_draft_dirty_with_the_exact_error_and_retries()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            const string failure = "injected startup save failure";
            GatedSettingsStore store = new(file.Path)
            {
                Failure = new SettingsSaveResult(false, "settings_io_failed", failure, "user_settings", true)
            };
            store.FailWhen = _ => store.Failure is not null;

            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store,
                appPaths: new TestAppPaths(Path.GetDirectoryName(file.Path)!));
            StartupSettingsViewModel section = main.Settings.StartupSettings;
            bool original = section.RememberLastDatabase;
            section.RememberLastDatabase = !original;

            await section.SaveAsync().WaitAsync(Deadline);

            section.SaveState.Should().Be(SettingsSaveState.Failed);
            section.LastError.Should().Be(failure);
            section.Status.Should().Be($"保存失败：{failure}");
            section.IsDirty.Should().BeTrue();
            section.CanSave.Should().BeTrue();
            section.RememberLastDatabase.Should().Be(!original, "a failed save never reverts the draft");
            PatchouliAppSettings.Load(file.Path).Runtime.RememberLastDatabase.Should().Be(original);

            store.Failure = null;
            await section.SaveAsync().WaitAsync(Deadline);

            section.SaveState.Should().Be(SettingsSaveState.Saved);
            section.LastError.Should().BeNull();
            section.IsDirty.Should().BeFalse();
            PatchouliAppSettings.Load(file.Path).Runtime.RememberLastDatabase.Should().Be(!original);
            return 0;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Startup_save_patches_only_runtime_and_never_remembers_an_unopened_typed_path()
    {
        await headless.Session.Dispatch<int>(async () =>
        {
            using TemporaryAppSettingsFile file = new();
            SeedRuntime(file.Path, runtime => runtime with { RememberLastDatabase = false });
            AppRuntimeOptions before = PatchouliAppSettings.Load(file.Path).Runtime;
            GatedSettingsStore store = new(file.Path);

            await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store,
                appPaths: new TestAppPaths(Path.GetDirectoryName(file.Path)!));
            StartupSettingsViewModel section = main.Settings.StartupSettings;
            string stale = main.AppOptions.MinerU.BaseUrl;
            const string newer = "https://newer-device-edit.example";
            // A newer device edit in another category lands in Current after the window presented its view.
            store.Update(current => current with { MinerU = current.MinerU with { BaseUrl = newer } }, "MinerU");
            main.AppOptions.MinerU.BaseUrl.Should().Be(stale);
            main.RuntimeDatabasePath = file.CreateDatabasePath("typed-not-opened");

            section.RememberLastDatabase = true;
            await section.SaveAsync().WaitAsync(Deadline);

            section.SaveState.Should().Be(SettingsSaveState.Saved);
            PatchouliAppSettings persisted = PatchouliAppSettings.Load(file.Path);
            persisted.Runtime.Should().Be(before with { RememberLastDatabase = true },
                "only the remember-last field changes; a typed-but-unopened path is never remembered");
            persisted.MinerU.BaseUrl.Should().Be(newer, "a Runtime save must not revert another category");
            store.Current.MinerU.BaseUrl.Should().Be(newer);
            main.AppOptions.MinerU.BaseUrl.Should().Be(newer);
            return 0;
        }, CancellationToken.None);
    }

    private static void SeedRuntime(string settingsPath, Func<AppRuntimeOptions, AppRuntimeOptions> update)
    {
        PatchouliAppSettings settings = PatchouliAppSettings.Load(settingsPath);
        (settings with { Runtime = update(settings.Runtime) }).Save(settingsPath).IsSuccess.Should().BeTrue();
    }

    private static bool SamePath(string left, string right)
    {
        return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Real store with a predicate-selected injected save failure; no debounce writes.</summary>
    private sealed class GatedSettingsStore(string settingsPath) : IAppSettingsStore
    {
        private readonly AppSettingsStore _inner =
            new(settingsPath, PatchouliAppSettings.Load(settingsPath), TimeSpan.FromDays(1));

        public Func<PatchouliAppSettings, bool>? FailWhen { get; set; }
        public Func<PatchouliAppSettings, bool>? Observe { get; set; }
        public SettingsSaveResult? Failure { get; set; }
        public int FailedSaves { get; private set; }
        public int ObservedSaves { get; private set; }
        public PatchouliAppSettings Current => _inner.Current;
        public bool IsDirty => _inner.IsDirty;

        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
        {
            add => _inner.SettingsCommitted += value;
            remove => _inner.SettingsCommitted -= value;
        }

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null)
        {
            _inner.Update(updater, fieldCategory);
        }

        public Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken cancellationToken = default)
        {
            PatchouliAppSettings snapshot = _inner.Current;
            if (Observe?.Invoke(snapshot) == true)
            {
                ObservedSaves++;
            }

            if (Failure is { } failure && FailWhen?.Invoke(snapshot) == true)
            {
                FailedSaves++;
                return Task.FromResult(failure);
            }

            return _inner.SaveImmediatelyAsync(cancellationToken);
        }

        public Task<SettingsSaveResult> SaveCategoriesImmediatelyAsync(IReadOnlySet<string>? categories,
            CancellationToken cancellationToken = default)
        {
            return _inner.SaveCategoriesImmediatelyAsync(categories, cancellationToken);
        }

        public Task<SettingsSaveResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            return _inner.FlushAsync(cancellationToken);
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, CancellationToken cancellationToken = default)
        {
            return _inner.UpdateSyncBindingAsync(settings, binding, cancellationToken);
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAndMetadataLookupAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, MetadataLookupAppSettings materializedMetadataLookup,
            CancellationToken cancellationToken = default)
        {
            return _inner.UpdateSyncBindingAndMetadataLookupAsync(settings, binding, materializedMetadataLookup,
                cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            return _inner.DisposeAsync();
        }
    }
}
