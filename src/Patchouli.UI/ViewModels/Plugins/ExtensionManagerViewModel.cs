using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Patchouli.Extensions.Contracts;
using Patchouli.Host.Composition;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels.Settings;
using Patchouli.UI.Views;

namespace Patchouli.UI.ViewModels;

public enum ExtensionManagerRowCategory
{
    Plugin,
    Extension
}

public enum ExtensionManagerInstallFilter
{
    All,
    Installed,
    NotInstalled
}

public enum ExtensionManagerCategoryFilter
{
    All,
    Plugin,
    Extension
}

public sealed partial class ExtensionManagerViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    private long _loadGeneration;
    private CancellationTokenSource? _loadCancellation;

    public ExtensionManagerViewModel(MainWindowViewModel main)
    {
        _main = main;
        PluginStore = new PluginStoreViewModel(main);
        Register(PluginStore);
        RefreshCommand = new AsyncCommand(RefreshAllAsync);
        PluginStore.PropertyChanged += OnPluginStorePropertyChanged;
        PluginStore.Plugins.CollectionChanged += (_, _) => RebuildVisibleRows();
        PluginStore.Extensions.CollectionChanged += (_, _) => RebuildVisibleRows();
        InstallFilters =
        [
            Option(UiText.Get("All"), () => SelectInstallFilter(ExtensionManagerInstallFilter.All), true),
            Option(UiText.Get("InstalledLabel"), () => SelectInstallFilter(ExtensionManagerInstallFilter.Installed)),
            Option(UiText.Get("NotInstalled"), () => SelectInstallFilter(ExtensionManagerInstallFilter.NotInstalled))
        ];
        CategoryFilters =
        [
            Option(UiText.Get("All"), () => SelectCategoryFilter(ExtensionManagerCategoryFilter.All), true),
            Option(UiText.Get("Plugins"), () => SelectCategoryFilter(ExtensionManagerCategoryFilter.Plugin)),
            Option(UiText.Get("ExtensionsLabel"), () => SelectCategoryFilter(ExtensionManagerCategoryFilter.Extension))
        ];
    }

    private static ExtensionFilterOptionViewModel Option(string label, Action select,
        bool selected = false)
    {
        return new ExtensionFilterOptionViewModel(label, select) { IsSelected = selected };
    }

    public PluginStoreViewModel PluginStore { get; }

    public ObservableCollection<ExtensionRowViewModel> Extensions { get; } = [];

    [ExcludeFromDerivedGeneration] public ObservableCollection<ExtensionManagerRowViewModel> VisibleRows { get; } = [];

    public IReadOnlyList<ExtensionFilterOptionViewModel> InstallFilters { get; }
    public IReadOnlyList<ExtensionFilterOptionViewModel> CategoryFilters { get; }
    public AsyncCommand RefreshCommand { get; }

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool ExtensionsBusy { get; private set; }

    [ObservableProperty] public partial string ExtensionStatus { get; private set; } = "";

    [ObservableProperty]
    public partial ExtensionManagerInstallFilter InstallFilter { get; private set; } =
        ExtensionManagerInstallFilter.All;

    [ObservableProperty]
    public partial ExtensionManagerCategoryFilter CategoryFilter { get; private set; } =
        ExtensionManagerCategoryFilter.All;

    [ExcludeFromDerivedGeneration] public bool IsBusy => PluginStore.IsBusy || ExtensionsBusy;

    [ExcludeFromDerivedGeneration]
    public string Status =>
        string.Join(" · ", new[] { PluginStore.Status, ExtensionStatus }
            .Where(text => !string.IsNullOrWhiteSpace(text)));

    [ExcludeFromDerivedGeneration] public string CatalogStatus => PluginStore.CatalogStatus;
    [ExcludeFromDerivedGeneration] public bool HasNoRows => VisibleRows.Count == 0;

    internal Func<ExtensionSettingsViewModel, Task>? ExtensionEditorShower { get; set; }

    internal Func<Window?>? OwnerWindowResolver { get; set; }

    partial void OnSearchTextChanged(string value)
    {
        RebuildVisibleRows();
    }

    partial void OnExtensionsBusyChanged(bool value)
    {
        Raise(nameof(IsBusy));
    }

    partial void OnExtensionStatusChanged(string value)
    {
        Raise(nameof(Status));
    }

    partial void OnInstallFilterChanged(ExtensionManagerInstallFilter value)
    {
        RebuildVisibleRows();
    }

    partial void OnCategoryFilterChanged(ExtensionManagerCategoryFilter value)
    {
        RebuildVisibleRows();
    }

    private void OnPluginStorePropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(PluginStoreViewModel.IsBusy))
        {
            Raise(nameof(IsBusy));
        }
        else if (args.PropertyName is nameof(PluginStoreViewModel.Status) or
                 nameof(PluginStoreViewModel.CatalogStatus))
        {
            Raise(nameof(Status));
            Raise(nameof(CatalogStatus));
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(PluginStore.LoadAsync(cancellationToken), LoadExtensionsAsync(cancellationToken));
    }

    private async Task RefreshAllAsync()
    {
        await Task.WhenAll(PluginStore.RefreshCommand.ExecuteAsync(), LoadExtensionsAsync());
    }

    private void SelectInstallFilter(ExtensionManagerInstallFilter filter)
    {
        InstallFilter = filter;
        UpdateOptionSelection(InstallFilters, (int)filter);
    }

    private void SelectCategoryFilter(ExtensionManagerCategoryFilter filter)
    {
        CategoryFilter = filter;
        UpdateOptionSelection(CategoryFilters, (int)filter);
    }

    private static void UpdateOptionSelection(IReadOnlyList<ExtensionFilterOptionViewModel> options,
        int selected)
    {
        for (int i = 0; i < options.Count; i++)
        {
            options[i].IsSelected = i == selected;
        }
    }

    internal bool Matches(ExtensionManagerRowViewModel row)
    {
        if (CategoryFilter == ExtensionManagerCategoryFilter.Plugin &&
            row.Category != ExtensionManagerRowCategory.Plugin)
        {
            return false;
        }

        if (CategoryFilter == ExtensionManagerCategoryFilter.Extension &&
            row.Category != ExtensionManagerRowCategory.Extension)
        {
            return false;
        }

        if (InstallFilter == ExtensionManagerInstallFilter.Installed && !row.IsInstalled)
        {
            return false;
        }

        if (InstallFilter == ExtensionManagerInstallFilter.NotInstalled && row.IsInstalled)
        {
            return false;
        }

        return row.MatchesSearch(SearchText.Trim());
    }

    internal void RebuildVisibleRows()
    {
        List<ExtensionManagerRowViewModel> rows = PluginStore.Plugins
            .Cast<ExtensionManagerRowViewModel>()
            .Concat(PluginStore.Extensions)
            .Concat(Extensions)
            .Where(Matches)
            .OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        VisibleRows.Clear();
        foreach (ExtensionManagerRowViewModel row in rows)
        {
            VisibleRows.Add(row);
        }

        Raise(nameof(HasNoRows));
    }

    private async Task LoadExtensionsAsync(CancellationToken cancellationToken = default)
    {
        long generation = ++_loadGeneration;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = _loadCancellation.Token;
        ExtensionsBusy = true;
        try
        {
            HostServices services = await _main.ServicesAsync();
            int libraryGeneration = _main.LibraryGeneration;
            List<ExtensionRowViewModel> rows =
                await Task.Run(() => BuildExtensionRowsAsync(services, token), token);
            if (generation != Volatile.Read(ref _loadGeneration) ||
                !_main.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            Extensions.Clear();
            foreach (ExtensionRowViewModel row in rows)
            {
                Extensions.Add(row);
            }

            ExtensionStatus = UiText.Format("ExtensionsLoaded", Extensions.Count);
            RebuildVisibleRows();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (generation == Volatile.Read(ref _loadGeneration))
            {
                UnexpectedExceptions.Sink.Report(exception, "extension-manager",
                    nameof(LoadExtensionsAsync));
                ExtensionStatus = UiText.Format("ExtensionLoadFailed", exception.Message);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _loadGeneration))
            {
                ExtensionsBusy = false;
            }
        }
    }

    private async Task<List<ExtensionRowViewModel>> BuildExtensionRowsAsync(HostServices services,
        CancellationToken cancellationToken)
    {
        IExtensionManager manager = services.TranslationExtensions.Manager;
        IReadOnlyList<ExtensionPackageSnapshot> bundled = services.TranslationExtensions.BundledPackageSnapshots;
        List<ExtensionRowViewModel> rows = [];
        HashSet<string> listed = new(StringComparer.Ordinal);
        foreach (ExtensionGenerationInfo generation in manager.List().Where(info => info.IsActive))
        {
            ExtensionPackageSnapshot? source = await ReadRowSourceAsync(manager, bundled, generation.Id,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add(source is null
                ? ExtensionRowViewModel.Unavailable(this, generation.Id, UiText.Get("Activated"))
                : CreateExtensionRow(services, source, generation.Fingerprint, true));
            listed.Add(generation.Id);
        }

        foreach (string id in services.TranslationExtensions.ListWorkingPackages()
                     .Where(id => !listed.Contains(id)))
        {
            ExtensionPackageSnapshot? source = await ReadRowSourceAsync(manager, bundled, id,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (source is not null)
            {
                rows.Add(CreateExtensionRow(services, source, source.Fingerprint, false));
            }

            listed.Add(id);
        }

        foreach (ExtensionPackageSnapshot package in bundled.Where(package => !listed.Contains(package.Id)))
        {
            rows.Add(CreateExtensionRow(services, package, package.Fingerprint, false));
        }

        return rows;
    }

    private static async Task<ExtensionPackageSnapshot?> ReadRowSourceAsync(IExtensionManager manager,
        IReadOnlyList<ExtensionPackageSnapshot> bundled, string id, CancellationToken cancellationToken)
    {
        try
        {
            return await ExtensionSettingsViewModel.ReadDisplaySourceAsync(manager, bundled, id,
                cancellationToken);
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException)
        {
            return null;
        }
    }

    private ExtensionRowViewModel CreateExtensionRow(HostServices services,
        ExtensionPackageSnapshot package, string fingerprint, bool active)
    {
        bool builtIn = services.TranslationExtensions.IsBuiltIn(package.Id);
        try
        {
            ExtensionEntryMetadata metadata = ExtensionEntryMetadata.Parse(package);
            string status = active
                ? package.Fingerprint == fingerprint ? UiText.Get("Activated") : UiText.Get("ActiveSourceDiffers")
                : UiText.Get("Inactive");
            return new ExtensionRowViewModel(this, metadata.Id, metadata.Name,
                UiText.Format("VersionFormat", metadata.Version), metadata.Kind, metadata.Summary, status, builtIn);
        }
        catch (ExtensionMetadataException error)
        {
            return ExtensionRowViewModel.Invalid(this, package.Id, error.Message,
                active ? UiText.Get("Activated") : UiText.Get("Inactive"), builtIn);
        }
    }

    internal async Task ConfigureExtensionAsync(ExtensionRowViewModel row)
    {
        using ExtensionSettingsViewModel editor = _main.Settings.CreateExtensionEditor();
        await editor.OpenAsync(row.ExtensionId);
        if (ExtensionEditorShower is { } shower)
        {
            await shower(editor);
            await LoadExtensionsAsync();
            return;
        }

        Window? owner = OwnerWindowResolver?.Invoke() ?? ResolveOwnerWindow();
        if (owner is null)
        {
            ExtensionStatus = UiText.Get("NoWindowAvailableForExtensionSettings");
            return;
        }

        await new ExtensionConfigurationDialog(editor).ShowDialog(owner);
        await LoadExtensionsAsync();
    }

    private static Window? ResolveOwnerWindow()
    {
        return Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.MainWindow
            : null;
    }

    internal static string KindLabel(ExtensionKind kind)
    {
        return kind switch
        {
            ExtensionKind.Translation => UiText.Get("Translation"),
            ExtensionKind.Metadata => UiText.Get("Metadata"),
            ExtensionKind.Ocr => "OCR",
            ExtensionKind.Retrieval => UiText.Get("Lookup"),
            ExtensionKind.PdfTextLayer => UiText.Get("TextLayer"),
            ExtensionKind.LayoutRecognition => UiText.Get("LayoutRecognition"),
            _ => UiText.Get("ExtensionsLabel")
        };
    }
}

public abstract class ExtensionManagerRowViewModel : ViewModelBase
{
    public abstract ExtensionManagerRowCategory Category { get; }
    public abstract bool IsInstalled { get; }
    public abstract string Name { get; }
    public abstract string IdText { get; }
    public virtual string Description => "";
    public virtual string VersionText => "";
    public virtual string MetaText => "";
    public virtual string StatusText => "";
    public virtual IReadOnlyList<string> Tags => [];
    public virtual bool IsBusy => false;
    public virtual bool ShowInstall => false;
    public virtual string InstallText => "";
    public virtual string InstallIcon => InstallText == UiText.Get("Update") ? "RefreshCw" : "Download";
    public virtual AsyncCommand? InstallCommand => null;
    public virtual bool ShowToggle => false;
    public virtual string ToggleText => "";
    public virtual AsyncCommand? ToggleCommand => null;
    public virtual bool ShowUninstall => false;
    public virtual AsyncCommand? UninstallCommand => null;
    public virtual bool ShowConfigure => false;
    public virtual AsyncCommand? ConfigureCommand => null;

    internal bool MatchesSearch(string search)
    {
        return search.Length == 0 ||
               Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               IdText.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               Description.Contains(search, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ExtensionRowViewModel : ExtensionManagerRowViewModel
{
    internal ExtensionRowViewModel(ExtensionManagerViewModel owner, string id, string name,
        string versionText, ExtensionKind? kind, string summary, string statusText, bool builtIn)
    {
        ExtensionId = id;
        Name = name;
        VersionText = versionText;
        Kind = kind;
        Description = summary;
        StatusText = statusText;
        List<string> tags = [UiText.Get("ExtensionsLabel")];
        if (kind is { } kindValue)
        {
            tags.Add(ExtensionManagerViewModel.KindLabel(kindValue));
        }

        tags.Add(builtIn ? UiText.Get("BuiltIn") : UiText.Get("Custom"));
        Tags = tags;
        ConfigureCommand = new AsyncCommand(() => owner.ConfigureExtensionAsync(this));
    }

    public string ExtensionId { get; }

    public ExtensionKind? Kind { get; }

    public override ExtensionManagerRowCategory Category => ExtensionManagerRowCategory.Extension;
    public override bool IsInstalled => true;
    public override string Name { get; }
    public override string IdText => ExtensionId;
    public override string Description { get; }
    public override string VersionText { get; }
    public override string StatusText { get; }
    public override IReadOnlyList<string> Tags { get; }
    public override bool ShowConfigure => true;
    public override AsyncCommand ConfigureCommand { get; }

    internal static ExtensionRowViewModel Unavailable(ExtensionManagerViewModel owner, string id,
        string statusText)
    {
        return new ExtensionRowViewModel(owner, id, id + UiText.Get("UnreadableSource"), "", null, "", statusText,
            false);
    }

    internal static ExtensionRowViewModel Invalid(ExtensionManagerViewModel owner, string id,
        string message, string statusText, bool builtIn)
    {
        return new ExtensionRowViewModel(owner, id, id + UiText.Get("InvalidMetadata"), "", null, message,
            statusText, builtIn);
    }
}

public sealed partial class ExtensionFilterOptionViewModel : ViewModelBase
{
    internal ExtensionFilterOptionViewModel(string label, Action select)
    {
        Label = label;
        SelectCommand = new RelayCommand(_ => select());
    }

    public string Label { get; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
    public RelayCommand SelectCommand { get; }
}
