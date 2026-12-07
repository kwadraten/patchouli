using Patchouli.UI.Device;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Credentials;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Csl;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Operations;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.McpServer;
using Patchouli.Ocr;
using Patchouli.Core.Search;
using Patchouli.UI.Themes;
using Patchouli.Host.Composition;
using Patchouli.Host.Settings;
using Patchouli.Host.CitationInterop;
using Patchouli.UI.CitationInterop;
using Patchouli.Host.Import;
using Patchouli.Host.Mcp;
using Patchouli.Host.Watching;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemWrite;
using Patchouli.UseCases.Ocr;
using Patchouli.UseCases.Search;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Patchouli.UI;

// The Host-owned Library session closed with this ViewModel's own component types, so
// AttachHostServices consumes the session without casts. The single cast from the Core
// runtime seam lives in the default opener below.
using OwnedLibrarySession = Patchouli.Core.Library.ILibrarySession<
    Patchouli.Host.Composition.HostServices,
    Patchouli.Host.Mcp.McpServerHost,
    Patchouli.Host.CitationInterop.CitationInteropHost,
    Patchouli.Host.Watching.FileSearchRootWatcherService,
    Patchouli.Host.Import.LibraryImportOrchestrator>;

namespace Patchouli.UI.ViewModels;

using Settings;
using Editor;
using Csl;
using Core;
using Dialogs;
using Agents;
using Views;
using Services;

