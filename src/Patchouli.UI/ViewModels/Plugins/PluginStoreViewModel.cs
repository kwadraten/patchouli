using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Results;
using Patchouli.UI.Device;
using Patchouli.UI.Services;
using Patchouli.Extensions.Contracts;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.UI.ViewModels;

public sealed partial class PluginStoreViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel? _main;
    private readonly IDevicePluginStore? _store;
    private readonly IDialogService _dialogs;

    public PluginStoreViewModel(MainWindowViewModel main)
    {
        _main = main;
        _dialogs = main.Dialogs;
        RefreshCommand = new AsyncCommand(cancellationToken => RefreshAsync(true, cancellationToken));
    }

    public PluginStoreViewModel(IDevicePluginStore store, IDialogService dialogs)
    {
        _store = store;
        _dialogs = dialogs;
        RefreshCommand = new AsyncCommand(cancellationToken => RefreshAsync(true, cancellationToken));
    }

    private Task<IDevicePluginStore> StoreAsync()
    {
        return _store is not null ? Task.FromResult(_store) : _main!.DevicePluginStoreAsync();
    }

    internal static string KindLabel(string kind)
    {
        return ExtensionManagerViewModel.KindLabel(Enum.Parse<ExtensionKind>(kind));
    }

    public ObservableCollection<PluginStoreRowViewModel> Plugins { get; } = [];
    public ObservableCollection<ExtensionStoreRowViewModel> Extensions { get; } = [];
    public AsyncCommand RefreshCommand { get; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string CatalogStatus { get; private set; } = "";
    [ObservableProperty] public partial bool IsEmpty { get; private set; }

    partial void OnIsBusyChanged(bool value)
    {
        foreach (PluginStoreRowViewModel plugin in Plugins)
        {
            plugin.NotifyBusyChanged();
        }

        foreach (ExtensionStoreRowViewModel extension in Extensions)
        {
            extension.NotifyBusyChanged();
        }
    }

    public override bool SupportsEditing => false;
    public override bool IsDirty => false;
    public override bool CanSave => false;

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        return RefreshAsync(false, cancellationToken);
    }

    public override Task SaveAsync()
    {
        return Task.CompletedTask;
    }

    public override Task DiscardAsync()
    {
        return Task.CompletedTask;
    }

    private async Task RefreshAsync(bool force, CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        Status = force ? UiText.Get("RefreshingSignedIndex") : UiText.Get("ReadingPluginCatalog");
        try
        {
            IDevicePluginStore services = await StoreAsync();
            Result<DevicePluginStoreSnapshot> result = await services.RefreshAsync(force, cancellationToken);
            if (result.IsFailure)
            {
                LastError = result.ErrorMessage;
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Format("PluginCatalogUnavailable", result.ErrorMessage);
                return;
            }

            Plugins.Clear();
            foreach (DevicePluginStoreItem item in result.Value.Items)
            {
                Plugins.Add(new PluginStoreRowViewModel(this, item));
            }

            Extensions.Clear();
            foreach (DeviceExtensionStoreItem item in result.Value.Extensions)
            {
                Extensions.Add(new ExtensionStoreRowViewModel(this, item));
            }

            IsEmpty = Plugins.Count == 0 && Extensions.Count == 0;
            LastError = null;
            SaveState = SettingsSaveState.Clean;
            string cacheStatus = result.Value.FromCache ? UiText.Get("VerifiedCache") : UiText.Get("OnlineIndex");
            CatalogStatus = UiText.Format("Indexed", cacheStatus, result.Value.GeneratedAt.ToLocalTime());
            Status = result.Value.Warning ??
                     UiText.Format("LoadedPluginsAndExtensions", Plugins.Count, Extensions.Count);
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
            SaveState = SettingsSaveState.Failed;
            Status = UiText.Format("PluginCatalogLoadFailed", exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal async Task InstallAsync(PluginStoreRowViewModel row, CancellationToken cancellationToken)
    {
        DevicePluginCard plugin = row.Item.Catalog;
        bool update = row.Item.InstalledVersion is not null;
        ConfirmDialogResult? choice = await _dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(update ? UiText.Get("UpdatePlugin") : UiText.Get("InstallPlugin"),
                $"{plugin.Name} {plugin.Version}\n" +
                UiText.Format("SourcePinnedSourceRevision", plugin.Repository, plugin.SourceRevision) +
                UiText.Format("AllowedHostCalls", string.Join(UiText.Get("ListSeparator"), plugin.RequestedVerbs)) +
                UiText.Get("LibraryPermissionsNone") +
                UiText.Get("PluginsRunInSeparateProcessesWithAccess"),
                update ? UiText.Get("Update") : UiText.Get("Install")));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        await RunOperationAsync(row, async services =>
            {
                Result result = row.Item.InstalledVersions.Contains(plugin.Version,
                    StringComparer.Ordinal)
                    ? await services.ActivateAsync(plugin.Id, plugin.Version, cancellationToken)
                    : await services.InstallAsync(plugin.Id, cancellationToken);
                return result.IsSuccess
                    ? Result.Success()
                    : Result.Failure(result.ErrorCode!, result.ErrorMessage!);
            }, update ? UiText.Get("PluginUpdateFailed") : UiText.Get("PluginInstallationFailed"),
            UiText.Format("InstalledFormatMessage", plugin.Name, plugin.Version));
    }

    internal async Task InstallExtensionAsync(ExtensionStoreRowViewModel row,
        CancellationToken cancellationToken)
    {
        DeviceExtensionCard extension = row.Item.Catalog;
        bool update = row.Item.InstalledVersion is not null;
        ConfirmDialogResult? choice = await _dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(update ? UiText.Get("UpdateExtension") : UiText.Get("InstallExtension"),
                $"{extension.Name} {extension.Version}\n" +
                UiText.Format("TypeFormat", KindLabel(extension.Kind)) +
                UiText.Format("SourcePinnedSourceRevision", extension.Repository, extension.SourceRevision) +
                UiText.Format("HostAPI", extension.HostApi) +
                UiText.Get("ExtensionTrustNotice"),
                update ? UiText.Get("Update") : UiText.Get("Install")));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        await RunOperationAsync(row, services =>
                services.InstallExtensionAsync(extension.Id, cancellationToken),
            update ? UiText.Get("ExtensionUpdateFailed") : UiText.Get("ExtensionInstallationFailed"),
            UiText.Format("InstalledFormatMessage", extension.Name, extension.Version));
    }

    internal Task ToggleAsync(PluginStoreRowViewModel row, CancellationToken cancellationToken)
    {
        bool enabled = !row.Item.IsEnabled;
        return RunOperationAsync(row,
            services => services.SetEnabledAsync(row.Item.Catalog.Id, enabled, cancellationToken),
            UiText.Get("CannotChangePluginStatus"),
            enabled ? UiText.Get("PluginEnabled") : UiText.Get("PluginDisabled"));
    }

    internal async Task UninstallAsync(PluginStoreRowViewModel row, CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            return;
        }

        DevicePluginCard plugin = row.Item.Catalog;
        int generation = _main?.LibraryGeneration ?? 0;
        string versions = string.Join(UiText.Get("ListSeparator"), row.Item.InstalledVersions);
        ConfirmDialogResult? choice = await _dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(UiText.Get("UninstallPlugin"),
                UiText.Format("UninstallAndDeleteTheInstalledVersion", plugin.Name) +
                (versions.Length > 0 ? UiText.Format("VersionListSuffix", versions) : "") +
                UiText.Get("AndRollbackPackagesWithTheirBundledData"),
                UiText.Get("Uninstall")));
        if (choice != ConfirmDialogResult.Confirm || IsBusy ||
            (_main?.LibraryGeneration ?? 0) != generation)
        {
            return;
        }

        IsBusy = true;
        Status = UiText.Format("Uninstalling", plugin.Name);
        try
        {
            IDevicePluginStore services = await StoreAsync();
            if (!(_main is null || _main.IsCurrentDevicePluginStore(services, generation)))
            {
                return;
            }

            Result result = await Task.Run(
                () => services.UninstallAsync(plugin.Id, cancellationToken),
                cancellationToken);
            bool mountGone = await Task.Run(() => !services.IsMounted(plugin.Id));
            if (!(_main is null || _main.IsCurrentDevicePluginStore(services, generation)))
            {
                return;
            }

            if (result.IsSuccess || mountGone)
            {
                await (_main?.ClosePluginViewsAsync(plugin.Id) ?? Task.CompletedTask);
            }

            if (result.IsFailure)
            {
                LastError = result.ErrorMessage;
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Format("PluginUninstallFailed", result.ErrorMessage);
                await RefreshAfterOperationAsync(services, Status);
                await (_main?.RefreshExtensionMenuAsync() ?? Task.CompletedTask);
                return;
            }

            LastError = null;
            SaveState = SettingsSaveState.Clean;
            await RefreshAfterOperationAsync(services, UiText.Format("Uninstalled", plugin.Name));
            await (_main?.RefreshExtensionMenuAsync() ?? Task.CompletedTask);
        }
        catch (Exception exception)
        {
            if ((_main?.LibraryGeneration ?? 0) == generation)
            {
                LastError = exception.Message;
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Format("PluginUninstallFailed", exception.Message);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunOperationAsync(ExtensionManagerRowViewModel row,
        Func<IDevicePluginStore, Task<Result>> operation, string failurePrefix, string successStatus)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        Status = UiText.Format("ProcessingFormat", row.Name);
        try
        {
            IDevicePluginStore services = await StoreAsync();
            Result result = await operation(services);
            if (result.IsFailure)
            {
                LastError = result.ErrorMessage;
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Format("LabelAndValue", failurePrefix, result.ErrorMessage);
                return;
            }

            LastError = null;
            SaveState = SettingsSaveState.Clean;
            await RefreshAfterOperationAsync(services, successStatus);
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
            SaveState = SettingsSaveState.Failed;
            Status = UiText.Format("LabelAndValue", failurePrefix, exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshAfterOperationAsync(IDevicePluginStore services, string successStatus)
    {
        Result<DevicePluginStoreSnapshot> refreshed = await services.RefreshAsync(false);
        if (refreshed.IsFailure)
        {
            Status = UiText.Format("ListRefreshFailedFormat", successStatus, refreshed.ErrorMessage);
            return;
        }

        Plugins.Clear();
        foreach (DevicePluginStoreItem item in refreshed.Value.Items)
        {
            Plugins.Add(new PluginStoreRowViewModel(this, item));
        }

        Extensions.Clear();
        foreach (DeviceExtensionStoreItem item in refreshed.Value.Extensions)
        {
            Extensions.Add(new ExtensionStoreRowViewModel(this, item));
        }

        IsEmpty = Plugins.Count == 0 && Extensions.Count == 0;
        Status = successStatus;
    }
}

public sealed class PluginStoreRowViewModel : ExtensionManagerRowViewModel
{
    private readonly PluginStoreViewModel _owner;

    internal PluginStoreRowViewModel(PluginStoreViewModel owner, DevicePluginStoreItem item)
    {
        _owner = owner;
        Item = item;
        InstallCommand = new AsyncCommand(cancellationToken => owner.InstallAsync(this, cancellationToken));
        ToggleCommand = new AsyncCommand(cancellationToken => owner.ToggleAsync(this, cancellationToken));
        UninstallCommand = new AsyncCommand(cancellationToken => owner.UninstallAsync(this, cancellationToken));
    }

    internal DevicePluginStoreItem Item { get; }
    public override bool IsBusy => _owner.IsBusy;

    internal void NotifyBusyChanged()
    {
        Raise(nameof(IsBusy));
    }

    public override ExtensionManagerRowCategory Category => ExtensionManagerRowCategory.Plugin;
    public override bool IsInstalled => Item.InstalledVersion is not null;
    public override string Name => Item.Catalog.Name;
    public override string Description => Item.Catalog.Description;
    public override string IdText => Item.Catalog.Id;

    public override string VersionText =>
        UiText.Format("VersionWithDetail", Item.Catalog.Version, Item.Catalog.License);

    public override string MetaText =>
        UiText.Format("SourceHostCallsLibraryPermissionsNone", Item.Catalog.Repository,
            string.Join(UiText.Get("ListSeparator"), Item.Catalog.RequestedVerbs));

    public override IReadOnlyList<string> Tags =>
        Item is { InstalledVersion: not null, IsManaged: false }
            ? [UiText.Get("Plugins"), UiText.Get("Local")]
            : [UiText.Get("Plugins"), UiText.Get("Community")];

    public string Id => Item.Catalog.Id;
    public string SourceText => UiText.Format("SourceFormat", Item.Catalog.Repository);

    public string PermissionsText =>
        UiText.Format("HostCallsLibraryPermissionsNone",
            string.Join(UiText.Get("ListSeparator"), Item.Catalog.RequestedVerbs));

    public override bool ShowInstall => Item.UnavailableReason is null &&
                                        (Item.InstalledVersion is null || Item.UpdateAvailable);

    public override string InstallText => Item.UpdateAvailable ? UiText.Get("Update") : UiText.Get("Install");
    public override bool ShowToggle => Item.InstalledVersion is not null;
    public override string ToggleText => Item.IsEnabled ? UiText.Get("Disable") : UiText.Get("Enable");
    public override bool ShowUninstall => Item.IsManaged && Item.InstalledVersion is not null;

    public override string StatusText => Item.UnavailableReason ??
                                         (Item.InstalledVersion is null
                                             ? UiText.Get("NotInstalledYet")
                                             : $"{Item.InstalledVersion} · {(Item.IsEnabled ? UiText.Get("Enabled") : UiText.Get("Disabled"))}" +
                                               (Item.UpdateAvailable ? UiText.Get("UpdateAvailable") : ""));

    public override AsyncCommand InstallCommand { get; }
    public override AsyncCommand ToggleCommand { get; }
    public override AsyncCommand UninstallCommand { get; }
}

public sealed class ExtensionStoreRowViewModel : ExtensionManagerRowViewModel
{
    private readonly PluginStoreViewModel _owner;

    internal ExtensionStoreRowViewModel(PluginStoreViewModel owner, DeviceExtensionStoreItem item)
    {
        _owner = owner;
        Item = item;
        InstallCommand = new AsyncCommand(cancellationToken =>
            owner.InstallExtensionAsync(this, cancellationToken));
    }

    internal DeviceExtensionStoreItem Item { get; }
    public override bool IsBusy => _owner.IsBusy;

    internal void NotifyBusyChanged()
    {
        Raise(nameof(IsBusy));
    }

    public override ExtensionManagerRowCategory Category => ExtensionManagerRowCategory.Extension;
    public override bool IsInstalled => Item.InstalledVersion is not null;
    public override string Name => Item.Catalog.Name;
    public override string Description => Item.Catalog.Description;
    public override string IdText => Item.Catalog.Id;
    public override string VersionText => UiText.Format("VersionFormat", Item.Catalog.Version);

    public override string MetaText =>
        UiText.Format("SourceTypeHostAPI", Item.Catalog.Repository, PluginStoreViewModel.KindLabel(Item.Catalog.Kind),
            Item.Catalog.HostApi);

    public override IReadOnlyList<string> Tags =>
        [UiText.Get("ExtensionsLabel"), UiText.Get("Community"), PluginStoreViewModel.KindLabel(Item.Catalog.Kind)];

    public override bool ShowInstall => Item.InstalledVersion is null || Item.UpdateAvailable;
    public override string InstallText => Item.UpdateAvailable ? UiText.Get("Update") : UiText.Get("Install");
    public override bool ShowToggle => false;
    public override string ToggleText => "";
    public override bool ShowUninstall => false;

    public override string StatusText => Item.InstalledVersion is null
        ? UiText.Get("NotInstalledYet")
        : UiText.Format("InstalledSuffix", Item.InstalledVersion) +
          (Item.UpdateAvailable ? UiText.Get("UpdateAvailable") : "");

    public override AsyncCommand InstallCommand { get; }
    public override AsyncCommand ToggleCommand { get; } = new(() => Task.CompletedTask);
    public override AsyncCommand UninstallCommand { get; } = new(() => Task.CompletedTask);
}
