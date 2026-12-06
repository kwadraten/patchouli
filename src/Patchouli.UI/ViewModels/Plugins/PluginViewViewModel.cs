using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Watching;
using Patchouli.Mcp;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels;

/// <summary>
/// Workspace-tab container for one plugin web view (placement "tab"). Loads the session HTML
/// once on first activation and releases it when the tab closes; the visual
/// <see cref="Controls.PluginWebViewHost"/> owns the actual NativeWebView lifetime.
/// </summary>
public sealed class PluginViewViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    private int _loadStarted;

    public PluginViewViewModel(MainWindowViewModel main, string pluginId, McpPluginViewInfo view)
        : this(main, pluginId, MainWindowViewModel.ProjectDevicePluginView(view))
    {
    }

    internal PluginViewViewModel(MainWindowViewModel main, string pluginId, DevicePluginViewInfo view)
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

    /// <summary>Idempotent first load, triggered by the page on attach/activation.</summary>
    internal async Task EnsureLoadedAsync()
    {
        if (Interlocked.Exchange(ref _loadStarted, 1) != 0)
        {
            return;
        }

        try
        {
            IDevicePluginViews plugins = await _main.DevicePluginViewsAsync();
            if (await Session.LoadDeviceViewAsync(plugins))
            {
                _main.Report($"已打开插件视图：{Title}");
            }
            else if (Session.ErrorText is { } error)
            {
                _main.ReportError(error);
            }
        }
        catch (OperationCanceledException)
        {
            // Library shutdown/switch canceled the load; the tab surfaces the session state.
        }
        catch (Exception exception)
        {
            _main.ReportError($"插件视图加载失败：{exception.Message}");
        }
    }

    /// <summary>Drops the session when the owning tab is closed (webview is released by the page).</summary>
    internal void OnClosed()
    {
        Session.Release();
    }
}

// Adapt the current host services at the existing UI composition boundary.
public sealed partial class MainWindowViewModel
{
    internal static IDeviceVirtualAddressParser GetDeviceVirtualAddressParser()
    {
        return HostServices.DeviceVirtualAddresses;
    }

    internal static DevicePluginViewInfo ProjectDevicePluginView(McpPluginViewInfo view)
    {
        return HostServices.ProjectDevicePluginView(view);
    }

    internal static IDevicePluginViews AdaptDevicePluginViews(IMcpPluginApi plugins)
    {
        return HostServices.AdaptDevicePluginViews(plugins);
    }

    internal async Task<IDevicePluginViews> DevicePluginViewsAsync()
    {
        return AdaptDevicePluginViews(await PluginsAsync());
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
