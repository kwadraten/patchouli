using Patchouli.Core.Capture;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Changes;
using Patchouli.UseCases.Citations;

namespace Patchouli.UseCases;

/// <summary>The execution location, not a transport between the UI and its local Host.</summary>
public enum LibrarySessionKind
{
    Local,
    Remote
}

/// <summary>Only delivered interaction groups are advertised. Unavailable entries fail explicitly.</summary>
public sealed record LibrarySessionCapabilities(
    bool CitationInterop,
    bool BibliographyImport,
    bool WebCapture = false,
    bool Catalog = false,
    bool Changes = false,
    bool FileImport = false,
    bool TranslationInvocation = false,
    bool ItemBrowse = false,
    bool ItemRead = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool DocumentExport = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool PageContent = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool DocumentPageRead = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool ItemWrite = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool DocumentMapRead = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool TranslationRead = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool StyleRead = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool LibraryAggregateRead = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool LegacyBibRead = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Snapshot = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool OcrQueue = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool OcrPresets = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool DocumentMedia = false,
    [property:
        System.Text.Json.Serialization.JsonIgnore(Condition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Search = false);

public static class SessionErrorCodes
{
    public const string Disconnected = "session_disconnected";
    public const string Unavailable = "session_unavailable";
    public const string CapabilityUnavailable = "capability_unavailable";
    public const string AuthenticationFailed = "session_authentication_failed";
    public const string Timeout = "session_timeout";
    public const string InvalidResponse = "session_invalid_response";
    public const string RateLimited = "session_rate_limited";
    public const string ResyncRequired = "resync_required";
}

/// <summary>
/// Library-owned interactions shared by local client surfaces (ADR 0058). Local entries execute
/// in process and own their worker boundary. New interaction groups are added by migration slice,
/// never by exposing a service graph. UI interactions and listener settings remain device-local.
/// </summary>
public interface ILibraryUseCases : ItemWrite.ILibraryItemLifecycleProvider
{
    LibrarySessionKind Kind { get; }
    LibrarySessionCapabilities Capabilities { get; }
    ICitationUseCases Citations { get; }

    /// <summary>
    /// Web capture (issue #59): Connector and Translation Server batches map and write on the
    /// Library's Host through one atomic pipeline. Unavailable when <see cref="LibrarySessionCapabilities.WebCapture"/> is false.
    /// </summary>
    IWebCaptureService Capture { get; }

    ITranslationCaptureService Translation => ITranslationCaptureService.Unavailable;

    /// <summary>
    /// Bounded, path-free first-screen browsing (issue #84 catalog slice): one page, its keyset
    /// cursor, HasMore and the snapshot watermark. Unavailable when
    /// <see cref="LibrarySessionCapabilities.Catalog"/> is false; device-local file locations
    /// are a separate Host-owned lookup, never part of this page.
    /// </summary>
    ILibraryCatalogUseCases Catalog { get; }

    ILibraryTaxonomyUseCases Taxonomy => UnavailableLibraryTaxonomy.Instance;

    Documents.IDocumentExportUseCases DocumentExport => Documents.UnavailableDocumentExport.Instance;
    Documents.IPageContentUseCases PageContent => Documents.UnavailablePageContent.Instance;
    Documents.IDocumentPageReadUseCases DocumentPageRead => Documents.UnavailableDocumentPageRead.Instance;
    Media.IDocumentMediaUseCases DocumentMedia => Media.UnavailableDocumentMediaUseCases.Instance;
    Search.ILibrarySearchUseCases Search => global::Patchouli.UseCases.Search.UnavailableLibrarySearchUseCases.Instance;
    Documents.IDocumentMapReadUseCases DocumentMapRead => Documents.UnavailableDocumentMapRead.Instance;
    Documents.ITranslationReadUseCases TranslationRead => Documents.UnavailableTranslationRead.Instance;
    Resources.IStyleReadUseCases StyleRead => Resources.UnavailableStyleRead.Instance;
    Resources.ILegacyBibReadUseCases LegacyBibRead => Resources.UnavailableLegacyBibRead.Instance;

    Snapshots.ILibrarySnapshotUseCases Snapshots =>
        global::Patchouli.UseCases.Snapshots.UnavailableLibrarySnapshots.Instance;

    Ocr.ILibraryOcrQueueUseCases OcrQueue => Ocr.UnavailableOcrQueue.Instance;
    Ocr.ILibraryOcrPresetUseCases OcrPresets => Ocr.UnavailableOcrPresets.Instance;
    Resources.ILibraryAggregateReadUseCases LibraryAggregateRead => Resources.UnavailableLibraryAggregateRead.Instance;

    ItemWrite.ILibraryItemWriteUseCases ItemWrite =>
        global::Patchouli.UseCases.ItemWrite.UnavailableLibraryItemWrite.Instance;

    ItemRead.ILibraryItemReadUseCases ItemRead =>
        global::Patchouli.UseCases.ItemRead.UnavailableLibraryItemRead.Instance;

    Browse.ILibraryBrowseUseCases Browse => global::Patchouli.UseCases.Browse.UnavailableLibraryBrowse.Instance;
    ILibraryChangeUseCases Changes => UnavailableLibraryChanges.Instance;
    Import.ILibraryImportUseCases Import => global::Patchouli.UseCases.Import.UnavailableLibraryImport.Instance;
}

/// <summary>Strongly typed access to the current session's use cases, without implementation casts.</summary>
public interface ILibraryUseCaseSource
{
    ILibraryUseCases UseCases { get; }
}

/// <summary>Connection epochs are device observations, never Library revisions.</summary>
public interface ILibraryConnectionState
{
    long ConnectionGeneration { get; }
    string? ConnectionError { get; }
}

/// <summary>The common local/remote lifetime shape, without any implementation graph.</summary>
public interface ILibrarySessionHandle : ILibraryUseCaseSource, IAsyncDisposable
{
}
