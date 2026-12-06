using Patchouli.Core.Capture;
using Patchouli.Core.Results;
using Patchouli.Host.Capture;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Changes;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Search;

namespace Patchouli.Host.UseCases;

/// <summary>Composition of delivered Library interactions; no service graph escapes this boundary.</summary>
internal sealed class LocalLibraryUseCases : ILibraryUseCases
{
    private readonly CitationInteropService _citations;
    private readonly LocalCaptureUseCases _capture;
    private readonly LocalCatalogUseCases _catalog;
    private readonly LocalLibraryChanges _changes;
    private readonly LocalLibraryImports _imports;
    private readonly LocalTranslationUseCases _translation;
    private readonly LocalBrowseUseCases _browse;
    private readonly LocalItemReadUseCases _itemRead;
    private readonly LocalDocumentExportUseCases _documentExport;
    private readonly LocalPageContentUseCases _pageContent;
    private readonly LocalDocumentPageReadUseCases _documentPageRead;
    private readonly LocalDocumentMediaUseCases _documentMedia;
    private readonly LocalLibrarySearchUseCases _search;
    private readonly LocalLibraryItemWriteUseCases _itemWrite;
    private readonly LocalDocumentMapReadUseCases _documentMapRead;
    private readonly LocalTranslationReadUseCases _translationRead;
    private readonly LocalStyleReadUseCases _styleRead;
    private readonly LocalLibraryAggregateReadUseCases _libraryAggregateRead;
    private readonly LocalLegacyBibReadUseCases _legacyBibRead;
    private readonly LocalLibrarySnapshotUseCases _snapshots;
    private readonly LocalLibraryOcrQueueUseCases _ocrQueue;
    private readonly LocalLibraryOcrPresetUseCases _ocrPresets;
    private readonly LocalLibraryTaxonomyUseCases _taxonomy;
    private readonly LocalLibraryItemLifecycleUseCases _itemLifecycle;

    internal LocalLibraryUseCases(HostServices services, IWebCaptureTargetProvider? captureTargets = null)
    {
        _citations = new CitationInteropService(services.LibraryItems, services.Items, services.CslItemMapper,
            services.CslRenderer, services.BiblatexImport);
        _capture = new LocalCaptureUseCases(new WebCaptureService(services.Items, services.Collections,
            services.Library, new ItemIdentifierLookup(services.ConnectionFactory, services.Library),
            services.FileImport, captureTargets ?? LibraryRootCaptureTargetProvider.Instance, services.Clock));
        _translation = new LocalTranslationUseCases(services, _capture);
        _browse = new LocalBrowseUseCases(services);
        _itemRead = new LocalItemReadUseCases(services);
        _itemWrite = new LocalLibraryItemWriteUseCases(services.McpWrites);
        _documentMapRead = new LocalDocumentMapReadUseCases(services.Mcp);
        _translationRead = new LocalTranslationReadUseCases(services.Mcp);
        _styleRead = new LocalStyleReadUseCases(services.Mcp);
        _libraryAggregateRead = new LocalLibraryAggregateReadUseCases(services.Mcp);
        _legacyBibRead = new LocalLegacyBibReadUseCases(services.Items, services.Mcp, services.BiblatexImport);
        _snapshots = new LocalLibrarySnapshotUseCases(services.SnapshotSync);
        _ocrQueue = new LocalLibraryOcrQueueUseCases(services);
        _ocrPresets = new LocalLibraryOcrPresetUseCases(services.OcrSelections, services.OcrPresets,
            services.OcrDefaults,
            () => services.OcrEngineSettings);
        _documentExport = new LocalDocumentExportUseCases(services.Documents,
            new Translation.TranslationDocumentExporter(services.Pages, services.DocumentTrees,
                services.DocumentMarkdown, services.PageTranslations));
        _pageContent = new LocalPageContentUseCases(services.DocumentTrees, services.DocumentTreeEditor,
            (Infrastructure.Documents.IPageEditExpectationProvider)services.DocumentTreeEditor,
            services.DocumentMarkdown, services.Markdown, services.Overlaps, services.Mcp, services.Items);
        _documentPageRead =
            new LocalDocumentPageReadUseCases((Infrastructure.Mcp.McpReadApi)services.Mcp, _pageContent);
        _documentMedia = new LocalDocumentMediaUseCases(services.Pages, services.PageRenders);
        _search = new LocalLibrarySearchUseCases(services.Search, services.VersionedEvidenceReader);
        _taxonomy = new LocalLibraryTaxonomyUseCases(services);
        _itemLifecycle = new LocalLibraryItemLifecycleUseCases(services);
        Capabilities =
            new LibrarySessionCapabilities(true, true, true, true, true, true, _translation.IsConfigured, true, true,
                true, true, true, true, true, true, true, true, true, true, true,
                true, true, true);
        _imports = new LocalLibraryImports(services);
        _catalog = new LocalCatalogUseCases(services.LibraryItems, services.Library);
        _changes = new LocalLibraryChanges(services.LibraryRevisions, _catalog, services.LibraryRevisionMonitor);
    }

