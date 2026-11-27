using System.Text.Json;
using Avalonia.Headless;
using FluentAssertions;
using Patchouli.Core.Credentials;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Settings;
using Patchouli.Llm;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;

namespace Patchouli.Tests;

[Collection("Avalonia")]
public sealed class MinerUPreferenceContractTests
{
    [Fact]
    public async Task
        Stale_presented_MinerU_capture_changes_ONLY_model_timeout_and_preserves_newer_Current_endpoint_flags_and_other_settings()
    {
        PatchouliAppSettings original = PatchouliAppSettings.Default();
        Store store = new(original);
        List<string> order = store.Trace;
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => order.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        DeviceMinerUModelPreferences captured = device.PresentedMinerUModelPreferences with
        {
            ModelVersion = "pipeline", PollingTimeoutSeconds = 321
        };
        PatchouliAppSettings newer = original with
        {
            MinerU = original.MinerU with
            {
                BaseUrl = "https://new-device.example", IsOcr = false, EnableTable = false,
                EnableFormula = false
            },
            Llm = original.Llm with { ChatModel = "new-other-setting" }
        };
        store.Update(_ => newer, "MinerU");
        order.Clear();
        TaskCompletionSource<SettingsSaveResult> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SaveHook = (_, _, token) => gate.Task.WaitAsync(token);
        owner.SettingsCommitted += (_, change) => order.Add("commit:" + change.Snapshot.MinerU.ModelVersion);
        PatchouliAppSettings expected = newer with
        {
            MinerU = newer.MinerU with
            {
                ModelVersion = captured.ModelVersion, PollingTimeoutSeconds = captured.PollingTimeoutSeconds
            }
        };
        Task<SettingsSaveResult> save = device.SaveMinerUModelPreferencesAsync(captured);
        save.IsCompleted.Should().BeFalse();
        order.Should().Equal("update:MinerU", "save:MinerU");
        JsonSerializer.Serialize(store.Current).Should().Be(JsonSerializer.Serialize(expected),
            "capturing a presented model choice must not restore stale BaseUrl/flags or any other setting");
        device.PresentedMinerUModelPreferences.Should().Be(captured,
            "CaptureCurrent precedes persistence, without an early refresh notification");
        PatchouliAppSettings duringSave = store.Current with
        {
            MinerU = store.Current.MinerU with { BaseUrl = "https://edited-during-save.example" }
        };
        store.Update(_ => duringSave, "MinerU");
        gate.TrySetResult(SettingsSaveResult.Success);
        (await save).IsSuccess.Should().BeTrue();
        order.Should().Equal("update:MinerU", "save:MinerU", "update:MinerU", "commit:pipeline", "refresh");
        JsonSerializer.Serialize(store.Saved.Single()).Should().Be(JsonSerializer.Serialize(expected));
        owner.PresentedSnapshot.Should().BeSameAs(store.Current);
        owner.PresentedSnapshot.MinerU.BaseUrl.Should().Be(duringSave.MinerU.BaseUrl);
    }

    [Fact]
    public async Task
        MinerU_owner_returns_exact_failure_dirty_capture_and_existing_configuration_projection_without_new_validation()
    {
        PatchouliAppSettings initial = PatchouliAppSettings.Default();
        Store store = new(initial);
        SettingsSaveResult failure = new(false, "injected", "original error", "user_settings", true);
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => store.Trace.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        JsonSerializer.Serialize(device.CreateMinerUConfiguration("caller-owned-token")).Should()
            .Be(JsonSerializer.Serialize(initial.MinerU.ToConfiguration("caller-owned-token")));
        store.SaveHook = (_, _, _) => Task.FromResult(failure);
        int commits = 0;
        owner.SettingsCommitted += (_, _) => commits++;
        DeviceMinerUModelPreferences choice = new("unvalidated-device-choice", -1);
        (await device.SaveMinerUModelPreferencesAsync(choice)).Should().BeSameAs(failure);
        device.PresentedMinerUModelPreferences.Should().Be(choice);
        commits.Should().Be(0);
        store.Disk.Should().BeSameAs(initial);
        store.IsDirty.Should().BeTrue();
        store.Trace.Should().Equal("update:MinerU", "save:MinerU", "refresh");
        JsonSerializer.Serialize(store.Current).Should().NotContain("caller-owned-token",
            "the configuration helper must not save the caller's credential");
    }

