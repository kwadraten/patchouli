using Patchouli.Core.Bibliography;
using Patchouli.Core.Agents;
using Patchouli.Core.Bibliography.MetadataLookup;
using Patchouli.Core.Cli;
using Patchouli.Core.Credentials;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Csl;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Operations;
using Patchouli.Core.Pagination;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Core.Time;
using Patchouli.Core.Translation;
using Patchouli.Core.Update;
using Patchouli.Core.View;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Agents;
using Patchouli.Infrastructure.Bibliography.Biblatex;
using Patchouli.Infrastructure.Bibliography.MetadataLookup;
using Patchouli.Infrastructure.Cli;
using Patchouli.Infrastructure.Credentials;
using Patchouli.Infrastructure.Csl;
using Patchouli.Infrastructure.Coordinates;
using Patchouli.Infrastructure.Conflicts;
using Patchouli.Infrastructure.Database;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.Documents.Translations;
using Patchouli.Infrastructure.Files;
using Patchouli.Infrastructure.Import;
using Patchouli.Infrastructure.Layout;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Migrations;
using Patchouli.Infrastructure.Ocr;
using Patchouli.Infrastructure.Ocr.MinerU;
using Patchouli.Infrastructure.Ocr.NdlKoten;
using Patchouli.Infrastructure.Ocr.NdlLite;
using Patchouli.Infrastructure.Ocr.RapidOcr;
using Patchouli.Infrastructure.Operations;
using Patchouli.Infrastructure.Rendering;
using Patchouli.Infrastructure.Search;
using Patchouli.Infrastructure.Settings;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.Infrastructure.Update;
using Patchouli.Infrastructure.Workflows;
using Patchouli.Mcp;
using Patchouli.UseCases.Citations;
using Patchouli.Extensions.Contracts;
using Patchouli.Ocr;
using Patchouli.Ocr.MinerU;
using Patchouli.Core.Search;
using Patchouli.Host.Caching;
using Patchouli.Host.Downloads;
using Patchouli.Host.Agents;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Mcp;
using Patchouli.Host.Metadata;
using Patchouli.Host.Network;
using Patchouli.Host.Translation;
using Patchouli.Host.Extensions;
using Patchouli.Host.Ocr;
using Patchouli.Host.PdfText;
using Patchouli.Host.Settings;
using Patchouli.UI;
using Patchouli.Llm;
using System.Collections.Generic;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices : UI.Device.IDevicePluginStore
{
    private static readonly Action<Exception, string, string?> FallbackUnexpectedExceptionReporter =
        static (exception, boundary, operation) =>
            System.Diagnostics.Trace.WriteLine(
                $"Patchouli unexpected error at {boundary}/{operation}: {exception}");

    private readonly OcrRunEngine _ocrEngine;
    private readonly PageRenderService _pageRenderService;
    private readonly HostLibraryServices _libraryServices;
    private readonly OnnxDocumentLayoutDetector _documentLayoutDetector = new();
    private readonly Action<Exception, string, string?> _reportUnexpectedException;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly object _shutdownGate = new();
    private readonly object _settingsCommitGate = new();

    private readonly Dictionary<string, long> _appliedSettingsCommitSequences =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly bool _ownsPluginApi;
    private readonly bool _ownsPluginStore;

    private long _metadataLookupApplyGeneration;
    private Task _metadataLookupApplyTask = Task.CompletedTask;
    private Task? _shutdownTask;
    private readonly IAppLogger _logger;
    private LlmAppSettings _llmSettings;
    private AgentIntegrationAppSettings _agentSettings;
    private HttpClient? _cslCatalogHttpClient;

    private readonly HttpMessageInvoker _extensionHttpInvoker;
    private readonly HttpMessageInvoker _llmHttpInvoker;

    private HttpClient? _ndlKotenModelHttpClient;
    private HttpClient? _ndlLiteModelHttpClient;
    private HttpClient? _rapidOcrModelHttpClient;

    private readonly HttpClient _layoutModelHttpClient;
    private readonly HttpClient _updateApiHttpClient;
    private readonly HttpClient _updateDownloadHttpClient;
    private readonly HttpClient _pluginCatalogHttpClient;
    private readonly HttpClient _pluginDownloadHttpClient;
    private readonly HttpClient _minerUHttpClient;
    private readonly HostHttpClientFactory _httpClients;
    private readonly IHttpTransportPolicy _transportPolicy;
    private NetworkAppSettings _networkSettings;
    private IAppSettingsStore? _observedSettingsStore;

    private IReadOnlyList<Core.Bibliography.MetadataLookup.MetadataSourcePreference>
        _metadataLookupPreferences = [];

    private HostServices(string runtimeDatabasePath, PatchouliAppSettings settings, string settingsPath,
        IAppLogger logger, Action<Exception, string, string?>? reportUnexpectedException = null,
        IHostActivityTracker? activityTracker = null, HostOcrCompositionOptions? ocrComposition = null,
        IAppPaths? appPaths = null, HostInfrastructureOptions? infrastructure = null)
    {
        _logger = logger;
        Credentials = new CredentialStore(settingsPath);
        _networkSettings = settings.Network.Normalize();
        _transportPolicy = infrastructure?.HttpTransportPolicy ?? new HttpTransportPolicy(_networkSettings,
            async cancellationToken =>
            {
                Result<string> secret = await Credentials
                    .GetActiveSecretForProviderAsync(ProviderIds.NetworkProxy, cancellationToken)
                    .ConfigureAwait(false);
                return secret.IsSuccess ? secret.Value : null;
            });
        _httpClients = new HostHttpClientFactory(infrastructure?.HttpHandlerFactory, _transportPolicy);
        HostHttpClientFactory httpClients = _httpClients;
        NetworkConnectionTest = new NetworkConnectionTestService(_transportPolicy);
        _minerUHttpClient = httpClients.CreateClient(HostHttpPurpose.MinerU);
        _extensionHttpInvoker = httpClients.CreateExtensionInvoker();
        // LLM calls use the subscription transport shape: proxy policy applied, redirects never
        // followed, so OAuth/subscription headers cannot be forwarded onto another authority.
        _llmHttpInvoker = httpClients.CreateTransportInvoker(HostHttpPurpose.Subscription);
        _layoutModelHttpClient = httpClients.CreateClient(HostHttpPurpose.LayoutModel);
        _updateApiHttpClient = httpClients.CreateClient(HostHttpPurpose.UpdateApi);
        _updateDownloadHttpClient = httpClients.CreateClient(HostHttpPurpose.UpdateDownload);
        _pluginCatalogHttpClient = httpClients.CreateClient(HostHttpPurpose.PluginCatalog);
        _pluginDownloadHttpClient = httpClients.CreateClient(HostHttpPurpose.PluginDownload);
        _reportUnexpectedException = reportUnexpectedException ?? FallbackUnexpectedExceptionReporter;
        ActivityTracker = activityTracker;
        RuntimeDatabasePath = runtimeDatabasePath;
        StartupSettings = settings;
        _llmSettings = settings.Llm;
        _agentSettings = settings.Agents;
        AgentPlatformEnvironment = new PlatformAgentEnvironment();
        AgentProcessRunner = infrastructure?.ProcessRunner ?? new SystemProcessRunner();
        AgentInstallOffers = new AgentRegistryInstallOfferProvider(AgentRegistryLocations.Resolve(),
            AgentPlatformEnvironment);
        AgentDetection = new AgentDetectionService(AgentProcessRunner, AgentPlatformEnvironment, AgentInstallOffers);
        AgentWorkspace = AgentWorkspaceLocator.FromRuntimeDatabase(runtimeDatabasePath);
        AgentSkills = new AgentSkillService();
        AgentLauncher = new AgentLaunchService(AgentDetection, AgentWorkspace, AgentSkills);
        AgentMcpConfig = new AgentMcpConfigService();
        AppStorageLocations storagePaths = (appPaths ?? new PlatformAppPaths()).Resolve();
        OcrStorage = OcrStorageLocations.FromResolved(storagePaths);
        ExtensionFiles = new ExtensionManagedFileService(OcrStorage.ModelsRoot, OcrStorage.ModelDirectoryFor,
            httpClients.CreateTransportInvoker(HostHttpPurpose.Extension));
        DownloadTasks = new DownloadTaskService();
        LayoutModelDownload =
            new LayoutModelDownloadService(_layoutModelHttpClient, OcrStorage.GetLayoutModelPath, DownloadTasks);
        ConnectionFactory = new SqliteConnectionFactory(runtimeDatabasePath);
        Clock = infrastructure?.Clock ?? new SystemClock();
        BlockingOperations = new BlockingOperationService(ConnectionFactory, Clock);
        MigrationRunner = new MigrationRunner(ConnectionFactory, Path.Combine(AppContext.BaseDirectory, "migrations"));
        _libraryServices = new HostLibraryServices(ConnectionFactory, Clock, _reportUnexpectedException);
        _cslCatalogHttpClient = httpClients.CreateClient(HostHttpPurpose.CslCatalog);
        CslCatalog = new CslStyleCatalog(ConnectionFactory, _cslCatalogHttpClient);
        CslStore = new CslStyleStore(ConnectionFactory, Clock, blockingOperations: BlockingOperations,
            revisions: LibraryRevisions);
        CslItemMapper = new CslItemMapper();
        CslRenderer = new CslRenderer(Items, CslStore, CslItemMapper);
        ItemTypeProfiles = new CslItemTypeProfileService();
        ItemTypeInference = new ItemTypeInferenceService(ConnectionFactory, Clock, ItemTypeProfiles, Items);
        _metadataLookupPreferences = ToMetadataLookupPreferences(settings.MetadataLookup);
        // The extension registry below supplies active metadata sources at call time.
        MetadataSources = new MetadataSourceRegistry([]);
        LibrarySettings = new LibrarySettingStore(ConnectionFactory);
        LibrarySettingRecords = new LibrarySettingRecordService(LibrarySettings, Clock);
        LibrarySettingCoordinator = new LibrarySettingCoordinator(LibrarySettings, LibrarySettingRecords);
        Files = new FileAssetService(ConnectionFactory, Library, Clock, revisions: LibraryRevisions);
        INativeFileAccessAdapter? nativeAdapter = OperatingSystem.IsMacOS()
            ? new MacOSNativeFileAccessAdapter()
            : null;
        FileSearchRootAccess = new FileSearchRootAccess(nativeAdapter,
            settings.FileScanning.ExclusionPatterns);
        AppSettingsDeviceRootBindingStore rootBindings = new(settingsPath);
        FileResolution = new FileResolutionService(ConnectionFactory, Library, Clock,
            blockingOperations: BlockingOperations, rootAccess: FileSearchRootAccess, rootBindings: rootBindings,
            revisions: LibraryRevisions);
        HostPdfServices pdf = infrastructure?.Pdf ?? HostPdfServices.CreateDefault();
        PdfPreviewRenderer = pdf.PreviewRenderer;
        // The render cache is built before the document service so document removal and item
        // purge can clear its per-document directory (issue #57).
        _pageRenderService = new PageRenderService(ConnectionFactory, Library, FileResolution,
            pdf.Renderer, Clock, Path.Combine(storagePaths.CacheDirectory, "page-renders"),
            FileSearchRootAccess,
            diskCacheByteLimit: settings.RenderCache.DiskLimitBytes,
            pngQuality: settings.RenderCache.PngQuality);
        PageRenders = _pageRenderService;
        CacheMaintenance = new CacheMaintenanceService(_pageRenderService, OcrStorage);
        Documents = new DocumentInstanceService(ConnectionFactory, Clock, LibraryRevisions, PageRenders);
        BiblatexHelper = new BiblatexHelperClient();
        BiblatexImport = new BiblatexImportService(BiblatexHelper, Items, Files, Documents, activityTracker,
            LifetimeToken);
        ConflictActions = new ConflictActionExecutorRegistry(
        [
            new FileConflictActionExecutor(FileResolution, ConflictCode.FileRelocationMultipleCandidates),
            new FileConflictActionExecutor(FileResolution, ConflictCode.SourceFileChangedOrBBoxBasisStale),
            new BiblatexConflictActionExecutor(ConflictCode.BiblatexItemFieldConflict),
            new BiblatexConflictActionExecutor(ConflictCode.BiblatexBatchLinkCandidates)
        ]);
        Pages = new PageService(ConnectionFactory, Clock);
        Markdown = new MarkdigMarkdownEngine();
        CompiledMarkdownCache = new CompiledMarkdownCache();
        DocumentTrees = new DocumentTreeService(ConnectionFactory, Clock, Markdown, LibraryRevisions,
            CompiledMarkdownCache);
        DocumentTreeEditor = (IDocumentTreeEditor)DocumentTrees;
        Overlaps = new OverlapProjectionService();
        DocumentMarkdown = new CachedDocumentMarkdownCompiler(
            new DocumentMarkdownCompiler(DocumentTrees, Markdown), CompiledMarkdownCache);
        PageTranslationCache pageTranslationCache = new();
        PageTranslations = new PageTranslationService(
            ConnectionFactory,
            DocumentTrees,
            DocumentMarkdown,
            Markdown,
            new CachedPageTranslationCompiler(
                new PageTranslationCompiler(ConnectionFactory, DocumentTrees, Markdown), pageTranslationCache),
            pageTranslationCache,
            Clock, LibraryRevisions);
        OcrPresets = new OcrPresetService(ConnectionFactory, Library, Clock);
        OcrSelections = new OcrPresetSelectionService(new OcrPresetSelectionStore(settingsPath), OcrPresets, Library);
        ModelPathValidator = new OcrModelPathValidator();
        OcrAdapterRegistry adapterRegistry = new();
        // Other engines route through the compiled-extension runtime.
        adapterRegistry.RegisterAdapter(new MinerUOcrAdapter());
        // Optional test/embedder adapters are registered last so an explicit dependency wins over
        // a product adapter with the same engine id. Production composition passes none.
        foreach (IRealOcrAdapter additionalAdapter in ocrComposition?.AdditionalOcrAdapters ?? [])
        {
            adapterRegistry.RegisterAdapter(additionalAdapter);
        }

        OcrAdapters = adapterRegistry;
        _ndlKotenModelHttpClient = httpClients.CreateClient(HostHttpPurpose.NdlKotenModel);
        NdlKotenModelDownload =
            new NdlKotenModelDownloadService(_ndlKotenModelHttpClient, OcrStorage.NdlKotenModelsDirectory,
                DownloadTasks);
        _ndlLiteModelHttpClient = httpClients.CreateClient(HostHttpPurpose.NdlLiteModel);
        NdlLiteModelDownload =
            new NdlLiteModelDownloadService(_ndlLiteModelHttpClient, OcrStorage.NdlLiteModelsDirectory, DownloadTasks);
        _rapidOcrModelHttpClient = httpClients.CreateClient(HostHttpPurpose.RapidOcrModel);
        RapidOcrModelDownload =
            new RapidOcrModelDownloadService(_rapidOcrModelHttpClient, OcrStorage.RapidOcrModelsDirectory,
                DownloadTasks);
        SourceFingerprintValidation = new SourceFingerprintValidationService();
        PageCoordinates = new PageCoordinateService(ConnectionFactory, SourceFingerprintValidation);
        SearchUnitBuilder searchUnitBuilder = new(ConnectionFactory, Clock, Markdown);
        SearchUnits = searchUnitBuilder;
        SearchIndex = new SearchIndexRebuilder(ConnectionFactory, Clock, activityTracker, LifetimeToken);
        OcrDocumentTreeImporter ocrTreeImporter = new(DocumentTrees);
        SearchProfileService searchProfiles = _libraryServices.SearchProfiles;
        SearchProfiles = searchProfiles;
        QueryRewriter = searchProfiles;
        Search = new SqliteSearchService(ConnectionFactory, searchProfiles);
        VersionedEvidenceReader =
            new VersionedEvidenceReader(ConnectionFactory, Library, DocumentTrees, DocumentMarkdown);
        MinerUImporter = new MinerUResultImporter(ConnectionFactory, Clock, ocrTreeImporter);
        ExtensionResources = new HostExtensionResources(() => LlmSettings, Credentials,
            _extensionHttpInvoker, _llmHttpInvoker);
        TranslationExtensions = new TranslationExtensionCatalog(
            DeviceExtensionRuntimeMigration.MigrateRuntime(runtimeDatabasePath, storagePaths.DataDirectory,
                _logger),
            () => LlmSettings, ExtensionResources, _logger);
        LayoutRecognition = new LayoutRecognitionService(TranslationExtensions, ExtensionFiles);
        ExtensionResources.BindLayoutRecognition(LayoutRecognition);
        // The lease registry pins engine and text-provider generations at queue acceptance.
        PdfTextLayerInputSource pdfTextLayerInputs = new(ConnectionFactory, FileResolution,
            FileSearchRootAccess, new SourceValidationService(), pdf.TextExtractor, PageRenders,
            _documentLayoutDetector);
        OcrExtensionEngineRuntime ocrEngineRuntime = new(TranslationExtensions, pdfTextLayerInputs,
            RecognizeBuiltInOcrRegionAsync, ExtensionFiles);
        OcrEngineRuntime = ocrEngineRuntime;
        // Preset pickers and execution share the runtime registration maps.
        OcrPresetCompositionService presetComposition = new(ocrEngineRuntime, TranslationExtensions,
            ExtensionFiles, () => LlmSettings, OcrStorage, settings.MinerU);
        OcrDefaults = new OcrPresetDefaults(OcrPresets, OcrStorage, () => LlmSettings,
            ocrEngineRuntime, (engineId, token) =>
                presetComposition.CaptureVersionAsync(engineId, null, cancellationToken: token));
        OcrEngineLeaseRegistry ocrEngineLeases = new(ocrEngineRuntime, OcrPresets.GetPresetVersionAsync);
        IOcrEngine pageOcrEngine = ocrComposition?.PageOcrEngine ?? new UnavailableOcrEngine();
        _ocrEngine = new OcrRunEngine(ConnectionFactory, Clock, Credentials.GetActiveSecretForProviderAsync,
            pageOcrEngine, searchUnitBuilder, ocrTreeImporter,
            adapterRegistry, PageRenders, PageCoordinates, MinerUImporter,
            configuration => (MinerUClientFactoryOverride ?? CreateMinerUClient)(configuration),
            OcrStorage.MinerUWorkDirectory,
            fileResolution: FileResolution, fileMaterialization: FileSearchRootAccess,
            revisions: LibraryRevisions, engineRuntime: ocrEngineRuntime);
        OcrQueueTaskExecutor ocrQueueExecutor = new(_ocrEngine, SearchUnits, SearchIndex,
            activityTracker, ocrEngineLeases);
        OcrQueueScheduler ocrQueueScheduler = new(
            async cancellationToken =>
            {
                Result<LibraryMetadata> library = await Library.GetCurrentLibraryAsync(cancellationToken);
                return library.IsFailure
                    ? Result<LibraryId>.Failure(library.ErrorCode!, library.ErrorMessage!)
                    : Result<LibraryId>.Success(library.Value.LibraryId);
            },
            Clock,
            ocrQueueExecutor,
            loopErrorLogger: exception =>
                _reportUnexpectedException(exception, "ocr-scheduler", "scheduler-loop"),
            activityTracker: activityTracker,
            engineLeases: ocrEngineLeases,
            allowDifferentPresetsConcurrent: async token =>
            {
                Result<OcrPresetSelections> selections = await OcrSelections.ReadStoredSelectionsAsync(token);
                return selections.IsSuccess && selections.Value.EnableDifferentOcrPresetsParallel;
            });
        Ocr = new QueuedOcrRunCoordinator(ocrQueueScheduler, _ocrEngine,
            () => LlmSettings.OcrSelection.ProviderId, ocrEngineRuntime);
        OcrCommands = new OcrCommandService(
            ocrQueueScheduler,
            _ocrEngine,
            OcrPresets,
            OcrDefaults,
            adapterRegistry,
            () => StartupSettings.OcrEngines.DocumentOcrEngine,
            ct => OcrSelections.ResolveStoredSelectionAsync(OcrScope.Document, ct));
        ExtensionDomains = new ExtensionDomainService(TranslationExtensions, Pages, PageRenders, DocumentTrees,
            ocrTreeImporter, Search);
        MetadataSources = new ExtensionMetadataRegistry(MetadataSources, () => TranslationExtensions.MetadataSources);
        MetadataLookup =
            new MetadataLookupService(Items, MetadataSources, ItemTypeInference, () => _metadataLookupPreferences);
        MetadataRuns = new MetadataRunService(MetadataLookup, LifetimeToken);
        TranslationRuns = new TranslationRunService(
            Pages,
            DocumentTrees,
            PageTranslations,
            () => LlmSettings,
            TranslationExtensions.Runner,
            TranslationExtensions.EnsureExtensionAsync,
            LifetimeToken);
        LogicalPageOcr = new LogicalPageOcrService(Ocr, DocumentTrees);
        DocumentPageMaps = new DocumentPageMapService(ConnectionFactory, Clock, Documents, Pages, DocumentTrees,
            LibraryRevisions);
        ChapterScanner = new ChapterScanService(Pages, DocumentTrees, DocumentMarkdown, Markdown);
        McpSettings = new McpServerSettingsService(settingsPath, Clock, BlockingOperations);
        PluginFiles = new Plugins.PluginManagedFileService(
            Path.Combine(storagePaths.DataDirectory, "models", "plugins"), _pluginDownloadHttpClient);
        Plugins = infrastructure?.PluginApi ?? new Plugins.HostPluginApi(
            Host.Plugins.PluginRegistry.RegistryPath(storagePaths.DataDirectory),
            reportException: (exception, operation) =>
                _reportUnexpectedException(exception, "plugins", operation),
            managedFiles: PluginFiles);
        _ownsPluginApi = infrastructure?.PluginApi is null;
        ManagedFileInventory = new ManagedFileInventoryService(TranslationExtensions,
            ExtensionFiles, OcrStorage, Plugins as Plugins.IPluginManagedDefinitionSource, PluginFiles,
            _pageRenderService);
        PluginStore = infrastructure?.PluginStore ?? new Plugins.PluginStore(_pluginCatalogHttpClient,
            _pluginDownloadHttpClient, new Plugins.PluginStoreOptions
            {
                DataDirectory = storagePaths.DataDirectory
            }, downloads: DownloadTasks, registryChanged: pluginId => Task.Run(() =>
            {
                if (Plugins is Plugins.HostPluginApi liveApi)
                {
                    liveApi.RefreshRegistry();
                }
                else
                {
                    _ = Plugins.Mounts;
                }
            }), extensionActivator: (package, token) => TranslationExtensions.InstallAsync(package, token),
            extensionInstalledVersions: ReadInstalledExtensionVersionsAsync);
        _ownsPluginStore = infrastructure?.PluginStore is null;
        Mcp = new McpReadApi(
            ConnectionFactory, Search, PageCoordinates, CslStore, CslRenderer, Markdown, DocumentMarkdown,
            CompiledMarkdownCache, PageTranslations, DocumentPageMaps);
        McpWrites = new McpWriteApi(Items, BiblatexHelper, CslStore, PageTranslations, DocumentTrees,
            DocumentPageMaps, new LibraryCatalogService(ConnectionFactory, Library, Clock, LibraryRevisions));
        CliPath = new CliPathService();
        // Endpoint descriptions use the same live registries as execution.
        McpImplementationCatalog = new McpHostImplementationCatalogApi(
            OcrAdapters,
            () => StartupSettings.OcrEngines.DocumentOcrEngine,
            TranslationExtensions,
            MetadataSources,
            () => LlmSettings.Translation.EngineId,
            OcrEngineRuntime,
            ResolveSelectedDocumentOcrEngineAsync);
        // Every MCP client acts through the same MCP command surface: identical validation,
        // permissions, atomic write set and error vocabulary.
        McpCommands = new McpCommandService(Mcp, McpWrites, BiblatexImport, Items, VersionedEvidenceReader,
            permissionSettings: async cancellationToken =>
            {
                Result<McpServerSettings> permissions =
                    await McpSettings.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
                return permissions.IsSuccess
                    ? permissions.Value
                    : throw new InvalidOperationException(permissions.ErrorMessage);
            },
            ocrCommands: OcrCommands,
            translationRuns: new McpHostTranslationRunsApi(TranslationRuns),
            metadataRuns: new McpHostMetadataRunsApi(MetadataRuns),
            implementationCatalog: McpImplementationCatalog,
            pluginApi: Plugins);
        SnapshotPublisher = new SnapshotPublisher(Clock);
        SnapshotImporter = new SnapshotImporter(BlockingOperations);
        BranchInspection = new SnapshotBranchInspectionService(SnapshotImporter, ConnectionFactory, Library);
        SnapshotSyncSettingsStore snapshotSyncSettingsStore =
            new(runtimeDatabasePath, settingsPath, settings.Runtime.DefaultStagingRoot);
        SnapshotSync = new SnapshotSyncCoordinator(
            SnapshotPublisher,
            SnapshotImporter,
            BranchInspection,
            snapshotSyncSettingsStore,
            Clock,
            activityTracker,
            LifetimeToken);
        PurgeItems =
            new ItemPurgeService(ConnectionFactory, Clock, Library, snapshotSyncSettingsStore, LibraryRevisions,
                logger, PageRenders);
        FileAssetGc = new FileAssetGcService(ConnectionFactory, snapshotSyncSettingsStore, logger);
        PdfMetadata = pdf.Metadata;
        PdfDiscovery = new PdfDiscoveryService(FileSearchRootAccess, activityTracker, LifetimeToken);
        PdfImport = new PdfImportWorkflow(
            new ImportBatchWriter(ConnectionFactory, LibraryRevisions),
            pdf.Metadata,
            Clock,
            Library,
            itemTypeInferenceService: ItemTypeInference,
            activityTracker: activityTracker,
            hostLifetime: LifetimeToken,
            pageInfoReader: pdf.PageInfo,
            maxFailedPageRatio: settings.Import.MaxFailedPageRatio);
        FileHandlingBehaviorSettings =
            new FileHandlingBehaviorSettingsService(settingsPath, Clock);
        UpdateCheckSettings = new UpdateCheckSettingsService(settingsPath, Clock);
        UpdateSource = new GitHubReleaseSource(_updateApiHttpClient);
        UpdateCoordinator = new UpdateCoordinator(
            UpdateSource,
            UpdateCheckSettings,
            new UpdateDownloader(_updateDownloadHttpClient),
            new UpdateLauncher(),
            Clock,
            Core.BuildInfo.Version);
        CslLocalInstall = new CslLocalFileInstallService(CslStore);
        // One claim registry for add and the watcher; the committed-location
        // probe lets import recovery avoid moving a file the database already references.
        FileOperations = new FileOperationCoordinator();
        FileImport = new FileImportService(
            PdfImport,
            CslLocalInstall,
            FileHandlingBehaviorSettings,
            FileResolution,
            new FileFingerprintService(),
            new FileImportRecoveryStore(ConnectionFactory),
            Clock,
            FileOperations,
            new CommittedFileLocationLookup(ConnectionFactory));
        PageImageView = new PageImageViewService(Pages, DocumentTrees, PageRenders);
        McpVerification = new McpVerificationService(ConnectionFactory, Mcp);
        FirstRunWorkflow = new FirstRunWorkflow(Library, PdfDiscovery, PdfImport, BlockingOperations);
    }

    public string RuntimeDatabasePath { get; }
    public IHostActivityTracker? ActivityTracker { get; }
    public CancellationToken LifetimeToken => _lifetimeCancellation.Token;

    /// <summary>Settings whose effects are applied while this host is constructed.</summary>
    public PatchouliAppSettings StartupSettings { get; }

    /// <summary>
    ///     The live engine-per-scope device configuration of THIS host, read at each use: the
    ///     observed store's authoritative Current (which already reflects in-memory, unsaved
    ///     edits), falling back to the startup snapshot until a store is attached (headless
    ///     sessions never attach one). Preset materialization must never read a caller's value.
    /// </summary>
    public OcrEnginesAppSettings OcrEngineSettings =>
        (Volatile.Read(ref _observedSettingsStore)?.Current ?? StartupSettings).OcrEngines;

    /// <summary>Live LLM settings shared by OCR and translation without rebuilding the Library host.</summary>
    public LlmAppSettings LlmSettings => Volatile.Read(ref _llmSettings);

    /// <summary>
    /// The unified outbound transport policy (issue #56): every host HTTP client routes through it,
    /// honoring the persisted "Network" proxy mode, bypass list and credential-store password.
    /// Loopback transports never use it.
    /// </summary>
    public IHttpTransportPolicy HttpTransportPolicy => _transportPolicy;

    /// <summary>Live network/proxy settings applied to new outbound connections.</summary>
    public NetworkAppSettings NetworkSettings => Volatile.Read(ref _networkSettings);

    /// <summary>Non-UI connectivity probe; classifies proxy tunnel / TLS / DNS / connection / auth failures.</summary>
    public NetworkConnectionTestService NetworkConnectionTest { get; }

    /// <summary>
    /// Live-updates the proxy configuration for subsequent outbound requests and drops cached
    /// proxy credentials. Called when the "Network" settings section commits.
    /// </summary>
    public void UpdateNetworkSettings(NetworkAppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        NetworkAppSettings normalized = settings.Normalize();
        Volatile.Write(ref _networkSettings, normalized);
        _transportPolicy.Update(normalized);
    }

    public UI.Device.IDeviceTranslatorStore OpenTranslatorStore(CitationInterop.CitationInteropHost listener)
    {
        return new ZoteroConnector.TranslatorStore(listener.Translators ??
                                                   throw new InvalidOperationException(
                                                       "Translator storage is unavailable."), _pluginCatalogHttpClient);
    }

    /// <summary>
    /// Creates an outbound HTTP client with the host transport policy applied (issue #56).
    /// Callers own the returned client. Intended for UI-side services such as the agent installer
    /// and subscription sign-in; loopback transports must keep their own clients.
    /// </summary>
    public HttpClient CreateHttpClient(HostHttpPurpose purpose)
    {
        return _httpClients.CreateClient(purpose);
    }

    public McpServerHostDependencies CreateMcpServerHostDependencies(ICitationUseCases? citations = null,
        Patchouli.UseCases.Import.ILibraryImportUseCases? imports = null,
        Patchouli.UseCases.Catalog.ILibraryCatalogUseCases? catalog = null,
        Patchouli.UseCases.Browse.ILibraryBrowseUseCases? browse = null,
        Patchouli.UseCases.ItemRead.ILibraryItemReadUseCases? itemRead = null,
        Patchouli.UseCases.Documents.IDocumentPageReadUseCases? documentPageRead = null,
        Patchouli.UseCases.ItemWrite.ILibraryItemWriteUseCases? itemWrite = null,
        Patchouli.UseCases.Documents.IDocumentMapReadUseCases? documentMapRead = null,
        Patchouli.UseCases.Documents.ITranslationReadUseCases? translationRead = null,
        Patchouli.UseCases.Resources.IStyleReadUseCases? styleRead = null,
        Patchouli.UseCases.Resources.ILibraryAggregateReadUseCases? libraryAggregateRead = null,
        Patchouli.UseCases.Documents.IPageContentUseCases? pageContent = null,
        Patchouli.UseCases.Resources.ILegacyBibReadUseCases? legacyBibRead = null)
    {
        return new McpServerHostDependencies(McpSettings, BlockingOperations,
            new HostServicesMcpServerInstanceFactory(this, citations, imports, catalog, browse, itemRead,
                documentPageRead, itemWrite, documentMapRead, translationRead, styleRead, libraryAggregateRead,
                pageContent, legacyBibRead));
    }

    public OcrPresetCompositionService CreateOcrPresetCompositionService(MinerUAppSettings? minerUSettings = null)
    {
        return new OcrPresetCompositionService(OcrEngineRuntime, TranslationExtensions, ExtensionFiles,
            () => LlmSettings, OcrStorage, minerUSettings);
    }

    public OcrPresetCompositionService CreateOcrPresetCompositionService(
        UI.Device.DeviceMinerUPresetPreferences settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return CreateOcrPresetCompositionService(new MinerUAppSettings(settings.BaseUrl, settings.ModelVersion,
            settings.IsOcr, settings.EnableTable, settings.EnableFormula, settings.PollingTimeoutSeconds));
    }

    public void UpdateLlmSettings(LlmAppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Volatile.Write(ref _llmSettings, settings);
    }

    /// <summary>Live Agent integration settings shared by detection, launch and the settings UI.</summary>
    public AgentIntegrationAppSettings AgentSettings => Volatile.Read(ref _agentSettings);

    public void UpdateAgentSettings(AgentIntegrationAppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Volatile.Write(ref _agentSettings, settings);
        AgentDetection.InvalidateCache();
    }

    public PlatformAgentEnvironment AgentPlatformEnvironment { get; }
    public IProcessRunner AgentProcessRunner { get; }
    public IAgentInstallOfferProvider AgentInstallOffers { get; }
    public AgentDetectionService AgentDetection { get; }
    public AgentWorkspaceLocator AgentWorkspace { get; }
    public AgentSkillService AgentSkills { get; }
    public AgentLaunchService AgentLauncher { get; }
    public AgentMcpConfigService AgentMcpConfig { get; }

    public SqliteConnectionFactory ConnectionFactory { get; }
    public IClock Clock { get; }
    public IBlockingOperationService BlockingOperations { get; }
    public MigrationRunner MigrationRunner { get; }
    public ILibraryIdentityService Library => _libraryServices.Identity;
    public ILibraryRevisionService LibraryRevisions => _libraryServices.Revisions;
    public ILibraryItemQueryService LibraryItems => _libraryServices.Queries;
    public ILocalFileLocationLookup LocalFileLocations => _libraryServices.LocalFileLocations;
    public IItemService Items => _libraryServices.Items;
    public IItemTagService Tags => _libraryServices.Tags;
    public ICollectionService Collections => _libraryServices.Collections;
    public LibraryItemCache LibraryItemCache => _libraryServices.Cache;
    public LibraryRevisionMonitor LibraryRevisionMonitor => _libraryServices.RevisionMonitor;
    public IItemMergeService MergeItems => _libraryServices.Merge;
    public IDuplicateItemDetectionService DuplicateItemDetection => _libraryServices.Duplicates;
    public IItemPurgeService PurgeItems { get; }
    public IFileAssetGcService FileAssetGc { get; }
    public ICslStyleCatalog CslCatalog { get; }
    public ICslStyleStore CslStore { get; }
    public ICslItemMapper CslItemMapper { get; }
    public ICslRenderer CslRenderer { get; }
    public ICslItemTypeProfileService ItemTypeProfiles { get; }
    public IItemTypeInferenceService ItemTypeInference { get; }
    public IMetadataSourceRegistry MetadataSources { get; }
    public IMetadataLookupService MetadataLookup { get; }
    public ILibrarySettingStore LibrarySettings { get; }
    public LibrarySettingRecordService LibrarySettingRecords { get; }
    public LibrarySettingCoordinator LibrarySettingCoordinator { get; }
    public IFileAssetService Files { get; }
    public IDocumentInstanceService Documents { get; }
    public IFileResolutionService FileResolution { get; }
    public IBiblatexHelperClient BiblatexHelper { get; }
    public IBiblatexImportService BiblatexImport { get; }
    public ConflictActionExecutorRegistry ConflictActions { get; }
    public FileSearchRootAccess FileSearchRootAccess { get; }
    public IPageService Pages { get; }
    public IMarkdownEngine Markdown { get; }
    public IDocumentTreeService DocumentTrees { get; }
    public IDocumentTreeEditor DocumentTreeEditor { get; }
    public IOverlapProjectionService Overlaps { get; }
    public ICompiledMarkdownCache CompiledMarkdownCache { get; }
    public IDocumentMarkdownCompiler DocumentMarkdown { get; }
    public IPageTranslationService PageTranslations { get; }
    public IOcrPresetService OcrPresets { get; }
    public OcrPresetDefaults OcrDefaults { get; }
    public OcrPresetSelectionService OcrSelections { get; }
    public ExtensionManagedFileService ExtensionFiles { get; }
    public DownloadTaskService DownloadTasks { get; }
    public IOcrModelPathValidator ModelPathValidator { get; }
    public IOcrAdapterRegistry OcrAdapters { get; }
    public OcrStorageLocations OcrStorage { get; }
    public LayoutModelDownloadService LayoutModelDownload { get; }
    public INdlKotenModelDownloadService NdlKotenModelDownload { get; }
    public INdlLiteModelDownloadService NdlLiteModelDownload { get; }
    public IRapidOcrModelDownloadService RapidOcrModelDownload { get; }
    public IPageRenderService PageRenders { get; }

    /// <summary>Periodic page-render LRU sweep and ocr-work cleanup (issue #57).</summary>
    public CacheMaintenanceService CacheMaintenance { get; }

    public IPdfPagePixelBufferRenderer PdfPreviewRenderer { get; }
    public IPageCoordinateService PageCoordinates { get; }
    public ISourceFingerprintValidationService SourceFingerprintValidation { get; }
    public IOcrRunCoordinator Ocr { get; }

    /// <summary>
    /// The composed engine registry: metadata listing for preset pickers plus task-lease
    /// acquisition. Also the custom-engine registration surface — extensions call
    /// <see cref="OcrExtensionEngineRuntime.RegisterEngine"/> through this property.
    /// </summary>
    public OcrExtensionEngineRuntime OcrEngineRuntime { get; }

    public IMcpOcrCommandApi OcrCommands { get; }
    public ITranslationRunService TranslationRuns { get; }
    public IMetadataRunService MetadataRuns { get; }
    public IMcpImplementationCatalogApi McpImplementationCatalog { get; }
    public TranslationExtensionCatalog TranslationExtensions { get; }
    public ExtensionDomainService ExtensionDomains { get; }
    public LayoutRecognitionService LayoutRecognition { get; }
    public HostExtensionResources ExtensionResources { get; }
    public Func<MinerUConfiguration, IMinerUClient>? MinerUClientFactoryOverride { get; set; }
    public ILogicalPageOcrService LogicalPageOcr { get; }
    public IDocumentPageMapService DocumentPageMaps { get; }
    public IChapterScanService ChapterScanner { get; }
    public ISearchUnitBuilder SearchUnits { get; }
    public ISearchIndexRebuilder SearchIndex { get; }
    public ISearchService Search { get; }
    public ISearchProfileService SearchProfiles { get; }
    public IQueryRewriter QueryRewriter { get; }
    public IVersionedEvidenceReader VersionedEvidenceReader { get; }
    public IMcpReadApi Mcp { get; }
    public IMcpWriteApi McpWrites { get; }
    public IMcpServerSettingsService McpSettings { get; }
    public McpCommandService McpCommands { get; }

    /// <summary>
    /// The device plugin mount surface behind the shared MCP find/fetch/send/view commands.
    /// Empty when no enabled registry records exist; plugin processes start lazily.
    /// </summary>
    public IMcpPluginApi Plugins { get; }

    /// <summary>
    /// Confirmed-download service for plugin-declared managed files ([[files]]). The UI bridge
    /// assigns <see cref="Plugins.PluginManagedFileService.Interaction"/>; nothing prompts or
    /// downloads without an explicit UI call — process launch only injects destination args.
    /// </summary>
    public Plugins.PluginManagedFileService PluginFiles { get; }

    /// <summary>
    /// Unified managed-file inventory: merges FSX extension declaration groups and plugin
    /// <c>[[files]]</c> declaration groups by canonical directory for Local Files management.
    /// </summary>
    public ManagedFileInventoryService ManagedFileInventory { get; }

    public Plugins.IPluginStore PluginStore { get; }
    public UI.Device.IDevicePluginStore DevicePluginStore => this;
    public IDeviceUpdateChecks DeviceUpdateChecks => UpdateCoordinator;

    public ICliPathService CliPath { get; }
    public ISnapshotPublisher SnapshotPublisher { get; }
    public ISnapshotImporter SnapshotImporter { get; }
    public ISnapshotBranchInspectionService BranchInspection { get; }
    public ISnapshotSyncCoordinator SnapshotSync { get; }
    public ICredentialStore Credentials { get; }
    public IPdfMetadataReader PdfMetadata { get; }
    public PdfDiscoveryService PdfDiscovery { get; }
    public IMinerUResultImporter MinerUImporter { get; }
    public PdfImportWorkflow PdfImport { get; }
    public IFileHandlingBehaviorSettingsService FileHandlingBehaviorSettings { get; }
    public IUpdateCheckSettingsService UpdateCheckSettings { get; }
    public IUpdateSource UpdateSource { get; }
    public UpdateCoordinator UpdateCoordinator { get; }
    public ICslLocalFileInstallService CslLocalInstall { get; }
    public IFileImportService FileImport { get; }

    /// <summary>
    /// Issue #30: the one path-claim registry shared by explicit imports
    /// (<see cref="FileImport"/>) and the file search root watcher, so both sides
    /// coordinate on the same claims.
    /// </summary>
    public IFileOperationCoordinator FileOperations { get; }

    public IPageImageViewService PageImageView { get; }
    public McpVerificationService McpVerification { get; }
    public FirstRunWorkflow FirstRunWorkflow { get; }

    public void UpdateMetadataLookupPreferences(MetadataLookupAppSettings settings)
    {
        _metadataLookupPreferences = ToMetadataLookupPreferences(settings);
    }

    public async Task<Result<MetadataLookupAppSettings?>> GetSyncedMetadataLookupAsync(
        CancellationToken cancellationToken = default)
    {
        Result<MetadataLookupAppSettings?> record =
            await LibrarySettingCoordinator.ReadAsync<MetadataLookupAppSettings>(
                LibrarySettingKeys.MetadataLookup,
                true,
                cancellationToken);
        if (record.IsFailure)
        {
            return Result<MetadataLookupAppSettings?>.Failure(record.ErrorCode!, record.ErrorMessage!);
        }

        if (record.Value is null)
        {
            return Result<MetadataLookupAppSettings?>.Success(null);
        }

        return Result<MetadataLookupAppSettings?>.Success(
            MetadataLookupAppSettings.MergeWithDefaults(record.Value.Sources));
    }

    public async Task<Result> SaveSyncedMetadataLookupAsync(MetadataLookupAppSettings settings, string deviceId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return Result.Failure(AppErrorCodes.ValidationFailed, "A device identity is required for synced settings.");
        }

        MetadataLookupAppSettings normalized = MetadataLookupAppSettings.MergeWithDefaults(settings.Sources);
        SettingsSaveResult saved = await LibrarySettingCoordinator.SaveEnabledAsync(
            LibrarySettingKeys.MetadataLookup,
            normalized,
            deviceId,
            _ => Task.FromResult(SettingsSaveResult.Success),
            UpdateMetadataLookupPreferences,
            cancellationToken);

        return saved.IsSuccess
            ? Result.Success()
            : Result.Failure(saved.ErrorCode ?? AppErrorCodes.DatabaseError, saved.ErrorMessage ??
                                                                             "Unable to save the synchronized setting.");
    }

    private async Task ApplySyncedMetadataLookupAsync(PatchouliAppSettings settings)
    {
        Result<LibraryMetadata> library = await Library.GetCurrentLibraryAsync();
        if (library.IsFailure ||
            !settings.Sync.IsSettingEnabled(LibrarySettingKeys.MetadataLookup, library.Value.LibraryId))
        {
            return;
        }

        Result<MetadataLookupAppSettings?> synced =
            await LibrarySettingCoordinator.ReadAsync<MetadataLookupAppSettings>(
                LibrarySettingKeys.MetadataLookup,
                true);
        if (synced.IsSuccess && synced.Value is not null)
        {
            UpdateMetadataLookupPreferences(MetadataLookupAppSettings.MergeWithDefaults(synced.Value.Sources));
        }
    }

    public void UpdateFileScanExclusions(FileScanningAppSettings settings)
    {
        FileSearchRootAccess.UpdateExclusionPatterns(settings.ExclusionPatterns);
    }

    /// <summary>
    /// Applies committed "RenderCache" settings live (issue #57): the limit setter schedules a
    /// sweep so the cache converges immediately; the quality applies to the next render.
    /// </summary>
    public void UpdateRenderCacheSettings(RenderCacheAppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        RenderCacheAppSettings normalized = settings.Normalize();
        _pageRenderService.SetDiskCacheLimit(normalized.DiskLimitBytes);
        _pageRenderService.SetPngQuality(normalized.PngQuality);
    }

    public void ObserveSettingsStore(IAppSettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        if (ReferenceEquals(_observedSettingsStore, settingsStore))
        {
            return;
        }

        if (_observedSettingsStore is not null)
        {
            _observedSettingsStore.SettingsCommitted -= OnSettingsCommitted;
            _observedSettingsStore.LlmRuntimeSnapshotChanged -= OnLlmRuntimeSnapshotChanged;
        }

        lock (_settingsCommitGate)
        {
            _appliedSettingsCommitSequences.Clear();
            _metadataLookupApplyGeneration++;
        }

        Volatile.Write(ref _observedSettingsStore, settingsStore);
        settingsStore.SettingsCommitted += OnSettingsCommitted;
        settingsStore.LlmRuntimeSnapshotChanged += OnLlmRuntimeSnapshotChanged;
    }

    private void OnLlmRuntimeSnapshotChanged(object? sender, LlmRuntimeSnapshotChangedEventArgs change)
    {
        // Credential-only change: replace the instance so cached clients re-resolve credentials.
        // The committed values and category sequences are untouched, so this is not a settings commit.
        UpdateLlmSettings(change.Snapshot);
    }

    private void OnSettingsCommitted(object? sender, AppSettingsCommittedEventArgs change)
    {
        if (change.Categories.Contains("Sync", StringComparer.OrdinalIgnoreCase))
        {
            lock (_settingsCommitGate)
            {
                if (AcceptSettingsCommitLocked("Sync", change.CommitSequence) &&
                    AcceptMetadataLookupDependencyLocked(change.CommitSequence))
                {
                    ScheduleMetadataLookupApplyLocked(change.Snapshot);
                }
            }
        }

        if (change.Categories.Contains("Llm", StringComparer.OrdinalIgnoreCase) &&
            change.CommitSequence > 0)
        {
            lock (_settingsCommitGate)
            {
                if (AcceptSettingsCommitLocked("Llm", change.CommitSequence))
                {
                    UpdateLlmSettings(change.Snapshot.Llm);
                }
            }
        }

        if (change.Categories.Contains("Agents", StringComparer.OrdinalIgnoreCase) &&
            change.CommitSequence > 0)
        {
            lock (_settingsCommitGate)
            {
                if (AcceptSettingsCommitLocked("Agents", change.CommitSequence))
                {
                    UpdateAgentSettings(change.Snapshot.Agents);
                }
            }
        }

        if (change.Categories.Contains("MetadataLookup", StringComparer.OrdinalIgnoreCase) &&
            change.CommitSequence > 0)
        {
            lock (_settingsCommitGate)
            {
                if (AcceptMetadataLookupDependencyLocked(change.CommitSequence))
                {
                    ScheduleMetadataLookupApplyLocked(change.Snapshot);
                }
            }
        }

        if (change.Categories.Contains("FileScanning", StringComparer.OrdinalIgnoreCase) &&
            change.CommitSequence > 0)
        {
            lock (_settingsCommitGate)
            {
                if (AcceptSettingsCommitLocked("FileScanning", change.CommitSequence))
                {
                    UpdateFileScanExclusions(change.Snapshot.FileScanning);
                }
            }
        }

        if (change.Categories.Contains("Network", StringComparer.OrdinalIgnoreCase) &&
            change.CommitSequence > 0)
        {
            lock (_settingsCommitGate)
            {
                if (AcceptSettingsCommitLocked("Network", change.CommitSequence))
                {
                    UpdateNetworkSettings(change.Snapshot.Network);
                }
            }
        }

        if (change.Categories.Contains("RenderCache", StringComparer.OrdinalIgnoreCase) &&
            change.CommitSequence > 0)
        {
            lock (_settingsCommitGate)
            {
                if (AcceptSettingsCommitLocked("RenderCache", change.CommitSequence))
                {
                    UpdateRenderCacheSettings(change.Snapshot.RenderCache);
                }
            }
        }
    }

    private bool AcceptSettingsCommitLocked(string category, long commitSequence)
    {
        if (_appliedSettingsCommitSequences.TryGetValue(category, out long applied) &&
            commitSequence <= applied)
        {
            return false;
        }

        _appliedSettingsCommitSequences[category] = commitSequence;
        return true;
    }

    private bool AcceptMetadataLookupDependencyLocked(long commitSequence)
    {
        if (_appliedSettingsCommitSequences.TryGetValue("MetadataLookup", out long applied) &&
            commitSequence <= applied)
        {
            return false;
        }

        _appliedSettingsCommitSequences["MetadataLookup"] = commitSequence;
        return true;
    }

    private async Task ApplyCommittedMetadataLookupAsync(PatchouliAppSettings settings, long generation)
    {
        try
        {
            Result<LibraryMetadata> library = await Library.GetCurrentLibraryAsync(LifetimeToken)
                .ConfigureAwait(false);
            if (library.IsFailure)
            {
                return;
            }

            if (settings.Sync.IsSettingEnabled(LibrarySettingKeys.MetadataLookup, library.Value.LibraryId))
            {
                Result<MetadataLookupAppSettings?> synced = await GetSyncedMetadataLookupAsync(LifetimeToken)
                    .ConfigureAwait(false);
                if (synced.IsSuccess && synced.Value is not null)
                {
                    lock (_settingsCommitGate)
                    {
                        if (_metadataLookupApplyGeneration == generation)
                        {
                            UpdateMetadataLookupPreferences(synced.Value);
                        }
                    }
                }

                return;
            }

            lock (_settingsCommitGate)
            {
                if (_metadataLookupApplyGeneration == generation)
                {
                    UpdateMetadataLookupPreferences(settings.MetadataLookup);
                }
            }
        }
        catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _reportUnexpectedException(exception, "settings-commit", "apply-metadata-lookup");
        }
    }

    private void ScheduleMetadataLookupApplyLocked(PatchouliAppSettings settings)
    {
        long generation = ++_metadataLookupApplyGeneration;
        Task apply = Task.Run(() => ApplyCommittedMetadataLookupAsync(settings, generation));
        _metadataLookupApplyTask = Task.WhenAll(_metadataLookupApplyTask, apply);
    }

    private static IReadOnlyList<Core.Bibliography.MetadataLookup.MetadataSourcePreference>
        ToMetadataLookupPreferences(MetadataLookupAppSettings settings)
    {
        return settings.Sources.Select((source, index) =>
            new Core.Bibliography.MetadataLookup.MetadataSourcePreference(source.SourceId, source.Enabled,
                index)).ToArray();
    }

    public Task<Result<IOcrQueueScheduler>> GetOcrQueueAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<IOcrQueueScheduler>.Success(((QueuedOcrRunCoordinator)Ocr).Queue));
    }

    public async Task<Result<IOcrQueueRowService>> GetOcrQueueRowsAsync(CancellationToken cancellationToken = default)
    {
        Result<IOcrQueueScheduler> queue = await GetOcrQueueAsync(cancellationToken);
        return queue.IsFailure
            ? Result<IOcrQueueRowService>.Failure(queue.ErrorCode!, queue.ErrorMessage!)
            : Result<IOcrQueueRowService>.Success(new OcrQueueRowService(queue.Value, ConnectionFactory));
    }

    private IMinerUClient CreateMinerUClient(MinerUConfiguration configuration)
    {
        return new MinerUClient(_minerUHttpClient, new MinerUOptions
        {
            Token = configuration.Token,
            BaseUrl = configuration.BaseUrl ?? StartupSettings.MinerU.BaseUrl,
            ModelVersion = configuration.ModelVersion ?? StartupSettings.MinerU.ModelVersion,
            IsOcr = configuration.IsOcr,
            EnableTable = configuration.EnableTable,
            EnableFormula = configuration.EnableFormula,
            PollingTimeoutSeconds = configuration.PollingTimeoutSeconds
        });
    }

    public static async Task<HostServices> CreateAsync(string path, PatchouliAppSettings? settings = null,
        string? settingsPath = null, IProgress<MigrationProgress>? migrationProgress = null,
        IAppLogger? logger = null, Action<Exception, string, string?>? reportUnexpectedException = null,
        IProgress<StartupStage>? startupProgress = null, IHostActivityTracker? activityTracker = null,
        RuntimeHostLease? runtimeHostLease = null, HostOcrCompositionOptions? ocrComposition = null,
        IAppPaths? appPaths = null, HostInfrastructureOptions? infrastructure = null)
    {
        Action<Exception, string, string?> reportUnexpected =
            reportUnexpectedException ?? FallbackUnexpectedExceptionReporter;
        runtimeHostLease?.ValidateOwnership(path);
        settingsPath ??= PatchouliAppSettings.ResolvePath();
        settings ??= PatchouliAppSettings.Load(settingsPath);
        startupProgress?.Report(StartupStage.ValidatingPaths);
        AppPathGuard.ValidateDatabasePath(path, settings.Runtime.DefaultSyncRoot);
        AppPathGuard.ValidateMutablePath(settings.Runtime.LogDirectory);
        await Task.Run(() => LibraryCompatibilityGuard.CheckAsync(path));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        IAppLogger startupLogger = logger ?? new SimpleFileLogger(settings.Runtime.LogDirectory);
        try
        {
            await startupLogger.LogAsync("startup", $"Opening runtime database {path}");
        }
        catch (Exception exception)
        {
            reportUnexpected(exception, "operation-log", "startup");
        }

        startupProgress?.Report(StartupStage.ComposingServices);
        HostServices services = new(path, settings, settingsPath, startupLogger, reportUnexpected, activityTracker,
            ocrComposition, appPaths, infrastructure);

        // Dapper runs synchronous I/O under the covers; offload the whole blocking DB bootstrap
        // onto the thread pool so the UI thread stays responsive while the loading page is shown.
        try
        {
            await Task.Run(async () =>
            {
                startupProgress?.Report(StartupStage.ApplyingMigrations);
                await services.MigrationRunner.RunAsync(CancellationToken.None, migrationProgress);
                try
                {
                    // Retired 1.0.0 built-in translation copies cannot self-upgrade (their
                    // entry metadata read fails before any version comparison), so the
                    // catalog replaces them with the bundled package before any engine
                    // listing can see them.
                    await services.TranslationExtensions
                        .MigrateLegacyBuiltInTranslationPackagesAsync(CancellationToken.None);
                }
                catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(
                                                      exception, "host.composition",
                                                      "legacy-extension-migration"))
                {
                }

                Result builtInStyles = await ((CslStyleStore)services.CslStore)
                    .EnsureBuiltInStylesAsync(CancellationToken.None);
                if (builtInStyles.IsFailure)
                {
                    throw new InvalidOperationException(builtInStyles.ErrorMessage);
                }

                if (runtimeHostLease is not null)
                {
                    try
                    {
                        await PageEditSessionRecovery.RecoverAsync(services.ConnectionFactory, runtimeHostLease, path);
                    }
                    catch
                    {
                        await services.ShutdownAsync();
                        throw;
                    }
                }

                startupProgress?.Report(StartupStage.PreparingSearchCache);
                await services.InitializeSearchCacheAsync();

                if (services.FileResolution is FileResolutionService fileResolution)
                {
                    startupProgress?.Report(StartupStage.AdoptingRootBindings);
                    Result adopted = await fileResolution.AdoptLegacyDeviceRootBindingsAsync();
                    if (adopted.IsFailure)
                    {
                        try
                        {
                            await startupLogger.LogAsync("migration",
                                adopted.ErrorMessage ?? "Legacy root binding migration failed.");
                        }
                        catch (Exception exception)
                        {
                            reportUnexpected(exception, "operation-log", "legacy-root-binding-migration");
                        }
                    }
                }

                startupProgress?.Report(StartupStage.ReconcilingOcrRuns);
                Result ocrReconcile = await services._ocrEngine.ReconcileInterruptedRunsAsync();
                if (ocrReconcile.IsFailure)
                {
                    try
                    {
                        await startupLogger.LogAsync("ocr-reconcile",
                            ocrReconcile.ErrorMessage ?? "OCR startup reconciliation failed.");
                    }
                    catch (Exception exception)
                    {
                        reportUnexpected(exception, "operation-log", "ocr-reconcile");
                    }
                }

                try
                {
                    ImportResidueGcService importResidueGc = new(
                        services.ConnectionFactory,
                        services.Clock,
                        services.LibraryRevisions,
                        services.FileAssetGc,
                        startupLogger);
                    ImportResidueGcResult residueResult = await importResidueGc.RunOnceAsync();
                    await startupLogger.LogAsync("import-residue-gc",
                        $"Startup import residue GC finished: instancesRemoved={residueResult.InstancesRemoved}, " +
                        $"itemsRemoved={residueResult.ItemsRemoved}, fileAssetsRemoved={residueResult.FileAssetsRemoved}.");
                }
                catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(
                                                      exception,
                                                      "host.composition",
                                                      "import-residue-gc"))
                {
                }

                startupProgress?.Report(StartupStage.StartingOcrQueue);
                await ((QueuedOcrRunCoordinator)services.Ocr).Queue.StartAsync();
                await services.CacheMaintenance.Start(services.LifetimeToken);

                startupProgress?.Report(StartupStage.ApplyingSyncedSettings);
                await services.ApplySyncedMetadataLookupAsync(settings);
            });
        }
        catch
        {
            await services.ShutdownAsync();
            throw;
        }

        try
        {
            await startupLogger.LogAsync("migration", "Pending migrations completed.");
        }
        catch (Exception exception)
        {
            reportUnexpected(exception, "operation-log", "migration");
        }

        return services;
    }

    private async Task InitializeSearchCacheAsync()
    {
        try
        {
            Result result = await SearchIndex.EnsureCacheAsync(LifetimeToken);
            if (result.IsFailure)
            {
                await _logger.LogAsync("search-index", result.ErrorMessage ?? "FTS cache initialization failed.");
            }
        }
        catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _reportUnexpectedException(exception, "search-index-cache", "initialize");
        }
    }

    private async Task<Result<string?>> ResolveSelectedDocumentOcrEngineAsync(CancellationToken cancellationToken)
    {
        Result<OcrPresetId?> selected = await OcrSelections.ResolveStoredSelectionAsync(OcrScope.Document,
            cancellationToken);
        if (selected.IsFailure)
        {
            return Result<string?>.Failure(selected.ErrorCode!, selected.ErrorMessage!);
        }

        if (selected.Value is not { } presetId)
        {
            return Result<string?>.Success(null);
        }

        Result<OcrPresetVersion> version = await OcrPresets.GetCurrentVersionAsync(presetId, cancellationToken);
        return version.IsFailure
            ? Result<string?>.Failure(version.ErrorCode!, version.ErrorMessage!)
            : Result<string?>.Success(version.Value.EngineId);
    }

    /// <summary>Quiesces background work before a runtime-host ownership lease is released.</summary>
    public Task ShutdownAsync()
    {
        lock (_shutdownGate)
        {
            return _shutdownTask ??= ShutdownCoreAsync();
        }
    }

    private async Task ShutdownCoreAsync()
    {
        if (_observedSettingsStore is not null)
        {
            _observedSettingsStore.SettingsCommitted -= OnSettingsCommitted;
            _observedSettingsStore.LlmRuntimeSnapshotChanged -= OnLlmRuntimeSnapshotChanged;
            Volatile.Write(ref _observedSettingsStore, null);
        }

        _lifetimeCancellation.Cancel();
        await CacheMaintenance.DisposeAsync();

        Task metadataSettings;
        lock (_settingsCommitGate)
        {
            metadataSettings = _metadataLookupApplyTask;
        }

        await metadataSettings.ConfigureAwait(false);
        if (_ownsPluginApi && Plugins is IAsyncDisposable pluginApi)
        {
            await pluginApi.DisposeAsync(); // Stops supervised plugin child processes.
        }

        if (_ownsPluginStore && PluginStore is IDisposable pluginStore)
        {
            pluginStore.Dispose();
        }

        DownloadTasks.Dispose();
        ExtensionFiles.Dispose(); // Close admission and cancel desktop prompts/direct downloads.
        PluginFiles.Dispose(); // Same admission close for confirmed plugin managed-file downloads.
        IOcrQueueScheduler ocrQueue = ((QueuedOcrRunCoordinator)Ocr).Queue;
        if (ocrQueue is IAsyncDisposable ownedOcrQueue)
        {
            await ownedOcrQueue.DisposeAsync();
        }
        else
        {
            await ocrQueue.StopAsync();
        }

        if (TranslationRuns is IAsyncDisposable translationRuns)
        {
            await translationRuns.DisposeAsync();
        }

        await ((IAsyncDisposable)MetadataRuns).DisposeAsync();

        await LibraryRevisionMonitor.DisposeAsync();
        await TranslationExtensions.DisposeAsync();
        await DownloadTasks.DisposeAsync();
        await ExtensionFiles.DisposeAsync();
        await PluginFiles.DisposeAsync();

        // Page rendering owns the reusable PDFium document sessions for interactive viewing.
        // Every render consumer has stopped above, so disposing it now closes every open
        // document handle (waiting for in-flight renders to drain) and a stopped host never
        // leaves source files locked after shutdown.
        if (PageRenders is IAsyncDisposable pageRenders)
        {
            await pageRenders.DisposeAsync();
        }

        _extensionHttpInvoker.Dispose();
        _llmHttpInvoker.Dispose();
        _documentLayoutDetector.Dispose();
        _layoutModelHttpClient.Dispose();
        _updateApiHttpClient.Dispose();
        _updateDownloadHttpClient.Dispose();
        _pluginCatalogHttpClient.Dispose();
        _pluginDownloadHttpClient.Dispose();
        _minerUHttpClient.Dispose();
        _cslCatalogHttpClient?.Dispose();
        _ndlKotenModelHttpClient?.Dispose();
        _ndlLiteModelHttpClient?.Dispose();
        _rapidOcrModelHttpClient?.Dispose();
        ConnectionFactory.ClearPools();
    }

    /// <summary>
    /// The built-in engine's input transport under an already-accepted task: a provider-declared
    /// <see cref="PdfTextRequiredRegion"/> runs the text-only MinerU region path, while a
    /// host-declared whole-page input (missing-text policy) runs the structured MinerU
    /// page-image transport. Both return job candidates — no second run, no undeclared
    /// fallback.
    /// </summary>
    private async Task<Result<IReadOnlyList<OcrExtensionBoxCandidate>>> RecognizeBuiltInOcrRegionAsync(
        OcrJobPage jobPage, OcrJobInput input, OcrPresetVersion version, int rotationDegrees,
        CancellationToken cancellationToken)
    {
        if (string.Equals(input.Kind, OcrInputKinds.PageImage, StringComparison.OrdinalIgnoreCase))
        {
            return await _ocrEngine.RecognizePageForVersionAsync(
                jobPage.Page.DocumentId, jobPage.Page.PageId, input.Id, version,
                cancellationToken, rotationDegrees);
        }

        Result<OcrRegionCandidate> recognized = await _ocrEngine.RecognizeRegionForVersionAsync(
            jobPage.Page.DocumentId, jobPage.Page.PageId, input.Region, version, cancellationToken,
            rotationDegrees);
        return recognized.IsFailure
            ? Result<IReadOnlyList<OcrExtensionBoxCandidate>>.Failure(
                recognized.ErrorCode!, recognized.ErrorMessage!)
            : Result<IReadOnlyList<OcrExtensionBoxCandidate>>.Success(
            [
                new OcrExtensionBoxCandidate(input.Id,
                    new DocumentBoxSeed(null, null, 0, recognized.Value.BoxType, null,
                        recognized.Value.BBox, recognized.Value.Payload,
                        recognized.Value.HeadingLevel,
                        Confidence: recognized.Value.Confidence))
            ]);
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadInstalledExtensionVersionsAsync(
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> versions = new(StringComparer.Ordinal);
        IExtensionManager manager = TranslationExtensions.Manager;
        HashSet<string> ids = new(TranslationExtensions.ListWorkingPackages(), StringComparer.Ordinal);
        foreach (ExtensionGenerationInfo generation in manager.List())
        {
            ids.Add(generation.Id);
        }

        foreach (string id in ids)
        {
            try
            {
                ExtensionPackageSnapshot source = await manager.ReadSourceAsync(id, cancellationToken)
                    .ConfigureAwait(false);
                versions[id] = ExtensionEntryMetadata.Parse(source).Version;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or ExtensionMetadataException)
            {
                // A package being rewritten mid-enumeration simply reports no version.
            }
        }

        return versions;
    }
}
