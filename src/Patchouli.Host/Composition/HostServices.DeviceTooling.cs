using Patchouli.Core.Results;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

/// <summary>Pure device-local forwarding; no session routing, state, cache or policy.</summary>
public sealed partial class HostServices
{
    Task<Result<DevicePluginStoreSnapshot>> IDevicePluginStore.RefreshAsync(bool force, CancellationToken token)
    {
        return PluginStore.RefreshDeviceAsync(force, token);
    }

    Task<Result> IDevicePluginStore.InstallAsync(string id, CancellationToken token)
    {
        return PluginStore.InstallDeviceAsync(id, token);
    }

    Task<Result> IDevicePluginStore.ActivateAsync(string id, string version, CancellationToken token)
    {
        return PluginStore.ActivateDeviceAsync(id, version, token);
    }

    Task<Result> IDevicePluginStore.InstallExtensionAsync(string id, CancellationToken token)
    {
        return PluginStore.InstallExtensionAsync(id, token);
    }

    Task<Result> IDevicePluginStore.SetEnabledAsync(string id, bool enabled, CancellationToken token)
    {
        return PluginStore.SetEnabledAsync(id, enabled, token);
    }

    Task<Result> IDevicePluginStore.UninstallAsync(string id, CancellationToken token)
    {
        return PluginStore.UninstallAsync(id, token);
    }

    bool IDevicePluginStore.IsMounted(string id)
    {
        return Plugins.FindMount(id) is not null;
    }
}
