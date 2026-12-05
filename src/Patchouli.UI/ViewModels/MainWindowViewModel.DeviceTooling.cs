using Patchouli.Core.Settings;
using Patchouli.Core.Update;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly object _deviceUpdatesGate = new();
    private (IDeviceUpdateChecks Checks, IUpdateCheckSettingsService Settings)? _deviceUpdates;

    internal IDeviceLlmCatalog DeviceLlmCatalog => HostServices.DeviceLlmCatalog;

    [ExcludeFromDerivedGeneration]
    internal IUpdateCheckSettingsService DeviceUpdateCheckSettings => GetDeviceUpdates().Settings;

    [ExcludeFromDerivedGeneration] internal HostServices? CurrentUpdateDownloadLibrary => Volatile.Read(ref _services);

    internal Task<IDeviceUpdateChecks> DeviceUpdateChecksAsync()
    {
        return Task.FromResult(GetDeviceUpdates().Checks);
    }

    private (IDeviceUpdateChecks Checks, IUpdateCheckSettingsService Settings) GetDeviceUpdates()
    {
        lock (_deviceUpdatesGate)
        {
            _deviceUpdates ??= HostServices.CreateDeviceUpdateChecks(_settingsPath, _hostInfrastructure);
            return _deviceUpdates.Value;
        }
    }

    private readonly object _devicePluginsGate = new();
    private (IDevicePluginStore Store, IDevicePluginFiles? Files)? _devicePlugins;

    internal Task<IDevicePluginStore> DevicePluginStoreAsync()
    {
        return Task.FromResult(GetDevicePlugins().Store);
    }

    internal Task<IDevicePluginFiles?> DevicePluginFilesAsync()
    {
        if (PluginApiProvider?.Invoke() is { } api)
        {
            return Task.FromResult(api as IDevicePluginFiles);
        }

        HostServices? library = Volatile.Read(ref _services);
        IDevicePluginFiles? files = library is not null && IsCurrentLibraryContext(library, LibraryGeneration)
            ? library.Plugins as IDevicePluginFiles
            : GetDevicePlugins().Files;
        return Task.FromResult(files);
    }

    internal bool IsCurrentDevicePluginStore(IDevicePluginStore store, int generation)
    {
        return Volatile.Read(ref _librarySwitchInProgress) == 0 && generation == LibraryGeneration &&
               ReferenceEquals(store, GetDevicePlugins().Store);
    }

    private (IDevicePluginStore Store, IDevicePluginFiles? Files) GetDevicePlugins()
    {
        lock (_devicePluginsGate)
        {
            _devicePlugins ??= HostServices.CreateDevicePlugins(_settingsPath, _hostAppPaths, _hostInfrastructure,
                () =>
                {
                    HostServices? library = Volatile.Read(ref _services);
                    return library is not null && IsCurrentLibraryContext(library, LibraryGeneration)
                        ? library.DevicePluginStore
                        : null;
                });
            return _devicePlugins.Value;
        }
    }

    internal (T Settings, Func<bool> IsCurrent) GetDevicePluginSettings<T>(
        Func<HostServices?, string?, IAppPaths?, T> compose)
    {
        int generation = LibraryGeneration;
        HostServices? library = Volatile.Read(ref _services);
        if (library is null || !IsCurrentLibraryContext(library, generation))
        {
            return (compose(null, _settingsPath, _hostAppPaths), static () => true);
        }

        return (compose(library, _settingsPath, _hostAppPaths), () => IsCurrentLibraryContext(library, generation));
    }
}
