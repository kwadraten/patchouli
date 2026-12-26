using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;
using Patchouli.UI.Views;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string PluginViewPlacementTab = "tab";
    private const string PluginViewPlacementWindow = "window";
    private const string PluginViewPlacementSidebar = "pdf-sidebar";

    private readonly Dictionary<PluginViewWindowKey, IPluginViewWindow> _pluginViewWindows = [];

    internal Func<PluginViewSession, IPluginViewWindow>? PluginViewWindowFactory { get; set; }

    internal Func<object>? PluginApiProvider { get; set; }

    internal Func<string, CancellationToken, Task<Result<PluginManagedFilesView>>>?
        PluginFilesStatusOverride { get; set; }

    internal Func<string, CancellationToken, Task<Result<PluginManagedFilesView>>>?
        PluginFilesEnsureOverride { get; set; }

    internal async Task<IDevicePluginViews> DevicePluginViewsAsync()
    {
        return PluginApiProvider?.Invoke() is { } pluginApi
            ? HostServices.ResolveDevicePluginViews(pluginApi)
            : (await ServicesAsync()).CreateDevicePluginViews();
    }

    internal void ConfigurePluginViewSession(PluginViewSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.ManagedFileStatusAsync = (pluginId, cancellationToken) =>
            PluginManagedFileDialogs.StatusAsync(this, pluginId, cancellationToken);
        session.ConfirmManagedFilesAsync = (pluginId, cancellationToken) =>
            PluginManagedFileDialogs.EnsureAsync(this, pluginId, cancellationToken);
    }

    internal async Task OpenPluginViewAsync(string pluginId, string viewId)
    {
        IDevicePluginViews plugins = await DevicePluginViewsAsync();
        DevicePluginViewInfo? view = plugins.FindView(pluginId, viewId);
        if (view is null)
        {
            ReportError(UiText.Get("PluginViewMissingOrDisabled"));
            return;
        }

        if (!plugins.AllowsVerb(pluginId, PluginViewSession.RequiredVerb))
        {
            ReportError(UiText.Format("PluginLacksViewPermission", pluginId));
            return;
        }

        switch (view.Placement)
        {
            case PluginViewPlacementTab:
                await ActivatePluginViewTabAsync(pluginId, view);
                return;
            case PluginViewPlacementWindow:
                await OpenPluginViewWindowAsync(pluginId, view);
                return;
            case PluginViewPlacementSidebar:
                await OpenPluginViewSidebarAsync(pluginId, view);
                return;
            default:
                ReportError(UiText.Format("UnsupportedPlacementForPluginView", view.Title, view.Placement));
                return;
        }
    }

    private Task ActivatePluginViewTabAsync(string pluginId, DevicePluginViewInfo view)
    {
        return ActivateTabAsync(
            WorkspaceTabKind.PluginView,
            $"PluginView:{pluginId}:{view.ViewId}",
            view.Title,
            "Puzzle",
            true,
            () => new PluginViewViewModel(this, pluginId, view));
    }

    private async Task OpenPluginViewWindowAsync(string pluginId, DevicePluginViewInfo view)
    {
        PluginViewWindowKey key = new(pluginId, view.ViewId);
        if (_pluginViewWindows.TryGetValue(key, out IPluginViewWindow? existing))
        {
            existing.Activate();
            return;
        }

        PluginViewSession session = new(pluginId, view);
        ConfigurePluginViewSession(session);
        IPluginViewWindow window = PluginViewWindowFactory?.Invoke(session)
                                   ?? new PluginViewWindow(session);
        _pluginViewWindows[key] = window;
        window.Closed += OnPluginViewWindowClosed;
        window.Show(ResolveMainWindow());
        await LoadPluginViewSessionAsync(session);
    }

    private async Task OpenPluginViewSidebarAsync(string pluginId, DevicePluginViewInfo view)
    {
        WorkspaceTabViewModel? pdfTab = Layout.ActiveTab is { Kind: WorkspaceTabKind.PdfWorkspace } active
            ? active
            : Layout.Tabs.FirstOrDefault(tab =>
                tab.Kind == WorkspaceTabKind.PdfWorkspace && tab.Content is PdfWorkspaceViewModel);
        if (pdfTab?.Content is not PdfWorkspaceViewModel pdf)
        {
            await ActivatePluginViewTabAsync(pluginId, view);
            return;
        }

        if (!ReferenceEquals(Layout.ActiveTab, pdfTab))
        {
            Workspace.Activate(pdfTab.TabId);
            await Layout.WaitForNavigationAsync();
        }

        await pdf.ActivatePluginViewAsync(view);
    }

    private async Task LoadPluginViewSessionAsync(PluginViewSession session)
    {
        try
        {
            IDevicePluginViews plugins = await DevicePluginViewsAsync();
            if (!await session.LoadAsync(plugins) && session.ErrorText is { } error)
            {
                ReportError(error);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ReportError(UiText.Format("PluginViewFailedToLoad", exception.Message));
        }
    }

    private void OnPluginViewWindowClosed(object? sender, EventArgs e)
    {
        foreach (KeyValuePair<PluginViewWindowKey, IPluginViewWindow> pair in _pluginViewWindows
                     .Where(pair => ReferenceEquals(pair.Value, sender))
                     .ToArray())
        {
            _pluginViewWindows.Remove(pair.Key);
        }

        if (sender is IPluginViewWindow window)
        {
            window.Closed -= OnPluginViewWindowClosed;
            window.Session.Release();
        }
    }

    internal async Task ClosePluginViewsAsync(string pluginId)
    {
        foreach (WorkspaceTabViewModel tab in Layout.Tabs
                     .Where(tab => tab.Kind == WorkspaceTabKind.PluginView &&
                                   tab.Content is PluginViewViewModel view &&
                                   string.Equals(view.PluginId, pluginId, StringComparison.Ordinal))
                     .ToArray())
        {
            await Workspace.CloseAsync(tab.TabId);
        }

        foreach (KeyValuePair<PluginViewWindowKey, IPluginViewWindow> pair in _pluginViewWindows
                     .Where(pair => string.Equals(pair.Key.PluginId, pluginId, StringComparison.Ordinal))
                     .ToArray())
        {
            _pluginViewWindows.Remove(pair.Key);
            IPluginViewWindow window = pair.Value;
            window.Closed -= OnPluginViewWindowClosed;
            try
            {
                window.Close();
            }
            catch (Exception exception)
            {
                UnexpectedExceptions.Sink.Report(exception, nameof(MainWindowViewModel), "close-plugin-view");
            }

            window.Session.Release();
        }

        foreach (PdfWorkspaceViewModel pdf in Layout.Tabs
                     .Select(tab => tab.Content).OfType<PdfWorkspaceViewModel>().ToArray())
        {
            await pdf.RemovePluginViewsAsync(pluginId);
        }
    }

    internal void CloseAllPluginViewWindows()
    {
        foreach (IPluginViewWindow window in _pluginViewWindows.Values.ToArray())
        {
            window.Closed -= OnPluginViewWindowClosed;
            try
            {
                window.Close();
            }
            catch (Exception exception)
            {
                UnexpectedExceptions.Sink.Report(exception, nameof(MainWindowViewModel), "close-plugin-view");
            }

            window.Session.Release();
        }

        _pluginViewWindows.Clear();
    }

    private static Window? ResolveMainWindow()
    {
        return (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow;
    }

    private readonly record struct PluginViewWindowKey(string PluginId, string ViewId);
}
