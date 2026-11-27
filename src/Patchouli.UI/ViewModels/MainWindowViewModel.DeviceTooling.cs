using Patchouli.UI.Device;
using Patchouli.Core.Update;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal IDeviceLlmCatalog DeviceLlmCatalog => Host.Composition.HostServices.DeviceLlmCatalog;

    internal async Task<IDeviceUpdateChecks> DeviceUpdateChecksAsync()
    {
        return (await ServicesAsync()).DeviceUpdateChecks;
    }

    internal async Task<IDevicePluginStore> DevicePluginStoreAsync()
    {
        return (await ServicesAsync()).DevicePluginStore;
    }

    internal async Task<IDevicePluginFiles?> DevicePluginFilesAsync()
    {
        return await PluginsAsync() as IDevicePluginFiles;
    }

    internal bool IsCurrentDevicePluginStore(IDevicePluginStore store, int generation)
    {
        return Volatile.Read(ref _librarySwitchInProgress) == 0 && generation == LibraryGeneration
                                                                && ReferenceEquals(store, _services?.DevicePluginStore);
    }
}
