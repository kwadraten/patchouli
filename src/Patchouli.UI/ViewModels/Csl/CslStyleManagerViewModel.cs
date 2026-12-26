using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Csl;
using Patchouli.Core.Results;
using Patchouli.UI.Device;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Settings;

namespace Patchouli.UI.ViewModels.Csl;

public sealed partial class CslStyleManagerViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private readonly DownloadOperationRunner _downloadRunner;
    private readonly bool _isConstructing;
    private string? _defaultStyleId;
    private bool _loadingCatalogSources;
    private ICslStyleStore? _loadedStore;
    private ICslStyleCatalog? _loadedCatalog;
    private int _searchVersion;
    private CslCatalogSourceViewModel _selectedCatalogSource = null!;

    private readonly Func<HttpClient>? _httpClientFactory;

    public CslStyleManagerViewModel(MainWindowViewModel main,
        Func<HttpClient>? httpClientFactory = null)
    {
        _httpClientFactory = httpClientFactory;
        _isConstructing = true;
        _main = main;
        _downloadRunner = new DownloadOperationRunner(main.Dialogs);
        RefreshCommand = new AsyncCommand(RefreshAsync, () => SelectedCatalogSource is not null);
        SearchCommand = new AsyncCommand(SearchAsync, () => SelectedCatalogSource is not null);
        _isConstructing = false;
    }

    [ObservableProperty] public partial string SearchQuery { get; set; } = "";

    [ObservableProperty] public partial string StatusText { get; private set; } = UiText.Get("Ready");

    partial void OnStatusTextChanged(string value)
    {
        if (_isConstructing)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            if (value.Contains(UiText.Get("FailedLabel"), StringComparison.OrdinalIgnoreCase) ||
                value.Contains(UiText.Get("Error"), StringComparison.OrdinalIgnoreCase))
            {
                _main.ReportError(value);
            }
            else
            {
                _main.Report(value);
            }
        }
    }

    public ObservableCollection<CslStyleViewModel> InstalledStyles { get; } = new();
    public ObservableCollection<CslCatalogStyleViewModel> RemoteStyles { get; } = new();
    public ObservableCollection<CslCatalogSourceViewModel> CatalogSources { get; } = new();

    public CslCatalogSourceViewModel SelectedCatalogSource
    {
        get => _selectedCatalogSource;
        set
        {
            if (value is null || !SetProperty(ref _selectedCatalogSource, value))
            {
                return;
            }

            RefreshCommand.NotifyCanExecuteChanged();
            SearchCommand.NotifyCanExecuteChanged();
            if (!_loadingCatalogSources)
            {
                ChangeCatalogSourceAsync(value)
                    .Observe(nameof(CslStyleManagerViewModel), nameof(ChangeCatalogSourceAsync));
            }
        }
    }

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand SearchCommand { get; }

    public override bool SupportsEditing => false;
    public override bool IsDirty => false;
    public override bool CanSave => false;

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        (IDeviceCslStyles styles, Func<bool> isCurrent) = await OpenStylesAsync();
        if (!ReferenceEquals(styles.Store, _loadedStore))
        {
            await LoadInstalledStylesAsync(styles.Store, isCurrent);
        }
    }

    public async Task InitializeCatalogAsync()
    {
        await LoadAsync();
        (IDeviceCslStyles styles, _) = await OpenStylesAsync();
        if (!ReferenceEquals(styles.Catalog, _loadedCatalog))
        {
            _searchVersion++;
            RemoteStyles.Clear();
            LoadCatalogSources(styles.Catalog);
            _loadedCatalog = styles.Catalog;
        }
    }

    public override Task SaveAsync()
    {
        return Task.CompletedTask;
    }

    public override Task DiscardAsync()
    {
        return Task.CompletedTask;
    }

    public Task RefreshIfLoadedAsync()
    {
        return _loadedStore is null ? Task.CompletedTask : RefreshInstalledStylesAsync();
    }

    public async Task RefreshInstalledStylesAsync()
    {
        (IDeviceCslStyles styles, Func<bool> isCurrent) = await OpenStylesAsync();
        await LoadInstalledStylesAsync(styles.Store, isCurrent);
    }

    private async Task LoadInstalledStylesAsync(ICslStyleStore store, Func<bool> isCurrent)
    {
        StatusText = UiText.Get("LoadingInstalledStyles");
        (Result<CslSettings> settingsResult, Result<IReadOnlyList<CslStyle>> installedResult) =
            await Task.Run(async () =>
                (await store.GetSettingsAsync(), await store.ListInstalledStylesAsync()));
        if (!isCurrent())
        {
            return;
        }

        if (settingsResult.IsSuccess)
        {
            _defaultStyleId = settingsResult.Value.DefaultStyleId;
        }
        else
        {
            StatusText = settingsResult.ErrorMessage ?? UiText.Get("FailedToLoadDefaultStyle");
            return;
        }

        if (installedResult.IsSuccess)
        {
            InstalledStyles.Clear();
            foreach (CslStyle style in installedResult.Value.OrderBy(s => s.DisplayName))
            {
                InstalledStyles.Add(new CslStyleViewModel(style, this, _defaultStyleId == style.StyleId));
            }

            _loadedStore = store;
            HashSet<string> installedIds = InstalledStyles.Select(style => style.StyleId).ToHashSet();
            foreach (CslCatalogStyleViewModel remote in RemoteStyles)
            {
                remote.IsInstalled = installedIds.Contains(remote.StyleId);
            }

            StatusText = UiText.Format("LocalStylesLoaded", InstalledStyles.Count);
        }
        else
        {
            StatusText = installedResult.ErrorMessage ?? UiText.Get("FailedToLoadLocalStyles");
        }
    }

    private void LoadCatalogSources(ICslStyleCatalog catalog)
    {
        _loadingCatalogSources = true;
        try
        {
            CatalogSources.Clear();
            foreach (CslCatalogSource source in catalog.Sources)
            {
                CatalogSources.Add(new CslCatalogSourceViewModel(source));
            }

            SelectedCatalogSource =
                CatalogSources.FirstOrDefault(source => source.SourceId == catalog.CurrentSource.SourceId)
                ?? CatalogSources.First();
        }
        finally
        {
            _loadingCatalogSources = false;
        }
    }

    private async Task RefreshAsync()
    {
        int searchVersion = ++_searchVersion;
        StatusText = UiText.Format("RefreshingRemoteIndex", SelectedCatalogSource.DisplayName);
        (IDeviceCslStyles styles, _) = await OpenStylesAsync();
        ICslStyleCatalog catalog = styles.Catalog;
        Result<IReadOnlyList<CslCatalogStyle>> refreshResult = await Task.Run(() => catalog.RefreshAsync());
        if (searchVersion != _searchVersion)
        {
            return;
        }

        if (refreshResult.IsFailure)
        {
            StatusText = refreshResult.ErrorMessage ?? UiText.Get("FailedToRefreshRemoteIndex");
            return;
        }

        StatusText = UiText.Get("IndexRefreshed");
        await SearchAsync();
    }

    private async Task SearchAsync()
    {
        int searchVersion = ++_searchVersion;
        StatusText = UiText.Format("SearchingRemoteStyles", SelectedCatalogSource.DisplayName);
        (IDeviceCslStyles styles, _) = await OpenStylesAsync();
        ICslStyleCatalog catalog = styles.Catalog;
        string? query = string.IsNullOrWhiteSpace(SearchQuery) ? null : SearchQuery;
        Result<IReadOnlyList<CslCatalogStyle>> searchResult =
            await Task.Run(() => catalog.SearchAsync(query));

        if (searchVersion != _searchVersion)
        {
            return;
        }

        if (searchResult.IsFailure)
        {
            StatusText = searchResult.ErrorMessage ?? UiText.Get("SearchFailedMessage");
            return;
        }

        RemoteStyles.Clear();
        HashSet<string> installedIds = InstalledStyles.Select(s => s.StyleId).ToHashSet();
        foreach (CslCatalogStyle catalogStyle in searchResult.Value.OrderBy(s => s.DisplayName).Take(100))
        {
            RemoteStyles.Add(new CslCatalogStyleViewModel(catalogStyle, this,
                installedIds.Contains(catalogStyle.StyleId)));
        }

        StatusText = UiText.Format("RemoteStylesFound", RemoteStyles.Count);
    }

    private async Task ChangeCatalogSourceAsync(CslCatalogSourceViewModel source)
    {
        _searchVersion++;
        (IDeviceCslStyles styles, _) = await OpenStylesAsync();
        ICslStyleCatalog catalog = styles.Catalog;
        string sourceId = source.SourceId;
        Result result = await Task.Run(() => catalog.SetSource(sourceId));
        if (result.IsFailure)
        {
            StatusText = result.ErrorMessage ?? UiText.Get("FailedToSwitchStyleSource");
            return;
        }

        RemoteStyles.Clear();
        StatusText = UiText.Format("StyleSourceChangedTo", source.DisplayName);
        await SearchAsync();
    }

    internal async Task InstallStyleAsync(CslCatalogStyle catalogStyle)
    {
        StatusText = UiText.Format("DownloadingAndInstalling", catalogStyle.DisplayName);
        if (string.IsNullOrWhiteSpace(catalogStyle.SourceUrl))
        {
            StatusText = UiText.Get("InstallationFailedMissingDownloadURL");
            return;
        }

        (IDeviceCslStyles styles, Func<bool> isCurrent) = await OpenStylesAsync();
        try
        {
            Result result = await styles.InstallCatalogStyleAsync(catalogStyle);
            if (!isCurrent())
            {
                return;
            }

            if (result.IsSuccess)
            {
                StatusText = UiText.Format("InstalledFormat", catalogStyle.DisplayName);
                await LoadInstalledStylesAsync(styles.Store, isCurrent);

                CslCatalogStyleViewModel? remote = RemoteStyles.FirstOrDefault(r => r.StyleId == catalogStyle.StyleId);
                if (remote != null)
                {
                    remote.IsInstalled = true;
                }
            }
            else
            {
                StatusText = result.ErrorMessage ?? UiText.Get("InstallationFailed");
            }
        }
        catch (Exception ex)
        {
            StatusText = UiText.Format("InstallationError", ex.Message);
        }
    }

    internal async Task SetDefaultStyleAsync(string styleId)
    {
        (IDeviceCslStyles styles, Func<bool> isCurrent) = await OpenStylesAsync();
        ICslStyleStore store = styles.Store;
        Result<CslSettings> result = await Task.Run(() => store.SaveDefaultStyleAsync(styleId));
        if (!isCurrent())
        {
            return;
        }

        if (result.IsSuccess)
        {
            _defaultStyleId = styleId;
            foreach (CslStyleViewModel style in InstalledStyles)
            {
                style.IsDefault = style.StyleId == styleId;
            }

            StatusText = UiText.Get("DefaultStyleUpdated");
            await _main.RefreshCslPreviewsAsync();
        }
        else
        {
            StatusText = result.ErrorMessage ?? UiText.Get("FailedToUpdateDefaultStyle");
        }
    }

    internal async Task RemoveStyleAsync(string styleId)
    {
        (IDeviceCslStyles styles, Func<bool> isCurrent) = await OpenStylesAsync();
        ICslStyleStore store = styles.Store;
        Result result = await Task.Run(() => store.RemoveStyleAsync(styleId));
        if (!isCurrent())
        {
            return;
        }

        if (result.IsSuccess)
        {
            StatusText = UiText.Get("StyleRemoved");
            await LoadInstalledStylesAsync(store, isCurrent);
            CslCatalogStyleViewModel? remote = RemoteStyles.FirstOrDefault(r => r.StyleId == styleId);
            if (remote != null)
            {
                remote.IsInstalled = false;
            }
        }
        else
        {
            StatusText = result.ErrorMessage ?? UiText.Get("RemovalFailed");
        }
    }

    private Task<(IDeviceCslStyles Styles, Func<bool> IsCurrent)> OpenStylesAsync()
    {
        return _main.OpenCslStylesAsync(_downloadRunner.RunAsync, _httpClientFactory);
    }
}

