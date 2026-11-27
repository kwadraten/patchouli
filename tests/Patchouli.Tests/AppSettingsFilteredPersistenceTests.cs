using System.Reflection;
using FluentAssertions;
using Patchouli.Core.Agents;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class AppSettingsFilteredPersistenceTests
{
    [Fact]
    public async Task Agents_save_persists_only_Agents_leaves_dirty_Llm_and_flush_later_persists_it()
    {
        using TemporaryAppSettingsFile file = new();
        PatchouliAppSettings initial = PatchouliAppSettings.Load(file.Path);
        AppSettingsStore store = new(file.Path, initial, TimeSpan.FromDays(1));
        await using AppSettingsPresentationOwner owner = new(store);
        List<AppSettingsCommittedEventArgs> commits = [];
        store.SettingsCommitted += (_, change) => commits.Add(change);
        store.Update(current => current with { Llm = current.Llm with { ChatModel = "dirty-llm-survives" } }, "Llm");
        owner.PresentedSnapshot.Llm.ChatModel.Should().Be(initial.Llm.ChatModel);
        AgentIntegrationAppSettings agents = initial.Agents.WithCustomPath("opencode", "C:\\device-agent.exe") with
        {
            Enabled = false
        };
        (await ((IDeviceAppSettingsOwner)owner).SaveAgentPreferencesAsync(agents)).IsSuccess.Should().BeTrue();
        PatchouliAppSettings disk = PatchouliAppSettings.Load(file.Path);
        disk.Agents.Enabled.Should().BeFalse();
        disk.Agents.FindCustomPath("opencode").Should().Be("C:\\device-agent.exe");
        disk.Llm.ChatModel.Should().Be(initial.Llm.ChatModel);
        store.Current.Llm.ChatModel.Should().Be("dirty-llm-survives");
        store.IsDirty.Should().BeTrue();
        commits.Should().ContainSingle().Which.Categories.Should().Equal("Agents");
        (await store.FlushAsync()).IsSuccess.Should().BeTrue();
        PatchouliAppSettings.Load(file.Path).Llm.ChatModel.Should().Be("dirty-llm-survives");
        store.IsDirty.Should().BeFalse();
        commits.Select(change => change.CommitSequence).Should().Equal(1, 2);
        commits[1].Categories.Should().Equal("Llm");
    }

    [Fact]
    public async Task Explicit_AGENTS_merge_arm_rejects_stale_unrelated_snapshot_fields()
    {
        using TemporaryAppSettingsFile file = new();
        PatchouliAppSettings stale = PatchouliAppSettings.Load(file.Path);
        AppSettingsStore store = new(file.Path, stale, TimeSpan.FromDays(1));
        await using AppSettingsPresentationOwner owner = new(store);
        store.Update(
            current => current with
            {
                Llm = current.Llm with { ChatModel = "newer" }, Ui = current.Ui with { PaletteId = "newer-palette" }
            }, "Llm");
        owner.UpdatePresented(stale with { Agents = stale.Agents with { Enabled = false } }, "aGeNtS",
            new DeviceSettingsReadScope(null, 0), null);
        store.Current.Llm.ChatModel.Should().Be("newer",
            "without an explicit AGENTS arm the default whole-snapshot branch clobbers this field");
        store.Current.Ui.PaletteId.Should().Be("newer-palette");
        store.Current.Agents.Enabled.Should().BeFalse();
        (await store.SaveCategoriesImmediatelyAsync(new HashSet<string> { "Agents" })).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Filtered_write_failure_leaves_both_categories_dirty_with_no_disk_change_or_notification()
    {
        using TemporaryAppSettingsFile file = new();
        string before = await File.ReadAllTextAsync(file.Path);
        string blocker = Path.Combine(Path.GetDirectoryName(file.Path)!, "blocked-parent");
        await File.WriteAllTextAsync(blocker, "not a directory");
        string failedTarget = Path.Combine(blocker, "settings.json");
        PatchouliAppSettings initial = PatchouliAppSettings.Load(file.Path);
        await using AppSettingsStore store = new(failedTarget, initial, TimeSpan.FromDays(1));
        int commits = 0;
        store.SettingsCommitted += (_, _) => commits++;
        store.Update(current => current with { Llm = current.Llm with { ChatModel = "pending-llm" } }, "Llm");
        store.Update(
            current => current with
            {
                Agents = current.Agents.WithCustomPath("opencode", "C:\\pending-agent.exe") with { Enabled = false }
            }, "Agents");
        (await store.SaveCategoriesImmediatelyAsync(new HashSet<string> { "Agents" })).IsSuccess.Should().BeFalse();
        store.IsDirty.Should().BeTrue();
        store.Current.Llm.ChatModel.Should().Be("pending-llm");
        store.Current.Agents.Enabled.Should().BeFalse();
        store.Current.Agents.FindCustomPath("opencode").Should().Be("C:\\pending-agent.exe");
        commits.Should().Be(0);
        File.Exists(failedTarget).Should().BeFalse();
        (await File.ReadAllTextAsync(file.Path)).Should().Be(before);
    }

    [Fact]
    public async Task Filtered_save_from_all_fields_dirty_keeps_sentinel_and_reports_written_revision()
    {
        using TemporaryAppSettingsFile file = new();
        PatchouliAppSettings initial = PatchouliAppSettings.Load(file.Path);
        await using AppSettingsStore store = new(file.Path, initial, TimeSpan.FromDays(1));
        AppSettingsCommittedEventArgs? committed = null;
        store.SettingsCommitted += (_, change) => committed = change;
        store.Update(current => current with
        {
            Llm = current.Llm with { ChatModel = "all-fields-pending" },
            Agents = current.Agents with { Enabled = false, SelectedAgentId = "unknown" }
        });
        (await store.SaveCategoriesImmediatelyAsync(new HashSet<string> { "Agents" })).IsSuccess.Should().BeTrue();
        committed.Should().NotBeNull();
        committed!.Categories.Should().Equal("Agents");
        committed.CategoryRevisions["Agents"].Should().BeGreaterThan(0);
        store.Current.Agents.SelectedAgentId.Should().Be(initial.Agents.SelectedAgentId);
        store.IsDirty.Should().BeTrue();
        PatchouliAppSettings.Load(file.Path).Llm.ChatModel.Should().Be(initial.Llm.ChatModel);
        (await store.FlushAsync()).IsSuccess.Should().BeTrue();
        PatchouliAppSettings.Load(file.Path).Llm.ChatModel.Should().Be("all-fields-pending");
        store.IsDirty.Should().BeFalse();
    }

    [Fact]
    public async Task Filtered_save_does_not_cancel_or_replace_unrelated_pending_debounce()
    {
        using TemporaryAppSettingsFile file = new();
        await using AppSettingsStore store = new(file.Path, PatchouliAppSettings.Load(file.Path), TimeSpan.FromDays(1));
        store.Update(current => current with { Llm = current.Llm with { ChatModel = "pending-debounce" } }, "Llm");
        store.Update(current => current with { Agents = current.Agents with { Enabled = false } }, "Agents");
        FieldInfo field = typeof(AppSettingsStore).GetField("_debounceCts",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        CancellationTokenSource pending = (CancellationTokenSource)field.GetValue(store)!;
        (await store.SaveCategoriesImmediatelyAsync(new HashSet<string> { "Agents" })).IsSuccess.Should().BeTrue();
        field.GetValue(store).Should().BeSameAs(pending);
        pending.IsCancellationRequested.Should().BeFalse();
        store.IsDirty.Should().BeTrue();
        (await store.FlushAsync()).IsSuccess.Should().BeTrue();
        PatchouliAppSettings.Load(file.Path).Llm.ChatModel.Should().Be("pending-debounce");
    }
}
