using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Results;
using Patchouli.UI.Device;
using Patchouli.UI.Services;

namespace Patchouli.UI.ViewModels;

public sealed partial class PdfWorkspaceViewModel
{
    [ObservableProperty] public partial DevicePluginViewInfo? ActivePluginView { get; private set; }

    [ObservableProperty] public partial PluginViewSession? ActivePluginSession { get; private set; }

    [ObservableProperty] public partial string? CurrentPageUri { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<DevicePluginViewInfo> AvailablePluginSidebarViews { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PluginViewMenuEntry> PluginSidebarMenuEntries { get; private set; } = [];

    [ObservableProperty] public partial bool HasNoPluginSidebarViews { get; private set; } = true;

    public bool IsPluginTabActive =>
        !IsEditMode && !IsBookReadingMode && ActiveSidebarTab == SidebarTab.Plugin;

    public async Task ActivatePluginViewAsync(DevicePluginViewInfo view)
    {
        ArgumentNullException.ThrowIfNull(view);
        string? pluginId = TryParsePluginId(view.Uri);
        if (pluginId is null)
        {
            Status = UiText.Format("InvalidPluginViewURI", view.Uri);
            return;
        }

        PluginViewSession session = new(pluginId, view);
        _main.ConfigurePluginViewSession(session);
        ActivePluginSession?.Release();
        ActivePluginView = view;
        ActivePluginSession = session;
        IsSidebarOpen = true;
        await SwitchSidebarTabAsync(SidebarTab.Plugin);
        PushPluginViewPageUri();
        try
        {
            IDevicePluginViews plugins = await _main.DevicePluginViewsAsync();
            if (!await session.LoadAsync(plugins, _workspaceCancellation.Token) &&
                session.ErrorText is { } error)
            {
                Status = error;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            session.Release();
            Status = UiText.Format("PluginViewFailedToLoad", exception.Message);
        }
    }

    internal async Task RemovePluginViewsAsync(string pluginId)
    {
        if (ActivePluginSession is { } session &&
            string.Equals(session.PluginId, pluginId, StringComparison.Ordinal))
        {
            session.Release();
            ActivePluginSession = null;
            ActivePluginView = null;
            if (ActiveSidebarTab == SidebarTab.Plugin)
            {
                ActiveSidebarTab = SidebarTab.Content;
            }
        }

        await RefreshPluginSidebarViewsAsync();
    }

    private async Task RefreshPluginSidebarViewsAsync()
    {
        try
        {
            IReadOnlyList<DevicePluginViewInfo> views = await _main.GetPdfSidebarPluginViewsAsync();
            AvailablePluginSidebarViews = views;
            PluginSidebarMenuEntries = views
                .Select(view => new PluginViewMenuEntry(view, ActivatePluginViewAsync))
                .ToArray();
            HasNoPluginSidebarViews = views.Count == 0;
        }
        catch (OperationCanceledException)
        {
            AvailablePluginSidebarViews = [];
            PluginSidebarMenuEntries = [];
            HasNoPluginSidebarViews = true;
        }
    }

    private void PushPluginViewPageUri()
    {
        CurrentPageUri = _loadedDocumentInstanceId is { } documentId
            ? PatchouliUriNavigationParser.BuildTextPageUri(documentId, PageIndex, _currentRevisionId)
            : null;
        if (ActivePluginSession is { } session)
        {
            session.PageUri = CurrentPageUri;
        }
    }

    private void DeactivatePluginView()
    {
        ActivePluginSession?.Release();
        ActivePluginSession = null;
        ActivePluginView = null;
        AvailablePluginSidebarViews = [];
        PluginSidebarMenuEntries = [];
        HasNoPluginSidebarViews = true;
        if (ActiveSidebarTab == SidebarTab.Plugin)
        {
            ActiveSidebarTab = SidebarTab.Content;
        }
    }

    private string? TryParsePluginId(string uri)
    {
        Result<DeviceVirtualAddress> parsed = _main.ParsePdfSidebarPluginUri(uri);
        return parsed.IsSuccess && parsed.Value.Kind == DeviceVirtualAddressKind.PluginResource
            ? parsed.Value.PluginId
            : null;
    }
}

public sealed partial class MainWindowViewModel
{
    internal Result<DeviceVirtualAddress> ParsePdfSidebarPluginUri(string uri)
    {
        return _virtualAddresses.Parse(uri);
    }

    internal async Task<IReadOnlyList<DevicePluginViewInfo>> GetPdfSidebarPluginViewsAsync()
    {
        IDevicePluginViews plugins = await DevicePluginViewsAsync();
        List<DevicePluginViewInfo> views = [];
        foreach (DevicePluginMountInfo mount in plugins.Mounts)
        {
            if (!plugins.AllowsVerb(mount.PluginId, PluginViewSession.RequiredVerb))
            {
                continue;
            }

            foreach (DevicePluginViewInfo view in plugins.Views(mount.PluginId))
            {
                if (string.Equals(view.Placement, PluginViewPlacementSidebar, StringComparison.Ordinal))
                {
                    views.Add(view);
                }
            }
        }

        return views;
    }
}
