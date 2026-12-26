using System.Collections.ObjectModel;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    private int _extensionMenuEpoch;

    [ExcludeFromDerivedGeneration] public ObservableCollection<object> ExtensionMenuEntries { get; } = new();

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<ExtensionMenuEntryViewModel> PluginViewMenuEntries { get; } = new();

    [ObservableProperty] public partial bool HasPluginViewMenuEntries { get; private set; }

    private void SeedExtensionMenuEntries()
    {
        ExtensionMenuEntries.Add(ExtensionMenuEntryViewModel.Command(UiText.Get("ManagePluginsAndExtensions"),
            OpenExtensionManagerCommand));
    }

    public async Task RefreshExtensionMenuAsync()
    {
        int epoch = ++_extensionMenuEpoch;
        IDevicePluginViews plugins;
        try
        {
            plugins = await DevicePluginViewsAsync();
        }
        catch (OperationCanceledException)
        {
            return;
        }

        List<PluginViewMenuSource> sources = [];
        foreach (DevicePluginMountInfo mount in plugins.Mounts)
        {
            if (string.Equals(mount.State, "failed", StringComparison.Ordinal) ||
                !plugins.AllowsVerb(mount.PluginId, PluginViewSession.RequiredVerb))
            {
                continue;
            }

            List<DevicePluginViewInfo> views = plugins.Views(mount.PluginId)
                .Where(view => view.Placement is PluginViewPlacementTab or PluginViewPlacementWindow)
                .ToList();
            if (views.Count > 0)
            {
                sources.Add(new PluginViewMenuSource(mount.PluginId, mount.Name, views));
            }
        }

        if (epoch != _extensionMenuEpoch)
        {
            return;
        }

        ExtensionMenuEntries.Clear();
        PluginViewMenuEntries.Clear();
        ExtensionMenuEntries.Add(ExtensionMenuEntryViewModel.Command(UiText.Get("ManagePluginsAndExtensions"),
            OpenExtensionManagerCommand));
        if (sources.Count > 0)
        {
            ExtensionMenuEntries.Add(new Separator());
            bool multiplePlugins = sources.Count > 1;
            foreach (PluginViewMenuSource source in sources)
            {
                foreach (DevicePluginViewInfo view in source.Views)
                {
                    string header = multiplePlugins
                        ? $"{source.DisplayName} · {view.Title}"
                        : view.Title;
                    ExtensionMenuEntryViewModel row = ExtensionMenuEntryViewModel.View(
                        source.PluginId, view, header, OpenPluginViewAsync);
                    PluginViewMenuEntries.Add(row);
                    ExtensionMenuEntries.Add(row);
                }
            }
        }

        HasPluginViewMenuEntries = sources.Count > 0;
    }

    private sealed record PluginViewMenuSource(
        string PluginId,
        string? Name,
        IReadOnlyList<DevicePluginViewInfo> Views)
    {
        public string DisplayName =>
            string.IsNullOrWhiteSpace(Name) ? PluginId : Name;
    }
}