    public LibrarySessionKind Kind => LibrarySessionKind.Local;
    public LibrarySessionCapabilities Capabilities { get; }
    public ICitationUseCases Citations => _citations;
    public IWebCaptureService Capture => _capture;
    public ITranslationCaptureService Translation => _translation;
    public ILibraryCatalogUseCases Catalog => _catalog;
    public ILibraryTaxonomyUseCases Taxonomy => _taxonomy;
    public Patchouli.UseCases.ItemWrite.ILibraryItemLifecycleUseCases ItemLifecycle => _itemLifecycle;
    public Patchouli.UseCases.Browse.ILibraryBrowseUseCases Browse => _browse;
    public Patchouli.UseCases.ItemRead.ILibraryItemReadUseCases ItemRead => _itemRead;
    public Patchouli.UseCases.Documents.IDocumentExportUseCases DocumentExport => _documentExport;
    public Patchouli.UseCases.Documents.IPageContentUseCases PageContent => _pageContent;
    public Patchouli.UseCases.Documents.IDocumentPageReadUseCases DocumentPageRead => _documentPageRead;
    public IDocumentMediaUseCases DocumentMedia => _documentMedia;
    public ILibrarySearchUseCases Search => _search;
    public Patchouli.UseCases.ItemWrite.ILibraryItemWriteUseCases ItemWrite => _itemWrite;
    public Patchouli.UseCases.Documents.IDocumentMapReadUseCases DocumentMapRead => _documentMapRead;
    public Patchouli.UseCases.Documents.ITranslationReadUseCases TranslationRead => _translationRead;
    public Patchouli.UseCases.Resources.IStyleReadUseCases StyleRead => _styleRead;
    public Patchouli.UseCases.Resources.ILibraryAggregateReadUseCases LibraryAggregateRead => _libraryAggregateRead;
    public Patchouli.UseCases.Resources.ILegacyBibReadUseCases LegacyBibRead => _legacyBibRead;
    public Patchouli.UseCases.Snapshots.ILibrarySnapshotUseCases Snapshots => _snapshots;
    public Patchouli.UseCases.Ocr.ILibraryOcrQueueUseCases OcrQueue => _ocrQueue;
    public Patchouli.UseCases.Ocr.ILibraryOcrPresetUseCases OcrPresets => _ocrPresets;
    public ILibraryChangeUseCases Changes => _changes;
    public Patchouli.UseCases.Import.ILibraryImportUseCases Import => _imports;

    internal async Task StopAdmissionAndDrainAsync(bool preserveManualDrafts = false)
    {
        Task itemWriteStopped = _itemWrite.StopAsync();
        Task mapStopped = _documentMapRead.StopAsync();
        Task styleStopped = _styleRead.StopAsync();
        Task aggregateStopped = _libraryAggregateRead.StopAsync();
        Task bibStopped = _legacyBibRead.StopAsync();
        Task snapshotsStopped = _snapshots.StopAsync();
        Task ocrQueueStopped = _ocrQueue.StopAdmissionAsync();
        Task ocrPresetsStopped = _ocrPresets.StopAdmissionAsync();
        Task translationReadStopped = _translationRead.StopAsync();
        Task documentPageReadStopped = _documentPageRead.StopAsync();
        Task documentMediaStopped = _documentMedia.StopAsync();
        Task searchStopped = _search.StopAsync();
        Task taxonomyStopped = _taxonomy.StopAdmissionAndDrainAsync();
        Task itemLifecycleStopped = _itemLifecycle.StopAsync();
        Task pageContentStopped = _pageContent.StopAsync(preserveManualDrafts);
        await _changes.StopAsync().ConfigureAwait(false);
        await _translation.StopAsync().ConfigureAwait(false);
        await Task.WhenAll(_citations.StopAdmissionAndDrainAsync(), _capture.StopAdmissionAndDrainAsync(),
                _catalog.StopAdmissionAndDrainAsync(), _imports.StopAsync(), _browse.StopAsync(), _itemRead.StopAsync(),
                _documentExport.StopAsync(), pageContentStopped, documentPageReadStopped, itemWriteStopped, mapStopped,
                translationReadStopped, styleStopped, aggregateStopped, bibStopped, snapshotsStopped, ocrQueueStopped,
                ocrPresetsStopped, documentMediaStopped, searchStopped, taxonomyStopped, itemLifecycleStopped)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Worker boundary and admission/drain for capture writes. Results are the in-process objects;
    /// nothing is serialized. A stopped session fails new captures explicitly instead of writing
    /// into a Library that is closing.
    /// </summary>
    private sealed class LocalCaptureUseCases(WebCaptureService inner) : IWebCaptureService
    {
        private readonly LocalUseCaseExecution _execution = new();

        public Task<Result<WebCaptureTarget>> GetCurrentTargetAsync(CancellationToken cancellationToken = default)
        {
            return _execution.RunAsync(() => inner.GetCurrentTargetAsync(cancellationToken), cancellationToken);
        }

        public Task<Result<WebCaptureTarget>> ResolveTargetAsync(WebCaptureTargetSelection target,
            CancellationToken cancellationToken = default)
        {
            return _execution.RunAsync(() => inner.ResolveTargetAsync(target, cancellationToken), cancellationToken);
        }

        public Task<Result<WebCaptureBatchResult>> SaveBatchAsync(WebCaptureBatch batch,
            CancellationToken cancellationToken = default)
        {
            return _execution.RunAsync(() => inner.SaveBatchAsync(batch, cancellationToken), cancellationToken);
        }

        public Task<Result<WebCaptureAttachmentResult>> SaveAttachmentAsync(WebCaptureAttachmentRequest request,
            CancellationToken cancellationToken = default)
        {
            return _execution.RunAsync(() => inner.SaveAttachmentAsync(request, cancellationToken),
                cancellationToken);
        }

        public Task StopAdmissionAndDrainAsync()
        {
            return _execution.StopAdmissionAndDrainAsync();
        }
    }
}
