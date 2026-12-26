using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class TranslatorStoreSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly Func<Task<IDeviceTranslatorStore>> _open;
    private IReadOnlyList<TranslatorListing> _catalog = [];
    private IReadOnlyList<InstalledTranslator> _installed = [];

    internal TranslatorStoreSettingsViewModel(Func<Task<IDeviceTranslatorStore>> open)
    {
        _open = open;
        RefreshCommand = new AsyncCommand(LoadAsync);
        InstallFilters =
        [
            new ExtensionFilterOptionViewModel(UiText.Get("All"), () => SelectFilter(ExtensionManagerInstallFilter.All))
                { IsSelected = true },
            new ExtensionFilterOptionViewModel(UiText.Get("InstalledLabel"),
                () => SelectFilter(ExtensionManagerInstallFilter.Installed)),
            new ExtensionFilterOptionViewModel(UiText.Get("NotInstalled"),
                () => SelectFilter(ExtensionManagerInstallFilter.NotInstalled))
        ];
    }

    public AsyncCommand RefreshCommand { get; }
    [ObservableProperty] public partial string Query { get; set; } = "";
    private ExtensionManagerInstallFilter _installFilter;
    public IReadOnlyList<ExtensionFilterOptionViewModel> InstallFilters { get; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<TranslatorRow> Rows { get; private set; } = [];

    public override bool SupportsEditing => false;
    public override bool IsDirty => false;
    public override bool CanSave => false;

    public override Task SaveAsync()
    {
        return Task.CompletedTask;
    }

    public override Task DiscardAsync()
    {
        return Task.CompletedTask;
    }

    partial void OnQueryChanged(string value)
    {
        Filter();
    }

    private void SelectFilter(ExtensionManagerInstallFilter filter)
    {
        _installFilter = filter;
        for (int i = 0; i < InstallFilters.Count; i++)
        {
            InstallFilters[i].IsSelected = i == (int)filter;
        }

        Filter();
    }

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        return RunAsync(async (store, token) =>
        {
            _installed = store.Installed;
            Filter();
            _catalog = await store.RefreshAsync(token);
        }, cancellationToken);
    }

    private async Task RunAsync(Func<IDeviceTranslatorStore, CancellationToken, Task> operation,
        CancellationToken token)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        Status = "";
        try
        {
            IDeviceTranslatorStore store = await _open();
            await operation(store, token);
            _installed = store.Installed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status = "";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException
                                              or HttpRequestException or UnauthorizedAccessException
                                              or OperationCanceledException or InvalidOperationException)
        {
            Status = UiText.Get("OperationFailed") + " · " + exception.Message;
        }
        finally
        {
            IsBusy = false;
            Filter();
        }
    }

    private void Filter()
    {
        string query = Query.Trim();
        Dictionary<string, InstalledTranslator> installed = _installed.ToDictionary(item => item.Listing.FileName);
        Rows = _catalog.Concat(_installed.Select(item => item.Listing))
            .DistinctBy(item => item.FileName)
            .Where(item => _installFilter == ExtensionManagerInstallFilter.All ||
                           installed.ContainsKey(item.FileName) ==
                           (_installFilter == ExtensionManagerInstallFilter.Installed))
            .Where(item => item.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                           item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => installed.ContainsKey(item.FileName))
            .ThenBy(item => item.FileName)
            .Select(item => CreateRow(item, installed.GetValueOrDefault(item.FileName)))
            .ToArray();
    }

    private TranslatorRow CreateRow(TranslatorListing item, InstalledTranslator? installed)
    {
        bool update = installed is not null &&
                      string.CompareOrdinal(item.LastUpdated, installed.Listing.LastUpdated) > 0;
        string version = installed?.Listing.LastUpdated ?? item.LastUpdated;
        if (update)
        {
            version += " → " + item.LastUpdated;
        }

        return new TranslatorRow(item.Label, $"{item.FileName} · {version}",
            installed is null || installed.IsDependency || update,
            update ? UiText.Get("Update") : UiText.Get("Install"), update ? "RefreshCw" : "Download",
            installed is { IsDependency: false }, installed is { IsDependency: true },
            new AsyncCommand(token => RunAsync((store, ct) => store.InstallAsync(item, ct), token)),
            new AsyncCommand(token => RunAsync((store, ct) => store.RemoveAsync(item.FileName, ct), token)));
    }
}

public sealed record TranslatorRow(
    string Title,
    string Detail,
    bool CanInstall,
    string ActionLabel,
    string InstallIcon,
    bool CanRemove,
    bool IsDependency,
    AsyncCommand InstallCommand,
    AsyncCommand RemoveCommand);
