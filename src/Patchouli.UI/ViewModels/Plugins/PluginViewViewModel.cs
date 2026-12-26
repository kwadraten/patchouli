using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Watching;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels;

public sealed class PluginViewViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    private int _loadStarted;

    public PluginViewViewModel(MainWindowViewModel main, string pluginId, DevicePluginViewInfo view)
    {
        ArgumentNullException.ThrowIfNull(main);
        _main = main;
        PluginId = pluginId;
        Session = new PluginViewSession(pluginId, view);
        _main.ConfigurePluginViewSession(Session);
    }

    public string PluginId { get; }
    public DevicePluginViewInfo View => Session.View;
    public PluginViewSession Session { get; }
    [ExcludeFromDerivedGeneration] public string Title => Session.Title;

    internal async Task EnsureLoadedAsync()
    {
        if (Interlocked.Exchange(ref _loadStarted, 1) != 0)
        {
            return;
        }

        try
        {
            IDevicePluginViews plugins = await _main.DevicePluginViewsAsync();
            if (await Session.LoadAsync(plugins))
            {
                _main.Report(UiText.Format("OpenedPluginView", Title));
            }
            else if (Session.ErrorText is { } error)
            {
                _main.ReportError(error);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _main.ReportError(UiText.Format("PluginViewFailedToLoad", exception.Message));
        }
    }

    internal void OnClosed()
    {
        Session.Release();
    }
}

public sealed partial class MainWindowViewModel
{
    internal static IDeviceVirtualAddressParser GetDeviceVirtualAddressParser()
    {
        return HostServices.DeviceVirtualAddresses;
    }

    internal async Task<IDeviceLibrarySearchRoots> DeviceLibrarySearchRootsAsync()
    {
        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        return services.CreateDeviceLibrarySearchRoots(() => IsCurrentLibraryContext(services, generation));
    }

    internal static bool TryValidateDeviceExclusionPatterns(IEnumerable<string> patterns, out string? error)
    {
        return HostServices.TryValidateDeviceExclusionPatterns(patterns, out error);
    }

    internal async Task<Result<DeviceFileSearchRootRescanSummary>> RescanDeviceFileSearchRootsAsync(
        string completionMessage, string trigger = FileSearchRootWatcherService.ManualTrigger)
    {
        Result<FileSearchRootRescanSummary> result = await RescanFileSearchRootsAsync(completionMessage,
            true, trigger: trigger);
        return HostServices.ProjectDeviceFileSearchRootRescan(result);
    }
}
