using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Host.Settings;
using Patchouli.UI;

namespace Patchouli.Tests.Capture;

/// <summary>Device-local Zotero Connector switch in the shared CitationInterop section (issue #59).</summary>
public sealed class ZoteroConnectorSettingsTests
{
    [Fact]
    public async Task Connector_is_off_by_default_and_old_sections_load_unchanged()
    {
        using TemporaryAppSettingsFile file = new();
        await File.WriteAllTextAsync(file.Path, """{"CitationInterop":{"Enabled":true,"Port":23120}}""");

        PatchouliAppSettings loaded = PatchouliAppSettings.Load(file.Path);

        loaded.CitationInterop.ZoteroConnectorEnabled.Should().BeFalse();
        loaded.CitationInterop.Enabled.Should().BeTrue();
        loaded.CitationInterop.Port.Should().Be(23120);
        CitationInteropAppSettings.Default().ListenerRequired.Should().BeFalse();
    }

    [Fact]
    public async Task Field_level_save_round_trips_the_connector_switch_and_keeps_other_sections()
    {
        using TemporaryAppSettingsFile file = new();
        await File.WriteAllTextAsync(file.Path, """{"Mcp":{"Port":4537},"CustomMarker":{"Keep":true}}""");
        PatchouliAppSettings settings = PatchouliAppSettings.Load(file.Path) with
        {
            CitationInterop = CitationInteropAppSettings.Default() with { ZoteroConnectorEnabled = true }
        };

        SettingsSaveResult saved =
            await settings.SaveFieldLevelAsync(file.Path, new HashSet<string> { "CitationInterop" });

        saved.IsSuccess.Should().BeTrue();
        JsonObject root = JsonNode.Parse(await File.ReadAllTextAsync(file.Path))!.AsObject();
        root["CitationInterop"]!["ZoteroConnectorEnabled"]!.GetValue<bool>().Should().BeTrue();
        root["CitationInterop"]!["Enabled"]!.GetValue<bool>().Should().BeFalse();
        root["CustomMarker"]!["Keep"]!.GetValue<bool>().Should().BeTrue();
        PatchouliAppSettings reloaded = PatchouliAppSettings.Load(file.Path);
        reloaded.CitationInterop.ZoteroConnectorEnabled.Should().BeTrue();
        reloaded.CitationInterop.ListenerRequired.Should().BeTrue();
    }
}
