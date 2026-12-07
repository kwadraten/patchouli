using FluentAssertions;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.ViewModels;

namespace Patchouli.Tests;

/// <summary>Pins the existing distinction between a credential-triggered UI reload and the store's pending edits.</summary>
[Collection("Avalonia")]
public sealed class AppSettingsReloadCharacterizationTests
{
    [Fact]
    public async Task
        Credential_disk_reload_hides_but_retains_pending_store_edits_and_store_commit_does_not_refresh_UI_view()
    {
        using TemporaryAppSettingsFile file = new();
        AppSettingsStore store = new(file.Path, PatchouliAppSettings.Load(file.Path), TimeSpan.FromDays(1));
        await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store,
            appPaths: new TestAppPaths(Path.GetDirectoryName(file.Path)!));
        await main.OpenDatabaseCommand.ExecuteAsync();
        await main.Library.CreateCommand.ExecuteAsync();
        await main.UpdateAppOptionsAsync(main.AppOptions, "Ui");
        string persisted = PatchouliAppSettings.Load(file.Path).Llm.ChatModel;
        const string pending = "pending-after-credential-reload";
        store.Update(current => current with { Llm = current.Llm with { ChatModel = pending } }, "Llm");
        store.IsDirty.Should().BeTrue();

        (await main.SaveMinerUTokenAsync("characterization-token")).Should().BeTrue();
        main.AppOptions.Llm.ChatModel.Should().Be(persisted,
            "the credential path currently reloads only the UI read view from disk");
        store.Current.Llm.ChatModel.Should().Be(pending);
        store.IsDirty.Should().BeTrue("reload neither cancels nor replaces the store draft");

        (await store.SaveImmediatelyAsync()).IsSuccess.Should().BeTrue();
        PatchouliAppSettings.Load(file.Path).Llm.ChatModel.Should().Be(pending);
        store.Current.Llm.ChatModel.Should().Be(pending);
        main.AppOptions.Llm.ChatModel.Should().Be(persisted,
            "a store-only commit currently has no UI snapshot-refresh continuation");

        await main.UpdateAppOptionsAsync(main.AppOptions, "Ui");
        main.AppOptions.Llm.ChatModel.Should().Be(pending,
            "a later MainWindow save refreshes its view from the store without overwriting an unrelated category");
    }

    [Fact]
    public async Task In_flight_MainWindow_save_finishing_after_credential_reload_restores_the_pending_view()
    {
        using TemporaryAppSettingsFile file = new();
        AppSettingsStore inner = new(file.Path, PatchouliAppSettings.Load(file.Path), TimeSpan.FromDays(1));
        PausedStore store = new(inner);
        await using MainWindowViewModel main = new(settingsPath: file.Path, settingsStore: store,
            appPaths: new TestAppPaths(Path.GetDirectoryName(file.Path)!));
        await main.OpenDatabaseCommand.ExecuteAsync();
        await main.Library.CreateCommand.ExecuteAsync();
        await main.UpdateAppOptionsAsync(main.AppOptions, "Ui");
        string persisted = PatchouliAppSettings.Load(file.Path).Llm.ChatModel;
        const string pending = "in-flight-across-credential-reload";
        store.Pause = true;
        Task<SettingsSaveResult> saving = main.UpdateAppOptionsAsync(main.AppOptions with
        {
            Llm = main.AppOptions.Llm with { ChatModel = pending }
        }, "Llm");
        try
        {
            await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            main.AppOptions.Llm.ChatModel.Should().Be(pending);
            (await main.SaveMinerUTokenAsync("characterization-token")).Should().BeTrue();
            main.AppOptions.Llm.ChatModel.Should().Be(persisted);
            store.Current.Llm.ChatModel.Should().Be(pending);
        }
        finally
        {
            store.Release.TrySetResult();
            await saving;
        }

        main.AppOptions.Llm.ChatModel.Should().Be(pending);
        PatchouliAppSettings.Load(file.Path).Llm.ChatModel.Should().Be(pending);
    }

    private sealed class PausedStore(IAppSettingsStore inner) : IAppSettingsStore
    {
        public bool Pause { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PatchouliAppSettings Current => inner.Current;
        public bool IsDirty => inner.IsDirty;

        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted
        {
            add => inner.SettingsCommitted += value;
            remove => inner.SettingsCommitted -= value;
        }

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? category = null)
        {
            inner.Update(updater, category);
        }

        public async Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            if (Pause)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }

            return await inner.SaveImmediatelyAsync(token);
        }

        public Task<SettingsSaveResult> FlushAsync(CancellationToken token = default)
        {
            return inner.FlushAsync(token);
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, CancellationToken token = default)
        {
            return inner.UpdateSyncBindingAsync(settings, binding, token);
        }

        public Task<SettingsSaveResult> UpdateSyncBindingAndMetadataLookupAsync(SyncAppSettings settings,
            DeviceRootBindingAppSettings binding, MetadataLookupAppSettings lookup, CancellationToken token = default)
        {
            return inner.UpdateSyncBindingAndMetadataLookupAsync(settings, binding, lookup, token);
        }

        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }
    }
}
