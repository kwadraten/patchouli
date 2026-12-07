using FluentAssertions;
using Patchouli.Core.Agents;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.Tests;

public sealed class AgentSettingsDeviceContractTests
{
    [Fact]
    public async Task Atomic_combined_save_writes_flags_selection_and_device_path_in_one_Agents_category()
    {
        using TemporaryAppSettingsFile file = new();
        Store store = new(file.Path);
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(store);
        AgentIntegrationSettingsViewModel page = new(owner);
        await page.LoadAsync();
        page.Enabled = false;
        AgentIntegrationRowViewModel row =
            page.Agents.First(agent => agent.Entry.Id != AgentIntegrationAppSettings.DefaultAgentId);
        row.IsSelected = true;
        row.CustomPath = "  C:\\device-tools\\agent.exe  ";
        await page.SaveAsync();
        store.Categories.Should().Equal("Agents");
        store.Saves.Should().Be(1);
        store.Commits.Should().Be(1);
        AgentIntegrationAppSettings saved = PatchouliAppSettings.Load(file.Path).Agents;
        saved.Enabled.Should().BeFalse();
        saved.SelectedAgentId.Should().Be(row.Entry.Id);
        saved.FindCustomPath(row.Entry.Id).Should().Be("C:\\device-tools\\agent.exe");
        owner.PresentedSettings.Agents.Should().BeEquivalentTo(saved);
        page.IsDirty.Should().BeFalse();
    }

    [Fact]
    public async Task Workspace_selection_uses_presented_preferences_and_the_unfiltered_immediate_save()
    {
        using TemporaryAppSettingsFile file = new();
        Store store = new(file.Path);
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(store);
        AgentIntegrationAppSettings presented = owner.PresentedSettings.Agents;
        store.Update(current => current with
        {
            Agents = current.Agents with { Enabled = !presented.Enabled },
            Llm = current.Llm with { ChatModel = "unrelated-dirty" }
        }, "Llm");
        store.Categories.Clear();

        (await owner.SaveSelectedAgentAsync("claude-acp")).IsSuccess.Should().BeTrue();

        store.Categories.Should().Equal("Agents");
        store.Saves.Should().Be(1);
        store.FilteredSaves.Should().Be(0);
        store.Current.Agents.Enabled.Should().Be(presented.Enabled);
        store.Current.Agents.SelectedAgentId.Should().Be("claude-acp");
        owner.PresentedSettings.Agents.Should().BeEquivalentTo(store.Current.Agents);
    }

    [Fact]
    public async Task Failed_write_keeps_both_edits_dirty_without_disk_change_or_committed_runtime_notification()
    {
        using TemporaryAppSettingsFile file = new();
        string before = await File.ReadAllTextAsync(file.Path);
        Store store = new(file.Path) { Fail = true };
        AppSettingsPresentationOwner owner = new(store);
        int committedRuntimeNotifications = 0;
        owner.SettingsCommitted += (_, _) => committedRuntimeNotifications++;
        AgentIntegrationSettingsViewModel page = new(owner);
        await page.LoadAsync();
        page.Enabled = false;
        page.Agents.First().CustomPath = "C:\\pending\\agent.exe";
        await page.SaveAsync();
        (await File.ReadAllTextAsync(file.Path)).Should().Be(before);
        committedRuntimeNotifications.Should().Be(0);
        store.Current.Agents.Enabled.Should().BeFalse();
        store.Current.Agents.FindCustomPath(page.Agents.First().Entry.Id).Should().Be("C:\\pending\\agent.exe");
        store.IsDirty.Should().BeTrue();
        ((IDeviceAppSettingsOwner)owner).PresentedSettings.Agents.Should().BeEquivalentTo(store.Current.Agents);
        page.IsDirty.Should().BeTrue();
        page.Status.Should().Be("保存失败：injected failure");
    }

    [Fact]
    public async Task Discard_reverts_both_flag_and_custom_path_to_the_same_presented_snapshot()
    {
        using TemporaryAppSettingsFile file = new();
        Store store = new(file.Path);
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(store);
        AgentIntegrationSettingsViewModel page = new(owner);
        await page.LoadAsync();
        page.Enabled = !owner.PresentedSettings.Agents.Enabled;
        page.Agents.First().CustomPath = "C:\\discard\\agent.exe";
        await page.DiscardAsync();
        page.Enabled.Should().Be(owner.PresentedSettings.Agents.Enabled);
        page.Agents.First().CustomPath.Should().BeNullOrEmpty();
        page.IsDirty.Should().BeFalse();
        store.Saves.Should().Be(0);
    }

    [Fact]
    public async Task Sync_reload_reads_both_flags_and_paths_from_owner_presented_not_a_second_store()
    {
        using TemporaryAppSettingsFile file = new();
        Store store = new(file.Path);
        AppSettingsPresentationOwner owner = new(store);
        AgentIntegrationSettingsViewModel page = new(owner);
        await page.LoadAsync();
        AgentIntegrationRowViewModel row = page.Agents.First();
        store.Update(current => current with
        {
            Agents = current.Agents with
            {
                Enabled = false, SelectedAgentId = row.Entry.Id,
                CustomPaths = new Dictionary<string, string> { [row.Entry.Id] = "C:\\reloaded\\agent.exe" }
            }
        }, "Agents");
        owner.RefreshPresentedFromCurrent();
        await page.LoadAsync();
        page.Enabled.Should().BeFalse();
        row.CustomPath.Should().Be("C:\\reloaded\\agent.exe");
        page.IsDirty.Should().BeFalse();
        store.Saves.Should().Be(0);
    }

