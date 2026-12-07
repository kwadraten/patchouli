using Patchouli.Core.Agents;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Host.Settings;

public sealed partial class AppSettingsPresentationOwner
{
    public AgentIntegrationAppSettings NormalizeAgentPreferences(AgentIntegrationAppSettings settings)
    {
        return settings.Normalize();
    }

    public AgentIntegrationAppSettings WithAgentCustomPath(AgentIntegrationAppSettings settings, string agentId,
        string? path)
    {
        return settings.WithCustomPath(agentId, path);
    }

    // One Agents category update includes flags, selected id AND custom executable paths atomically.
    public Task<SettingsSaveResult> SaveAgentPreferencesAsync(AgentIntegrationAppSettings settings,
        CancellationToken cancellationToken = default)
    {
        return UpdateAndSaveDeviceAsync(Current with { Agents = settings }, "Agents",
            new DeviceSettingsReadScope(null, 0), null,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Agents" }, cancellationToken);
    }

    public Task<SettingsSaveResult> SaveSelectedAgentAsync(string agentId,
        CancellationToken cancellationToken = default)
    {
        AgentIntegrationAppSettings settings = _presented.Agents.Normalize() with { SelectedAgentId = agentId };
        return UpdateAndSavePresentedAsync(Current with { Agents = settings }, "Agents",
            new DeviceSettingsReadScope(null, 0), null, cancellationToken);
    }
}