public sealed partial class MainWindowViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly IScheduler _timingScheduler;
    private readonly IScheduler _uiScheduler;

    private readonly SerialDisposable _mcpSubscriptions = new();
    private readonly SerialDisposable _watcherSubscriptions = new();
    private readonly Subject<bool> _queryRewriteRequests = new();
    private readonly AsyncLocal<bool> _suppressQueryRewritePersist = new();

    private static readonly Action<Exception, string, string?> ReportUnexpectedException =
        static (exception, boundary, operation) =>
            UnexpectedExceptions.Sink.Report(exception, boundary, operation);

    private readonly IDeviceVirtualAddressParser _virtualAddresses;
    private HostServices? _services;
    private readonly SemaphoreSlim _libraryLifecycleGate = new(1, 1);
    private readonly object _startupGate = new();
    private Task? _startupTask;
    private readonly object _shutdownGate = new();
    private Task? _shutdownTask;
    private ILibraryUseCases? _observedChangeUseCases;
    private McpServerHost? _mcpHost;
    private CitationInteropHost? _citationInteropHost;
    private readonly SerialDisposable _citationInteropSubscriptions = new();
    private FileSearchRootWatcherService? _fileSearchRootWatcher;
    private LibraryImportOrchestrator? _importOrchestrator;
    private OwnedLibrarySession? _session;
    private ILibraryDeviceRuntime? _deviceRuntime;
    private ILibrarySessionHandle? _remoteSession;

    private RemoteLibraryViewModel? _remoteLibrary;
    private const string RemotePeerSettingsCategory = nameof(PatchouliAppSettings.RemotePeer);

    private static readonly PropertyInfo RemotePeerSettingsProperty =
        typeof(PatchouliAppSettings).GetProperty(RemotePeerSettingsCategory)!;

    // Runtime ownership and lazy view construction use explicit lifecycle notifications.
    [ExcludeFromDerivedGeneration] public bool IsRemoteSession => _remoteSession is not null;

    [ExcludeFromDerivedGeneration]
    private bool CanOpenItemEditor => _remoteSession is not { } remote || LibraryDataDelivery.ItemRead(remote.UseCases);

    [ExcludeFromDerivedGeneration]
    internal bool CanWriteLibraryItems => _remoteSession is not { } remote || remote.UseCases.Capabilities.ItemWrite;

    [ExcludeFromDerivedGeneration]
    private bool CanTranslateLibraryDocuments =>
        _remoteSession is not { } remote || remote.UseCases.Capabilities.TranslationInvocation;

    [ExcludeFromDerivedGeneration]
    private bool CanImportBiblatex =>
        _remoteSession is not { } remote || remote.UseCases.Capabilities.BibliographyImport;

    [ExcludeFromDerivedGeneration]
    internal bool CanOpenDocument => _remoteSession is not { } remote || remote.UseCases.Capabilities.DocumentMedia;

    [ExcludeFromDerivedGeneration]
    public RemoteLibraryViewModel RemoteLibrary => _remoteLibrary ??= CreateRemoteLibrary();

    private RemoteLibraryViewModel CreateRemoteLibrary()
    {
        CatalogSharingViewModel sharing = new(() => _deviceRuntime as ICatalogPeerControl,
            () => HasOpenRuntimeDatabase && !IsRemoteSession, text => Clipboard.SetTextAsync(text),
            SaveRemotePeerSettingsAsync);
        JsonObject peer = ReadRemotePeerSettings(_settings);
        sharing.LoadSettings(peer["Enabled"]?.GetValue<bool>() ?? false, peer["Port"]?.GetValue<int>() ?? 4537,
            peer["PersistentToken"]?.GetValue<string>() ?? "", peer["PersistentScope"]?.GetValue<string>() == "read",
            peer["ShortLivedTtlMinutes"]?.GetValue<int>() ?? 15);

        return new RemoteLibraryViewModel(OpenRemoteLibraryAsync,
            () => (_deviceRuntime as ILibraryRequestSource)?.TryAcquire(), sharing, RestartSessionChangesAsync,
            AwaitLibraryChangeBaselineAsync);
    }

    // Project just the peer section so the UI uses the existing settings snapshot and scalar values.
    private static JsonObject ReadRemotePeerSettings(PatchouliAppSettings settings)
    {
        return JsonSerializer.SerializeToNode(RemotePeerSettingsProperty.GetValue(settings)) as JsonObject ??
               new JsonObject();
    }

    private async Task SaveRemotePeerSettingsAsync(bool enabled, int port, string token, bool readOnly, int ttlMinutes)
    {
        UpdateAppOptionsDeferred(current =>
        {
            JsonObject peer = ReadRemotePeerSettings(current);
            peer["Enabled"] = enabled;
            peer["Port"] = port;
            peer["PersistentToken"] = token;
            peer["PersistentScope"] = readOnly ? "read" : "full";
            peer["ShortLivedTtlMinutes"] = ttlMinutes;

            PatchouliAppSettings updated = current with { };
            RemotePeerSettingsProperty.SetValue(updated, peer.Deserialize(RemotePeerSettingsProperty.PropertyType));
            return updated;
        }, RemotePeerSettingsCategory);
        SettingsSaveResult result = await _settingsStore.SaveCategoriesImmediatelyAsync(
            new HashSet<string>(StringComparer.Ordinal) { RemotePeerSettingsCategory });
        if (!result.IsSuccess)
        {
            throw new IOException($"Could not save remote access settings ({result.ErrorCode}).");
        }
    }

    private readonly AsyncLocal<RescanCompletionCapture?> _activeRescanCapture = new();
    private readonly bool _autoStartMcpServer;
    private readonly bool _enforceRuntimeHostOwnership;
    private DeviceMetadataLookupOverlay? _metadataLookupOverlay;

    [ExcludeFromDerivedGeneration]
    private DeviceSettingsReadScope SettingsReadScope => new(_metadataLookupOverlay?.LibraryId, LibraryGeneration);

    [ExcludeFromDerivedGeneration]
    private PatchouliAppSettings _settings =>
        _settingsStore.GetEffectivePresented(SettingsReadScope, _metadataLookupOverlay);

    /// <summary>
    /// The same effective presented projection as <see cref="_settings"/>, including the current
    /// Library metadata overlay, exposed to device settings sections without a Host snapshot type.
    /// </summary>
    internal DeviceAppSettingsProjection GetEffectiveDeviceSettings()
    {
        return DeviceSettingsOwner.GetEffectiveSettings(SettingsReadScope, _metadataLookupOverlay);
    }

    [ExcludeFromDerivedGeneration]
    public IDeviceAppSettingsOwner DeviceSettingsOwner => (IDeviceAppSettingsOwner)_settingsStore;

    private readonly IAppSettingsStore _settingsStore;
    private readonly IHostActivityTracker _activityTracker;
    private readonly bool _ownsActivityTracker;
    private IDisposable? _activitySubscription;
    private readonly string? _settingsPath;
    private readonly HostOcrCompositionOptions? _ocrComposition;
    private readonly IAppPaths? _hostAppPaths;
    private readonly HostInfrastructureOptions? _hostInfrastructure;
    private string? _lastOpenedDatabasePath;
    private int _libraryGeneration;
    private bool _queryRewriteEnabledPersisted = true;
    private SearchFiltersViewModel? _searchFilters;
    private SettingsViewModel? _settingsViewModel;
    private LibraryViewModel? _libraryViewModel;
    private BibliographyViewModel? _bibliographyViewModel;
    private FileDocumentViewModel? _fileDocumentViewModel;
    private OcrQueueViewModel? _ocrQueueViewModel;
    private SearchEvidenceViewModel? _searchEvidenceViewModel;
    private AgentWorkspaceViewModel? _agentWorkspace;
    private ExtensionManagerViewModel? _extensionManagerViewModel;

    public WorkspaceLayoutViewModel Layout { get; }
    public WorkspaceManager Workspace { get; }
    [ExcludeFromDerivedGeneration] public ObservableCollection<WorkspaceTabViewModel> OpenTabs => Layout.Tabs;

    public WorkspaceTabViewModel? ActiveTab
    {
        get => Layout.ActiveTab;
        set => Layout.ActiveTab = value;
    }

    [ObservableProperty] public partial string RuntimeDatabasePath { get; set; }

    partial void OnRuntimeDatabasePathChanged(string value)
    {
        _settingsViewModel?.NotifyRuntimeDatabasePathChanged();
        OpenDatabaseCommand?.NotifyCanExecuteChanged();
    }

    [ExcludeFromDerivedGeneration]
    public string DefaultSyncRootPath =>
        DeviceSettingsOwner.PresentedRuntimePreferences.DefaultSyncRoot;

    /// <summary>Device default runtime database path (remember-last disabled), materialized by the device owner.</summary>
    [ExcludeFromDerivedGeneration]
    internal string DefaultRuntimeDatabasePath => DeviceSettingsOwner.DefaultRuntimeDatabasePath(_hostAppPaths);

    /// <summary>
    /// The database a NEXT launch opens: the last path this session successfully opened, otherwise the
    /// persisted preference. A typed-but-unopened path must never become the remembered database.
    /// </summary>
    [ExcludeFromDerivedGeneration]
    internal string NextLaunchRuntimeDatabasePath =>
        _lastOpenedDatabasePath ?? DeviceSettingsOwner.PresentedRuntimePreferences.RuntimeDatabasePath;

    public ObservableCollection<SidebarFileSearchRootViewModel> FileSearchRoots { get; } = new();

    [ObservableProperty] public partial bool HasFileSearchRoots { get; private set; }

    [ObservableProperty] public partial bool NoFileSearchRoots { get; private set; } = true;

    partial void OnHasFileSearchRootsChanged(bool value)
    {
        Shell?.RaisePageStateChanged();
    }

    partial void OnNoFileSearchRootsChanged(bool value)
    {
        Shell?.RaisePageStateChanged();
    }

    [ObservableProperty] public partial string Status { get; set; } = "请选择运行数据库路径，然后创建或打开资料库。";

    [ObservableProperty] public partial bool StatusIsError { get; set; }

    [ObservableProperty]
    public partial string McpEndpoint { get; private set; } = $"http://localhost:{McpServerOptions.DefaultPort}/mcp";

    [ObservableProperty] public partial string McpStatusText { get; private set; } = "MCP: 未启动";

    [ExcludeFromDerivedGeneration] public bool McpServerRunning => _mcpHost?.IsRunning == true;

    [ObservableProperty] public partial string CitationInteropStatusText { get; private set; } = "CAYW: 未启动";

    [ObservableProperty] public partial string CitationInteropStatusDetail { get; private set; } = "等待运行数据库打开。";

    [ObservableProperty] public partial string CitationInteropEndpoint { get; private set; } = "http://127.0.0.1:23119";

    [ExcludeFromDerivedGeneration] public bool CitationInteropRunning => _citationInteropHost?.IsRunning == true;

    [ExcludeFromDerivedGeneration] internal CitationInteropHost? CitationInteropHostOrNull => _citationInteropHost;

    public bool CanStopMcpServer => true;

    [ExcludeFromDerivedGeneration] public string ToggleMcpServerLabel => McpServerRunning ? "关闭 MCP" : "开启 MCP";

    [ExcludeFromDerivedGeneration] public long? McpRunningSettingsRevision => _mcpHost?.RunningSettingsRevision;
    [ExcludeFromDerivedGeneration] internal McpServerSettings? McpRunningSettings => _mcpHost?.RunningSettings;
    [ExcludeFromDerivedGeneration] internal McpServerSettings? McpAppliedSettings => _mcpHost?.AppliedSettings;

    [ObservableProperty] public partial string McpStatusDetail { get; private set; } = "等待运行数据库打开。";

    [ObservableProperty] public partial IBrush McpStatusBrush { get; private set; } = Brushes.Gray;

    public string VersionInfo =>
        $"{Patchouli.Core.BuildInfo.AppName} {Patchouli.Core.BuildInfo.Version} | Schema {Patchouli.Core.BuildInfo.SchemaVersion} | {RuntimeDatabasePath}";

    [ExcludeFromDerivedGeneration]
    public string StatusBarVersion =>
        $"{Patchouli.Core.BuildInfo.AppName} {Patchouli.Core.BuildInfo.Version} | Schema {Patchouli.Core.BuildInfo.SchemaVersion}";

    [ExcludeFromDerivedGeneration] public string SettingsFilePath => PatchouliAppSettings.ResolvePath(_settingsPath);

    [ExcludeFromDerivedGeneration]
    public bool HasOpenRuntimeDatabase => _services is not null && Volatile.Read(ref _librarySwitchInProgress) == 0;

    private int _librarySwitchInProgress;

    [ExcludeFromDerivedGeneration] public int LibraryGeneration => Volatile.Read(ref _libraryGeneration);

    internal bool IsCurrentLibraryContext(HostServices services, int generation)
    {
        return Volatile.Read(ref _librarySwitchInProgress) == 0 && generation == LibraryGeneration &&
               ReferenceEquals(services, _services);
    }

    public IClipboardService Clipboard { get; }

    /// <summary>Device-level Agent Skill view shared with settings and desktop startup maintenance.</summary>
    public IDeviceAgentSkills AgentSkills { get; } = HostServices.CreateDeviceAgentSkills();

    public IFilePickerService FilePicker { get; }
    public IDialogService Dialogs { get; }
    public IModalOperationRunner ModalOperations { get; }
    public UpdateFlowService UpdateFlow { get; }
    public IAppLogger Logger { get; }
    public LibraryShellViewModel Shell { get; }

    [ExcludeFromDerivedGeneration]
    public SettingsViewModel Settings =>
        _settingsViewModel ??= CreateSettingsViewModel();

    [ExcludeFromDerivedGeneration] public bool HasDirtySettings => _settingsViewModel?.HasDirtySections == true;

    [ExcludeFromDerivedGeneration]
    public bool HasPendingMcpSettings => _settingsViewModel?.McpSettings.HasPendingLeaveDecision == true;

    [ObservableProperty] public partial FirstRunViewModel FirstRun { get; private set; }

    [ObservableProperty] public partial bool IsFirstRunVisible { get; set; }

    partial void OnIsFirstRunVisibleChanged(bool value)
    {
        Shell?.RaisePageStateChanged();
    }

    public bool IsLibraryVisible => !IsFirstRunVisible;
    public bool IsSearchEnabled => !IsFirstRunVisible;

    [ObservableProperty] public partial bool IsStartupLoadingVisible { get; set; } = true;

    [ObservableProperty] public partial string StartupLoadingStatus { get; set; } = "正在启动…";

    public bool ShowInspectorPane
    {
        get => Layout.ShowInspectorPane;
        set => Layout.ShowInspectorPane = value;
    }

    [ObservableProperty] public partial bool ShowSidebar { get; private set; }

    [ObservableProperty] public partial bool IsInspectorVisible { get; private set; }

    partial void OnShowSidebarChanged(bool value)
    {
        Shell?.RaisePageStateChanged();
    }

    partial void OnIsInspectorVisibleChanged(bool value)
    {
        Shell?.RaisePageStateChanged();
    }

    public bool ShowLibraryLeftSidebarPreference
    {
        get => _settings.Ui.ShowLibraryLeftSidebar;
        set
        {
            if (_settings.Ui.ShowLibraryLeftSidebar == value)
            {
                return;
            }

            UpdateAppOptionsDeferred(
                _settings with { Ui = _settings.Ui with { ShowLibraryLeftSidebar = value } }, "Ui");

            // Manual Raise notifies ShowLibraryLeftSidebarPreference property change to trigger UI update and downstream generator derivation for IsLibraryLeftSidebarVisible.
            Raise();
            Shell.RaisePageStateChanged();
        }
    }

    public bool ShowLibraryRightSidebarPreference
    {
        get => _settings.Ui.ShowLibraryRightSidebar;
        set
        {
            if (_settings.Ui.ShowLibraryRightSidebar == value)
            {
                return;
            }

            UpdateAppOptionsDeferred(
                _settings with { Ui = _settings.Ui with { ShowLibraryRightSidebar = value } }, "Ui");

            // Manual Raise notifies ShowLibraryRightSidebarPreference property change to trigger UI update and downstream generator derivation for IsLibraryRightSidebarVisible.
            Raise();
            Shell.RaisePageStateChanged();
        }
    }

    public bool IsLibraryLeftSidebarVisible => ShowLibraryLeftSidebarPreference && ShowSidebar;
    public bool IsLibraryRightSidebarVisible => ShowLibraryRightSidebarPreference && IsInspectorVisible;

    /// <summary>
    /// Per-library query-rewrite switch bound to the 搜索 menu checkbox. The setter fires a persist
    /// request; <see cref="ApplyQueryRewriteEnabled"/> is the non-persisting path used while loading
    /// per-library state and when reverting a failed persist.
    /// </summary>
    [ObservableProperty]
    public partial bool QueryRewriteEnabled { get; set; }

    partial void OnQueryRewriteEnabledChanged(bool value)
    {
        if (_suppressQueryRewritePersist.Value)
        {
            return;
        }

        _queryRewriteRequests.OnNext(value);
    }

    [ObservableProperty] public partial bool ShowSelectedDocumentTab { get; private set; }

    [ObservableProperty] public partial bool ShowSettingsTab { get; private set; }

    [ObservableProperty] public partial bool ShowItemEditorTab { get; private set; }

    [ObservableProperty] public partial bool IsLibraryTabActive { get; private set; }

    [ObservableProperty] public partial bool IsReaderTabActive { get; private set; }

    [ObservableProperty] public partial bool IsSettingsVisible { get; private set; }

    [ObservableProperty] public partial bool IsItemEditorVisible { get; private set; }

    [ObservableProperty] public partial string LibraryTabTitle { get; private set; } = "我的书库";

    partial void OnLibraryTabTitleChanged(string value)
    {
        WorkspaceTabViewModel? libTab = OpenTabs.FirstOrDefault(t => t.Kind == WorkspaceTabKind.Library);
        if (libTab != null)
        {
            libTab.Title = value;
        }
    }

    [ObservableProperty] public partial string PdfTabTitle { get; private set; } = "";

    [ExcludeFromDerivedGeneration]
    public LibraryViewModel Library =>
        _libraryViewModel ??= CreateWithActivityTracker(() => new LibraryViewModel(this));

    [ExcludeFromDerivedGeneration]
    public PdfWorkspaceViewModel PdfWorkspace =>
        GetWorkspaceContent<PdfWorkspaceViewModel>(WorkspaceTabKind.PdfWorkspace) ??
        throw new InvalidOperationException("PDF workspace tab is not open.");

    [ExcludeFromDerivedGeneration]
    public ItemEditorViewModel ItemEditor => GetWorkspaceContent<ItemEditorViewModel>(WorkspaceTabKind.ItemEditor) ??
                                             throw new InvalidOperationException("Item editor tab is not open.");

    [ExcludeFromDerivedGeneration]
    public BibliographyViewModel Bibliography =>
        _bibliographyViewModel ??= CreateWithActivityTracker(() => new BibliographyViewModel(this));

    [ExcludeFromDerivedGeneration]
    public FileDocumentViewModel FileDocument =>
        _fileDocumentViewModel ??= CreateWithActivityTracker(() => new FileDocumentViewModel(this));

    [ExcludeFromDerivedGeneration]
    public OcrQueueViewModel OcrQueue =>
        _ocrQueueViewModel ??= CreateWithActivityTracker(() => new OcrQueueViewModel(this));

    [ExcludeFromDerivedGeneration]
    public SearchEvidenceViewModel SearchEvidence =>
        _searchEvidenceViewModel ??= CreateSearchEvidenceViewModel();

    /// <summary>
    /// The cached Agent integration page. It is cached, not recreated, so a session the user chose to
    /// leave running in the background can be reattached when the tab is reopened.
    /// </summary>
    [ExcludeFromDerivedGeneration]
    public AgentWorkspaceViewModel AgentWorkspace =>
        _agentWorkspace ??= CreateWithActivityTracker(() => new AgentWorkspaceViewModel(this));

    /// <summary>
    /// The cached 插件与扩展管理 page — kept alive across tab closes so a reopen reuses the
    /// loaded catalog state and refreshes in place.
    /// </summary>
    [ExcludeFromDerivedGeneration]
    public ExtensionManagerViewModel ExtensionManager =>
        _extensionManagerViewModel ??= CreateWithActivityTracker(() => new ExtensionManagerViewModel(this));

    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<SearchModeOption> ToolbarSearchModeOptions => SearchPageAwareness.ModeOptions;

    [ExcludeFromDerivedGeneration]
    public SearchFiltersViewModel SearchFilters
    {
        get
        {
            if (_searchFilters is null)
            {
                _searchFilters = new SearchFiltersViewModel(this);
                Register(_searchFilters);
            }

            return _searchFilters;
        }
    }

    [ObservableProperty] public partial bool IsToolbarSearchFilterOpen { get; set; }

    [ObservableProperty] public partial string ToolbarSearchQuery { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToolbarBibliographicSearch))]
    [NotifyPropertyChangedFor(nameof(IsToolbarFullTextSearch))]
    [NotifyPropertyChangedFor(nameof(IsToolbarDocumentFullTextSearch))]
    [NotifyPropertyChangedFor(nameof(IsToolbarSettingsSearch))]
    public partial SearchModeOption ToolbarSearchMode { get; set; } = SearchPageAwareness.ModeOptions[1];

    [ExcludeFromDerivedGeneration]
    public bool IsToolbarBibliographicSearch => ToolbarSearchMode.Mode == SearchMode.Bibliographic;

    [ExcludeFromDerivedGeneration] public bool IsToolbarFullTextSearch => ToolbarSearchMode.Mode == SearchMode.FullText;

    [ExcludeFromDerivedGeneration]
    public bool IsToolbarDocumentFullTextSearch => ToolbarSearchMode.Mode == SearchMode.DocumentFullText;

    [ExcludeFromDerivedGeneration] public bool IsToolbarSettingsSearch => ToolbarSearchMode.Mode == SearchMode.Settings;

    [RelayCommand(CanExecute = nameof(CanSelectToolbarSearchMode))]
    private void SelectToolbarSearchMode(SearchModeOption mode)
    {
        if (mode.Mode == SearchMode.DocumentFullText &&
            (!IsToolbarDocumentSearchAvailable || !CanSelectToolbarSearchMode(mode)))
        {
            return;
        }

        if (mode.Mode == SearchMode.Settings && !IsToolbarSettingsSearchAvailable)
        {
            return;
        }

        IsToolbarSearchPageAware = false;
        ToolbarSearchMode = mode;
    }

    private bool CanSelectToolbarSearchMode(SearchModeOption? mode)
    {
        return mode is not null && (mode.Mode != SearchMode.DocumentFullText ||
                                    _remoteSession is not { } remote || remote.UseCases.Capabilities.Search);
    }

    partial void OnToolbarSearchModeChanged(SearchModeOption value)
    {
        if (IsRemoteSession)
        {
            RunToolbarSearchCommand?.NotifyCanExecuteChanged();
        }

        if (value.Mode is SearchMode.DocumentFullText)
        {
            IsToolbarSearchFilterOpen = false;
        }

        if (value.Mode is SearchMode.Settings)
        {
            IsToolbarSearchFilterOpen = false;
            RefreshSettingsSearch();
        }
        else
        {
            DismissSettingsSearch();
        }
    }

    private McpPreviewViewModel? _mcpPreview;

    [ExcludeFromDerivedGeneration]
    public McpPreviewViewModel McpPreview =>
        _mcpPreview ??= CreateWithActivityTracker(() => new McpPreviewViewModel(this));

    private SnapshotViewModel? _snapshot;

    [ExcludeFromDerivedGeneration] public SnapshotViewModel Snapshot => _snapshot ??= CreateSnapshotViewModel();

    private AboutViewModel? _about;

    [ExcludeFromDerivedGeneration]
    public AboutViewModel About => _about ??= CreateWithActivityTracker(() => new AboutViewModel(this));

    public AsyncCommand OpenDatabaseCommand { get; }

    public AsyncCommand OpenOtherLibraryCommand { get; }
    public AsyncCommand OpenRemoteLibraryCommand { get; }

    public AsyncCommand ToggleMcpServerCommand { get; }

    public AsyncCommand CompleteFirstRunCommand { get; }
    public AsyncCommand ShowLibraryCommand { get; }
    public AsyncCommand ShowReadingCommand { get; }
    public AsyncCommand RunToolbarSearchCommand { get; }
    public AsyncCommand LoadToolbarSearchFiltersCommand { get; }
    public AsyncCommand OpenSettingsCommand { get; }
    public AsyncCommand OpenSearchRewriteSettingsCommand { get; }
    public AsyncCommand OpenMcpSettingsCommand { get; }
    public AsyncCommand OpenExtensionManagerCommand { get; }
    public AsyncCommand OpenProcessingSettingsCommand { get; }
    public AsyncCommand OpenOcrQueueCommand { get; }
    public AsyncCommand OpenAgentTabCommand { get; }

    public AsyncCommand ActivateSettingsTabCommand { get; }
    public AsyncCommand ActivateSearchTabCommand { get; }
    public AsyncCommand ActivateOcrQueueTabCommand { get; }
    public AsyncCommand ActivateAboutTabCommand { get; }
    public AsyncCommand CheckSyncStateCommand { get; }
    public AsyncCommand CopyCslBibliographyCommand { get; }
    public AsyncCommand ExportItemCommand { get; }
    public AsyncCommand ImportBiblatexBatchCommand { get; }
    public AsyncCommand ExportBiblatexCommand { get; }
    public AsyncCommand CopyBiblatexCommand { get; }
    public AsyncCommand CreateItemMenuCommand { get; }
    public AsyncCommand OpenItemEditorCommand { get; }
    public AsyncCommand EditSelectedItemCommand { get; }
    public AsyncCommand DetectDuplicateItemsCommand { get; }
    public AsyncCommand RunSelectedItemOcrCommand { get; }
    public AsyncCommand ClosePdfWorkspaceTabCommand { get; }
    public AsyncCommand CloseSettingsTabCommand { get; }
    public AsyncCommand CloseSearchTabCommand { get; }
    public AsyncCommand CloseOcrQueueTabCommand { get; }
    public AsyncCommand CloseItemEditorTabCommand { get; }
    public AsyncCommand CloseAboutTabCommand { get; }
    public AsyncCommand RebuildSearchIndexCommand { get; }
    public AsyncCommand RescanFileSearchRootsCommand { get; }
    public AsyncCommand ToggleInspectorPaneCommand { get; }
    public AsyncCommand ShowAboutCommand { get; }
    public AsyncCommand ShowChangelogCommand { get; }
    public AsyncCommand CheckForUpdatesCommand { get; }
    public AsyncCommand OpenCslStyleManagerCommand { get; }
    public UiCommandDescriptor CheckSyncStateDescriptor { get; }
    public UiCommandDescriptor PublishSnapshotDescriptor { get; }
    public UiCommandDescriptor ExportSnapshotPackageDescriptor { get; }
    public UiCommandDescriptor ReceiveSnapshotDescriptor { get; }
    public UiCommandDescriptor OpenSnapshotPackageDescriptor { get; }
    public UiCommandDescriptor CopyCslBibliographyDescriptor { get; }
    public UiCommandDescriptor ExportItemDescriptor { get; }
    public UiCommandDescriptor ImportBiblatexBatchDescriptor { get; }
    public UiCommandDescriptor ExportBiblatexDescriptor { get; }
    public UiCommandDescriptor CopyBiblatexDescriptor { get; }

    [ExcludeFromDerivedGeneration] public PatchouliAppSettings AppOptions => _settings;
    [ExcludeFromDerivedGeneration] public IAppSettingsStore SettingsStore => _settingsStore;
    [ExcludeFromDerivedGeneration] public IHostActivityTracker ActivityTracker => _activityTracker;

    /// <summary>The window a workspace view model belongs to (used for its host services and status).</summary>
    [ExcludeFromDerivedGeneration]
    public MainWindowViewModel Main => this;

    [ObservableProperty] public partial bool IsActivityBusy { get; private set; }
    [ObservableProperty] public partial string? ActivitySummary { get; private set; }
    [ObservableProperty] public partial string? ActivityReason { get; private set; }
    [ObservableProperty] public partial string ActivityDescription { get; private set; } = "空闲";

    private void UpdateActivitySnapshot(HostActivitySnapshot snapshot)
    {
        IsActivityBusy = snapshot.IsBusy;
        ActivitySummary = snapshot.ActiveSummary;
        ActivityReason = snapshot.IsBusy ? null : snapshot.SleepReason;
        ActivityDescription = FormatActivityDescription(snapshot);
    }

    public static string FormatActivityDescription(HostActivitySnapshot snapshot)
    {
        if (snapshot.IsBusy)
        {
            return string.IsNullOrWhiteSpace(snapshot.ActiveSummary)
                ? "运行中"
                : $"运行中: {snapshot.ActiveSummary}";
        }

        if (!string.IsNullOrWhiteSpace(snapshot.SleepReason))
        {
            return $"等待中: {snapshot.SleepReason}";
        }

        return "空闲";
    }

    public void UpdateAppOptionsDeferred(Func<PatchouliAppSettings, PatchouliAppSettings> updater,
        string? fieldCategory = "Ui")
    {
        _settingsStore.UpdatePresented(updater, fieldCategory, SettingsReadScope, _metadataLookupOverlay);
    }

    public void UpdateAppOptionsDeferred(PatchouliAppSettings settings, string? fieldCategory = "Ui")
    {
        _settingsStore.UpdatePresented(settings, fieldCategory, SettingsReadScope, _metadataLookupOverlay);
    }

    public SettingsSaveResult UpdateAppOptions(PatchouliAppSettings settings)
    {
        _settingsStore.UpdatePresented(settings, null, SettingsReadScope, _metadataLookupOverlay);
        return SettingsSaveResult.Success;
    }

    public Task<SettingsSaveResult> UpdateAppOptionsAsync(PatchouliAppSettings settings, string? fieldCategory = null,
        CancellationToken cancellationToken = default)
    {
        return _settingsStore.UpdateAndSavePresentedAsync(settings, fieldCategory, SettingsReadScope,
            _metadataLookupOverlay, cancellationToken);
    }

    public Task<SettingsSaveResult> UpdateSyncBindingAsync(SyncAppSettings settings,
        DeviceRootBindingAppSettings binding,
        CancellationToken cancellationToken = default)
    {
        return _settingsStore.UpdateSyncBindingAsync(settings, binding, cancellationToken);
    }

    private Task<SettingsSaveResult> UpdateSyncBindingAndMetadataLookupAsync(SyncAppSettings settings,
        DeviceRootBindingAppSettings binding, MetadataLookupAppSettings materializedMetadataLookup,
        CancellationToken cancellationToken = default)
    {
        return _settingsStore.UpdateSyncBindingAndMetadataLookupAsync(settings, binding, materializedMetadataLookup,
            cancellationToken);
    }

    internal void NotifyLlmCredentialsChanged()
    {
        _settingsStore.NotifyLlmCredentialsChanged();
    }

    public async Task<SettingsSaveResult> SaveMetadataLookupSettingsAsync(MetadataLookupAppSettings metadataLookup)
    {
        if (!HasAnyMetadataLookupSyncEnabled())
        {
            return await UpdateAppOptionsAsync(_settings with { MetadataLookup = metadataLookup }, "MetadataLookup");
        }

        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        Result<LibraryMetadata> library = await Task.Run(() => services.Library.GetCurrentLibraryAsync());
        if (!IsCurrentLibraryContext(services, generation))
        {
            return new SettingsSaveResult(false, AppErrorCodes.InvalidState, "书库已切换。", "library_identity", true);
        }

        if (library.IsFailure)
        {
            return new SettingsSaveResult(false, library.ErrorCode, library.ErrorMessage, "library_identity", true);
        }

        if (!_settings.Sync.IsSettingEnabled(LibrarySettingKeys.MetadataLookup, library.Value.LibraryId))
        {
            return await UpdateAppOptionsAsync(_settings with { MetadataLookup = metadataLookup }, "MetadataLookup");
        }

        MetadataLookupAppSettings normalized = MetadataLookupAppSettings.MergeWithDefaults(metadataLookup.Sources);
        string deviceId = _settings.Sync.DeviceId;
        TaskScheduler uiScheduler = SynchronizationContext.Current is null
            ? TaskScheduler.Default
            : TaskScheduler.FromCurrentSynchronizationContext();
        return await Task.Run(() => services.LibrarySettingCoordinator.SaveEnabledAsync(
            LibrarySettingKeys.MetadataLookup,
            normalized,
            deviceId,
            ct => Task.Factory.StartNew(() => IsCurrentLibraryContext(services, generation)
                ? UpdateAppOptionsAsync(_settings with { MetadataLookup = normalized }, "MetadataLookup")
                : Task.FromResult(new SettingsSaveResult(false, AppErrorCodes.InvalidState, "书库已切换。",
                    "library_identity", true)), ct, TaskCreationOptions.DenyChildAttach, uiScheduler).Unwrap(),
            services.UpdateMetadataLookupPreferences));
    }

    private bool HasAnyMetadataLookupSyncEnabled()
    {
        return _settings.Sync.SyncMetadataLookup ||
               _settings.Sync.Bindings.Any(binding =>
                   string.Equals(binding.RootKind, LogicalRootKinds.SyncRoot, StringComparison.Ordinal) &&
                   LibrarySettingCatalog.NormalizeSnapshotKeys(binding.SyncedSettingKeys)
                       .Contains(LibrarySettingKeys.MetadataLookup, StringComparer.Ordinal));
    }

    public async Task<SettingsSaveResult> SetMetadataLookupSyncEnabledAsync(
        bool enabled,
        SyncAppSettings? syncOverride = null)
    {
        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        Result<LibraryMetadata> library = await Task.Run(() => services.Library.GetCurrentLibraryAsync());
        if (!IsCurrentLibraryContext(services, generation))
        {
            return new SettingsSaveResult(false, AppErrorCodes.InvalidState, "书库已切换。", "library_identity", true);
        }

        if (library.IsFailure)
        {
            return new SettingsSaveResult(false, library.ErrorCode, library.ErrorMessage, "library_identity", true);
        }

        bool currentlyEnabled =
            _settings.Sync.IsSettingEnabled(LibrarySettingKeys.MetadataLookup, library.Value.LibraryId);
        if (enabled == currentlyEnabled && syncOverride is null)
        {
            return SettingsSaveResult.Success;
        }

        SyncAppSettings nextSync = syncOverride ?? _settings.Sync.WithSettingEnabled(
            library.Value.LibraryId,
            LibrarySettingKeys.MetadataLookup,
            enabled);
        DeviceRootBindingAppSettings? binding = syncOverride is null
            ? nextSync.CurrentSyncRootBinding(library.Value.LibraryId)
            : nextSync.Bindings.FirstOrDefault(candidate =>
                !string.IsNullOrWhiteSpace(nextSync.SyncRootId) &&
                candidate.Matches(library.Value.LibraryId.ToString(), LogicalRootKinds.SyncRoot,
                    nextSync.SyncRootId, nextSync.DeviceId));
        binding ??= nextSync.CurrentSyncRootBinding(library.Value.LibraryId);
        binding ??= nextSync.EnsureCurrentSyncRootBinding(library.Value.LibraryId);
        TaskScheduler uiScheduler = SynchronizationContext.Current is null
            ? TaskScheduler.Default
            : TaskScheduler.FromCurrentSynchronizationContext();

        if (enabled)
        {
            MetadataLookupAppSettings normalized =
                MetadataLookupAppSettings.MergeWithDefaults(_settings.MetadataLookup.Sources);
            string deviceId = _settings.Sync.DeviceId;
            return await Task.Run(() => services.LibrarySettingCoordinator.SaveEnabledAsync(
                LibrarySettingKeys.MetadataLookup,
                normalized,
                deviceId,
                ct => Task.Factory.StartNew(() => IsCurrentLibraryContext(services, generation)
                    ? UpdateSyncBindingAsync(nextSync, binding)
                    : Task.FromResult(new SettingsSaveResult(false, AppErrorCodes.InvalidState, "书库已切换。",
                        "library_identity", true)), ct, TaskCreationOptions.DenyChildAttach, uiScheduler).Unwrap(),
                services.UpdateMetadataLookupPreferences));
        }

        MetadataLookupAppSettings fallback = _settings.MetadataLookup;
        return await Task.Run(() =>
            services.LibrarySettingCoordinator.DisableAndMaterializeAsync<MetadataLookupAppSettings>(
                LibrarySettingKeys.MetadataLookup,
                currentlyEnabled,
                fallback,
                (materialized, cancellationToken) => Task.Factory.StartNew(() =>
                        IsCurrentLibraryContext(services, generation)
                            ? UpdateSyncBindingAndMetadataLookupAsync(
                                nextSync,
                                binding,
                                MetadataLookupAppSettings.MergeWithDefaults(materialized.Sources),
                                cancellationToken)
                            : Task.FromResult(new SettingsSaveResult(false, AppErrorCodes.InvalidState, "书库已切换。",
                                "library_identity", true)), cancellationToken, TaskCreationOptions.DenyChildAttach,
                    uiScheduler).Unwrap(),
                materialized => services.UpdateMetadataLookupPreferences(
                    MetadataLookupAppSettings.MergeWithDefaults(materialized.Sources))));
    }

    /// <summary>
    /// Attempts the remember-last database-path save. Returns null when no save was attempted (remember
    /// disabled or the path is unchanged), otherwise the exact store result; the caller owns reporting.
    /// </summary>
    private async Task<SettingsSaveResult?> PersistRuntimeDatabasePathIfEnabledAsync()
    {
        DeviceRuntimePreferences runtime = DeviceSettingsOwner.PresentedRuntimePreferences;
        if (!runtime.RememberLastDatabase)
        {
            return null;
        }

        string normalizedPath = Path.GetFullPath(RuntimeDatabasePath);
        string currentPath = Path.GetFullPath(runtime.RuntimeDatabasePath);
        if (string.Equals(normalizedPath, currentPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return await DeviceSettingsOwner.SaveRuntimeDatabasePathAsync(normalizedPath);
    }

    public MainWindowViewModel(IClipboardService? clipboard = null, IAppLogger? logger = null,
        IDialogService? dialogs = null, bool autoStartMcpServer = false, int mcpPort = McpServerOptions.DefaultPort,
        string? settingsPath = null, IModalOperationRunner? modalOperations = null,
        IFilePickerService? filePicker = null, bool enforceRuntimeHostOwnership = false,
        IScheduler? timingScheduler = null, IScheduler? uiScheduler = null,
        IAppSettingsStore? settingsStore = null,
        IHostActivityTracker? activityTracker = null,
        HostOcrCompositionOptions? ocrComposition = null, IAppPaths? appPaths = null,
        HostInfrastructureOptions? infrastructure = null, IDeviceVirtualAddressParser? virtualAddresses = null)
    {
        _virtualAddresses = virtualAddresses ?? HostServices.DeviceVirtualAddresses;
        _timingScheduler = timingScheduler ?? TaskPoolScheduler.Default;
        _uiScheduler = uiScheduler ?? (SynchronizationContext.Current is { } synchronizationContext
            ? new SynchronizationContextScheduler(synchronizationContext)
            : ImmediateScheduler.Instance);

        Register(_mcpSubscriptions);
        Register(_citationInteropSubscriptions);
        Register(_watcherSubscriptions);
        _settingsPath = settingsPath;
        _ocrComposition = ocrComposition;
        _hostAppPaths = appPaths;
        _hostInfrastructure = infrastructure;
        SettingsLoadFailure? settingsLoadFailure = null;
        _settingsStore = AppSettingsStore.CreatePresentationOwner(settingsPath, settingsStore,
            failure => settingsLoadFailure ??= failure, RefreshToolbarSearchContextForSettingsChange);
        _activityTracker = activityTracker ?? new HostActivityTracker();
        _ownsActivityTracker = activityTracker is null;
        using IDisposable commandActivityTracker = AsyncCommand.UseActivityTracker(_activityTracker);
        UpdateActivitySnapshot(_activityTracker.Current);
        _activitySubscription = _activityTracker.SnapshotStream
            .ObserveOn(_uiScheduler)
            .Subscribe(UpdateActivitySnapshot);
        Register(_activitySubscription);
        if (settingsLoadFailure is not null)
        {
            Status = settingsLoadFailure.ErrorMessage;
            StatusIsError = true;
        }

        if (settingsLoadFailure is null)
        {
            _settingsStore.InitializePresentedDeviceIdentity();
        }

        ThemePaletteApplier.Apply(_settings.Ui.PaletteId, _settings.Ui.ThemeMode);

        DeviceRuntimePreferences runtimePreferences = DeviceSettingsOwner.PresentedRuntimePreferences;
        RuntimeDatabasePath = runtimePreferences.RememberLastDatabase
            ? runtimePreferences.RuntimeDatabasePath
            : DefaultRuntimeDatabasePath;
        _autoStartMcpServer = autoStartMcpServer;
        _enforceRuntimeHostOwnership = enforceRuntimeHostOwnership;
        McpEndpoint = $"http://localhost:{mcpPort}/mcp";
        Clipboard = clipboard ?? new AvaloniaClipboardService();
        FilePicker = filePicker ?? new AvaloniaFilePickerService();
        Dialogs = dialogs ?? CreateDialogService();
        ModalOperations = modalOperations ?? new ModalOperationRunner(Dialogs);
        UpdateFlow = new UpdateFlowService(this);
        Links = CreateLinkNavigator();
        Logger = logger ?? new SimpleFileLogger(runtimePreferences.LogDirectory);
        Layout = new WorkspaceLayoutViewModel(_uiScheduler);
        Layout.ConfirmNavigationAsync = ConfirmWorkspaceNavigationAsync;
        Workspace = new WorkspaceManager(Layout);
        WireToolbarSearchContextDefaults();
        Shell = new LibraryShellViewModel(this);

        Shell.MinerUToken = "";

        IDisposable queryRewriteSub = _queryRewriteRequests
            .ObserveOn(_uiScheduler)
            .Select(enabled => Observable.FromAsync(async ct =>
            {
                try
                {
                    await PersistQueryRewriteEnabledAsync(enabled, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    UnexpectedExceptions.Sink.Report(ex, "query-rewrite", "persist");
                }
            }))
            .Switch()
            .Subscribe();
        Register(queryRewriteSub);
        Register(_queryRewriteRequests);

        IObservable<EventPattern<PropertyChangedEventArgs>> layoutChanges =
            Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                h => Layout.PropertyChanged += h,
                h => Layout.PropertyChanged -= h);

        layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.HasPdfWorkspaceTab))
            .Select(_ => Layout.HasPdfWorkspaceTab)
            .BindOutput(this, v => ShowSelectedDocumentTab = v, _uiScheduler, null, true, Layout.HasPdfWorkspaceTab);

        layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.HasSettingsTab))
            .Select(_ => Layout.HasSettingsTab)
            .BindOutput(this, v => ShowSettingsTab = v, _uiScheduler, null, true, Layout.HasSettingsTab);

        layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.HasItemEditorTab))
            .Select(_ => Layout.HasItemEditorTab)
            .BindOutput(this, v => ShowItemEditorTab = v, _uiScheduler, null, true, Layout.HasItemEditorTab);

        layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.IsLibraryActive))
            .Select(_ => Layout.IsLibraryActive)
            .BindOutput(this, v => IsLibraryTabActive = v, _uiScheduler, null, true, Layout.IsLibraryActive);

        layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.IsReaderActive))
            .Select(_ => Layout.IsReaderActive)
            .BindOutput(this, v => IsReaderTabActive = v, _uiScheduler, null, true, Layout.IsReaderActive);

        layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.IsSettingsActive))
            .Select(_ => Layout.IsSettingsActive)
            .BindOutput(this, v => IsSettingsVisible = v, _uiScheduler, null, true, Layout.IsSettingsActive);

        layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.IsItemEditorActive))
            .Select(_ => Layout.IsItemEditorActive)
            .BindOutput(this, v => IsItemEditorVisible = v, _uiScheduler, null, true, Layout.IsItemEditorActive);

        IObservable<EventPattern<PropertyChangedEventArgs>> shellChanges =
            Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                h => Shell.PropertyChanged += h,
                h => Shell.PropertyChanged -= h);

        IObservable<bool> layoutShowSidebar = layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.ShowSidebar))
            .Select(_ => Layout.ShowSidebar)
            .StartWith(Layout.ShowSidebar);

        IObservable<bool> shellReadingMode = shellChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(LibraryShellViewModel.IsReadingMode))
            .Select(_ => Shell.IsReadingMode)
            .StartWith(Shell.IsReadingMode);

        layoutShowSidebar.CombineLatest(shellReadingMode, (show, reading) => show && !reading)
            .BindOutput(this, v => ShowSidebar = v, _uiScheduler, null, true,
                Layout.ShowSidebar && !Shell.IsReadingMode);

        IObservable<bool> layoutInspector = layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.IsInspectorVisible))
            .Select(_ => Layout.IsInspectorVisible)
            .StartWith(Layout.IsInspectorVisible);

        layoutInspector.CombineLatest(shellReadingMode, (inspector, reading) => inspector && !reading)
            .BindOutput(this, v => IsInspectorVisible = v, _uiScheduler, null, true,
                Layout.IsInspectorVisible && !Shell.IsReadingMode);

        shellChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(LibraryShellViewModel.LibraryName))
            .Select(_ => string.IsNullOrWhiteSpace(Shell.LibraryName) ? "我的书库" : Shell.LibraryName)
            .BindOutput(this, v => LibraryTabTitle = v, _uiScheduler, null, true,
                string.IsNullOrWhiteSpace(Shell.LibraryName) ? "我的书库" : Shell.LibraryName);

        shellChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(LibraryShellViewModel.SelectedItem))
            .Select(_ =>
                BuildItemWorkspaceTabTitle("PDF 工作台",
                    Shell.SelectedItem?.Title ?? Shell.SelectedItem?.FileName ?? "PDF 阅读"))
            .BindOutput(this, v => PdfTabTitle = v, _uiScheduler, null, true,
                BuildItemWorkspaceTabTitle("PDF 工作台",
                    Shell.SelectedItem?.Title ?? Shell.SelectedItem?.FileName ?? "PDF 阅读"));

        IObservable<EventPattern<NotifyCollectionChangedEventArgs>> rootsChanged =
            Observable.FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => FileSearchRoots.CollectionChanged += h,
                h => FileSearchRoots.CollectionChanged -= h);

        rootsChanged.Select(_ => FileSearchRoots.Count > 0)
            .BindOutput(this, v => HasFileSearchRoots = v, _uiScheduler, null, true, FileSearchRoots.Count > 0);

        rootsChanged.Select(_ => FileSearchRoots.Count == 0)
            .BindOutput(this, v => NoFileSearchRoots = v, _uiScheduler, null, true, FileSearchRoots.Count == 0);

        IDisposable activeTabSub = layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.ActiveTab))
            .ObserveOn(_uiScheduler)
            .Subscribe(_ =>
            {
                if (Layout.IsLibraryActive)
                {
                    Shell.ExitReadingMode();
                }

                OnPropertyChanged(nameof(ActiveTab));
            }, exception => UnexpectedExceptions.Sink.Report(exception, "layout-active-tab"));
        Register(activeTabSub);

        IDisposable inspectorPaneSub = layoutChanges
            .Where(e => e.EventArgs.PropertyName is null or nameof(WorkspaceLayoutViewModel.ShowInspectorPane))
            .ObserveOn(_uiScheduler)
            .Subscribe(_ =>
            {
                OnPropertyChanged(nameof(ShowInspectorPane));
                Shell.RaisePageStateChanged();
            }, exception => UnexpectedExceptions.Sink.Report(exception, "layout-inspector-pane"));
        Register(inspectorPaneSub);

        OpenDatabaseCommand = new AsyncCommand(async () =>
        {
            if (HasDirtySettings)
            {
                ReportError("设置有未保存的更改，请先保存或放弃后再切换数据库。");
                return;
            }

            await _libraryLifecycleGate.WaitAsync();
            try
            {
                await BeginLibrarySwitchCoreAsync("正在切换运行数据库。");
                await RunWithStartupLoadingAsync(async () =>
                {
                    try
                    {
                        OwnedLibrarySession session = await OpenLibrarySessionAsync(RuntimeDatabasePath);
                        SetServices(session);
                        // Only a successfully opened path may become the remembered database; a failed
                        // open must never poison the next launch.
                        _lastOpenedDatabasePath = RuntimeDatabasePath;
                    }
                    catch (Exception exception) when (IsLibraryCompatibilityError(exception))
                    {
                        ReportError(FormatLibraryCompatibilityError(exception));
                        return;
                    }

                    HostServices services = _services!;

                    StartupLoadingStatus = "正在同步元数据查找设置…";
                    await RefreshSyncedMetadataLookupAsync(services);
                    if (_settingsViewModel is { } settings)
                    {
                        await settings.ReloadCleanSectionsAsync();
                    }

                    await RefreshQueryRewriteEnabledAsync(services);
                    SettingsSaveResult? pathSave = await PersistRuntimeDatabasePathIfEnabledAsync();
                    StartupLoadingStatus = "正在恢复 MinerU 凭据…";
                    await LoadPersistedMinerUTokenAsync();
                    StartupLoadingStatus = "正在刷新文件搜索路径…";
                    await RefreshSidebarPathsAsync();
                    Status = $"数据库已就绪：{RuntimeDatabasePath}";
                    if (pathSave is { IsSuccess: false })
                    {
                        // Keep the ready status at its original timing and report the remember-last save
                        // failure afterwards so it stays visible instead of being overwritten.
                        ReportError(pathSave.ErrorMessage ?? "无法保存运行数据库路径。");
                    }

                    if (_autoStartMcpServer)
                    {
                        StartupLoadingStatus = "正在启动 MCP 服务器…";
                        await StartMcpServerWithFallbackAsync();
                    }
                });
            }
            finally
            {
                _libraryLifecycleGate.Release();
            }
        }, () => !string.IsNullOrWhiteSpace(RuntimeDatabasePath));
        FirstRun = CreateFirstRunViewModel();

        Workspace.OpenOrActivate(WorkspaceTabKind.Library, "Library", "我的书库", "Database", false, () => Shell);

        CompleteFirstRunCommand = new AsyncCommand(CompleteFirstRunAsync);
        ShowLibraryCommand = new AsyncCommand(ShowLibraryAsync);
        ShowReadingCommand = new AsyncCommand(ShowReadingAsync, () => !IsRemoteSession ||
                                                                      (CanOpenDocument &&
                                                                       !string.IsNullOrWhiteSpace(Shell.SelectedItem
                                                                           ?.DocumentInstanceId)));
        RunToolbarSearchCommand = new AsyncCommand(RunToolbarSearchAsync, () => CanRunToolbarSearch() ||
            (_settings.Ui.ParseVirtualLinksInSearchBar &&
             PatchouliUriNavigationParser.ParseInput(ToolbarSearchQuery).HasProtocolPrefix));
        LoadToolbarSearchFiltersCommand = new AsyncCommand(
            () => IsRemoteSession ? Task.CompletedTask : SearchFilters.LoadOptionsAsync(), () => !IsRemoteSession);
        OpenSettingsCommand = new AsyncCommand(() => OpenSettingsAsync("appearance"));
        OpenSearchRewriteSettingsCommand = new AsyncCommand(OpenSearchRewriteSettingsAsync);
        OpenProcessingSettingsCommand = new AsyncCommand(() => OpenSettingsAsync("import"));
        OpenMcpSettingsCommand = new AsyncCommand(() => OpenSettingsAsync("mcp"));
        OpenExtensionManagerCommand = new AsyncCommand(OpenExtensionManagerAsync);
        SeedExtensionMenuEntries();
        OpenOcrQueueCommand = new AsyncCommand(OpenOcrQueueAsync);
        OpenAgentTabCommand = new AsyncCommand(OpenAgentTabAsync);
        OpenOtherLibraryCommand = new AsyncCommand(OpenOtherLibraryAsync);
        OpenRemoteLibraryCommand = new AsyncCommand(OpenRemoteLibraryDialogAsync);
        ToggleMcpServerCommand = new AsyncCommand(async () =>
        {
            if (McpServerRunning)
            {
                await StopMcpServerAsync();
            }
            else
            {
                await StartMcpServerAsync();
            }
        });
        ActivateSettingsTabCommand = new AsyncCommand(() => ActivateExistingTabAsync(WorkspaceTabKind.Settings));
        ActivateSearchTabCommand = new AsyncCommand(() => ActivateExistingTabAsync(WorkspaceTabKind.SearchResults));
        ActivateOcrQueueTabCommand = new AsyncCommand(() => ActivateExistingTabAsync(WorkspaceTabKind.OcrQueue));
        ActivateAboutTabCommand = new AsyncCommand(() => ActivateExistingTabAsync(WorkspaceTabKind.About));
        CheckSyncStateCommand = new AsyncCommand(OpenSyncCenterAsync);
        CopyCslBibliographyCommand = new AsyncCommand(CopyCslBibliographyAsync, () => Shell.SelectedItem is not null);
        ExportItemCommand = new AsyncCommand(ExportSelectedItemBibliographyAsync, () => Shell.SelectedItem is not null);
        ImportBiblatexBatchCommand = new AsyncCommand(ImportBiblatexBatchAsync, () => CanImportBiblatex);
        ExportBiblatexCommand = new AsyncCommand(ExportBiblatexAsync);
        CopyBiblatexCommand = new AsyncCommand(CopyBiblatexAsync);
        CreateItemMenuCommand = new AsyncCommand(OpenNewItemEditorAsync, () => CanWriteLibraryItems);
        OpenItemEditorCommand = new AsyncCommand(OpenItemEditorTabAsync, () => CanOpenItemEditor);
        EditSelectedItemCommand = new AsyncCommand(EditSelectedItemAsync, CanEditSelectedItem);
        DetectDuplicateItemsCommand =
            new AsyncCommand(() => Shell.DetectDuplicatesAsync(), () => HasOpenRuntimeDatabase || IsRemoteSession);
        RunSelectedItemOcrCommand = new AsyncCommand(RunSelectedItemOcrAsync, () => Shell.SelectedItem is not null);
        _startFullTranslationCommand = new AsyncCommand(
            () => IsRemoteSession ? RunRemoteFullTranslationAsync() : RunFullTranslationFromLibrarySelectionAsync(),
            () => CanTranslateLibraryDocuments,
            activityTracker: ActivityTracker);
        ClosePdfWorkspaceTabCommand = new AsyncCommand(() => CloseTabAsync(WorkspaceTabKind.PdfWorkspace),
            () => Layout.HasPdfWorkspaceTab);
        CloseSettingsTabCommand = new AsyncCommand(CloseSettingsTabAsync, () => Layout.HasSettingsTab);
        CloseSearchTabCommand = new AsyncCommand(() => CloseTabAsync(WorkspaceTabKind.SearchResults));
        CloseOcrQueueTabCommand = new AsyncCommand(() => CloseTabAsync(WorkspaceTabKind.OcrQueue));
        CloseItemEditorTabCommand = new AsyncCommand(() => CloseTabAsync(WorkspaceTabKind.ItemEditor),
            () => Layout.HasItemEditorTab);
        CloseAboutTabCommand = new AsyncCommand(() => CloseTabAsync(WorkspaceTabKind.About));
        RebuildSearchIndexCommand = new AsyncCommand(RebuildSearchIndexAsync, () => HasOpenRuntimeDatabase);
        RescanFileSearchRootsCommand = new AsyncCommand(() => RescanFileSearchRootsAsync("手动重新扫描完成。", true),
            () => HasOpenRuntimeDatabase);
        ToggleInspectorPaneCommand = new AsyncCommand(() =>
        {
            ShowInspectorPane = !ShowInspectorPane;
            return Task.CompletedTask;
        });
        ShowAboutCommand = new AsyncCommand(OpenAboutAsync);
        ShowChangelogCommand = new AsyncCommand(OpenChangelogAsync);
        CheckForUpdatesCommand = new AsyncCommand(() => UpdateFlow.CheckForUpdatesManualAsync());
        OpenCslStyleManagerCommand = new AsyncCommand(OpenCslStyleManagerAsync);

        IDisposable commandInvalidationSub = layoutChanges.ObserveOn(_uiScheduler).Subscribe(_ =>
        {
            ClosePdfWorkspaceTabCommand?.NotifyCanExecuteChanged();
            CloseSettingsTabCommand?.NotifyCanExecuteChanged();
            CloseItemEditorTabCommand?.NotifyCanExecuteChanged();
        }, exception => UnexpectedExceptions.Sink.Report(exception, "layout-command-invalidation"));
        Register(commandInvalidationSub);

        IDisposable shellCommandSub = shellChanges.ObserveOn(_uiScheduler).Subscribe(_ =>
        {
            EditSelectedItemCommand?.NotifyCanExecuteChanged();
            if (IsRemoteSession)
            {
                ShowReadingCommand?.NotifyCanExecuteChanged();
            }

            ExportItemCommand?.NotifyCanExecuteChanged();
            RunSelectedItemOcrCommand?.NotifyCanExecuteChanged();
            CopyCslBibliographyCommand?.NotifyCanExecuteChanged();
        }, exception => UnexpectedExceptions.Sink.Report(exception, "shell-command-invalidation"));
        Register(shellCommandSub);

        CheckSyncStateDescriptor = new UiCommandDescriptor("sync.open_center", "打开同步中心", CheckSyncStateCommand);
        PublishSnapshotDescriptor = new UiCommandDescriptor(
            "sync.publish",
            "发布到同步目录",
            new AsyncCommand(async () =>
            {
                await OpenSyncCenterAsync();
                await Snapshot.PublishCommand.ExecuteAsync();
            }));
        ExportSnapshotPackageDescriptor = new UiCommandDescriptor(
            "sync.export_package",
            "导出快照包…",
            new AsyncCommand(OpenSyncCenterAsync));
        ReceiveSnapshotDescriptor = new UiCommandDescriptor(
            "sync.receive_current",
            "检查同步根目录中的快照",
            new AsyncCommand(async () =>
            {
                await OpenSyncCenterAsync();
                await Snapshot.CheckCurrentCommand.ExecuteAsync();
            }));
        OpenSnapshotPackageDescriptor = new UiCommandDescriptor(
            "sync.open_package",
            "从快照包打开…",
            new AsyncCommand(OpenSyncCenterAsync));
        RefreshSyncDescriptors();
        CopyCslBibliographyDescriptor =
            new UiCommandDescriptor("csl.copy_bibliography", "复制 CSL 题录", CopyCslBibliographyCommand);
        ExportItemDescriptor = new UiCommandDescriptor("csl.export_item", "导出 CSL 题录", ExportItemCommand);
        ImportBiblatexBatchDescriptor =
            new UiCommandDescriptor("biblatex.import_batch", "从 BibLaTeX 批量导入…", ImportBiblatexBatchCommand);
        ExportBiblatexDescriptor =
            new UiCommandDescriptor("biblatex.export", "导出 BibLaTeX…", ExportBiblatexCommand);
        CopyBiblatexDescriptor =
            new UiCommandDescriptor("biblatex.copy", "复制 BibLaTeX", CopyBiblatexCommand);
    }

    public Task<bool> SaveDirtySettingsAsync()
    {
        return _settingsViewModel?.SaveAllDirtySectionsAsync() ?? Task.FromResult(true);
    }

    private T CreateWithActivityTracker<T>(Func<T> factory)
    {
        using IDisposable activityTracker = AsyncCommand.UseActivityTracker(_activityTracker);
        return factory();
    }

    private SettingsViewModel CreateSettingsViewModel()
    {
        SettingsViewModel settings = CreateWithActivityTracker(() => new SettingsViewModel(this));
        settings.OcrProviderSettings.LoadPersistedToken(Shell.MinerUToken);
        return settings;
    }

    private SearchEvidenceViewModel CreateSearchEvidenceViewModel()
    {
        SearchEvidenceViewModel search =
            CreateWithActivityTracker(() => new SearchEvidenceViewModel(this));
        Register(search);
        return search;
    }

    private SnapshotViewModel CreateSnapshotViewModel()
    {
        SnapshotViewModel snapshot =
            CreateWithActivityTracker(() => new SnapshotViewModel(UseCasesAsync, new SnapshotViewModel.DeviceOwner(
                () => ServicesAsync(), IsCurrentLibraryContext, IsCurrentSnapshotUseCases,
                () => LibraryGeneration, () => $"{AppOptions.Sync.DeviceName}（{AppOptions.Sync.DeviceId}）",
                ActivityTracker, ModalOperations,
                LogOperationAsync, RefreshSyncedMetadataLookupAsync,
                (conflict, executor) => ResolveConflictAsync(conflict, executor))));
        IObservable<EventPattern<PropertyChangedEventArgs>> snapshotChanges =
            Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                h => snapshot.PropertyChanged += h,
                h => snapshot.PropertyChanged -= h);
        IDisposable snapshotSub = snapshotChanges
            .ObserveOn(_uiScheduler)
            .Subscribe(e =>
            {
                if (e.EventArgs.PropertyName is null or
                    nameof(SnapshotViewModel.OperationStateText) or
                    nameof(SnapshotViewModel.OperationMessage))
                {
                    _settingsViewModel?.SyncSettings.NotifySnapshotStateChanged();
                }

                if (e.EventArgs.PropertyName is null or
                    nameof(SnapshotViewModel.OperationStateText) or
                    nameof(SnapshotViewModel.OperationState))
                {
                    RefreshSyncDescriptors();
                }
            }, exception => UnexpectedExceptions.Sink.Report(exception, "snapshot-property-changed"));
        Register(snapshotSub);
        return snapshot;
    }

    internal string GetSnapshotOperationStateText()
    {
        return _snapshot?.OperationStateText ?? "尚未打开同步中心";
    }

    internal string GetSnapshotOperationMessage()
    {
        return _snapshot?.OperationMessage ?? "同步中心尚未检查同步目录。";
    }

    public async Task<HostServices> ServicesAsync(bool startMcpServer = true)
    {
        if (IsRemoteSession)
        {
            throw new OperationCanceledException(
                "capability_unavailable: local Library services are unavailable in a remote session.");
        }

        if (Volatile.Read(ref _librarySwitchInProgress) != 0)
        {
            throw new OperationCanceledException("书库正在关闭或切换，不能开始新的操作。");
        }

        if (_services is { } current)
        {
            if (!ReferenceEquals(current, _services) || Volatile.Read(ref _librarySwitchInProgress) != 0)
            {
                throw new OperationCanceledException("资料库已关闭或切换。");
            }

            return current;
        }

        await RunStartupAsync(startMcpServer);
        HostServices opened = _services ?? throw new OperationCanceledException("资料库已关闭或切换。");
        if (!ReferenceEquals(opened, _services) || Volatile.Read(ref _librarySwitchInProgress) != 0)
        {
            throw new OperationCanceledException("资料库已关闭或切换。");
        }

        return opened;
    }

    public Task RunStartupAsync(bool startMcpServer)
    {
        lock (_startupGate)
        {
            if (_startupTask is { IsCompleted: false })
            {
                return _startupTask;
            }

            return _startupTask = RunStartupSerializedAsync(startMcpServer, false);
        }
    }

    /// <summary>
    /// The desktop window's first startup. Identical to <see cref="RunStartupAsync"/> except that a
    /// profile without a runtime database shows the first-run page immediately instead of creating
    /// and composing a database at the default path first; the first-run page opens the session at
    /// the location the user picks. <see cref="ServicesAsync"/> keeps its lazy-open behaviour.
    /// </summary>
    public Task RunInitialStartupAsync(bool startMcpServer)
    {
        lock (_startupGate)
        {
            if (_startupTask is { IsCompleted: false })
            {
                return _startupTask;
            }

            return _startupTask = RunStartupSerializedAsync(startMcpServer, true);
        }
    }

    private async Task RunStartupSerializedAsync(bool startMcpServer, bool deferSessionWithoutDatabase)
    {
        // Publish the shared task before callbacks can reenter initialization.
        await Task.Yield();
        await _libraryLifecycleGate.WaitAsync();
        try
        {
            if (_shutdownTask is not null)
            {
                throw new OperationCanceledException("应用正在关闭。");
            }

            if (_services is null)
            {
                await RunStartupCoreAsync(startMcpServer, deferSessionWithoutDatabase);
            }
        }
        finally
        {
            _libraryLifecycleGate.Release();
        }
    }

    private async Task RunStartupCoreAsync(bool startMcpServer, bool deferSessionWithoutDatabase)
    {
        string databasePath = RuntimeDatabasePath;
        bool hadDatabase = File.Exists(databasePath) && new FileInfo(databasePath).Length > 0;
        using IActivityScope startupActivity =
            _activityTracker.BeginScope("启动", HostActivityKind.Startup, "初始化运行环境");
        IsStartupLoadingVisible = true;
        StartupLoadingStatus = "正在启动…";
        try
        {
            // Issue #15: sweep installer downloads left in temp (kept via
            // "稍后安装" or after a successful install) older than the
            // retention window. Best-effort; never throws.
            await Task.Run(HostServices.DeviceUpdateFiles.CleanupStaleDownloads);
            if (_settingsStore.IsDirty)
            {
                SettingsSaveResult pendingSettings = await _settingsStore.SaveImmediatelyAsync();
                if (!pendingSettings.IsSuccess)
                {
                    ReportError(pendingSettings.ErrorMessage ?? "无法保存启动设置。");
                }
            }

            if (deferSessionWithoutDatabase && !hadDatabase)
            {
                // First-run fast path: nothing to compose yet. The first-run page decides where
                // the database lives and opens the session itself (OpenFirstRunDatabaseAsync).
                await ShowInlineFirstRunAsync();
                return;
            }

            OwnedLibrarySession session = await OpenLibrarySessionAsync(databasePath);
            SetServices(session);
            _lastOpenedDatabasePath = databasePath;
            HostServices services = _services!;
            StartupLoadingStatus = "正在同步元数据查找设置…";
            startupActivity.UpdateDetail(StartupLoadingStatus);
            await RefreshSyncedMetadataLookupAsync(services);
            StartupLoadingStatus = "正在恢复 MinerU 凭据…";
            startupActivity.UpdateDetail(StartupLoadingStatus);
            await LoadPersistedMinerUTokenAsync();
            StartupLoadingStatus = "正在加载查询重写设置…";
            startupActivity.UpdateDetail(StartupLoadingStatus);
            await RefreshQueryRewriteEnabledAsync(services);
            StartupLoadingStatus = "正在刷新文件搜索路径…";
            startupActivity.UpdateDetail(StartupLoadingStatus);
            await RefreshSidebarPathsAsync();
            if (startMcpServer && _autoStartMcpServer)
            {
                StartupLoadingStatus = "正在启动 MCP 服务器…";
                startupActivity.UpdateDetail(StartupLoadingStatus);
                await StartMcpServerWithFallbackAsync();
            }

            StartupLoadingStatus = "正在加载资料库内容…";
            startupActivity.UpdateDetail(StartupLoadingStatus);
            Result<LibraryMetadata> library = await Task.Run(() => services.Library.GetCurrentLibraryAsync());
            if (library.IsFailure)
            {
                // A lazy open while the deferred first-run page is already showing must not
                // replace that page's view model (and the user's in-progress input).
                if (!IsFirstRunVisible)
                {
                    await ShowInlineFirstRunAsync();
                }

                if (hadDatabase && _importOrchestrator is not null)
                {
                    FirstRun.Resume(_importOrchestrator, null);
                }
            }
            else
            {
                ExistingDatabaseSetup setup =
                    await Task.Run(() => HostServices.InspectDeviceFirstRunDatabaseAsync(databasePath));
                if (setup.CurrentStep == FirstRunStep.Complete && string.IsNullOrWhiteSpace(Shell.MinerUToken))
                {
                    setup = setup with
                    {
                        CurrentStep = FirstRunStep.MinerUConfig, IsComplete = false,
                        ProgressText = "请完成 MinerU API token 配置。"
                    };
                }

                if (!setup.IsComplete && _importOrchestrator is not null)
                {
                    await ShowInlineFirstRunAsync();
                    FirstRun.Resume(_importOrchestrator, setup);
                }
                else
                {
                    await Shell.RefreshAsync();
                }
            }

            // Issue #15: fire-and-forget automatic update check — never blocks
            // startup and never throws; stays silent unless an update is found.
            UpdateFlow.StartAutomaticCheckOnStartup();
        }
        catch (Exception exception) when (IsLibraryCompatibilityError(exception))
        {
            ReportError(FormatLibraryCompatibilityError(exception));
        }
        finally
        {
            IsStartupLoadingVisible = false;
        }
    }

    private static bool IsLibraryCompatibilityError(Exception exception)
    {
        return exception is LibraryRequiresNewerHostException or UnsupportedLibrarySchemaException
            or InvalidDataException;
    }

    private static string FormatLibraryCompatibilityError(Exception exception)
    {
        return exception switch
        {
            LibraryRequiresNewerHostException newer when newer.FoundSchemaEpoch > newer.SupportedSchemaEpoch =>
                $"无法打开资料库：书库 schema epoch（{newer.FoundSchemaEpoch}）高于当前支持的 {newer.SupportedSchemaEpoch}。请升级应用（当前 {newer.CurrentHostVersion}）。",
            LibraryRequiresNewerHostException newer =>
                $"无法打开资料库：需要更新的 Patchouli（最低 {newer.RequiredHostVersion}，当前 {newer.CurrentHostVersion}）。请升级应用。",
            UnsupportedLibrarySchemaException =>
                "无法打开资料库：书库版本过旧。请新建资料库并重新导入源文档。",
            _ => "无法打开资料库：结构无法识别或已损坏。请检查文件或从备份恢复。"
        };
    }

    /// <summary>
    /// Opens a Host-owned Library session through the Core composition seam. The Host
    /// implementation owns the runtime-host lease, the version gate and the per-Library
    /// host components; a failed open releases everything it acquired.
    /// </summary>
    private async Task<OwnedLibrarySession> OpenLibrarySessionAsync(string databasePath)
    {
        LibrarySessionOpenRequest request = new(
            databasePath,
            _enforceRuntimeHostOwnership
                ? LibrarySessionOwnership.Desktop
                : LibrarySessionOwnership.None,
            _settings,
            SettingsFilePath,
            HostServices.AdaptDeviceMigrationProgress(new Progress<DeviceMigrationProgress>(migration =>
                StartupLoadingStatus =
                    $"正在应用数据库迁移 ({migration.Ordinal}/{migration.Total})：{migration.Name}")),
            new Progress<object>(update =>
            {
                if (update is StartupStage stage)
                {
                    StartupLoadingStatus = DescribeStartupStage(stage);
                }
            }),
            ReportUnexpectedException,
            _activityTracker,
            Logger,
            _ocrComposition,
            _hostAppPaths,
            _hostInfrastructure,
            _ => new DesktopCitationBridge(this),
            new DialogImportConflictPrompt(this),
            new DialogBiblatexImportPrompt(this),
            true, DeviceCitationBridge: new DesktopCitationBridge(this));
        _deviceRuntime ??= LibrarySessionRuntime.CreateDeviceRuntime(request);
        request = request with { DeviceRuntime = _deviceRuntime };
        // Issue #46: the open acquires the lease and composes services; keep the UI
        // thread unblocked while the loading page is shown.
        return await Task.Run(() => _openLibrarySession(request, CancellationToken.None));
    }

    // Tests may substitute the session opener without changing the public constructor
    // surface; production always goes through the Host-registered Core runtime seam.
    private static Func<LibrarySessionOpenRequest, CancellationToken, Task<OwnedLibrarySession>>
        _openLibrarySession = OpenViaRuntime;

    internal static Func<LibrarySessionOpenRequest, CancellationToken, Task<OwnedLibrarySession>>
        OpenLibrarySessionOverride
    {
        get => _openLibrarySession;
        set => _openLibrarySession = value ?? OpenViaRuntime;
    }

    private static async Task<OwnedLibrarySession> OpenViaRuntime(
        LibrarySessionOpenRequest request, CancellationToken cancellationToken)
    {
        // The Core seam is object-typed (Core cannot name Host types); the Host
        // implementation already produced this closed interface instance.
        return (OwnedLibrarySession)await LibrarySessionRuntime.Open(request, cancellationToken)
            .ConfigureAwait(false);
    }

    private static string DescribeStartupStage(StartupStage stage)
    {
        return stage switch
        {
            StartupStage.ValidatingPaths => "正在校验并准备存储路径…",
            StartupStage.ComposingServices => "正在初始化服务组件…",
            StartupStage.ApplyingMigrations => "正在检查数据库迁移…",
            StartupStage.PreparingSearchCache => "正在准备全文搜索缓存…",
            StartupStage.AdoptingRootBindings => "正在对账文件搜索根目录绑定…",
            StartupStage.ReconcilingOcrRuns => "正在对账中断的 OCR 任务…",
            StartupStage.StartingOcrQueue => "正在启动 OCR 处理队列…",
            StartupStage.ApplyingSyncedSettings => "正在应用同步的元数据设置…",
            _ => "正在启动…"
        };
    }

    private async Task RunWithStartupLoadingAsync(Func<Task> action)
    {
        IsStartupLoadingVisible = true;
        StartupLoadingStatus = "正在切换数据库…";
        try
        {
            await action();
        }
        finally
        {
            IsStartupLoadingVisible = false;
        }
    }

    private void SetServices(OwnedLibrarySession session)
    {
        HostServices services = session.Services;
        if (ReferenceEquals(_services, services))
        {
            StartCurrentSessionChanges().Observe("session-changes", "subscribe");
            return;
        }

        DetachLibraryChangeNotifications();
        _session = session;
        _services = services;
        StartCurrentSessionChanges().Observe("session-changes", "subscribe");
        AttachHostServices(session, services);
        // Manual Raise: HasOpenRuntimeDatabase derives from private HostServices field _services (not an ObservableObject).
        Raise(nameof(HasOpenRuntimeDatabase));
        _remoteLibrary?.Sharing.RefreshStatus();
        StartConfiguredCatalogPeerAsync().Observe("catalog-peer", "start-configured-sharing");
        DetectDuplicateItemsCommand?.NotifyCanExecuteChanged();
        RebuildSearchIndexCommand?.NotifyCanExecuteChanged();
        RescanFileSearchRootsCommand?.NotifyCanExecuteChanged();
    }

    private async Task StartConfiguredCatalogPeerAsync()
    {
        await _libraryLifecycleGate.WaitAsync();
        try
        {
            if (_shutdownTask is null && HasOpenRuntimeDatabase && !IsRemoteSession && !IsFirstRunVisible &&
                ReadRemotePeerSettings(_settings)["Enabled"]?.GetValue<bool>() == true)
            {
                await RemoteLibrary.Sharing.StartConfiguredSharingAsync();
            }
        }
        finally
        {
            _libraryLifecycleGate.Release();
        }
    }

    /// <summary>
    /// Attaches Library services and watcher subscriptions, plus the device-owned listener
    /// status surfaces exposed by the session. A switch replaces only Library resources.
    /// </summary>
    private void AttachHostServices(OwnedLibrarySession session, HostServices services)
    {
        OcrManagedFileDialogs.EnsureAttached(this, services);
        PluginManagedFileDialogs.EnsureAttached(this, services);
        services.ObserveSettingsStore(_settingsStore);
        AttachDeviceListeners(session.McpHost, session.CitationInteropHost);

        if (session.FileSearchRootWatcher is not { } fileSearchRootWatcher)
        {
            throw new InvalidOperationException("The Library session did not create a file-search-root watcher.");
        }

        _fileSearchRootWatcher = fileSearchRootWatcher;
        CompositeDisposable watcherSubs = new();
        watcherSubs.Add(Observable.FromEventPattern<FileSearchRootRescanCompleted>(
                h => fileSearchRootWatcher.RescanCompleted += h,
                h => fileSearchRootWatcher.RescanCompleted -= h)
            .Where(e => !CaptureFileSearchRootRescanCompleted(e.Sender, e.EventArgs))
            .ObserveOn(_uiScheduler)
            .Subscribe(e => OnFileSearchRootRescanCompleted(e.Sender, e.EventArgs)));
        watcherSubs.Add(Observable.FromEventPattern<FileSearchRootRescanFailed>(
                h => fileSearchRootWatcher.RescanFailed += h,
                h => fileSearchRootWatcher.RescanFailed -= h)
            .Where(e => !CaptureFileSearchRootRescanFailed(e.Sender, e.EventArgs))
            .ObserveOn(_uiScheduler)
            .Subscribe(e => OnFileSearchRootRescanFailed(e.Sender, e.EventArgs)));
        watcherSubs.Add(Observable.FromEventPattern<SearchRootAvailabilityChanged>(
                h => fileSearchRootWatcher.SearchRootAvailabilityChanged += h,
                h => fileSearchRootWatcher.SearchRootAvailabilityChanged -= h)
            .ObserveOn(_uiScheduler)
            .Subscribe(e => OnSearchRootAvailabilityChanged(e.Sender, e.EventArgs)));
        _watcherSubscriptions.Disposable = watcherSubs;

        _importOrchestrator = session.ImportOrchestrator;
    }

    /// <summary>
    /// Detaches the UI from the per-Library host components (subscriptions and field
    /// references). The components themselves are stopped and disposed by the owning
    /// session's <see cref="IAsyncDisposable.DisposeAsync"/>; see <see cref="DisposeLibrarySessionAsync"/>.
    /// </summary>
    private void AttachDeviceListeners(McpServerHost mcpHost, CitationInteropHost citationInteropHost)
    {
        if (!ReferenceEquals(_mcpHost, mcpHost))
        {
            _mcpHost = mcpHost;
            CompositeDisposable subscriptions = new();
            subscriptions.Add(Observable.FromEventPattern<McpServerHostStatusChangedEventArgs>(
                    h => mcpHost.StatusChanged += h, h => mcpHost.StatusChanged -= h)
                .ObserveOn(_uiScheduler).Subscribe(e => OnMcpHostStatusChanged(e.Sender, e.EventArgs)));
            subscriptions.Add(Observable.FromEventPattern<EventHandler, EventArgs>(
                    h => mcpHost.ConnectionCountsChanged += h, h => mcpHost.ConnectionCountsChanged -= h)
                .ObserveOn(_uiScheduler).Subscribe(e => OnMcpHostConnectionCountsChanged(e.Sender, e.EventArgs)));
            _mcpSubscriptions.Disposable = subscriptions;
        }

        if (!ReferenceEquals(_citationInteropHost, citationInteropHost))
        {
            _citationInteropHost = citationInteropHost;
            _citationInteropSubscriptions.Disposable = Observable.FromEventPattern<EventHandler, EventArgs>(
                    h => citationInteropHost.StatusChanged += h, h => citationInteropHost.StatusChanged -= h)
                .ObserveOn(_uiScheduler).Subscribe(_ => OnCitationInteropHostStatusChanged(citationInteropHost));
            citationInteropHost.StartAsync(_settingsStore.Current.CitationInterop)
                .Observe("host-services", "start-citation-interop");
        }
    }

    private void DetachHostServices()
    {
        // Device listener references and status subscriptions survive the no-Library window.
        _watcherSubscriptions.Disposable = null;
        _fileSearchRootWatcher = null;
        _importOrchestrator = null;
    }

    /// <summary>
    /// Disposes the current Library session (MCP stop, watcher stop, revision monitor,
    /// services shutdown, component disposal, lease release). Disposal is idempotent in
    /// the session, so partial teardown paths can call this safely.
    /// </summary>
    private Task DisposeLibrarySessionAsync()
    {
        return DisposeLibrarySessionAsync(false);
    }

    private async Task DisposeLibrarySessionAsync(bool preserveManualDrafts)
    {
        OwnedLibrarySession? session = _session;
        ILibrarySessionHandle? remote = _remoteSession;
        _session = null;
        _remoteSession = null;
        if (remote is not null)
        {
            PropertyChanged -= OnRemoteToolbarQueryChanged;
        }

        _remoteLibrary?.Detach();
        NotifyRemoteContextChanged(remote is not null);
        if (session is not null)
        {
            if (preserveManualDrafts)
            {
                await session.ShutdownPreservingManualDraftsAsync();
            }
            else
            {
                await session.DisposeAsync();
            }
        }

        if (remote is not null)
        {
            await remote.DisposeAsync();
        }
    }

    private void NotifyRemoteContextChanged(bool invalidateRemoteCommands)
    {
        Raise(nameof(IsRemoteSession));
        Shell.NotifyRemoteContextChanged();
        CreateItemMenuCommand.NotifyCanExecuteChanged();
        ImportBiblatexBatchCommand.NotifyCanExecuteChanged();
        DetectDuplicateItemsCommand.NotifyCanExecuteChanged();
        StartFullTranslationCommand.NotifyCanExecuteChanged();
        if (!invalidateRemoteCommands)
        {
            return;
        }

        OpenItemEditorCommand.NotifyCanExecuteChanged();
        EditSelectedItemCommand.NotifyCanExecuteChanged();
        ShowReadingCommand.NotifyCanExecuteChanged();
        RunToolbarSearchCommand.NotifyCanExecuteChanged();
        LoadToolbarSearchFiltersCommand.NotifyCanExecuteChanged();
        SelectToolbarSearchModeCommand.NotifyCanExecuteChanged();
    }

    private void OnRemoteToolbarQueryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ToolbarSearchQuery) && !CanRunToolbarSearch())
        {
            RunToolbarSearchCommand.NotifyCanExecuteChanged();
        }
    }

    internal async Task<LibraryImportOrchestrator> ImportOrchestratorAsync()
    {
        await ServicesAsync();
        return _importOrchestrator ??
               throw new InvalidOperationException("The import orchestrator is not available.");
    }

    /// <summary>
    /// The current session's typed use cases (ADR 0058). The lazy-open semantics match
    /// <see cref="ServicesAsync"/>: the Library is opened first, then the session's contract is
    /// returned; migrated surfaces await it directly and never wrap it in another offload.
    /// </summary>
    internal async Task<ILibraryUseCases> UseCasesAsync()
    {
        if (Volatile.Read(ref _librarySwitchInProgress) != 0)
        {
            throw new OperationCanceledException();
        }

        if (_remoteSession is { } remote)
        {
            return remote.UseCases;
        }

        await ServicesAsync();
        return (_session as ILibraryUseCaseSource)?.UseCases
               ?? throw new InvalidOperationException("The Library session does not expose use cases.");
    }

    private Task StartCurrentSessionChanges()
    {
        ILibraryUseCases? useCases = _remoteSession?.UseCases ?? (_session as ILibraryUseCaseSource)?.UseCases;
        return useCases is null ? Task.CompletedTask : EnsureSessionChangeNotifications(useCases);
    }

    /// <summary>Only Catalog page readers need the register/snapshot baseline; service acquisition does not.</summary>
    internal Task AwaitLibraryChangeBaselineAsync(CancellationToken cancellationToken = default)
    {
        return StartCurrentSessionChanges().WaitAsync(cancellationToken);
    }

    private async Task RefreshAfterLibraryChangeAsync(
        ILibraryUseCases useCases,
        LibraryChangeSet changeSet,
        CancellationToken cancellationToken)
    {
        int gen = LibraryGeneration;
        cancellationToken.ThrowIfCancellationRequested();
        if (_services is null || !ReferenceEquals(useCases, _observedChangeUseCases) || gen != LibraryGeneration)
        {
            return;
        }

        if (changeSet.ItemIds.Count > 0)
        {
            await RefreshOpenItemEditorsAsync(changeSet.ItemIds, changeSet.NewRevision);
            if (_searchEvidenceViewModel is { } search && _services is { } services)
            {
                await search.ReconcileHitsAsync(services, changeSet.ItemIds, cancellationToken);
            }
        }

        if (gen != LibraryGeneration)
        {
            return;
        }

        if (changeSet.StyleIds.Count > 0)
        {
            if (_settingsViewModel is { } settings)
            {
                await settings.CslStyleManager.RefreshIfLoadedAsync();
            }

            await RefreshCslPreviewsAsync();
        }

        if (gen != LibraryGeneration)
        {
            return;
        }

        if (changeSet.CollectionIds.Count > 0)
        {
            // Collection catalog changes reach the search filter panel and editors through
            // the same committed change-set flow: options/catalogs reload in place while staged
            // editor selections are preserved.
            if (_searchFilters is { } filters)
            {
                await filters.ReloadOptionsAsync();
            }

            foreach (ItemEditorViewModel editor in OpenTabs.Select(tab => tab.Content)
                         .OfType<ItemEditorViewModel>())
            {
                await editor.RefreshCollectionCatalogAsync();
            }
        }
    }

    public void StartMcpServerInBackground()
    {
        if (!_autoStartMcpServer)
        {
            return;
        }

        StartMcpServerInBackgroundAsync().Observe("application-initialization", "start-mcp-server");
    }

    private async Task StartMcpServerInBackgroundAsync()
    {
        HostServices services = await ServicesAsync(false);
        await _libraryLifecycleGate.WaitAsync();
        try
        {
            if (ReferenceEquals(_services, services) && _shutdownTask is null)
            {
                await StartMcpServerWithFallbackAsync();
            }
        }
        finally
        {
            _libraryLifecycleGate.Release();
        }
    }

    public async Task RefreshSyncedMetadataLookupAsync()
    {
        await RefreshSyncedMetadataLookupAsync(await ServicesAsync());
    }

    private async Task RefreshSyncedMetadataLookupAsync(HostServices services)
    {
        int generation = LibraryGeneration;
        Result<LibraryMetadata> library = await Task.Run(() => services.Library.GetCurrentLibraryAsync());
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (library.IsFailure ||
            !_settings.Sync.IsSettingEnabled(LibrarySettingKeys.MetadataLookup, library.Value.LibraryId))
        {
            return;
        }

        Result<MetadataLookupAppSettings?> synced = await Task.Run(() => services.GetSyncedMetadataLookupAsync());
        if (!IsCurrentLibraryContext(services, generation) || synced.IsFailure || synced.Value is null)
        {
            return;
        }

        _metadataLookupOverlay = new DeviceMetadataLookupOverlay(library.Value.LibraryId, generation, synced.Value);
        services.UpdateMetadataLookupPreferences(synced.Value);
        _settingsViewModel?.MetadataLookupSettings.ReloadFromEffectiveSettingsIfClean(synced.Value);
    }

    /// <summary>Loads the per-library 搜索重写 switch without persisting it back to the service.</summary>
    public async Task RefreshQueryRewriteEnabledAsync()
    {
        if (_services is null)
        {
            return;
        }

        await RefreshQueryRewriteEnabledAsync(_services);
    }

    private async Task RefreshQueryRewriteEnabledAsync(HostServices services)
    {
        int generation = LibraryGeneration;
        Result<SearchProfileSettings> settings = await Task.Run(() => services.SearchProfiles.GetSearchSettingsAsync());
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (settings.IsFailure)
        {
            ApplyQueryRewriteEnabled(false);
            return;
        }

        _queryRewriteEnabledPersisted = settings.Value.RewriteEnabled;
        ApplyQueryRewriteEnabled(settings.Value.RewriteEnabled);
    }

    internal async Task SetQueryRewriteEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ApplyQueryRewriteEnabled(enabled);
        await PersistQueryRewriteEnabledAsync(enabled, cancellationToken);
    }

    private async Task PersistQueryRewriteEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        int gen = LibraryGeneration;
        cancellationToken.ThrowIfCancellationRequested();
        HostServices? services = _services;
        if (services is null)
        {
            return;
        }

        // The setter already reflects the user's latest choice. Reapplying a queued older
        // request here would overwrite newer input before Switch cancels that request.
        Result saved = await Task.Run(() => services.SearchProfiles.SetRewriteEnabledAsync(enabled, cancellationToken),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (gen != LibraryGeneration)
        {
            return;
        }

        if (saved.IsFailure)
        {
            ApplyQueryRewriteEnabled(_queryRewriteEnabledPersisted);
            ReportError($"查询重写设置保存失败：{saved.ErrorCode} {saved.ErrorMessage}");
            return;
        }

        _queryRewriteEnabledPersisted = enabled;
        Report(enabled ? "已启用查询重写。" : "已停用查询重写。");
    }

    private void ApplyQueryRewriteEnabled(bool enabled)
    {
        if (QueryRewriteEnabled == enabled)
        {
            return;
        }

        bool previousSuppression = _suppressQueryRewritePersist.Value;
        _suppressQueryRewritePersist.Value = true;
        try
        {
            QueryRewriteEnabled = enabled;
        }
        finally
        {
            _suppressQueryRewritePersist.Value = previousSuppression;
        }
    }

    public async Task<Result<ConflictResolutionResult>> ResolveConflictAsync(
        ConflictDescriptor conflict,
        IConflictActionExecutor? executor = null,
        CancellationToken cancellationToken = default)
    {
        HostServices services = await ServicesAsync();
        ConflictResolutionCoordinator coordinator = new(Dialogs, services.ConflictActions);
        return await coordinator.ResolveAsync(conflict, executor, cancellationToken);
    }

    public async Task RefreshSidebarPathsAsync()
    {
        FileSearchRoots.Clear();

        try
        {
            HostServices services = await ServicesAsync();
            int generation = LibraryGeneration;
            (Result<IReadOnlyList<FileSearchRoot>> roots, (FileSearchRoot Root, int Count)[] entries) =
                await Task.Run(async () =>
                {
                    Result<IReadOnlyList<FileSearchRoot>> loadedRoots =
                        await services.FileResolution.ListSearchRootsAsync();
                    if (loadedRoots.IsFailure)
                    {
                        return (loadedRoots, Array.Empty<(FileSearchRoot Root, int Count)>());
                    }

                    Result<IReadOnlyList<string>> paths = await services.Files.ListOriginalPathsAsync();
                    if (paths.IsFailure)
                    {
                        throw new InvalidOperationException(paths.ErrorMessage);
                    }

                    return (loadedRoots, loadedRoots.Value.Select(root =>
                        (root, paths.Value.Count(path => IsPathUnderRoot(path, root.RootPath)))).ToArray());
                });
            if (!IsCurrentLibraryContext(services, generation))
            {
                return;
            }

            if (roots.IsSuccess)
            {
                foreach ((FileSearchRoot root, int fileCount) in entries)
                {
                    FileSearchRoots.Add(new SidebarFileSearchRootViewModel(
                        root.RootPath,
                        root.IsAvailable,
                        root.UpdatedAt,
                        fileCount));
                }

                RefreshFileSearchRootWatchers(roots.Value);
            }
        }
        catch
        {
            FileSearchRoots.Clear();
        }

        // FileSearchRoots mutations are notified via ObservableCollection.CollectionChanged (wired to HasFileSearchRoots/NoFileSearchRoots via Rx).
        // DefaultSyncRootPath is not changed here; Shell page state is refreshed below.
        Shell.RaisePageStateChanged();
    }

    public async Task<Result<FileSearchRootRescanSummary>> RescanFileSearchRootsAsync(
        string completionMessage = "文件重新扫描完成。",
        bool showBlockingDialog = false,
        CancellationToken cancellationToken = default,
        Action<int?, int?, string, string?>? progress = null,
        string trigger = FileSearchRootWatcherService.ManualTrigger)
    {
        HostServices services = await ServicesAsync();
        int libraryGeneration = LibraryGeneration;
        FileSearchRootWatcherService watcher = _fileSearchRootWatcher ??
                                               throw new InvalidOperationException("文件搜索根监视服务不可用。");
        // The service raises its completion events synchronously on the rescan thread before
        // returning. Capture them for this call so the UI follow-up is awaited by the caller
        // (manual rescans); watcher-triggered rescans with no direct caller are marshaled to the
        // UI thread by the event handlers instead.
        RescanCompletionCapture capture = new();
        RescanCompletionCapture? previousCapture = _activeRescanCapture.Value;
        _activeRescanCapture.Value = capture;
        try
        {
            Result<FileSearchRootRescanSummary> result;
            if (showBlockingDialog)
            {
                result = await ModalOperations.RunAsync(
                    new ModalOperationOptions(
                        "文件重新扫描",
                        "正在扫描文件搜索根并导入新发现的 PDF。",
                        true),
                    context => watcher.RescanFileSearchRootsAsync(
                        completionMessage,
                        context.CancellationToken,
                        context.Report,
                        trigger),
                    cancellationToken);
            }
            else
            {
                Progress<(int? Current, int? Total, string Label, string? Detail)> reports = new(update =>
                    progress?.Invoke(update.Current, update.Total, update.Label, update.Detail));
                result = await Task.Run(() => watcher.RescanFileSearchRootsAsync(completionMessage, cancellationToken,
                    (current, total, label, detail) => ((IProgress<(int?, int?, string, string?)>)reports)
                        .Report((current, total, label, detail)), trigger), cancellationToken);
            }

            // Follow-up creates watchers and background work; those must not inherit this
            // completed manual scan's capture through their execution context.
            _activeRescanCapture.Value = previousCapture;
            if (!IsCurrentLibraryContext(services, libraryGeneration) ||
                !ReferenceEquals(watcher, _fileSearchRootWatcher))
            {
                return result;
            }

            if (capture.Failed is { } failed)
            {
                ReportError(failed.Message);
            }
            else if (capture.Completed is { } completed)
            {
                await ApplyFileSearchRootRescanResultAsync(completed);
            }

            return result;
        }
        catch (OperationCanceledException exception) when (
            cancellationToken.IsCancellationRequested || exception.CancellationToken.IsCancellationRequested)
        {
            Report("文件重新扫描已取消。");
            throw;
        }
        finally
        {
            if (ReferenceEquals(_activeRescanCapture.Value, capture))
            {
                _activeRescanCapture.Value = previousCapture;
            }
        }
    }

    private sealed class RescanCompletionCapture
    {
        public FileSearchRootRescanCompleted? Completed { get; set; }
        public FileSearchRootRescanFailed? Failed { get; set; }
    }

    private bool CaptureFileSearchRootRescanCompleted(object? sender, FileSearchRootRescanCompleted completed)
    {
        if (ReferenceEquals(sender, _fileSearchRootWatcher) && _activeRescanCapture.Value is { } capture)
        {
            capture.Completed = completed;
            return true;
        }

        return false;
    }

    private void OnFileSearchRootRescanCompleted(object? sender, FileSearchRootRescanCompleted completed)
    {
        if (!ReferenceEquals(sender, _fileSearchRootWatcher))
        {
            return;
        }

        ApplyFileSearchRootRescanResultAsync(completed)
            .Observe("file-search-root-rescan", "completed");
    }

    private async Task ApplyFileSearchRootRescanResultAsync(FileSearchRootRescanCompleted completed)
    {
        int gen = LibraryGeneration;
        await RefreshSidebarPathsAsync();
        if (LibraryGeneration != gen)
        {
            return;
        }

        await Shell.RefreshItemsAsync();
        if (LibraryGeneration != gen)
        {
            return;
        }

        if (completed.Summary.HasWarnings)
        {
            ReportError(completed.Message);
        }
        else
        {
            Report(completed.Message);
        }
    }

    private bool CaptureFileSearchRootRescanFailed(object? sender, FileSearchRootRescanFailed failed)
    {
        if (ReferenceEquals(sender, _fileSearchRootWatcher) && _activeRescanCapture.Value is { } capture)
        {
            capture.Failed = failed;
            return true;
        }

        return false;
    }

    private void OnFileSearchRootRescanFailed(object? sender, FileSearchRootRescanFailed failed)
    {
        if (!ReferenceEquals(sender, _fileSearchRootWatcher))
        {
            return;
        }

        ReportError(failed.Message);
    }

    private void OnSearchRootAvailabilityChanged(object? sender, SearchRootAvailabilityChanged change)
    {
        if (!ReferenceEquals(sender, _fileSearchRootWatcher))
        {
            return;
        }

        for (int index = 0; index < FileSearchRoots.Count; index++)
        {
            if (!string.Equals(FileSearchRoots[index].RootPath, change.RootPath,
                    StringComparison.OrdinalIgnoreCase) ||
                FileSearchRoots[index].IsAvailable == change.IsAvailable)
            {
                continue;
            }

            FileSearchRoots[index] = FileSearchRoots[index] with { IsAvailable = change.IsAvailable };
        }
    }

    private async Task RebuildSearchIndexAsync()
    {
        HostServices services = await ServicesAsync();
        int libraryGeneration = LibraryGeneration;
        try
        {
            await ModalOperations.RunAsync(
                new ModalOperationOptions(
                    "重建搜索索引",
                    "正在重建本地 FTS 搜索索引。",
                    true),
                async context =>
                {
                    Result<BlockingOperation> started = await services.BlockingOperations.StartAsync(
                        BlockingOperationTypes.SearchIndexRebuild,
                        BlockingOperationScopeTypes.SearchIndex,
                        "library",
                        true,
                        "正在重建本地 FTS 搜索索引。",
                        cancellationToken: context.CancellationToken);
                    BlockingOperationId? operationId =
                        started.IsSuccess ? started.Value.OperationId : (BlockingOperationId?)null;
                    try
                    {
                        SearchIndexRebuildPhase? loggedPhase = null;
                        Result result = await services.SearchIndex.RebuildFtsForLibraryAsync(
                            context.CancellationToken,
                            update =>
                            {
                                string label = DescribeSearchIndexProgress(update);
                                string? detail = loggedPhase == update.Phase ? null : label;
                                loggedPhase = update.Phase;
                                context.Report(update.ProcessedUnits, update.TotalUnits, label, detail);
                            });
                        if (result.IsFailure)
                        {
                            if (operationId is not null)
                            {
                                await services.BlockingOperations.FailAsync(operationId.Value, result.ErrorCode!,
                                    result.ErrorMessage!, cancellationToken: CancellationToken.None);
                            }

                            throw new InvalidOperationException(result.ErrorMessage);
                        }

                        if (operationId is not null)
                        {
                            await services.BlockingOperations.CompleteAsync(operationId.Value, "本地 FTS 搜索索引已重建。",
                                cancellationToken: CancellationToken.None);
                        }

                        return true;
                    }
                    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                    {
                        if (operationId is not null)
                        {
                            await services.BlockingOperations.CancelAsync(operationId.Value, "搜索索引重建已取消。",
                                cancellationToken: CancellationToken.None);
                        }

                        throw;
                    }
                });
            if (IsCurrentLibraryContext(services, libraryGeneration))
            {
                Report("本地 FTS 搜索索引已重建。");
            }
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            Report("搜索索引重建已取消。");
        }
    }

    private static string DescribeSearchIndexProgress(SearchIndexRebuildProgress update)
    {
        return update.Phase switch
        {
            SearchIndexRebuildPhase.Preparing => "正在准备 FTS 索引缓存...",
            SearchIndexRebuildPhase.ClearingCache => "正在清空旧 FTS 索引...",
            SearchIndexRebuildPhase.CountingUnits => "正在统计待重建的搜索单元...",
            SearchIndexRebuildPhase.WritingEntries => update.TotalUnits > 0
                ? $"正在写入 FTS 索引（{update.ProcessedUnits ?? 0}/{update.TotalUnits}）..."
                : "没有需要写入的搜索单元。",
            SearchIndexRebuildPhase.Committing => "正在提交 FTS 索引事务...",
            SearchIndexRebuildPhase.UpdatingStatus => "正在更新书库索引状态...",
            SearchIndexRebuildPhase.Completed => "本地 FTS 搜索索引已重建。",
            _ => "正在重建本地 FTS 搜索索引。"
        };
    }

    private void RefreshFileSearchRootWatchers(IReadOnlyList<FileSearchRoot> roots)
    {
        _fileSearchRootWatcher?.RefreshWatchers(roots);
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
    }

    public Task ShutdownAsync()
    {
        lock (_shutdownGate)
        {
            return _shutdownTask ??= ShutdownCoreAsync();
        }
    }

    private async Task ShutdownCoreAsync()
    {
        await _libraryLifecycleGate.WaitAsync();
        try
        {
            await ShutdownLibraryCoreAsync();
        }
        finally
        {
            _libraryLifecycleGate.Release();
        }
    }

    /// <summary>Upper bound for one application-shutdown step; a hung step is reported and skipped.</summary>
    private static readonly TimeSpan ShutdownStepTimeout = TimeSpan.FromSeconds(15);

    private async Task ShutdownLibraryCoreAsync()
    {
        Interlocked.Exchange(ref _librarySwitchInProgress, 1);
        // Every step is failure- and hang-isolated: one failing or stuck component must not
        // skip the remaining teardown, and above all must not skip the final settings flush.
        await RunShutdownStepAsync("close-plugin-windows", () =>
        {
            CloseAllPluginViewWindows();
            return Task.CompletedTask;
        });
        await RunShutdownStepAsync("drain-item-purge", () => Shell.CancelAndDrainItemPurgeAsync());
        foreach (PdfWorkspaceViewModel pdf in Layout.Tabs.Select(tab => tab.Content).OfType<PdfWorkspaceViewModel>()
                     .ToArray())
        {
            await RunShutdownStepAsync("stop-pdf-workspace", () => pdf.StopAsync());
        }

        foreach (ItemEditorViewModel editor in Layout.Tabs.Select(tab => tab.Content).OfType<ItemEditorViewModel>()
                     .ToArray())
        {
            await RunShutdownStepAsync("dispose-item-editor", () => editor.DisposeAsync().AsTask());
        }

        await RunShutdownStepAsync("stop-root-watchers", StopFileSearchRootWatchersAsync);
        await RunShutdownStepAsync("detach-library-notifications", () =>
        {
            DetachLibraryChangeNotifications();
            return Task.CompletedTask;
        });
        await RunShutdownStepAsync("dispose-shell", () => Shell.DisposeAsync().AsTask());
        if (_agentWorkspace is { } agentWorkspace)
        {
            await RunShutdownStepAsync("shutdown-agent-workspace", () => agentWorkspace.ShutdownAsync());
        }

        await RunShutdownStepAsync("stop-mcp", () => StopMcpServerAsync());
        await RunShutdownStepAsync("dispose-library-session", () => DisposeLibrarySessionAsync(true));
        if (_deviceRuntime is { } deviceRuntime)
        {
            await RunShutdownStepAsync("dispose-device-runtime", () => deviceRuntime.DisposeAsync().AsTask());
        }

        await RunShutdownStepAsync("flush-settings", DisposeSettingsStoreAsync);
        DisposeActivityTracker();
    }

    private static Task RunShutdownStepAsync(string step, Func<Task> action)
    {
        return RunShutdownStepAsync(step, action, ShutdownStepTimeout, UnexpectedExceptions.Sink);
    }

    /// <summary>Runs one shutdown step; failures and timeouts are reported, never rethrown.</summary>
    internal static async Task RunShutdownStepAsync(string step, Func<Task> action, TimeSpan timeout,
        IUnexpectedExceptionSink sink)
    {
        try
        {
            await action().WaitAsync(timeout);
        }
        catch (TimeoutException exception)
        {
            sink.Report(new TimeoutException($"Shutdown step '{step}' did not finish within {timeout}.",
                exception), "application-shutdown", step);
        }
        catch (Exception exception)
        {
            sink.Report(exception, "application-shutdown", step);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeActivityTracker();
        }

        base.Dispose(disposing);
    }

    private async Task DisposeSettingsStoreAsync()
    {
        if (_settingsStore is not null)
        {
            try
            {
                await _settingsStore.DisposeAsync();
            }
            catch (Exception ex)
            {
                UnexpectedExceptions.Sink.Report(ex, "app-settings-store", "dispose");
            }
        }
    }

    private void DisposeActivityTracker()
    {
        _activitySubscription?.Dispose();
        _activitySubscription = null;
        if (_ownsActivityTracker && _activityTracker is IDisposable trackerDisposable)
        {
            try
            {
                trackerDisposable.Dispose();
            }
            catch (Exception ex)
            {
                UnexpectedExceptions.Sink.Report(ex, "activity-tracker", "dispose");
            }
        }
    }

    private async Task StopFileSearchRootWatchersAsync()
    {
        if (_fileSearchRootWatcher is not null)
        {
            await _fileSearchRootWatcher.StopAsync();
        }
    }

    public async Task StartMcpServerAsync()
    {
        if (_mcpHost is null)
        {
            await ServicesAsync();
        }

        await ModalOperations.RunAsync(
            new ModalOperationOptions(
                "启动 MCP Server",
                "正在验证设置并启动 HTTP listener。",
                false),
            async context =>
            {
                await StartMcpServerWithFallbackAsync();
                if (_mcpHost?.IsRunning != true)
                {
                    throw new InvalidOperationException("MCP Server 未能启动。请检查状态栏中的错误详情。");
                }

                return true;
            });
    }

    public async Task StopMcpServerAsync(string detail = "MCP HTTP 服务已停止。")
    {
        if (_mcpHost is not null)
        {
            await _mcpHost.StopAsync(detail);
            return;
        }

        SetMcpStatus("MCP: 未启动", detail, Brushes.Gray);
    }

    /// <summary>
    /// Restarts the MCP server from the currently persisted settings (settings-apply flow).
    /// A stopped server is started the same way; the failure carries the host's actual reason.
    /// </summary>
    public async Task RestartMcpServerAsync(string detail = "应用新设置")
    {
        if (_mcpHost is null)
        {
            await ServicesAsync();
        }

        if (_mcpHost is null)
        {
            throw new InvalidOperationException("MCP Server 主机不可用。");
        }

        McpServerHost host = _mcpHost;
        await Task.Run(() => host.StopAsync(detail));
        // Applying an explicit configuration must not silently substitute another port.
        await Task.Run(() => host.StartAsync());
        if (!host.IsRunning)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(host.StatusDetail)
                ? "MCP Server 未能启动。"
                : host.StatusDetail);
        }

        await PublishRuntimeHostAsync();
    }

    /// <summary>
    /// Withdraws the current Library and drains it before a switch.
    /// Device listeners remain bound and return unavailable until the next session is admitted.
    /// </summary>
    public async Task BeginLibrarySwitchAsync(string detail = "正在切换资料库。")
    {
        await _libraryLifecycleGate.WaitAsync();
        try
        {
            await BeginLibrarySwitchCoreAsync(detail);
        }
        finally
        {
            _libraryLifecycleGate.Release();
        }
    }

    private async Task BeginLibrarySwitchCoreAsync(string detail)
    {
        foreach (WorkspaceTabViewModel tab in Layout.Tabs.Where(tab => tab.Kind == WorkspaceTabKind.PdfWorkspace)
                     .ToArray())
        {
            if (!await Workspace.CloseAsync(tab.TabId))
            {
                throw new InvalidOperationException("页面草稿清理失败，无法切换书库。");
            }
        }

        Interlocked.Exchange(ref _librarySwitchInProgress, 1);
        Interlocked.Increment(ref _libraryGeneration);
        Raise(nameof(LibraryGeneration));
        DetachLibraryChangeNotifications();
        IsToolbarSearchFilterOpen = false;
        _searchFilters?.DetachLibraryContext();
        _searchEvidenceViewModel?.DetachLibraryContext();
        _ocrQueueViewModel?.DetachLibraryContext();
        _snapshot?.DetachLibraryContext();
        await Shell.CancelAndDrainItemPurgeAsync();
        foreach (ItemEditorViewModel editor in Layout.Tabs.Select(tab => tab.Content).OfType<ItemEditorViewModel>()
                     .ToArray())
        {
            await editor.DetachLibraryContextAsync();
        }

        await StopFileSearchRootWatchersAsync();
        DetachHostServices();
        _services = null;
        await DisposeLibrarySessionAsync();
        Interlocked.Exchange(ref _librarySwitchInProgress, 0);
        _queryRewriteEnabledPersisted = false;
        ApplyQueryRewriteEnabled(false);
        _settingsViewModel?.NotifyLibraryContextChanged();
        // Manual Raise: HasOpenRuntimeDatabase derives from lifecycle field _services being cleared.
        Raise(nameof(HasOpenRuntimeDatabase));
        _remoteLibrary?.Sharing.RefreshStatus();
        DetectDuplicateItemsCommand?.NotifyCanExecuteChanged();
        RebuildSearchIndexCommand?.NotifyCanExecuteChanged();
        RescanFileSearchRootsCommand?.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Starts MCP from the persisted settings through the owning session (one ephemeral-port
    /// fallback keeps the configured settings applied), then publishes the runtime-host
    /// discovery record when the server is running.
    /// </summary>
    private async Task StartMcpServerWithFallbackAsync()
    {
        OwnedLibrarySession? session = _session;
        if (session is null)
        {
            McpServerHost host = _mcpHost ?? throw new InvalidOperationException("MCP Server 主机不可用。");
            await Task.Run(() => host.StartAsync());
            return;
        }

        bool running =
            await Task.Run(() => session.StartMcpFromPersistedSettingsAsync(true));
        if (running)
        {
            await PublishRuntimeHostAsync();
        }
    }

    private async Task PublishRuntimeHostAsync()
    {
        OwnedLibrarySession? session = _session;
        HostServices? services = _services;
        if (session is null || services is null || _mcpHost?.IsRunning != true)
        {
            return;
        }

        int generation = LibraryGeneration;
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        // The session stamps the health identity (instance/library) BEFORE publishing
        // the discovery record, so /health answers with the binding immediately.
        await Task.Run(() => session.PublishAsync(CancellationToken.None));
    }

    private void OnCitationInteropHostStatusChanged(CitationInteropHost host)
    {
        if (!ReferenceEquals(host, _citationInteropHost))
        {
            return;
        }

        CitationInteropHostStatusSnapshot snapshot = host.Status;
        CitationInteropStatusText = snapshot.Status switch
        {
            CitationInteropHostStatus.Running => "CAYW: 运行中",
            CitationInteropHostStatus.Starting => "CAYW: 启动中",
            CitationInteropHostStatus.Error => "CAYW: 错误",
            _ => "CAYW: 未启动"
        };
        CitationInteropStatusDetail = snapshot.Detail;
        if (snapshot.Endpoint is not null)
        {
            CitationInteropEndpoint = snapshot.Endpoint;
        }

        // Manual Raise: CitationInteropRunning bridges the host's external status.
        Raise(nameof(CitationInteropRunning));
    }

    /// <summary>
    /// Restarts the citation interop service from the persisted settings
    /// (settings-apply flow for the 「Cite As You Write」 page). A bind failure
    /// does not throw: it lands in the host status the settings page shows.
    /// </summary>
    public async Task RestartCitationInteropAsync()
    {
        if (_citationInteropHost is null)
        {
            return;
        }

        await _citationInteropHost.RestartAsync(_settingsStore.Current.CitationInterop);
    }

    private void OnMcpHostStatusChanged(object? sender, McpServerHostStatusChangedEventArgs change)
    {
        if (!ReferenceEquals(sender, _mcpHost))
        {
            return;
        }

        (string text, IBrush brush) = change.Status switch
        {
            McpServerHostStatus.Running => ("MCP: 运行中", Brushes.LimeGreen),
            McpServerHostStatus.Starting => ("MCP: 启动中", Brushes.Goldenrod),
            McpServerHostStatus.Error => ("MCP: 错误", Brushes.IndianRed),
            _ => ("MCP: 未启动", Brushes.Gray)
        };

        SetMcpStatus(text, change.Detail, brush);

        if (change.Status == McpServerHostStatus.Running && _mcpHost is { } host)
        {
            SetMcpEndpoint(host.Endpoint);
            // The owning Library session re-stamps the lease instance id on the health
            // endpoint whenever the listener (re)starts; nothing to do here.

            // Manual Raise: McpRunningSettingsRevision bridges _mcpHost external status change into ViewModel PropertyChanged.
            Raise(nameof(McpRunningSettingsRevision));
            LogOperationAsync("mcp_http_start", $"MCP HTTP server listening on {host.Endpoint}")
                .Observe("mcp-server", "log-start");
        }
        else if (change.Status == McpServerHostStatus.Error)
        {
            LogOperationAsync("mcp_http_start_failed", change.Detail)
                .Observe("mcp-server", "log-start-failed");
        }
        else if (change.Status == McpServerHostStatus.Stopped)
        {
            // Manual Raise: McpRunningSettingsRevision bridges _mcpHost external status change into ViewModel PropertyChanged.
            Raise(nameof(McpRunningSettingsRevision));
        }
    }

    private void SetMcpStatus(string text, string detail, IBrush brush)
    {
        McpStatusText = text;
        McpStatusDetail = detail;
        McpStatusBrush = brush;
        // Manual Raise: McpServerRunning bridges _mcpHost external status change into ViewModel PropertyChanged.
        Raise(nameof(McpServerRunning));
        Raise(nameof(ToggleMcpServerLabel));
    }

    private void SetMcpEndpoint(string endpoint)
    {
        McpEndpoint = endpoint;
    }

    private string BuildMcpConnectionDetail()
    {
        (long active, long total) = _session?.McpConnectionCounts ?? (0, 0);
        return $"连接数: {active} / {total}";
    }

    private void OnMcpHostConnectionCountsChanged(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _mcpHost) || _mcpHost?.IsRunning != true)
        {
            return;
        }

        McpStatusDetail = BuildMcpConnectionDetail();
    }

    public void Report(string message)
    {
        Status = message;
        StatusIsError = false;
    }

    public void ReportError(string message)
    {
        Status = message;
        StatusIsError = true;
    }

    public Task ShowInlineFirstRunAsync()
    {
        FirstRun = CreateFirstRunViewModel();
        FirstRun.DatabasePath = RuntimeDatabasePath;
        IsFirstRunVisible = true;
        return Task.CompletedTask;
    }

    public async Task HideInlineFirstRunAsync()
    {
        IsFirstRunVisible = false;
        await Shell.RefreshItemsAsync();
        await RefreshQueryRewriteEnabledAsync();
        StartConfiguredCatalogPeerAsync().Observe("catalog-peer", "start-configured-sharing");
    }

    private FirstRunViewModel CreateFirstRunViewModel()
    {
        return new FirstRunViewModel(OpenFirstRunDatabaseAsync, ModalOperations, CompleteFirstRunAsync)
        {
            DatabasePath = RuntimeDatabasePath, MinerUToken = Shell.MinerUToken, OnError = ReportError,
            OnProgress = Report
        };
    }

    private async Task<LibraryImportOrchestrator?> OpenFirstRunDatabaseAsync(string path)
    {
        RuntimeDatabasePath = path;
        await OpenDatabaseCommand.ExecuteAsync();
        return _importOrchestrator;
    }

    private async Task CompleteFirstRunAsync()
    {
        if (FirstRun.CurrentStep is not (FirstRunStep.MinerUConfig or FirstRunStep.Complete))
        {
            ReportError("请先完成资料库身份和 PDF 目录配置。");
            return;
        }

        if (string.IsNullOrWhiteSpace(FirstRun.MinerUToken))
        {
            await FirstRun.FinishSetupCommand.ExecuteAsync();
            return;
        }

        if (_services is not null)
        {
            await PublishRuntimeHostAsync();
        }

        bool persisted = await SaveMinerUTokenSettingsAsync(FirstRun.MinerUToken);
        if (!persisted)
        {
            return;
        }

        LibraryImportOrchestrator orchestrator = await ImportOrchestratorAsync();
        Result<OcrPresetId> preset = await Task.Run(() => orchestrator.EnsurePresetForEngineAsync(OcrEngineIds.MinerU));
        if (preset.IsFailure)
        {
            ReportError(preset.ErrorMessage ?? "无法保存 OCR Preset。");
            return;
        }

        await FirstRun.FinishSetupCommand.ExecuteAsync();
        if (!FirstRun.IsComplete)
        {
            return;
        }

        Report("初始化完成。请选择题录，并通过右键菜单运行 MinerU OCR。");
        await RefreshSidebarPathsAsync();
        await HideInlineFirstRunAsync();
    }

    public MinerUConfiguration CreateMinerUConfiguration(string token)
    {
        return DeviceSettingsOwner.CreateMinerUConfiguration(token);
    }

    public async Task<string> GetPersistedMinerUTokenAsync()
    {
        HostServices services = await ServicesAsync();
        Result<string> secret =
            await Task.Run(() => services.Credentials.GetActiveSecretForProviderAsync(ProviderIds.MinerU));
        return secret.IsSuccess ? secret.Value : "";
    }

    public async Task<bool> SaveMinerUTokenAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        HostServices services = await ServicesAsync();
        Result<ProviderCredentialMetadata> saved =
            await Task.Run(() => services.Credentials.SaveAsync(ProviderIds.MinerU, "MinerU API token",
                token.Trim()));
        if (saved.IsFailure)
        {
            Report(saved.ErrorMessage ?? "无法保存 MinerU API token。");
            return false;
        }

        _settingsStore.ReloadPresentedFromDisk();
        return true;
    }

    public async Task<bool> SaveMinerUTokenSettingsAsync(string token)
    {
        DeviceMinerUModelPreferences preferences = DeviceSettingsOwner.PresentedMinerUModelPreferences;
        return await SaveMinerUSettingsAsync(token, preferences.ModelVersion, preferences.PollingTimeoutSeconds);
    }

    public async Task<bool> SaveMinerUSettingsAsync(string token, string modelVersion, int pollingTimeoutSeconds)
    {
        if (modelVersion is not ("vlm" or "pipeline"))
        {
            ReportError("MinerU 模型必须选择 vlm 或 pipeline。");
            return false;
        }

        string trimmed = token.Trim();
        bool persisted = await SaveMinerUTokenAsync(trimmed);
        if (!persisted)
        {
            return false;
        }

        SettingsSaveResult settingsSaved = await DeviceSettingsOwner.SaveMinerUModelPreferencesAsync(
            new DeviceMinerUModelPreferences(modelVersion, pollingTimeoutSeconds));
        if (!settingsSaved.IsSuccess)
        {
            ReportError(settingsSaved.ErrorMessage ?? "无法保存 MinerU 模型设置。");
            return false;
        }

        Shell.MinerUToken = trimmed;
        FirstRun.MinerUToken = trimmed;
        _settingsViewModel?.OcrProviderSettings.LoadPersistedCredential(trimmed);
        Report("MinerU 凭据已保存。");
        return true;
    }

    public async Task<bool> SaveMinerUModelSettingsAsync(string modelVersion, int pollingTimeoutSeconds)
    {
        if (modelVersion is not ("vlm" or "pipeline"))
        {
            ReportError("MinerU 模型必须选择 vlm 或 pipeline。");
            return false;
        }

        SettingsSaveResult settingsSaved = await DeviceSettingsOwner.SaveMinerUModelPreferencesAsync(
            new DeviceMinerUModelPreferences(modelVersion, pollingTimeoutSeconds));
        if (!settingsSaved.IsSuccess)
        {
            ReportError(settingsSaved.ErrorMessage ?? "无法保存 MinerU 模型设置。");
            return false;
        }

        Report("MinerU 模型设置已保存。");
        return true;
    }

    /// <summary>Persists the selected UI palette and applies it to the live theme brushes.</summary>
    public async Task<bool> SaveAppearancePaletteAsync(string paletteId)
    {
        string resolved = UiColorPalettes.ResolveId(paletteId);
        SettingsSaveResult saved = await UpdateAppOptionsAsync(
            _settings with { Ui = _settings.Ui with { PaletteId = resolved } }, "Ui");
        if (!saved.IsSuccess)
        {
            ReportError(saved.ErrorMessage ?? "无法保存外观配色设置。");
            return false;
        }

        ThemePaletteApplier.Apply(resolved, _settings.Ui.ThemeMode);
        Report("外观配色已保存。");
        return true;
    }


    /// <summary>Persists both palette and theme mode together.</summary>
    public async Task<bool> SaveAppearanceThemeAsync(string paletteId, string themeMode)
    {
        string resolvedPalette = UiColorPalettes.ResolveId(paletteId);
        string resolvedMode = UiPreferences.NormalizeThemeMode(themeMode);
        SettingsSaveResult saved = await UpdateAppOptionsAsync(
            _settings with { Ui = _settings.Ui with { PaletteId = resolvedPalette, ThemeMode = resolvedMode } }, "Ui");
        if (!saved.IsSuccess)
        {
            ReportError(saved.ErrorMessage ?? "无法保存外观设置。");
            return false;
        }

        ThemePaletteApplier.Apply(resolvedPalette, resolvedMode);
        Report("外观设置已保存。");
        return true;
    }

    /// <summary>Persists the reading-mode font family and size. An empty family selects the
    /// system default font; the size is clamped to the supported [10, 28] range. Like the
    /// palette, the choice only takes effect through the header 保存设置 action.</summary>
    public bool SaveReadingFont(string fontFamily, double fontSize)
    {
        string family = (fontFamily ?? string.Empty).Trim();
        double size = Math.Clamp(fontSize, 10, 28);
        UpdateAppOptionsDeferred(
            _settings with { Ui = _settings.Ui with { ReadingFontFamily = family, ReadingFontSize = size } }, "Ui");
        return true;
    }

    public async Task<bool> SaveReadingFontImmediatelyAsync(string fontFamily, double fontSize)
    {
        string family = (fontFamily ?? string.Empty).Trim();
        double size = Math.Clamp(fontSize, 10, 28);
        SettingsSaveResult saved = await UpdateAppOptionsAsync(
            _settings with { Ui = _settings.Ui with { ReadingFontFamily = family, ReadingFontSize = size } }, "Ui");
        if (!saved.IsSuccess)
        {
            ReportError(saved.ErrorMessage ?? "无法保存阅读字体设置。");
            return false;
        }

        Report("阅读字体设置已保存。");
        return true;
    }

    /// <summary>Persists the whole-book reading compare layout (side-by-side or translation below
    /// the source paragraph). Workspaces read the persisted value when they are created.</summary>
    public async Task<bool> SaveReadingCompareModeImmediatelyAsync(string compareMode)
    {
        string mode = UiPreferences.NormalizeReadingCompareMode(compareMode);
        SettingsSaveResult saved = await UpdateAppOptionsAsync(
            _settings with { Ui = _settings.Ui with { ReadingCompareMode = mode } }, "Ui");
        if (!saved.IsSuccess)
        {
            ReportError(saved.ErrorMessage ?? "无法保存对照翻译布局设置。");
            return false;
        }

        Report("对照翻译布局设置已保存。");
        return true;
    }

    /// <summary>Persists the PDF rapid page-turn debounce threshold in milliseconds (0 disables debouncing).</summary>
    public async Task<bool> SavePageTurnDebounceImmediatelyAsync(int debounceMs)
    {
        int normalized = UiPreferences.NormalizePageTurnDebounceMs(debounceMs);
        SettingsSaveResult saved = await UpdateAppOptionsAsync(
            _settings with { Ui = _settings.Ui with { PageTurnDebounceMs = normalized } }, "Ui");
        if (!saved.IsSuccess)
        {
            ReportError(saved.ErrorMessage ?? "无法保存翻页防抖设置。");
            return false;
        }

        Report("翻页防抖设置已保存。");
        return true;
    }

    /// <summary>Persists the whole-book import failure threshold. The failed-page ratio is clamped
    /// to [0, 0.9]; strictly above the threshold a book import fails and rolls back.</summary>
    public async Task<bool> SaveImportSettingsAsync(double maxFailedPageRatio)
    {
        double ratio = ImportAppSettings.ClampRatio(maxFailedPageRatio);
        SettingsSaveResult saved = await UpdateAppOptionsAsync(
            _settings with { Import = _settings.Import with { MaxFailedPageRatio = ratio } }, "Import");
        if (!saved.IsSuccess)
        {
            ReportError(saved.ErrorMessage ?? "无法保存导入设置。");
            return false;
        }

        Report("导入设置已保存。");
        return true;
    }

    /// <summary>Issue #11: loads the device-local file handling behavior settings.</summary>
    public async Task<FileHandlingBehaviorSettings> GetFileHandlingBehaviorAsync()
    {
        HostServices services = await ServicesAsync();
        Result<FileHandlingBehaviorSettings> settings =
            await Task.Run(() => services.FileHandlingBehaviorSettings.GetSettingsAsync());
        if (settings.IsFailure)
        {
            ReportError(settings.ErrorMessage ?? "无法读取文件处理设置。");
            return FileHandlingBehaviorSettings.Default();
        }

        return settings.Value;
    }

    /// <summary>Issue #11: saves the device-local file handling behavior settings.</summary>
    public async Task<bool> SaveFileHandlingBehaviorAsync(FileHandlingBehaviorSettings settings)
    {
        HostServices services = await ServicesAsync();
        Result<FileHandlingBehaviorSettings> saved =
            await Task.Run(() => services.FileHandlingBehaviorSettings.SaveSettingsAsync(settings));
        if (saved.IsFailure)
        {
            ReportError(saved.ErrorMessage ?? "无法保存文件处理设置。");
            return false;
        }

        Report("文件处理设置已保存。");
        return true;
    }

    public async Task<bool> RemoveMinerUCredentialAsync()
    {
        ConfirmDialogResult? choice = await Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "移除 MinerU 凭据",
                "将从本机凭据存储中删除 MinerU API token。移除后本机无法执行 OCR，直到重新配置。",
                "移除",
                confirmDanger: true));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return true;
        }

        HostServices services = await ServicesAsync();
        Result removed = await Task.Run(() => services.Credentials.RemoveAsync(ProviderIds.MinerU));
        if (removed.IsFailure)
        {
            ReportError(removed.ErrorMessage ?? "无法移除 MinerU API token。");
            return false;
        }

        _settingsStore.ReloadPresentedFromDisk();
        Shell.MinerUToken = "";
        FirstRun.MinerUToken = "";
        _settingsViewModel?.OcrProviderSettings.LoadPersistedCredential("");
        Report("MinerU 凭据已移除。");
        return true;
    }

    private async Task LoadPersistedMinerUTokenAsync()
    {
        string token = await GetPersistedMinerUTokenAsync();
        Shell.MinerUToken = token;
        FirstRun.MinerUToken = token;
        _settingsViewModel?.OcrProviderSettings.LoadPersistedToken(token);
    }

    private static IDialogService CreateDialogService()
    {
        DialogService service = new();
        service.Register<BlockingOperationDialogViewModel, BlockingOperationDialog>();
        service.Register<ConflictResolutionDialogViewModel, ConflictResolutionDialog>();
        service.Register<BiblatexImportPreviewDialogViewModel, BiblatexImportPreviewDialog>();
        service.Register<ConfirmDialogViewModel, ConfirmDialog>();
        service.Register<PurgeConfirmDialogViewModel, PurgeConfirmDialog>();
        service.Register<TagNamePromptDialogViewModel, TagNamePromptDialog>();
        service.Register<PdfBBoxViewModel, BoxEditorDialog>();
        service.Register<PdfWorkspaceViewModel, NewBoxDialog>();
        service.Register<ItemMergePreviewDialogViewModel, ItemMergePreviewDialog>();
        service.Register<DuplicateItemsDialogViewModel, DuplicateItemsDialog>();
        service.Register<AgentMcpConfigDialogViewModel, AgentMcpConfigDialog>();
        service.Register<UpdateAvailableDialogViewModel, UpdateAvailableDialog>();
        service.Register<InfoDialogViewModel, InfoDialog>();
        service.Register<TaskQueueErrorsDialogViewModel, TaskQueueErrorsDialog>();
        service.Register<DownloadOperationDialogViewModel, DownloadOperationDialog>();
        service.Register<RemoteLibraryViewModel, RemoteLibraryDialog>();
        return service;
    }

    private async Task OpenRemoteLibraryDialogAsync()
    {
        bool connected = await Dialogs.ShowDialogAsync<bool>(RemoteLibrary);
        if (connected)
        {
            await ShowLibraryCommand.ExecuteAsync();
            await Shell.RefreshItemsAsync();
        }
    }

    public void RaiseLibraryTitleChanged()
    {
        WorkspaceTabViewModel? libTab = OpenTabs.FirstOrDefault(t => t.Kind == WorkspaceTabKind.Library);
        if (libTab != null)
        {
            libTab.Title = LibraryTabTitle;
        }

        // Manual Raise retained for explicit cross-component synchronization contract.
        Raise(nameof(LibraryTabTitle));
    }

    public async Task LogOperationAsync(string operation, string message)
    {
        try
        {
            await Logger.LogAsync(operation, message);
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "operation-log", operation);
        }
    }

    private T? GetWorkspaceContent<T>(WorkspaceTabKind kind) where T : ViewModelBase
    {
        return Workspace.FindKind(kind)?.Content as T;
    }

    public void RefreshItemWorkspaceTabTitles(string itemId, string itemTitle, ViewModelBase? editorContent = null)
    {
        if (IsRemoteSession)
        {
            foreach (WorkspaceTabViewModel tab in OpenTabs)
            {
                if (tab.Content is PdfWorkspaceViewModel pdf && pdf.Item.ItemId == itemId)
                {
                    tab.Title = BuildItemWorkspaceTabTitle("PDF 工作台", itemTitle);
                }
            }
        }
        else if (Workspace.Find($"PdfWorkspace_{itemId}") is { } pdfTab)
        {
            pdfTab.Title = BuildItemWorkspaceTabTitle("PDF 工作台", itemTitle);
        }

        WorkspaceTabViewModel? editorTab = Workspace.Find($"ItemEditor_{itemId}") ??
                                           OpenTabs.FirstOrDefault(tab =>
                                               editorContent is not null &&
                                               ReferenceEquals(tab.Content, editorContent));
        if (editorTab is not null)
        {
            editorTab.Title = BuildItemWorkspaceTabTitle("编辑题录", itemTitle);
        }
    }

    public async Task RefreshOpenItemEditorsAsync(IReadOnlyCollection<ItemId> itemIds)
    {
        HashSet<string> wanted = itemIds.Select(itemId => itemId.ToString()).ToHashSet(StringComparer.Ordinal);
        foreach (ItemEditorViewModel editor in OpenTabs.Select(tab => tab.Content).OfType<ItemEditorViewModel>())
        {
            if (wanted.Contains(editor.ItemIdText) && !editor.IsSaving)
            {
                await editor.LoadAsync(editor.ItemIdText);
            }
        }
    }

    internal async Task RefreshOpenItemEditorsAsync(IReadOnlyCollection<ItemId> itemIds, long? newRevision)
    {
        HashSet<string> wanted = itemIds.Select(itemId => itemId.ToString()).ToHashSet(StringComparer.Ordinal);
        foreach (ItemEditorViewModel editor in OpenTabs.Select(tab => tab.Content).OfType<ItemEditorViewModel>())
        {
            if (wanted.Contains(editor.ItemIdText)
                && !editor.IsSaving
                && !editor.HasUnsavedChanges
                && (newRevision is null || editor.LoadedRevision < newRevision.Value))
            {
                await editor.LoadAsync(editor.ItemIdText);
            }
        }
    }

    /// <summary>
    /// Returns whether the given item is open in an editor with unsaved changes. Used by the merge
    /// service to refuse merging items that are currently being edited.
    /// </summary>
    public bool ItemHasUnsavedEdits(ItemId itemId)
    {
        string id = itemId.ToString();
        return OpenTabs.Select(tab => tab.Content).OfType<ItemEditorViewModel>()
            .Any(editor => string.Equals(editor.ItemIdText, id, StringComparison.Ordinal) && editor.HasUnsavedChanges);
    }

    private static string BuildItemWorkspaceTabTitle(string pageName, string itemTitle)
    {
        string title = string.IsNullOrWhiteSpace(itemTitle) ? "未命名题录" : itemTitle.Trim();
        return TruncateWorkspaceTabTitle($"{pageName}：{title}");
    }

    private static string TruncateWorkspaceTabTitle(string title)
    {
        const int maxLength = 32;
        const string suffix = "...";
        return title.Length <= maxLength
            ? title
            : title[..(maxLength - suffix.Length)] + suffix;
    }

    internal async Task RefreshCslPreviewsAsync()
    {
        foreach (ItemEditorViewModel editor in OpenTabs.Select(tab => tab.Content)
                     .OfType<ItemEditorViewModel>().ToArray())
        {
            await editor.RefreshStylePreviewAsync();
        }
    }

    private Task OpenCslStyleManagerAsync()
    {
        return OpenSettingsAsync("csl_installed");
    }

    public async Task OpenSettingsAsync(string section, string? statusMessage = null)
    {
        await ActivateTabAsync(WorkspaceTabKind.Settings, "Settings", "设置", "Menu", true, () => Settings);
        await Settings.SelectSectionAsync(section);
    }

    private async Task OpenSearchRewriteSettingsAsync()
    {
        await OpenSettingsAsync("search_rewrite");
        await Settings.SearchRewriteSettings.LoadAsync();
    }

    public async Task OpenAboutAsync()
    {
        await ActivateTabAsync(WorkspaceTabKind.About, "About", "关于", "Info", true, () => About);
    }

    public Task OpenChangelogAsync()
    {
        return ActivateTabAsync(WorkspaceTabKind.Changelog, "Changelog", "更新日志", "List", true,
            () => new ChangelogViewModel(Links));
    }

    /// <summary>
    ///     Opens the OCR queue and refreshes its rows.
    /// </summary>
    private async Task OpenOcrQueueAsync()
    {
        OcrQueue.SelectedTaskType = "全部任务";
        await ActivateTabAsync(WorkspaceTabKind.OcrQueue, "OcrQueue", "任务队列", "List", true, () => OcrQueue);
        await OcrQueue.RefreshAsync();
    }

    [ObservableProperty] public partial bool IsOcrMenuOpen { get; set; }

    partial void OnIsOcrMenuOpenChanged(bool value)
    {
        if (value)
        {
            UnexpectedExceptionBoundary.RunAsync(RefreshProcessingMenuAsync, "ocr-preset-menu-refresh")
                .Observe("ui-event", "ocr-preset-menu-refresh");
        }
    }

    private async Task RefreshProcessingMenuAsync()
    {
        if (!IsRemoteSession)
        {
            await RefreshOcrPresetMenuAsync();
            return;
        }

        int epoch = ++_presetMenuEpoch;
        ILibraryUseCases useCases = await UseCasesAsync();
        int generation = LibraryGeneration;
        if (epoch != _presetMenuEpoch || !IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (generation != _presetMenuEntriesGeneration)
        {
            ClearPresetMenuEntries();
        }

        if (!useCases.Capabilities.OcrPresets)
        {
            ReportError($"文献加工菜单不可用：{SessionErrorCodes.CapabilityUnavailable}");
            return;
        }

        ILibraryOcrPresetUseCases presets = useCases.OcrPresets;
        Result defaults = await presets.EnsureDefaultsAsync();
        Result<OcrPresetSelectionData> selections = await presets.ReadSelectionsAsync();
        Result<IReadOnlyList<OcrPresetOptionData>> options = await presets.ListActivePresetsAsync();
        if (epoch != _presetMenuEpoch || !IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (defaults.IsFailure && defaults.ErrorCode != "insufficient_scope")
        {
            ReportError($"无法初始化 OCR 引擎默认预设：{defaults.ErrorMessage}");
        }

        if (selections.IsSuccess)
        {
            _presetMenuSelections = selections.Value;
            _presetMenuSelectionsGeneration = generation;
        }
        else
        {
            ReportError(selections.ErrorMessage ?? "无法读取当前文献库的 OCR 预设选择。");
            if (generation != _presetMenuSelectionsGeneration)
            {
                _presetMenuSelections = OcrPresetSelectionData.Empty;
            }
        }

        if (options.IsFailure)
        {
            ReportError(options.ErrorMessage ?? "无法列出当前文献库的 OCR 预设。");
            return;
        }

        PopulatePresetMenu(DocumentOcrPresetMenuEntries, OcrScope.Document, options.Value,
            _presetMenuSelections.DocumentPresetId, generation);
        PopulatePresetMenu(PageOcrPresetMenuEntries, OcrScope.Page, options.Value,
            _presetMenuSelections.PagePresetId, generation);
        PopulatePresetMenu(RegionOcrPresetMenuEntries, OcrScope.Region, options.Value,
            _presetMenuSelections.RegionPresetId, generation);
        _presetMenuEntriesGeneration = generation;
    }

    /// <summary>
    /// Opens the Agent integration page. The entry stays available without a database and with the
    /// integration disabled; the page itself renders the corresponding empty state.
    /// </summary>
    public async Task OpenAgentTabAsync()
    {
        await ActivateTabAsync(WorkspaceTabKind.Agent, "Agent", "Agent 集成", "Terminal", true,
            () => AgentWorkspace);
        await AgentWorkspace.RefreshAsync(false);
    }

    /// <summary>Opens the standalone 插件与扩展管理 page and refreshes both inventories.</summary>
    public async Task OpenExtensionManagerAsync()
    {
        await ActivateTabAsync(WorkspaceTabKind.ExtensionManager, "ExtensionManager", "插件与扩展管理",
            "Puzzle", true, () => ExtensionManager);
        await ExtensionManager.LoadAsync();
    }

    public async Task OpenRemoteLibraryAsync(RemoteLibraryConnectionProfile profile)
    {
        if (HasDirtySettings)
        {
            throw new OperationCanceledException("Save or discard device settings before switching Libraries.");
        }

        await _libraryLifecycleGate.WaitAsync();
        try
        {
            await BeginLibrarySwitchCoreAsync("正在连接远程书库。");
            Interlocked.Exchange(ref _librarySwitchInProgress, 1);
            _deviceRuntime ??= LibrarySessionRuntime.CreateDeviceRuntime(new LibrarySessionOpenRequest(
                RuntimeDatabasePath, LibrarySessionOwnership.None, _settings, SettingsFilePath,
                ReportUnexpected: ReportUnexpectedException, AppPaths: _hostAppPaths,
                DeviceCitationBridge: new DesktopCitationBridge(this)));
            _remoteSession = (ILibrarySessionHandle)await _deviceRuntime.OpenRemoteAsync(profile);
            if (_deviceRuntime is IDeviceLibraryListeners<McpServerHost, CitationInteropHost> listeners)
            {
                AttachDeviceListeners(listeners.Mcp, listeners.CitationInterop);
            }

            Shell.ClearForRemoteSession();
            IsFirstRunVisible = false;
            PropertyChanged += OnRemoteToolbarQueryChanged;
            NotifyRemoteContextChanged(true);
            EnsureSessionChangeNotifications(_remoteSession.UseCases).Observe("session-changes", "remote-subscribe");
            if (_autoStartMcpServer)
            {
                await StartMcpServerWithFallbackAsync();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _librarySwitchInProgress, 0);
            _libraryLifecycleGate.Release();
        }
    }

    private async Task OpenOtherLibraryAsync()
    {
        if (HasDirtySettings)
        {
            ReportError("设置有未保存的更改，请先保存或放弃后再切换书库。");
            return;
        }

        string? path = await FilePicker.OpenFileAsync("打开其他书库", "书库数据库", ["*.sqlite", "*.sqlite3", "*.db"]);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        RuntimeDatabasePath = path;
        await OpenDatabaseCommand.ExecuteAsync();
        if (_services is not null)
        {
            await Shell.RefreshAsync();
            await ShowLibraryAsync();
        }
    }

    private async Task ShowLibraryAsync()
    {
        Shell.ExitReadingMode();
        await ActivateTabAsync(WorkspaceTabKind.Library, "Library", LibraryTabTitle, "Database", false, () => Shell);
    }

    public async Task ShowReadingAsync()
    {
        LibraryItemViewModel? item = Shell.SelectedItem;
        if (item is null)
        {
            Report("请先选择一个题录。");
            return;
        }

        await ShowReadingAsync(item);
    }

    public async Task ShowReadingAsync(LibraryItemViewModel item)
    {
        if (!CanOpenDocument)
        {
            Report("当前远程书库未提供 PDF 预览。");
            return;
        }

        if (IsRemoteSession && string.IsNullOrWhiteSpace(item.DocumentInstanceId))
        {
            Report("该题录没有可预览的 PDF 文件。");
            return;
        }

        string tabId = $"PdfWorkspace_{item.ItemId}";
        if (IsRemoteSession)
        {
            tabId += $"_{item.DocumentInstanceId}";
        }

        string title = BuildItemWorkspaceTabTitle("PDF 工作台", item.Title ?? item.FileName);
        await ActivateTabAsync(WorkspaceTabKind.PdfWorkspace, tabId, title, "FolderOpen", true, () =>
        {
            PdfWorkspaceViewModel workspace = new(this, item);
            if (IsRemoteSession)
            {
                workspace.UseRemoteBookSearch();
            }

            return workspace;
        });

        if (ActiveTab is { Content: PdfWorkspaceViewModel pdf } tab && tab.TabId == tabId && !pdf.HasImage)
        {
            await pdf.LoadAsync();
        }
    }

    private bool CanRunToolbarSearch()
    {
        if (_remoteSession is not { } remote)
        {
            return true;
        }

        return ToolbarSearchMode.Mode switch
        {
            SearchMode.FullText or SearchMode.DocumentFullText => remote.UseCases.Capabilities.Search,
            _ => true
        };
    }

    private async Task RunToolbarSearchAsync()
    {
        IsToolbarSearchFilterOpen = false;
        if (_settings.Ui.ParseVirtualLinksInSearchBar)
        {
            PatchouliNavigationParseResult navigation = PatchouliUriNavigationParser.ParseInput(ToolbarSearchQuery);
            if (navigation.HasProtocolPrefix)
            {
                if (navigation.Target is null)
                {
                    ReportError(navigation.ErrorMessage ?? "无法解析 Patchouli URI。");
                    return;
                }

                await NavigateToPatchouliUriAsync(navigation.Target);
                return;
            }
        }

        if (ToolbarSearchMode.Mode == SearchMode.Settings)
        {
            await RunSettingsSearchAsync();
            return;
        }

        if (!CanRunToolbarSearch())
        {
            Report("当前远程书库未提供全文检索。");
            return;
        }

        if (ToolbarSearchMode.Mode == SearchMode.DocumentFullText)
        {
            await RunToolbarDocumentSearchAsync();
            return;
        }

        string query = ToolbarSearchQuery.Trim();
        int libraryGeneration = LibraryGeneration;
        if (IsToolbarBibliographicSearch)
        {
            BibliographicItemSearch request = new(query, SearchFilters.BuildFilters());
            using (EnterToolbarSearchContextSuppression())
            {
                await ShowLibraryAsync();
            }

            if (ActiveTab?.Kind == WorkspaceTabKind.Library && LibraryGeneration == libraryGeneration)
            {
                await Shell.ApplyMetadataSearchAsync(request);
            }

            return;
        }

        SearchEvidenceViewModel search = SearchEvidence;
        using (EnterToolbarSearchContextSuppression())
        {
            await ActivateTabAsync(WorkspaceTabKind.SearchResults, "SearchResults", "全文搜索结果", "Search",
                true, () => search);
        }

        if (ActiveTab?.Content == search && LibraryGeneration == libraryGeneration)
        {
            search.Query = query;
            await search.SearchCommand.ExecuteAsync();
        }
    }

    public async Task NavigateToSearchHitAsync(string versionedUri)
    {
        PatchouliNavigationParseResult parsed = PatchouliUriNavigationParser.ParseInput(versionedUri);
        if (!parsed.IsSuccess || parsed.Target is null)
        {
            ReportError(parsed.ErrorMessage ?? "无法解析证据 URI。");
            return;
        }

        await NavigateToPatchouliUriAsync(parsed.Target);
    }

    private async Task NavigateToPatchouliUriAsync(PatchouliNavigationTarget target)
    {
        switch (target.Kind)
        {
            case PatchouliNavigationKind.Item:
                await NavigateToItemUriAsync(target);
                return;
            case PatchouliNavigationKind.TextDocument:
            case PatchouliNavigationKind.TextPage:
                await NavigateToTextUriAsync(target);
                return;
            case PatchouliNavigationKind.CslStyle:
                if (IsRemoteSession)
                {
                    Report("当前远程书库未提供 CSL 样式管理。");
                    return;
                }

                await OpenCslStyleManagerAsync();
                Report($"已打开 CSL 样式管理：{target.ResourceId}");
                return;
            default:
                ReportError("不支持的 Patchouli URI。");
                return;
        }
    }

    private async Task NavigateToItemUriAsync(PatchouliNavigationTarget target)
    {
        if (IsRemoteSession)
        {
            await EditItemByIdAsync(target.ResourceId);
            return;
        }

        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        ItemId itemId = ItemId.Parse(target.ResourceId);
        Result<IReadOnlyList<LibraryItemRow>> rows =
            await Task.Run(() => services.LibraryItems.GetRowsByIdsAsync([itemId]));
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (rows.IsFailure || rows.Value.Count == 0)
        {
            ReportError(rows.ErrorMessage ?? $"题录不存在：{target.CanonicalUri}");
            return;
        }

        LibraryItemViewModel? visibleItem = Shell.Items.FirstOrDefault(candidate =>
            string.Equals(candidate.ItemId, target.ResourceId, StringComparison.OrdinalIgnoreCase));
        if (visibleItem is not null)
        {
            Shell.SelectedItem = visibleItem;
        }

        await EditItemByIdAsync(target.ResourceId);
        Report($"已打开题录：{rows.Value[0].Title}");
    }

    private async Task NavigateToTextUriAsync(PatchouliNavigationTarget target)
    {
        if (!CanOpenDocument)
        {
            Report("当前远程书库未提供 PDF 预览。");
            return;
        }

        int generation = LibraryGeneration;
        HostServices? services = null;
        if (!IsRemoteSession)
        {
            services = await ServicesAsync();
            await Shell.RefreshItemsAsync();
        }

        LibraryItemViewModel? item = await Shell.ResolveDocumentItemAsync(target.ResourceId);
        if (services is null && generation != LibraryGeneration)
        {
            return;
        }

        if (item is null)
        {
            ReportError($"文档或其关联题录不可用：{target.CanonicalUri}");
            return;
        }

        Shell.SelectedItem = item;
        await ShowReadingAsync(item);
        if ((services is null && generation != LibraryGeneration) ||
            ActiveTab?.Content is not PdfWorkspaceViewModel pdf ||
            !string.Equals(pdf.Item.DocumentInstanceId, item.DocumentInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int pageIndex = target.PageIndex ?? 0;
        if (services is not null || pdf.PageIndex != pageIndex)
        {
            await pdf.GoToPageAsync(pageIndex + 1);
        }

        if (services is null && (generation != LibraryGeneration || ActiveTab?.Content != pdf ||
                                 !pdf.HasImage || pdf.PageIndex != pageIndex))
        {
            return;
        }

        if (target.RevisionId is null && target.BoxId is null)
        {
            Report($"已打开文档第 {pageIndex + 1} 页。");
            return;
        }

        Result<EvidencePageText> resolved;
        DocumentInstanceId documentId = DocumentInstanceId.Parse(target.ResourceId);
        if (services is { } localServices)
        {
            generation = LibraryGeneration;
            resolved = await Task.Run(() => localServices.VersionedEvidenceReader.GetBoxTextAsync(documentId,
                pageIndex + 1, target.RevisionId, target.BoxId));
            if (!IsCurrentLibraryContext(localServices, generation))
            {
                return;
            }
        }
        else
        {
            ILibraryUseCases useCases = await UseCasesAsync();
            if (!useCases.Capabilities.Search)
            {
                Report("当前远程书库未提供版本化证据查询。");
                return;
            }

            resolved = await useCases.Search.ResolveEvidenceAsync(new LibraryEvidenceRequest(documentId,
                pageIndex + 1, target.RevisionId, target.BoxId));
            if (!IsCurrentSnapshotUseCases(useCases, generation) || ActiveTab?.Content != pdf ||
                pdf.PageIndex != pageIndex)
            {
                return;
            }
        }

        if (resolved.IsFailure)
        {
            ReportError($"证据解析失败：{resolved.ErrorMessage}");
            return;
        }

        bool highlighted = target.BoxId is not null && pdf.TryHighlightBox(target.BoxId.Value);
        if (!highlighted)
        {
            Report($"已打开证据页面；当前布局中没有可高亮的原 Box（{resolved.Value.TreeRevisionId}）。");
        }
        else
        {
            Report($"已打开并高亮证据（版本 {resolved.Value.TreeRevisionId}）。");
        }
    }

    private async Task OpenNewItemEditorAsync()
    {
        if (IsRemoteSession)
        {
            int generation = LibraryGeneration;
            ILibraryUseCases useCases = await UseCasesAsync();
            string? title = await Dialogs.ShowDialogAsync<string?>(
                new TagNamePromptDialogViewModel("新建题录", "题录标题：", "创建"));
            if (string.IsNullOrWhiteSpace(title) || !IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            Result<ItemMetadata> created = await useCases.ItemLifecycle.CreateItemAsync("general", title.Trim());
            if (!IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (created.IsFailure)
            {
                ReportError($"创建题录失败：{created.ErrorMessage}");
                return;
            }

            await Shell.RefreshItemsAsync();
            if (IsCurrentSnapshotUseCases(useCases, generation))
            {
                await EditItemByIdAsync(created.Value.ItemId.ToString());
            }

            return;
        }

        string tabId = $"ItemEditor_New_{Guid.NewGuid()}";
        await ActivateTabAsync(WorkspaceTabKind.ItemEditor, tabId, "新建题录", "Pencil", true,
            () => new ItemEditorViewModel(this));

        if (ActiveTab?.Content is ItemEditorViewModel editor)
        {
            await editor.NewAsync();
        }
    }

    public Task EditItemByIdAsync(string itemId)
    {
        return OpenExistingItemEditorAsync(itemId, "编辑题录");
    }

    private async Task OpenExistingItemEditorAsync(string itemId, string tabTitle)
    {
        if (!CanOpenItemEditor)
        {
            Report("当前远程书库未提供题录详情。");
            return;
        }

        string tabId = $"ItemEditor_{itemId}";
        await ActivateTabAsync(WorkspaceTabKind.ItemEditor, tabId, tabTitle, "Pencil", true,
            () => new ItemEditorViewModel(this));
        if (ActiveTab is { Content: ItemEditorViewModel editor } tab && tab.TabId == tabId)
        {
            await editor.LoadAsync(itemId);
        }
    }

    private bool CanEditSelectedItem()
    {
        return Shell.SelectedItem is { } item && (!IsRemoteSession ||
                                                  (CanOpenItemEditor && Shell.IsSingleSelectionOrNone &&
                                                   (Shell.IsSearchSelectionActive || Shell.Sidebar.IsActiveSelected) &&
                                                   Guid.TryParse(item.ItemId, out _)));
    }

    private async Task EditSelectedItemAsync()
    {
        if (!CanOpenItemEditor)
        {
            Report("当前远程书库未提供题录详情。");
            return;
        }

        if (!Shell.IsSearchSelectionActive && !Shell.Sidebar.IsActiveSelected)
        {
            Report("回收站中的题录不可编辑。");
            return;
        }

        if (Shell.SelectedItems.Count > 1)
        {
            Report("编辑元数据仅支持单选，请只选中一个题录。");
            return;
        }

        LibraryItemViewModel? item = Shell.SelectedItem;
        if (item is null || (IsRemoteSession && !Guid.TryParse(item.ItemId, out _)))
        {
            Report("请先选择一个题录。");
            return;
        }

        await OpenExistingItemEditorAsync(item.ItemId, BuildItemWorkspaceTabTitle("编辑题录", item.Title));
    }

    private Task OpenItemEditorTabAsync()
    {
        if (CanOpenItemEditor && Workspace.ActivateKind(WorkspaceTabKind.ItemEditor))
        {
            return Task.CompletedTask;
        }

        return EditSelectedItemAsync();
    }

    private async Task RunSelectedItemOcrAsync()
    {
        bool canRunOcr = IsRemoteSession
            ? Shell.IsSearchSelectionActive || Shell.Sidebar.IsActiveSelected
            : Shell.CanModifyLibraryItems;
        if (!canRunOcr)
        {
            Report("回收站中的题录不可运行 OCR。");
            return;
        }

        IReadOnlyList<LibraryItemViewModel> items = Shell.SelectedItems.Count > 0
            ? Shell.SelectedItems.ToArray()
            : Shell.SelectedItem is not null
                ? [Shell.SelectedItem]
                : Array.Empty<LibraryItemViewModel>();
        if (items.Count == 0)
        {
            Report("请先选择题录。");
            return;
        }

        int generation = LibraryGeneration;
        await ActivateTabAsync(WorkspaceTabKind.Library, "Library", LibraryTabTitle, "Database", false, () => Shell);
        if (generation != LibraryGeneration)
        {
            return;
        }

        if (!IsRemoteSession)
        {
            await Shell.RunOcrBatchAsync(items);
            return;
        }

        ILibraryUseCases useCases = await UseCasesAsync();
        if (!IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (!useCases.Capabilities.OcrQueue)
        {
            ReportError($"OCR 队列不可用：{SessionErrorCodes.CapabilityUnavailable}");
            return;
        }

        int enqueued = 0;
        int skipped = 0;
        List<string> failures = [];
        foreach (LibraryItemViewModel item in items)
        {
            if (!Guid.TryParse(item.DocumentInstanceId, out Guid documentId) || documentId == Guid.Empty)
            {
                skipped++;
                continue;
            }

            Result<DocumentOcrEnqueueResult> result = await useCases.OcrQueue.EnqueueDocumentOcrAsync(
                new DocumentOcrEnqueueRequest(new DocumentInstanceId(documentId),
                    Priority: DocumentOcrPriority.BatchCollection));
            if (!IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (result.IsSuccess)
            {
                enqueued++;
            }
            else
            {
                failures.Add($"{item.Title}：{result.ErrorMessage ?? result.ErrorCode}");
            }
        }

        string summary = $"所选题录 OCR：成功入队 {enqueued}，失败 {failures.Count}，无可用文档 {skipped}。";
        if (failures.Count > 0)
        {
            ReportError($"{summary}{string.Join("；", failures)}");
        }
        else
        {
            Report(summary);
        }
    }

    private Task ActivateExistingTabAsync(WorkspaceTabKind kind)
    {
        Workspace.ActivateKind(kind);
        return Task.CompletedTask;
    }

    public async Task OpenSyncCenterAsync()
    {
        await ActivateTabAsync(WorkspaceTabKind.SyncCenter, "SyncCenter", "同步中心", "RefreshCw", true, () => Snapshot);
        await Snapshot.RefreshAsync();
    }

    private void RefreshSyncDescriptors()
    {
        bool busy = _snapshot?.OperationState is UseCases.Snapshots.SnapshotOperationState.Validating
            or UseCases.Snapshots.SnapshotOperationState.Publishing
            or UseCases.Snapshots.SnapshotOperationState.Exporting
            or UseCases.Snapshots.SnapshotOperationState.CheckingIncoming
            or UseCases.Snapshots.SnapshotOperationState.InspectingBranch
            or UseCases.Snapshots.SnapshotOperationState.Applying;
        foreach (UiCommandDescriptor descriptor in new[]
                 {
                     PublishSnapshotDescriptor, ExportSnapshotPackageDescriptor, ReceiveSnapshotDescriptor,
                     OpenSnapshotPackageDescriptor
                 })
        {
            descriptor.Enabled = !busy;
            descriptor.DisabledReason = busy ? "同步操作进行中，请等待完成。" : string.Empty;
        }
    }


    /// <summary>
    /// Runs the single-entry BibLaTeX import into the item editor. Returns true only
    /// when an entry was mapped and applied; failures and cancellations return false
    /// so the caller can keep the current editor state and its status message.
    /// </summary>
    public async Task<bool> ImportBiblatexTextIntoEditorAsync(string text, string? bibFileDirectory,
        ItemId? targetItemId)
    {
        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        LibraryImportOrchestrator orchestrator = await ImportOrchestratorAsync();
        Result<BiblatexImportApplyResult?> result =
            await Task.Run(() =>
                orchestrator.ImportBiblatexTextAsync(text, bibFileDirectory, targetItemId, services.LifetimeToken));
        if (!IsCurrentLibraryContext(services, generation))
        {
            return false;
        }

        if (result.IsFailure)
        {
            ReportError($"BibLaTeX 导入失败：{result.ErrorCode} {result.ErrorMessage}");
            return false;
        }

        if (result.Value is null)
        {
            Report("已取消 BibLaTeX 导入。");
            return false;
        }

        BiblatexImportApplyResult applied = result.Value;
        Report(applied.StatusMessage);
        await Shell.ApplyChangeSetAsync(applied.CreatedItemIds.Concat(applied.UpdatedItemIds)
            .Select(ItemId.Parse).ToArray());
        if (targetItemId is { } existingItemId)
        {
            await EditItemByIdAsync(existingItemId.ToString());
        }
        else if (applied.CreatedItemIds is [string createdId, ..])
        {
            await EditItemByIdAsync(createdId);
        }

        return true;
    }

    private async Task ImportBiblatexBatchAsync()
    {
        int generation = LibraryGeneration;
        string? path = await FilePicker.OpenFileAsync("选择 BibLaTeX 文件", "BibLaTeX", ["*.bib"]);
        if (string.IsNullOrWhiteSpace(path) || generation != LibraryGeneration)
        {
            return;
        }

        if (IsRemoteSession)
        {
            ILibraryUseCases useCases = await UseCasesAsync();
            string text = await File.ReadAllTextAsync(path);
            if (!IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            Result<LibraryBiblatexImportTextResult> imported =
                await useCases.ItemLifecycle.ImportBiblatexTextAsync(text);
            if (!IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (imported.IsFailure)
            {
                ReportError($"BibLaTeX 批量导入失败：{imported.ErrorMessage}");
                return;
            }

            LibraryBiblatexImportTextResult summary = imported.Value;
            Report(
                $"BibLaTeX 导入完成：新建 {summary.CreatedCount} 条，更新 {summary.UpdatedCount} 条，跳过 {summary.SkippedCount} 条。");
            await Shell.RefreshItemsAsync();
            if (IsCurrentSnapshotUseCases(useCases, generation))
            {
                await RefreshOpenItemEditorsAsync(summary.AffectedItemIds, null);
            }

            return;
        }

        HostServices services = await ServicesAsync();
        LibraryImportOrchestrator orchestrator = await ImportOrchestratorAsync();
        Result<BiblatexImportApplyResult?> result =
            await Task.Run(() => orchestrator.ImportBiblatexFileAsync(path, services.LifetimeToken));
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (result.IsFailure)
        {
            Report($"BibLaTeX 批量导入失败：{result.ErrorCode} {result.ErrorMessage}");
            return;
        }

        if (result.Value is null)
        {
            Report("已取消 BibLaTeX 批量导入。");
            return;
        }

        Report(result.Value.StatusMessage);
        await Shell.ApplyChangeSetAsync(result.Value.CreatedItemIds.Concat(result.Value.UpdatedItemIds)
            .Select(ItemId.Parse).ToArray());
    }

    private async Task ExportBiblatexAsync()
    {
        IReadOnlyList<ItemId> ids = GetSelectedItemIds();
        if (ids.Count == 0)
        {
            Report("请先选择一个或多个题录。");
            return;
        }

        int generation = LibraryGeneration;
        Result<string>? text = await GetBiblatexAsync(ids, generation);
        if (text is null)
        {
            return;
        }

        if (text.IsFailure)
        {
            Report($"BibLaTeX 导出失败：{text.ErrorCode} {text.ErrorMessage}");
            return;
        }

        string? path = await FilePicker.SaveFileAsync(
            "导出 BibLaTeX",
            ids.Count == 1 ? "export.bib" : "export-batch.bib",
            "BibLaTeX",
            ["*.bib"]);
        if (string.IsNullOrWhiteSpace(path) || generation != LibraryGeneration)
        {
            return;
        }

        await File.WriteAllTextAsync(path, text.Value, new System.Text.UTF8Encoding(false));
        Report($"已导出 {ids.Count} 条 BibLaTeX 到 {path}");
    }

    private async Task CopyBiblatexAsync()
    {
        IReadOnlyList<ItemId> ids = GetSelectedItemIds();
        if (ids.Count == 0)
        {
            Report("请先选择一个或多个题录。");
            return;
        }

        int generation = LibraryGeneration;
        Result<string>? text = await GetBiblatexAsync(ids, generation);
        if (text is null)
        {
            return;
        }

        if (text.IsFailure)
        {
            Report($"BibLaTeX 复制失败：{text.ErrorCode} {text.ErrorMessage}");
            return;
        }

        await Clipboard.SetTextAsync(text.Value);
        Report($"已复制 {ids.Count} 条 BibLaTeX 到剪贴板。");
    }

    private async Task<Result<string>?> GetBiblatexAsync(IReadOnlyList<ItemId> ids, int generation)
    {
        if (IsRemoteSession)
        {
            ILibraryUseCases useCases = await UseCasesAsync();
            Result<string> text = await useCases.ItemLifecycle.ExportBiblatexAsync(ids);
            return IsCurrentSnapshotUseCases(useCases, generation) ? text : null;
        }

        HostServices services = await ServicesAsync();
        Result<string> exported = await Task.Run(() => services.BiblatexImport.ExportItemsAsync(ids));
        return IsCurrentLibraryContext(services, generation) ? exported : null;
    }

    private async Task RunRemoteFullTranslationAsync()
    {
        if (!Shell.IsSearchSelectionActive && !Shell.Sidebar.IsActiveSelected)
        {
            Report("请选择可翻译的活动题录。");
            return;
        }

        string?[] selectedDocuments = Shell.HasBatchSelection
            ? Shell.SelectedItems.Select(item => item.DocumentInstanceId).ToArray()
            : [Shell.SelectedItem?.DocumentInstanceId];
        DocumentInstanceId[] documents = selectedDocuments.Where(id => Guid.TryParse(id, out _))
            .Select(id => DocumentInstanceId.Parse(id!)).Distinct().ToArray();
        if (documents.Length == 0)
        {
            Report("所选内容没有可翻译的文档。");
            return;
        }

        int generation = LibraryGeneration;
        ILibraryUseCases useCases = await UseCasesAsync();
        LibraryFullTranslationEnqueueResult? first = null;
        int started = 0;
        string? error = null;
        foreach (DocumentInstanceId document in documents)
        {
            Result<LibraryFullTranslationEnqueueResult> result =
                await useCases.ItemLifecycle.StartFullTranslationAsync(document);
            if (!IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (result.IsSuccess)
            {
                first ??= result.Value;
                started++;
            }
            else
            {
                error ??= result.ErrorMessage ?? result.ErrorCode ?? "未知错误";
            }
        }

        if (first is not null && useCases.Capabilities.OcrQueue)
        {
            OcrQueue.FocusedTaskId = first.TaskId.ToString();
            OcrQueue.SelectedTaskTabIndex =
                first.Status == nameof(Patchouli.Core.Translation.TranslationRunLifecycle.Running)
                    ? 0
                    : 1;
            OcrQueue.SelectedTaskType = "全部任务";
            await OpenOcrQueueAsync();
        }

        if (!IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (error is null)
        {
            Report($"已启动 {started} 个文档的全文翻译。");
        }
        else
        {
            ReportError($"全文翻译已启动 {started} 个文档，失败 {documents.Length - started} 个：{error}");
        }
    }

    private IReadOnlyList<ItemId> GetSelectedItemIds()
    {
        if (Shell.HasBatchSelection)
        {
            return Shell.SelectedItems.Select(static item => ItemId.Parse(item.ItemId)).ToArray();
        }

        return Shell.SelectedItem is null
            ? Array.Empty<ItemId>()
            : new[] { ItemId.Parse(Shell.SelectedItem.ItemId) };
    }


    private async Task CopyCslBibliographyAsync()
    {
        IReadOnlyList<ItemId> itemIds = GetSelectedItemIds();
        if (itemIds.Count == 0)
        {
            Report("请先选择题录。");
            return;
        }

        ILibraryUseCases useCases = await UseCasesAsync();
        int generation = LibraryGeneration;
        Result<CslRenderResult> rendered =
            await useCases.Citations.RenderBibliographyAsync(new CslRenderRequest(itemIds));
        if (!IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (rendered.IsFailure)
        {
            Report($"CSL 题录生成失败：{rendered.ErrorCode} {rendered.ErrorMessage}");
            return;
        }

        await Clipboard.SetTextAsync(rendered.Value.RenderedText);
        string warning = rendered.Value.Warnings.Count > 0
            ? $"，warnings: {string.Join("; ", rendered.Value.Warnings)}"
            : "";
        string itemDesc = itemIds.Count > 1 ? $"{itemIds.Count} 条题录" : "题录";
        Report($"已复制 {itemDesc} CSL：{rendered.Value.StyleDisplayName}{warning}");
    }

    private async Task ExportSelectedItemBibliographyAsync()
    {
        IReadOnlyList<ItemId> itemIds = GetSelectedItemIds();
        if (itemIds.Count == 0)
        {
            Report("请先选择题录。");
            return;
        }

        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        Result<CslRenderResult> rendered =
            await Task.Run(() => services.CslRenderer.RenderAsync(new CslRenderRequest(itemIds)));
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (rendered.IsFailure)
        {
            Report($"题录导出失败：{rendered.ErrorCode} {rendered.ErrorMessage}");
            return;
        }

        await Clipboard.SetTextAsync(rendered.Value.RenderedHtml);
        string itemDesc = itemIds.Count > 1 ? $"{itemIds.Count} 条题录" : "题录";
        Report($"已导出 {itemDesc} HTML 到剪贴板：{rendered.Value.StyleDisplayName}");
    }

    private async Task ActivateTabAsync(WorkspaceTabKind kind, string tabId, string title, string iconName,
        bool isClosable,
        Func<ViewModelBase> contentFactory)
    {
        Workspace.OpenOrActivate(kind, tabId, title, iconName, isClosable, contentFactory);
        await Layout.WaitForNavigationAsync();
    }

    private async Task CloseTabAsync(WorkspaceTabKind kind)
    {
        await Workspace.CloseKindAsync(kind);
    }

    private async Task CloseSettingsTabAsync()
    {
        if (_settingsViewModel is not null && !await _settingsViewModel.ConfirmLeaveMcpAsync())
        {
            return;
        }

        if (_settingsViewModel?.HasDirtySections == true)
        {
            _settingsViewModel.GlobalStatus = "设置有未保存的更改；请先保存或放弃后再关闭设置。";
            return;
        }

        await Workspace.CloseKindAsync(WorkspaceTabKind.Settings);
    }

    private Task<bool> ConfirmWorkspaceNavigationAsync(WorkspaceTabViewModel? target)
    {
        return Layout.ActiveTab?.Content is SettingsViewModel settings && target?.Content != settings
            ? settings.ConfirmLeaveMcpAsync()
            : Task.FromResult(true);
    }

    internal Task<bool> ConfirmMcpSettingsBeforeExitAsync()
    {
        return _settingsViewModel?.ConfirmLeaveMcpAsync() ?? Task.FromResult(true);
    }

    private async Task CloseTabAsync(string tabId)
    {
        await Workspace.CloseAsync(tabId);
    }

    public async Task ExportEvidenceMarkdownToFileAsync(string versionedUri, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(versionedUri))
        {
            Report("请先选择一个可导出的版本化证据 URI。");
            SearchEvidence.Output = "ERROR validation_failed: Versioned evidence URI is required.";
            SearchEvidence.RaiseOutput();
            return;
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            Report("请选择 Evidence Markdown 导出路径。");
            SearchEvidence.Output = "ERROR validation_failed: Export path is required.";
            SearchEvidence.RaiseOutput();
            return;
        }

        PatchouliNavigationParseResult parsed = PatchouliUriNavigationParser.ParseInput(versionedUri);
        if (!parsed.IsSuccess || parsed.Target is not { Kind: PatchouliNavigationKind.TextPage } target)
        {
            Report("无法解析版本化证据 URI。");
            SearchEvidence.Output = "ERROR validation_failed: Invalid versioned evidence URI.";
            SearchEvidence.RaiseOutput();
            return;
        }

        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        Result<EvidencePageText> markdown = await Task.Run(() => services.VersionedEvidenceReader.GetBoxTextAsync(
            DocumentInstanceId.Parse(target.ResourceId),
            (target.PageIndex ?? 0) + 1,
            target.RevisionId,
            target.BoxId));
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (markdown.IsFailure)
        {
            string message = $"ERROR {markdown.ErrorCode}: {markdown.ErrorMessage}";
            SearchEvidence.Output = message;
            SearchEvidence.RaiseOutput();
            Report(message);
            return;
        }

        string? directory = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(targetPath, markdown.Value.Markdown);
        SearchEvidence.Markdown = markdown.Value.Markdown;
        SearchEvidence.Output = $"Exported Evidence Markdown: {targetPath}";
        SearchEvidence.RaiseMarkdown();
        SearchEvidence.RaiseOutput();
        Report(SearchEvidence.Output);
        await LogOperationAsync("export_evidence_markdown", SearchEvidence.Output);
    }

    private static bool IsPathUnderRoot(string path, string rootPath)
    {
        string fullPath = Path.GetFullPath(path);
        string fullRoot = EnsureTrailingDirectorySeparator(rootPath);
        return string.Equals(fullPath, Path.GetFullPath(rootPath), StringComparison.OrdinalIgnoreCase)
               || fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureTrailingDirectorySeparator(string path)
    {
        string fullPath = Path.GetFullPath(path);
        return fullPath.EndsWith(Path.DirectorySeparatorChar)
            ? fullPath
            : fullPath + Path.DirectorySeparatorChar;
    }
}

public sealed partial class PdfWorkspaceViewModel
{
    internal void UseRemoteBookSearch()
    {
        _runBookSearchCommand = new AsyncCommand(RunRemoteBookSearchAsync);
    }

    private async Task RunRemoteBookSearchAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        ResetBookSearchState();
        string query = BookSearchQuery.Trim();
        if (query.Length == 0)
        {
            BookSearchStatusText = "请输入搜索词。";
            return;
        }

        if (!TryGetDocumentInstanceId(out DocumentInstanceId documentId))
        {
            BookSearchStatusText = "当前题录没有可搜索的文档。";
            return;
        }

        int generation = Volatile.Read(ref _bookSearchGeneration);
        int libraryGeneration = _main.LibraryGeneration;
        CancellationToken token = ReplaceBookSearchCancellation().Token;
        IsBookSearchRunning = true;
        BookSearchStatusText = "正在搜索全书…";
        try
        {
            ILibraryUseCases useCases = await _main.UseCasesAsync();
            if (!_main.IsCurrentSnapshotUseCases(useCases, libraryGeneration))
            {
                return;
            }

            List<BookSearchResultViewModel> matches = new();
            string? cursor = null;
            string indexStatus;
            int matchedPages = 0;
            do
            {
                Result<LibrarySearchPage> page = await useCases.Search.SearchAsync(
                    new LibraryFullTextSearchRequest(query, documentId, BookSearchPageSize, cursor), token);
                token.ThrowIfCancellationRequested();
                if (!_main.IsCurrentSnapshotUseCases(useCases, libraryGeneration) ||
                    generation != Volatile.Read(ref _bookSearchGeneration) ||
                    !TryGetDocumentInstanceId(out DocumentInstanceId current) || current != documentId)
                {
                    return;
                }

                if (page.IsFailure)
                {
                    BookSearchStatusText = $"全书搜索失败：{page.ErrorMessage}";
                    Status = BookSearchStatusText;
                    return;
                }

                matchedPages += page.Value.Results.Count;
                foreach (SearchPageResult hit in page.Value.Results)
                {
                    foreach (SearchMatchedUnit unit in hit.MatchedUnits.Where(unit => unit.IsMatch))
                    {
                        SearchMatchedUnitViewModel row = new(unit.UnitId.ToString(), unit.Text, unit.BoxType,
                            unit.Ordinal, true, hit.DocumentInstanceId, hit.PageIndex, unit.BoxId, unit.TreeRevisionId);
                        matches.Add(new BookSearchResultViewModel(row, query, hit.PageLabel, matches.Count));
                    }
                }

                cursor = page.Value.NextCursor;
                indexStatus = page.Value.IndexStatus;
            } while (cursor is not null);

            ReplaceBookSearchResults(matches);
            BookSearchStatusText = matches.Count == 0 ? "没有命中结果。" : $"{matches.Count} 处 · {matchedPages} 页";
            if (indexStatus != SearchIndexStatusValue.Current)
            {
                BookSearchStatusText += $"（索引状态：{indexStatus}）";
            }

            Status = BookSearchStatusText;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (generation == Volatile.Read(ref _bookSearchGeneration))
            {
                IsBookSearchRunning = false;
            }
        }
    }
}