    [Fact]
    public async Task Contract_only_construction_load_and_path_edits_start_no_installer_detection_or_skill_probes()
    {
        using TemporaryAppSettingsFile file = new();
        Store store = new(file.Path);
        AgentIntegrationSettingsViewModel page = new(new AppSettingsPresentationOwner(store));
        await page.LoadAsync();
        page.Agents.First().CustomPath = "C:\\configuration-only\\agent.exe";
        page.HasActiveOperation.Should().BeFalse();
        page.IsDetecting.Should().BeFalse();
        page.IsInstalling.Should().BeFalse();
        page.Agents.Should().OnlyContain(row => !row.IsDetecting && !row.IsInstalling);
        page.Agents.Should().OnlyContain(row => string.IsNullOrEmpty(row.ErrorText),
            "even a failed attempt to probe the missing runtime would have reported a detection error");
        page.LastError.Should().BeNull();
        foreach (string field in new[] { "_main", "_installer", "_skills" })
        {
            typeof(AgentIntegrationSettingsViewModel).GetField(field,
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)
                .Should().BeNull("no runtime/detection/installer or skill context is available to probe");
        }

        store.Saves.Should().Be(0);
    }

    [Fact]
    public void Existing_normalization_is_the_only_path_and_selected_id_policy()
    {
        using TemporaryAppSettingsFile file = new();
        IDeviceAppSettingsOwner owner = new AppSettingsPresentationOwner(new Store(file.Path));
        AgentIntegrationAppSettings raw = new(false, "unknown-agent", new Dictionary<string, string>
            { [" opencode "] = " C:\\tools\\agent.exe ", ["OPENCODE"] = " C:\\other.exe ", ["blank"] = " " });
        owner.NormalizeAgentPreferences(raw).Should().BeEquivalentTo(raw.Normalize());
        owner.WithAgentCustomPath(raw, "opencode", " C:\\new.exe ").Should()
            .BeEquivalentTo(raw.WithCustomPath("opencode", " C:\\new.exe "));
    }

    [Fact]
    public async Task Edit_during_save_retains_new_flag_and_path_draft_until_next_single_category_save()
    {
        using TemporaryAppSettingsFile file = new();
        Store store = new(file.Path) { Pause = true };
        AgentIntegrationSettingsViewModel page = new(new AppSettingsPresentationOwner(store));
        await page.LoadAsync();
        AgentIntegrationRowViewModel row = page.Agents.First();
        page.Enabled = false;
        row.CustomPath = "C:\\old-draft.exe";
        Task saving = page.SaveAsync();
        await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        page.Enabled = true;
        row.CustomPath = "C:\\new-draft.exe";
        store.Release.TrySetResult();
        await saving;
        AgentIntegrationAppSettings saved = PatchouliAppSettings.Load(file.Path).Agents;
        saved.Enabled.Should().BeFalse();
        saved.FindCustomPath(row.Entry.Id).Should().Be("C:\\old-draft.exe");
        page.Enabled.Should().BeTrue();
        row.CustomPath.Should().Be("C:\\new-draft.exe");
        page.IsDirty.Should().BeTrue();
        page.Status.Should().Be("已保存旧版本，仍有新的未保存更改");
        await page.SaveAsync();
        saved = PatchouliAppSettings.Load(file.Path).Agents;
        saved.Enabled.Should().BeTrue();
        saved.FindCustomPath(row.Entry.Id).Should().Be("C:\\new-draft.exe");
        store.Categories.Should().Equal("Agents", "Agents");
    }

    private sealed class Store(string file) : IAppSettingsStore
    {
        public PatchouliAppSettings Current { get; private set; } = PatchouliAppSettings.Load(file);
        public bool IsDirty { get; private set; }
        public bool Fail { get; init; }
        public bool Pause { get; init; }
        public int Saves { get; private set; }
        public int FilteredSaves { get; private set; }
        public int Commits { get; private set; }
        public List<string> Categories { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<AppSettingsCommittedEventArgs>? SettingsCommitted;

        public void Update(Func<PatchouliAppSettings, PatchouliAppSettings> update, string? category = null)
        {
            Current = update(Current);
            IsDirty = true;
            Categories.Add(category!);
        }

        public async Task<SettingsSaveResult> SaveImmediatelyAsync(CancellationToken token = default)
        {
            Saves++;
            PatchouliAppSettings captured = Current;
            if (Pause)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }

            if (Fail)
            {
                return new SettingsSaveResult(false, "write_failed", "injected failure", "user_settings", true);
            }

            SettingsSaveResult result =
                await captured.SaveFieldLevelAsync(file, new HashSet<string>(["Agents"]), token);
            if (result.IsSuccess)
            {
                IsDirty = false;
                Commits++;
                SettingsCommitted?.Invoke(this,
                    new AppSettingsCommittedEventArgs(captured, ["Agents"],
                        new Dictionary<string, long> { ["Agents"] = Commits }, Commits));
            }

            return result;
        }

        public Task<SettingsSaveResult> SaveCategoriesImmediatelyAsync(IReadOnlySet<string>? categories,
            CancellationToken token = default)
        {
            FilteredSaves++;
            categories.Should().Equal("Agents");
            return SaveImmediatelyAsync(token);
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
