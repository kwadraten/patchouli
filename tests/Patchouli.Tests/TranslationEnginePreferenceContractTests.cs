using System.Text.Json;
using FluentAssertions;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class TranslationEnginePreferenceContractTests
{
    [Fact]
    public async Task
        Engine_preference_reads_presented_but_saves_ONLY_engine_id_from_Current_with_original_commit_then_refresh_order()
    {
        PatchouliAppSettings initial = PatchouliAppSettings.Default();
        PatchouliAppSettings current = initial with
        {
            Llm = initial.Llm with
            {
                ChatModel = "new-current-chat",
                Translation = initial.Llm.Translation with
                {
                    EngineId = "current-engine", Model = "new-current-model", TargetLanguage = "de"
                }
            },
            Ui = initial.Ui with { ThemeMode = "Dark" }
        };
        Store store = new(current)
        {
            SaveGate = new TaskCompletionSource<SettingsSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => store.Trace.Add("refresh"),
            initialPresented: initial);
        IDeviceAppSettingsOwner device = owner;
        device.PresentedTranslationEngineId.Should().Be(initial.Llm.Translation.EngineId);
        owner.SettingsCommitted += (_, change) =>
            store.Trace.Add("commit:" + change.CommitSequence + ":" + change.Snapshot.Llm.Translation.EngineId);
        PatchouliAppSettings expected = current with
        {
            Llm = current.Llm with { Translation = current.Llm.Translation with { EngineId = "chosen-engine" } }
        };
        Task<SettingsSaveResult> save = device.SaveTranslationEngineAsync("chosen-engine");
        save.IsCompleted.Should().BeFalse();
        store.Trace.Should().Equal("update:Llm", "save");
        JsonSerializer.Serialize(store.Current).Should().Be(JsonSerializer.Serialize(expected),
            "no other translation/model/device preference may be overwritten by a stale presented view");
        device.PresentedTranslationEngineId.Should().Be("chosen-engine",
            "the existing pre-save CaptureCurrent occurs before awaiting persistence, without an early presentation notification");
        PatchouliAppSettings newer = store.Current with
        {
            Llm = store.Current.Llm with { ChatModel = "edited-while-saving" }
        };
        store.Update(_ => newer, "Llm");
        store.SaveGate.TrySetResult(SettingsSaveResult.Success);
        (await save).IsSuccess.Should().BeTrue();
        store.Trace.Should().Equal("update:Llm", "save", "update:Llm", "commit:1:chosen-engine", "refresh");
        JsonSerializer.Serialize(store.Saved.Single()).Should().Be(JsonSerializer.Serialize(expected));
        owner.PresentedSnapshot.Should().BeSameAs(store.Current);
        owner.PresentedSnapshot.Llm.ChatModel.Should().Be("edited-while-saving");
    }

    [Fact]
    public async Task
        Failed_engine_save_returns_SAME_failure_keeps_dirty_Current_and_refreshes_without_commit_like_existing_owner()
    {
        PatchouliAppSettings original = PatchouliAppSettings.Default();
        SettingsSaveResult failure = new(false, "injected_failure", "original save message", "user_settings", true);
        Store store = new(original) { SaveResult = failure };
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => store.Trace.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        int commits = 0;
        owner.SettingsCommitted += (_, _) => commits++;
        SettingsSaveResult result = await device.SaveTranslationEngineAsync("unknown-id-kept-verbatim");
        result.Should().BeSameAs(failure);
        commits.Should().Be(0);
        store.IsDirty.Should().BeTrue();
        store.Disk.Should().BeSameAs(original);
        device.PresentedTranslationEngineId.Should().Be("unknown-id-kept-verbatim",
            "catalog validation/normalization belongs to MainWindow, not a duplicate owner rule");
        store.Trace.Should().Equal("update:Llm", "save", "refresh");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("unavailable.explicit")]
    public void Presented_engine_scalar_does_not_normalize_default_or_unavailable_choices(string raw)
    {
        PatchouliAppSettings settings = PatchouliAppSettings.Default();
        settings = settings with
        {
            Llm = settings.Llm with { Translation = settings.Llm.Translation with { EngineId = raw } }
        };
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(new Store(settings));
        owner.PresentedTranslationEngineId.Should().Be(raw);
    }

    [Fact]
    public async Task Engine_save_passes_cancellation_without_changing_existing_pre_save_capture_or_emitting_refresh()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Store store = new(PatchouliAppSettings.Default());
        AppSettingsPresentationOwner owner = new(store, presentationChanged: () => store.Trace.Add("refresh"));
        IDeviceAppSettingsOwner device = owner;
        CancellationToken token = cancellation.Token;
        Func<Task> save = async () => await device.SaveTranslationEngineAsync("selected", token);
        await save.Should().ThrowAsync<OperationCanceledException>();
        store.SeenToken.Should().Be(token);
        store.Trace.Should().Equal("update:Llm", "save");
        device.PresentedTranslationEngineId.Should().Be("selected");
    }

    private sealed class Store(PatchouliAppSettings initial) : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = initial;
        public PatchouliAppSettings Disk { get; private set; } = initial;
        public bool IsDirty { get; private set; }
        public List<string> Trace = [];
        public List<PatchouliAppSettings> Saved = [];
        public TaskCompletionSource<SettingsSaveResult>? SaveGate;
        public SettingsSaveResult SaveResult = SettingsSaveResult.Success;
        public CancellationToken SeenToken;
        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted;

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> updater, string? fieldCategory = null)
        {
            Current = updater(Current);
            IsDirty = true;
            Trace.Add("update:" + fieldCategory);
        }

        public async Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            SeenToken = token;
            Trace.Add("save");
            PatchouliAppSettings snapshot = Current;
            Saved.Add(snapshot);
            token.ThrowIfCancellationRequested();
            SettingsSaveResult result = SaveGate is null ? SaveResult : await SaveGate.Task.WaitAsync(token);
            if (result.IsSuccess)
            {
                Disk = snapshot;
                IsDirty = !ReferenceEquals(Current, snapshot);
                SettingsCommitted?.Invoke(this,
                    new AppSettingsCommittedEventArgs(snapshot, ["Llm"], new Dictionary<string, long> { ["Llm"] = 1 },
                        1));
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