    [Fact]
    public async Task MinerU_save_keeps_existing_cancellation_capture_and_no_finally_refresh()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Store store = new(PatchouliAppSettings.Default());
        IDeviceAppSettingsOwner owner =
            new AppSettingsPresentationOwner(store, presentationChanged: () => store.Trace.Add("refresh"));
        DeviceMinerUModelPreferences pair = new("pipeline", 12);
        CancellationToken token = cancellation.Token;
        Func<Task> save = async () => await owner.SaveMinerUModelPreferencesAsync(pair, token);
        await save.Should().ThrowAsync<OperationCanceledException>();
        store.SeenToken.Should().Be(token);
        owner.PresentedMinerUModelPreferences.Should().Be(pair);
        store.Trace.Should().Equal("update:MinerU", "save:MinerU");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Main_MinerU_preserves_token_persist_THEN_settings_save_THEN_credentials_UI_and_reporting(
        bool success)
    {
        using TemporaryAppSettingsFile settings = new();
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch(async () =>
        {
            Store store = new(PatchouliAppSettings.Load(settings.Path));
            await using MainWindowViewModel main = new(settingsPath: settings.Path, settingsStore: store,
                appPaths: new TestAppPaths(Path.GetDirectoryName(settings.Path)!));
            await main.OpenDatabaseCommand.ExecuteAsync();
            await main.Library.CreateCommand.ExecuteAsync();
            HostServices services = await main.ServicesAsync();
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<SettingsSaveResult> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            string oldShellToken = main.Shell.MinerUToken;
            string oldFirstRunToken = main.FirstRun.MinerUToken;
            store.SaveHook = async (_, category, token) =>
            {
                if (category != "MinerU")
                {
                    return SettingsSaveResult.Success;
                }

                Result<string> savedSecret =
                    await services.Credentials.GetActiveSecretForProviderAsync(ProviderIds.MinerU);
                savedSecret.Value.Should().Be("ordered-token",
                    "credential persistence MUST finish before saving model settings");
                entered.TrySetResult();
                return await release.Task.WaitAsync(token);
            };
            Task<bool>? operation = null;
            try
            {
                operation = main.SaveMinerUSettingsAsync("  ordered-token  ", "pipeline", 150);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                operation.IsCompleted.Should().BeFalse();
                // Assert on the live Main owner outside the saved callback, while persistence is still held.
                main.Shell.MinerUToken.Should().Be(oldShellToken);
                main.FirstRun.MinerUToken.Should().Be(oldFirstRunToken);
                release.TrySetResult(success
                    ? SettingsSaveResult.Success
                    : new SettingsSaveResult(false, "injected", "settings failed after token persisted",
                        "user_settings", true));
                (await operation.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(success);
                if (success)
                {
                    main.Shell.MinerUToken.Should().Be("ordered-token");
                    main.FirstRun.MinerUToken.Should().Be("ordered-token");
                    main.Status.Should().Be("MinerU 凭据已保存。");
                }
                else
                {
                    main.Shell.MinerUToken.Should().Be(oldShellToken);
                    main.FirstRun.MinerUToken.Should().Be(oldFirstRunToken);
                    main.StatusIsError.Should().BeTrue();
                    main.Status.Should().Be("settings failed after token persisted");
                }

                (await services.Credentials.GetActiveSecretForProviderAsync(ProviderIds.MinerU)).Value.Should().Be(
                    "ordered-token",
                    "the existing workflow does not roll back an already persisted token on model-save failure");
            }
            finally
            {
                release.TrySetResult(SettingsSaveResult.Success);
                try
                {
                    if (operation is not null)
                    {
                        await operation.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                }
                finally
                {
                    store.SaveHook = null;
                }
            }

            return true;
        }, CancellationToken.None);
    }

    private sealed class Store(PatchouliAppSettings initial) : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = initial;
        public PatchouliAppSettings Disk { get; private set; } = initial;
        public bool IsDirty { get; private set; }
        public List<string> Trace = [];
        public List<PatchouliAppSettings> Saved = [];
        private string? _category;
        public Func<PatchouliAppSettings, string?, CancellationToken, Task<SettingsSaveResult>>? SaveHook;
        public CancellationToken SeenToken;
        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted;

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null)
        {
            Current = updater(Current);
            IsDirty = true;
            _category = fieldCategory;
            Trace.Add("update:" + fieldCategory);
        }

        public async Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            SeenToken = token;
            PatchouliAppSettings snapshot = Current;
            string? category = _category;
            Trace.Add("save:" + category);
            Saved.Add(snapshot);
            token.ThrowIfCancellationRequested();
            SettingsSaveResult result =
                SaveHook is null ? SettingsSaveResult.Success : await SaveHook(snapshot, category, token);
            if (result.IsSuccess)
            {
                Disk = snapshot;
                IsDirty = !ReferenceEquals(Current, snapshot);
                SettingsCommitted?.Invoke(this,
                    new AppSettingsCommittedEventArgs(snapshot, [category ?? "MinerU"],
                        new Dictionary<string, long> { [category ?? "MinerU"] = 1 }, 1));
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
