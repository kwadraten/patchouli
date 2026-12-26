using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Extensions.Contracts;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UI.ViewModels.Csl;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class SettingsViewModel : ViewModelBase
{
    private static readonly TimeSpan AutoSaveThrottle = TimeSpan.FromMilliseconds(800);

    private const int MaxAutoSavePasses = 4;

    private readonly MainWindowViewModel _main;
    private readonly IScheduler _timingScheduler;
    private readonly IScheduler _uiScheduler;
    private readonly Subject<Unit> _autoSaveTriggers = new();
    private readonly SemaphoreSlim _autoSaveGate = new(1, 1);
    private IDisposable? _autoSaveSubscription;
    private bool _isAutoSaving;
    private bool _isRoutingCommand;
    private Task _activeSectionLoad = Task.CompletedTask;
    private Task _navigationTask = Task.CompletedTask;
    private NavCategoryViewModel _activeCategory = null!;
    private string _reportedErrorSummary = "";
    private string? _reportedErrorStatus;
    private bool _sectionTitlesReady;
    private readonly IReadOnlyList<ISettingsSection> _sections;

    private readonly Dictionary<string, NavCategoryViewModel>
        _sectionCategories = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<ISettingsSection, string> _sectionTitles = new();

    public SettingsViewModel(MainWindowViewModel main)
        : this(
            main,
            TaskPoolScheduler.Default,
            SynchronizationContext.Current is { } synchronizationContext
                ? new SynchronizationContextScheduler(synchronizationContext)
                : CurrentThreadScheduler.Instance)
    {
    }

    internal SettingsViewModel(MainWindowViewModel main, IScheduler timingScheduler, IScheduler uiScheduler)
    {
        using IDisposable commandActivityTracker = AsyncCommand.UseActivityTracker(main.ActivityTracker);
        _main = main;
        _timingScheduler = timingScheduler;
        _uiScheduler = uiScheduler;
        Register(_autoSaveTriggers);
        AppearanceSettings = new AppearanceSettingsViewModel(main);
        StartupSettings = new StartupSettingsViewModel(main);
        LibrarySettings = new LibrarySettingsViewModel(main);
        McpSettings = new McpSettingsViewModel(main);
        VirtualLinkSettings = new VirtualLinkSettingsViewModel(main);
        OcrProviderSettings = new OcrProviderSettingsViewModel(main);
        LayoutModelCatalog = new OcrComponentCatalogSettingsViewModel(main, ExtensionKind.LayoutRecognition);
        OcrEngineCatalog = new OcrComponentCatalogSettingsViewModel(main, ExtensionKind.Ocr);
        OcrTextLayerCatalog =
            new OcrComponentCatalogSettingsViewModel(main, ExtensionKind.PdfTextLayer);
        OcrComponents = new OcrComponentsSettingsViewModel(LayoutModelCatalog, OcrEngineCatalog,
            OcrTextLayerCatalog);
        LlmSettings = new LlmSettingsViewModel(main);
        ExtensionSettings = new ExtensionSettingsViewModel(main);
        AgentIntegrationSettings = new AgentIntegrationSettingsViewModel(main);
        MetadataLookupSettings = new MetadataLookupSettingsViewModel(main);
        SearchRewriteSettings = new SearchRewriteSettingsViewModel(main);
        SearchAwarenessSettings = SearchRewriteSettings.Awareness;
        SearchLinkSettings = new SearchLinkSettingsViewModel(VirtualLinkSettings);
        McpPermissionsSettings = new McpPermissionsSettingsViewModel(McpSettings);
        CslLocalizationSettings = new CslLocalizationSettingsViewModel(main);
        CslStyleManager = new CslStyleManagerViewModel(main);
        CslOnlineStyles = new CslOnlineStylesSettingsViewModel(CslStyleManager);
        CaywSettings = new CaywSettingsViewModel(main);
        Register(CslLocalizationSettings);
        Register(CslStyleManager);
        Register(CslOnlineStyles);
        TranslatorStore = new TranslatorStoreSettingsViewModel(main.OpenTranslatorStoreAsync);
        Register(TranslatorStore);
        Register(CaywSettings);
        SyncSettings = new SyncSettingsViewModel(main);
        LocalFileManagement = new LocalFileManagementSettingsViewModel(main);
        NetworkProxySettings = new NetworkProxySettingsViewModel(main);
        SystemIntegrationSettings = new SystemIntegrationSettingsViewModel(
            VirtualLinkSettings, NetworkProxySettings, McpSettings);
        ImportSettings = new ImportSettingsViewModel(main);
        UpdateSettings = new UpdateSettingsViewModel(main);

        ISettingsSection[] sections =
        [
            AppearanceSettings, StartupSettings, LibrarySettings, SyncSettings, McpSettings, VirtualLinkSettings,
            NetworkProxySettings, OcrProviderSettings, OcrEngineCatalog, OcrTextLayerCatalog, LayoutModelCatalog,
            LlmSettings, AgentIntegrationSettings, MetadataLookupSettings, SearchRewriteSettings,
            SearchAwarenessSettings,
            LocalFileManagement, ImportSettings, CslLocalizationSettings, CslStyleManager, CslOnlineStyles,
            CaywSettings, TranslatorStore, UpdateSettings
        ];

        _sections = sections;

        IDisposable sectionSubscription = Observable.Merge(
                sections.Select(section =>
                    Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                        handler => ((INotifyPropertyChanged)section).PropertyChanged += handler,
                        handler => ((INotifyPropertyChanged)section).PropertyChanged -= handler)))
            .Subscribe(
                _ =>
                {
                    RaiseActiveSectionState();
                    RequestAutoSave();
                },
                ex => UnexpectedExceptions.Sink.Report(ex, "settings-section-property-changed",
                    nameof(SettingsViewModel)));

        Register(sectionSubscription);

        SectionEntries =
        [
            new SettingsSectionEntryViewModel("appearance", UiText.Get("ThemeAndReading"), AppearanceSettings),
            new SettingsSectionEntryViewModel("startup", UiText.Get("Startup"), StartupSettings),
            new SettingsSectionEntryViewModel("system_integration", UiText.Get("LinksAndSystem"),
                SystemIntegrationSettings),
            new SettingsSectionEntryViewModel("update", UiText.Get("Update"), UpdateSettings),
            new SettingsSectionEntryViewModel("library", UiText.Get("FilesAndScanning"), LibrarySettings),
            new SettingsSectionEntryViewModel("import", UiText.Get("Import"), ImportSettings),
            new SettingsSectionEntryViewModel("local_files", UiText.Get("LocalStorage"), LocalFileManagement),
            new SettingsSectionEntryViewModel("ocr_presets", UiText.Get("OCRPresets"), OcrProviderSettings),
            new SettingsSectionEntryViewModel("ocr_components", UiText.Get("OCRComponents"), OcrComponents),
            new SettingsSectionEntryViewModel("translation", UiText.Get("Translation"),
                new TranslationDefaultsViewModel(LlmSettings)),
            new SettingsSectionEntryViewModel("metadata", UiText.Get("MetadataSources"), MetadataLookupSettings),
            new SettingsSectionEntryViewModel("llm", UiText.Get("ModelConnections"), LlmSettings),
            new SettingsSectionEntryViewModel("agents", "Agent", AgentIntegrationSettings),
            new SettingsSectionEntryViewModel("mcp", UiText.Get("MCPService"), McpSettings),
            new SettingsSectionEntryViewModel("permissions", UiText.Get("AccessPermissions"), McpPermissionsSettings),
            new SettingsSectionEntryViewModel("search_rewrite", UiText.Get("SearchRewriting"), SearchRewriteSettings),
            new SettingsSectionEntryViewModel("search_awareness", UiText.Get("PageAwareness"), SearchAwarenessSettings),
            new SettingsSectionEntryViewModel("search_links", UiText.Get("LinkResolution"), SearchLinkSettings),
            new SettingsSectionEntryViewModel("csl_localization", UiText.Get("Localization"), CslLocalizationSettings),
            new SettingsSectionEntryViewModel("csl_installed", UiText.Get("InstalledStyles"), CslStyleManager),
            new SettingsSectionEntryViewModel("csl_online", UiText.Get("OnlineStyles"), CslOnlineStyles),
            new SettingsSectionEntryViewModel("csl_cayw", UiText.Get("ZoteroCompatibility"), CaywSettings),
            new SettingsSectionEntryViewModel("translators", UiText.Get("ThirdPartyTranslators"), TranslatorStore),
            new SettingsSectionEntryViewModel("sync", UiText.Get("Sync"), SyncSettings)
        ];
        foreach (SettingsSectionEntryViewModel entry in SectionEntries)
        {
            if (entry.Content is ISettingsSection section && !_sectionTitles.ContainsKey(section))
            {
                _sectionTitles[section] = entry.Title;
            }
        }

        _sectionTitles[LayoutModelCatalog] = UiText.Get("LayoutRecognitionModel");
        _sectionTitles[OcrEngineCatalog] = UiText.Get("OCREngine");
        _sectionTitles[OcrTextLayerCatalog] = UiText.Get("TextLayerExtraction");
        _sectionTitles[VirtualLinkSettings] = UiText.Get("LinksAndSystem");
        _sectionTitles[NetworkProxySettings] = UiText.Get("NetworkProxy");
        _sectionTitlesReady = true;

        SettingsSectionEntryViewModel Entry(string id)
        {
            return SectionEntries.Single(entry => entry.Id == id);
        }

        SettingsSectionGroupViewModel behavior = new(Entry("startup"), Entry("system_integration"),
            Entry("update"));
        SettingsSectionGroupViewModel data = new(Entry("import"), Entry("local_files"));
        SettingsSectionGroupViewModel processing = new(Entry("ocr_presets"), Entry("ocr_components"),
            Entry("translation"), Entry("metadata"));
        SettingsSectionGroupViewModel ai = new(Entry("llm"), Entry("agents"), Entry("mcp"),
            Entry("permissions"));
        SettingsSectionGroupViewModel search = new(Entry("search_rewrite"), Entry("search_awareness"),
            Entry("search_links"));
        SettingsSectionGroupViewModel citations = new(Entry("csl_localization"), Entry("csl_installed"),
            Entry("csl_online"), Entry("csl_cayw"), Entry("translators"));
        Categories =
        [
            new NavCategoryViewModel(UiText.Get("Display"), "Palette", AppearanceSettings),
            new NavCategoryViewModel(UiText.Get("Behavior"), "MousePointer2", behavior),
            new NavCategoryViewModel(UiText.Get("Library"), "Database", LibrarySettings),
            new NavCategoryViewModel(UiText.Get("Data"), "FolderOpen", data),
            new NavCategoryViewModel(UiText.Get("DocumentProcessing"), "ScanText", processing),
            new NavCategoryViewModel(UiText.Get("AIIntegrationLabel"), "Sparkles", ai),
            new NavCategoryViewModel(UiText.Get("Search"), "Search", search),
            new NavCategoryViewModel(UiText.Get("Citations"), "Quote", citations),
            new NavCategoryViewModel(UiText.Get("Sync"), "Cloud", SyncSettings)
        ];
        foreach (NavCategoryViewModel category in Categories)
        {
            if (category.Content is SettingsSectionGroupViewModel group)
            {
                group.SelectionRequested = entry => RequestNavigation(category, entry);
                foreach (SettingsSectionEntryViewModel entry in group.Entries)
                {
                    _sectionCategories[entry.Id] = category;
                }

                Register(Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                        handler => group.PropertyChanged += handler,
                        handler => group.PropertyChanged -= handler)
                    .Where(change => change.EventArgs.PropertyName == nameof(SettingsSectionGroupViewModel.ActiveEntry))
                    .Subscribe(_ =>
                    {
                        if (ReferenceEquals(ActiveCategory, category))
                        {
                            StartActiveSectionLoad();
                        }
                    }, exception => UnexpectedExceptions.Sink.Report(exception, "settings-subpage")));
                Register(group);
            }
            else
            {
                SettingsSectionEntryViewModel entry =
                    SectionEntries.Single(entry => ReferenceEquals(entry.Content, category.Content));
                _sectionCategories[entry.Id] = category;
            }
        }

        ActiveCategory = Categories.First();

        SaveCommand = new AsyncCommand(SaveAllSectionsAsync);

        DiscardCommand = new AsyncCommand(DiscardAllSectionsAsync);
    }

    public AppearanceSettingsViewModel AppearanceSettings { get; }
    public StartupSettingsViewModel StartupSettings { get; }
    public LibrarySettingsViewModel LibrarySettings { get; }
    public McpSettingsViewModel McpSettings { get; }
    public McpPermissionsSettingsViewModel McpPermissionsSettings { get; }
    public VirtualLinkSettingsViewModel VirtualLinkSettings { get; }
    public OcrProviderSettingsViewModel OcrProviderSettings { get; }
    public OcrComponentCatalogSettingsViewModel LayoutModelCatalog { get; }
    public OcrComponentCatalogSettingsViewModel OcrEngineCatalog { get; }
    public OcrComponentCatalogSettingsViewModel OcrTextLayerCatalog { get; }
    public OcrComponentsSettingsViewModel OcrComponents { get; }
    public LlmSettingsViewModel LlmSettings { get; }
    public ExtensionSettingsViewModel ExtensionSettings { get; }

    public ExtensionSettingsViewModel CreateExtensionEditor()
    {
        return new ExtensionSettingsViewModel(_main);
    }

    public ExtensionCreationViewModel CreateExtensionDraft(ExtensionKind kind)
    {
        return new ExtensionCreationViewModel(_main, kind);
    }

    public AgentIntegrationSettingsViewModel AgentIntegrationSettings { get; }
    public MetadataLookupSettingsViewModel MetadataLookupSettings { get; }
    public SearchRewriteSettingsViewModel SearchRewriteSettings { get; }
    public SearchPageAwarenessSettingsViewModel SearchAwarenessSettings { get; }
    public SearchLinkSettingsViewModel SearchLinkSettings { get; }
    public CslLocalizationSettingsViewModel CslLocalizationSettings { get; }
    public CslStyleManagerViewModel CslStyleManager { get; }
    public TranslatorStoreSettingsViewModel TranslatorStore { get; }
    public CslOnlineStylesSettingsViewModel CslOnlineStyles { get; }
    public CaywSettingsViewModel CaywSettings { get; }
    public SyncSettingsViewModel SyncSettings { get; }
    public LocalFileManagementSettingsViewModel LocalFileManagement { get; }
    public NetworkProxySettingsViewModel NetworkProxySettings { get; }
    public SystemIntegrationSettingsViewModel SystemIntegrationSettings { get; }
    public ImportSettingsViewModel ImportSettings { get; }
    public UpdateSettingsViewModel UpdateSettings { get; }

    public ObservableCollection<NavCategoryViewModel> Categories { get; }
    public IReadOnlyList<SettingsSectionEntryViewModel> SectionEntries { get; }

    public NavCategoryViewModel ActiveCategory
    {
        get => _activeCategory;
        set
        {
            if (value is not null && !ReferenceEquals(value, _activeCategory))
            {
                RequestNavigation(value, null);
            }
        }
    }

    [ExcludeFromDerivedGeneration]
    public SettingsSectionGroupViewModel? ActiveTabbedGroup =>
        ActiveCategory?.Content as SettingsSectionGroupViewModel;

    [ExcludeFromDerivedGeneration] public bool HasSectionTabs => ActiveTabbedGroup is not null;

    private void SetActiveCategory(NavCategoryViewModel value)
    {
        _activeCategory = value;
        Raise(nameof(ActiveCategory));
        Raise(nameof(ActiveTabbedGroup));
        Raise(nameof(HasSectionTabs));
        StartActiveSectionLoad();
    }

    private void RequestNavigation(NavCategoryViewModel category, SettingsSectionEntryViewModel? entry)
    {
        _navigationTask = NavigateAsync(category, entry);
        _navigationTask.Observe(nameof(SettingsViewModel), nameof(NavigateAsync));
    }

    private async Task NavigateAsync(NavCategoryViewModel category, SettingsSectionEntryViewModel? entry)
    {
        bool leavesMcp = ActiveSections().Contains(McpSettings) &&
                         (!ReferenceEquals(category, ActiveCategory) ||
                          (entry is not null && entry.Content is not
                              (McpSettingsViewModel or McpPermissionsSettingsViewModel)));
        if (leavesMcp && !await ConfirmLeaveMcpAsync())
        {
            Raise(nameof(ActiveCategory));
            ActiveTabbedGroup?.RefreshSelection();
            return;
        }

        bool subpageChanged = false;
        if (entry is not null && category.Content is SettingsSectionGroupViewModel group)
        {
            subpageChanged = !ReferenceEquals(group.ActiveEntry, entry);
            if (subpageChanged)
            {
                group.SetActiveEntry(entry);
            }
        }

        if (!ReferenceEquals(ActiveCategory, category))
        {
            SetActiveCategory(category);
        }
        else if (!subpageChanged)
        {
            StartActiveSectionLoad();
        }
    }

    public Task<bool> ConfirmLeaveMcpAsync()
    {
        return McpSettings.ConfirmLeaveAsync();
    }

    [ObservableProperty] public partial string GlobalStatus { get; set; } = "";

    partial void OnGlobalStatusChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (_sections.Any(section => section.ValidationState == SettingsValidationState.Invalid ||
                                         section.SaveState == SettingsSaveState.Failed))
            {
                _main.ReportError(value);
                _reportedErrorStatus = value;
            }
            else
            {
                _main.Report(value);
                _reportedErrorStatus = null;
            }
        }
    }

    public AsyncCommand SaveCommand { get; }
    public AsyncCommand DiscardCommand { get; }

    [ExcludeFromDerivedGeneration] public bool HasDirtySections => _sections.Any(section => section.IsDirty);

    [ExcludeFromDerivedGeneration]
    public string ValidationSummary => string.Join(Environment.NewLine,
        _sections.Where(section => !string.IsNullOrWhiteSpace(section.LastError) &&
                                   (section.ValidationState == SettingsValidationState.Invalid ||
                                    section.SaveState == SettingsSaveState.Failed))
            .Select(section => UiText.Format("LabelAndValue", _sectionTitles[section], section.LastError)));

    [ExcludeFromDerivedGeneration]
    public bool ShowSaveControls => ActiveSections().Any(section => section.SupportsEditing);

    [ExcludeFromDerivedGeneration]
    public bool CanSaveAll => HasDirtySections &&
                              _sections
                                  .Where(section => section.IsDirty)
                                  .All(section => section.SupportsEditing && section.CanSave) &&
                              !_isRoutingCommand;

    [ExcludeFromDerivedGeneration] public bool CanDiscardAll => HasDirtySections && !_isRoutingCommand;

    public void EnableAutoSave()
    {
        if (_autoSaveSubscription is not null)
        {
            return;
        }

        _autoSaveSubscription = ReactiveUiFlow.SubscribeLatest(
            _autoSaveTriggers,
            AutoSaveThrottle,
            _timingScheduler,
            _uiScheduler,
            AutoSaveDirtySectionsAsync,
            ex => UnexpectedExceptions.Sink.Report(ex, nameof(SettingsViewModel),
                nameof(AutoSaveDirtySectionsAsync)));
        Register(_autoSaveSubscription);

        if (HasAutoSaveChanges)
        {
            _autoSaveTriggers.OnNext(Unit.Default);
        }
    }

    public async Task WaitForActiveSectionLoadAsync()
    {
        await _navigationTask;
        await _activeSectionLoad;
    }

    internal async Task WaitForAutoSaveAsync()
    {
        await _autoSaveGate.WaitAsync();
        _autoSaveGate.Release();
    }

    public async Task ReloadCleanSectionsAsync()
    {
        await _activeSectionLoad;
        foreach (ISettingsSection section in _sections
                     .Where(section => !section.IsDirty && section != TranslatorStore))
        {
            await section.LoadAsync();
        }

        RaiseActiveSectionState();
    }

    public void NotifyRuntimeDatabasePathChanged()
    {
        LibrarySettings.NotifyRuntimeDatabasePathChanged();
        StartupSettings.NotifyRuntimeDatabasePathChanged();
        SyncSettings.NotifyLibraryContextChanged();
        NetworkProxySettings.NotifyLibraryContextChanged();
    }

    public void NotifyLibraryContextChanged()
    {
        SyncSettings.NotifyLibraryContextChanged();
        NetworkProxySettings.NotifyLibraryContextChanged();
    }

    public Task<bool> SaveAllDirtySectionsAsync()
    {
        return SaveDirtySectionsAsync(new Dictionary<ISettingsSection, string>());
    }

    private async Task<bool> SaveDirtySectionsAsync(Dictionary<ISettingsSection, string> failures,
        bool includeMcp = true)
    {
        List<string> savedTitles = [];
        List<string> warnings = [];
        bool requiresReload = false;
        foreach (ISettingsSection section in _sections)
        {
            if (!section.SupportsEditing || !section.IsDirty || failures.ContainsKey(section) ||
                (!includeMcp && ReferenceEquals(section, McpSettings)))
            {
                continue;
            }

            try
            {
                await section.SaveAsync();
            }
            catch (Exception exception)
            {
                ((SettingsSectionViewModelBase)section).ReportSaveFailure(exception.Message);
                failures[section] = UiText.Format("FailedToSave", _sectionTitles[section], exception.Message);
                continue;
            }

            if (section.SaveState == SettingsSaveState.Failed || section.IsSaving)
            {
                failures[section] = UiText.Format("FailedToSave", _sectionTitles[section],
                    section.LastError ?? section.SaveStateText);
                continue;
            }

            savedTitles.Add(_sectionTitles[section]);
            requiresReload |= section.RequiresReload;
            if (section.ValidationState == SettingsValidationState.Invalid)
            {
                warnings.Add(UiText.Format("SectionWarning", _sectionTitles[section], section.SaveStateText));
            }
        }

        if (savedTitles.Count > 0)
        {
            GlobalStatus = UiText.Format("SavedFormat", string.Join(UiText.Get("ListSeparator"), savedTitles)) +
                           (requiresReload ? UiText.Get("RestartMCPToApplySaveAndRestart") : "");
        }

        if (failures.Count > 0 || warnings.Count > 0)
        {
            GlobalStatus = (savedTitles.Count > 0 ? GlobalStatus : "") +
                           string.Join(UiText.Get("ClauseSeparator"), warnings.Concat(failures.Values));
        }

        Raise(nameof(HasDirtySections));
        RaiseActiveSectionState();
        return failures.Count == 0;
    }

    private void RequestAutoSave()
    {
        if (_autoSaveSubscription is not null && !_isAutoSaving && HasAutoSaveChanges)
        {
            _autoSaveTriggers.OnNext(Unit.Default);
        }
    }

    private async Task AutoSaveDirtySectionsAsync(CancellationToken cancellationToken)
    {
        await _autoSaveGate.WaitAsync(CancellationToken.None);
        bool completed = true;
        Dictionary<ISettingsSection, string> failures = new();
        try
        {
            _isAutoSaving = true;
            for (int pass = 0;
                 pass < MaxAutoSavePasses && !cancellationToken.IsCancellationRequested &&
                 _sections.Any(section =>
                     section != McpSettings && section.SupportsEditing && section.IsDirty &&
                     !failures.ContainsKey(section));
                 pass++)
            {
                try
                {
                    await SaveDirtySectionsAsync(failures, false);
                }
                catch (Exception exception)
                {
                    GlobalStatus = UiText.Format("AutosaveFailed", exception.Message);
                    _main.ReportError(GlobalStatus);
                    _reportedErrorStatus = GlobalStatus;
                    completed = false;
                    break;
                }
            }
        }
        finally
        {
            _isAutoSaving = false;
            _autoSaveGate.Release();
            if (completed && !cancellationToken.IsCancellationRequested &&
                _sections.Any(section =>
                    section != McpSettings && section.SupportsEditing && section.IsDirty &&
                    !failures.ContainsKey(section)))
            {
                RequestAutoSave();
            }
        }
    }

    [ExcludeFromDerivedGeneration]
    private bool HasAutoSaveChanges =>
        _sections.Any(section => section != McpSettings && section.SupportsEditing && section.IsDirty);

    private async Task SaveAllSectionsAsync()
    {
        if (!HasDirtySections)
        {
            return;
        }

        _isRoutingCommand = true;
        RaiseActiveSectionState();
        try
        {
            await SaveAllDirtySectionsAsync();
        }
        finally
        {
            _isRoutingCommand = false;
            RaiseActiveSectionState();
        }
    }

    private async Task DiscardAllSectionsAsync()
    {
        if (!HasDirtySections)
        {
            return;
        }

        _isRoutingCommand = true;
        RaiseActiveSectionState();
        try
        {
            foreach (ISettingsSection section in _sections
                         .Where(section => section.SupportsEditing && section.IsDirty))
            {
                await section.DiscardAsync();
            }

            GlobalStatus = UiText.Get("AllPendingChangesDiscarded");
        }
        finally
        {
            _isRoutingCommand = false;
            RaiseActiveSectionState();
        }
    }

    private void RaiseActiveSectionState()
    {
        if (_sectionTitlesReady)
        {
            string summary = ValidationSummary;
            if (summary != _reportedErrorSummary)
            {
                if (summary.Length > 0)
                {
                    _main.ReportError(summary);
                    _reportedErrorStatus = summary;
                }
                else if (_main.StatusIsError && _main.Status == _reportedErrorStatus)
                {
                    _main.Report(UiText.Get("SettingsValidated"));
                    _reportedErrorStatus = null;
                }

                _reportedErrorSummary = summary;
            }
        }

        Raise(nameof(ValidationSummary));
        Raise(nameof(ShowSaveControls));
        Raise(nameof(CanSaveAll));
        Raise(nameof(CanDiscardAll));
        Raise(nameof(HasDirtySections));
    }

    public event EventHandler<SettingsCardNavigationEventArgs>? CardNavigationRequested;

    public async Task NavigateToSearchEntryAsync(SettingsSearchEntry entry)
    {
        await SelectSectionAsync(entry.SectionId);
        if (!_sectionCategories.TryGetValue(entry.SectionId, out NavCategoryViewModel? category) ||
            !ReferenceEquals(ActiveCategory, category) ||
            (category.Content is SettingsSectionGroupViewModel group && group.ActiveEntry.Id != entry.SectionId))
        {
            return;
        }

        CardNavigationRequested?.Invoke(this, new SettingsCardNavigationEventArgs(entry.CardAnchorId));
    }

    public async Task SelectSectionAsync(string id)
    {
        if (!_sectionCategories.TryGetValue(id, out NavCategoryViewModel? category))
        {
            throw new ArgumentException(UiText.Format("UnknownSettingsEntry", id), nameof(id));
        }

        SettingsSectionEntryViewModel? selectedEntry = null;
        if (category.Content is SettingsSectionGroupViewModel group)
        {
            selectedEntry =
                group.Entries.Single(entry => entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        }

        RequestNavigation(category, selectedEntry);
        await WaitForActiveSectionLoadAsync();
    }

    private IEnumerable<ISettingsSection> ActiveSections()
    {
        if (ActiveCategory?.Content is SettingsSectionGroupViewModel group)
        {
            return group.ActiveEntry.Content switch
            {
                TranslationDefaultsViewModel translation => [translation.Settings],
                OcrComponentsSettingsViewModel components => components.Catalogs,
                McpPermissionsSettingsViewModel permissions => [permissions.Mcp],
                SystemIntegrationSettingsViewModel integration => [integration.VirtualLinks, integration.NetworkProxy],
                SearchLinkSettingsViewModel links => [links.VirtualLinks],
                ISettingsSection selectedSection => [selectedSection],
                _ => []
            };
        }

        return ActiveCategory?.Content is ISettingsSection section ? [section] : [];
    }

    private void StartActiveSectionLoad()
    {
        RaiseActiveSectionState();
        _activeSectionLoad = LoadActiveSectionsAsync();
        _activeSectionLoad.Observe(nameof(SettingsViewModel), nameof(ISettingsSection.LoadAsync));
    }

    private async Task LoadActiveSectionsAsync()
    {
        bool loadTranslationEngines = ActiveCategory.Content is SettingsSectionGroupViewModel
        {
            ActiveEntry.Content: TranslationDefaultsViewModel
        };
        bool refreshCli = ActiveCategory.Content is SettingsSectionGroupViewModel
        {
            ActiveEntry.Content: SystemIntegrationSettingsViewModel
        };
        foreach (ISettingsSection section in ActiveSections().ToArray())
        {
            await section.LoadAsync();
        }

        if (loadTranslationEngines)
        {
            await LlmSettings.RefreshTranslationEnginesCommand.ExecuteAsync();
        }

        if (refreshCli)
        {
            await McpSettings.RefreshCliStatusAsync();
        }
    }
}

public sealed record SettingsCardNavigationEventArgs(string AnchorId);