public sealed partial class CslCatalogSourceViewModel : ViewModelBase
{
    public string SourceId { get; }
    public string DisplayName { get; }
    public string Description { get; }

    public CslCatalogSourceViewModel(CslCatalogSource source)
    {
        SourceId = source.SourceId;
        DisplayName = source.DisplayName;
        Description = source.Description;
    }

    public override string ToString()
    {
        return DisplayName;
    }
}

public sealed partial class CslStyleViewModel : ViewModelBase
{
    private readonly CslStyleManagerViewModel _parent;
    public string StyleId { get; }
    public string Title { get; }
    public string FormattedUpdated { get; }

    [ObservableProperty] public partial bool IsDefault { get; set; }

    public bool IsNotDefault => !IsDefault;

    public AsyncCommand SetDefaultCommand { get; }
    public AsyncCommand RemoveCommand { get; }

    public CslStyleViewModel(CslStyle style, CslStyleManagerViewModel parent, bool isDefault)
    {
        _parent = parent;
        StyleId = style.StyleId;
        Title = style.DisplayName;
        FormattedUpdated = style.UpdatedAt.ToLocalTime().ToString("g");
        IsDefault = isDefault;

        SetDefaultCommand = new AsyncCommand(() => _parent.SetDefaultStyleAsync(StyleId));
        RemoveCommand = new AsyncCommand(() => _parent.RemoveStyleAsync(StyleId));
    }
}

public sealed partial class CslCatalogStyleViewModel : ViewModelBase
{
    private readonly CslStyleManagerViewModel _parent;
    private readonly CslCatalogStyle _catalogStyle;

    public string StyleId { get; }
    public string Title { get; }

    [ObservableProperty] public partial bool IsInstalled { get; set; }

    public bool IsNotInstalled => !IsInstalled;

    public AsyncCommand InstallCommand { get; }

    public CslCatalogStyleViewModel(CslCatalogStyle catalogStyle, CslStyleManagerViewModel parent, bool isInstalled)
    {
        _catalogStyle = catalogStyle;
        _parent = parent;
        StyleId = catalogStyle.StyleId;
        Title = catalogStyle.DisplayName;
        IsInstalled = isInstalled;
        InstallCommand = new AsyncCommand(() => _parent.InstallStyleAsync(_catalogStyle));
    }
}
