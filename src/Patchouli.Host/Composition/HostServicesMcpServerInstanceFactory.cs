using Patchouli.Core.Mcp;
using Patchouli.Host.Mcp;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Import;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Browse;

namespace Patchouli.Host.Composition;

/// <summary>Production MCP adapter; the protocol and listener do not depend on the composition root.</summary>
internal sealed class HostServicesMcpServerInstanceFactory(
    HostServices services,
    ICitationUseCases? citations = null,
    ILibraryImportUseCases? imports = null,
    ILibraryCatalogUseCases? catalog = null,
    ILibraryBrowseUseCases? browse = null,
    Patchouli.UseCases.ItemRead.ILibraryItemReadUseCases? itemRead = null,
    Patchouli.UseCases.Documents.IDocumentPageReadUseCases? documentPageRead = null,
    Patchouli.UseCases.ItemWrite.ILibraryItemWriteUseCases? itemWrite = null,
    Patchouli.UseCases.Documents.IDocumentMapReadUseCases? documentMapRead = null,
    Patchouli.UseCases.Documents.ITranslationReadUseCases? translationRead = null,
    Patchouli.UseCases.Resources.IStyleReadUseCases? styleRead = null,
    Patchouli.UseCases.Resources.ILibraryAggregateReadUseCases? libraryAggregateRead = null,
    Patchouli.UseCases.Documents.IPageContentUseCases? pageContent = null,
    Patchouli.UseCases.Resources.ILegacyBibReadUseCases? legacyBibRead = null)
    : IMcpServerInstanceFactory
{
    public IMcpServerInstance Create(McpServerSettings settings,
        Action<Exception, string> reportException)
    {
        return new McpHttpServerInstance(new McpHttpServer(
            CreateHandler(services, settings, reportException, citations, imports, catalog, browse, itemRead,
                documentPageRead, itemWrite, documentMapRead, translationRead, styleRead, libraryAggregateRead,
                pageContent, legacyBibRead),
            settings,
            reportException));
    }

    internal static McpProtocolHandler CreateHandler(HostServices services, McpServerSettings settings,
        Action<Exception, string> reportException, ICitationUseCases? citations = null,
        ILibraryImportUseCases? imports = null, ILibraryCatalogUseCases? catalog = null,
        ILibraryBrowseUseCases? browse = null, Patchouli.UseCases.ItemRead.ILibraryItemReadUseCases? itemRead = null,
        Patchouli.UseCases.Documents.IDocumentPageReadUseCases? documentPageRead = null,
        Patchouli.UseCases.ItemWrite.ILibraryItemWriteUseCases? itemWrite = null,
        Patchouli.UseCases.Documents.IDocumentMapReadUseCases? documentMapRead = null,
        Patchouli.UseCases.Documents.ITranslationReadUseCases? translationRead = null,
        Patchouli.UseCases.Resources.IStyleReadUseCases? styleRead = null,
        Patchouli.UseCases.Resources.ILibraryAggregateReadUseCases? libraryAggregateRead = null,
        Patchouli.UseCases.Documents.IPageContentUseCases? pageContent = null,
        Patchouli.UseCases.Resources.ILegacyBibReadUseCases? legacyBibRead = null)
    {
        return new McpProtocolHandler(services.Mcp, services.McpWrites, services.BiblatexImport,
            services.Items, services.VersionedEvidenceReader, services.ConnectionFactory, settings,
            reportException, activityTracker: services.ActivityTracker, hostLifetime: services.LifetimeToken,
            ocrRuns: new McpHostOcrRunsApi(services.GetOcrQueueRowsAsync),
            fileImport: services.FileImport, pageView: services.PageImageView,
            ocrCommands: services.OcrCommands,
            translationRuns: new McpHostTranslationRunsApi(services.TranslationRuns),
            metadataRuns: new McpHostMetadataRunsApi(services.MetadataRuns),
            implementationCatalog: services.McpImplementationCatalog,
            pluginApi: services.Plugins, citations: citations, imports: imports, catalog: catalog, browse: browse,
            itemRead: itemRead, documentPageRead: documentPageRead, itemWrite: itemWrite,
            documentMapRead: documentMapRead, translationRead: translationRead, styleRead: styleRead,
            libraryAggregateRead: libraryAggregateRead, pageContent: pageContent, legacyBibRead: legacyBibRead);
    }
}
