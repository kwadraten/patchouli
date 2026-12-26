using System.Text.Json;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Core.Capture;

/// <summary>
/// Web capture use case (issue #59, ADR 0058 "capture" group): the single write pipeline that
/// every capture protocol adapter (Zotero Connector, later the Translation Server client)
/// reaches through the Library session. It runs on the Host that owns the Library: a local
/// session calls it in process, a remote session forwards the protocol-neutral
/// <see cref="WebCaptureBatch"/> unchanged to the peer. Adapters never map Zotero data, write
/// SQLite or keep their own idempotency state.
/// </summary>
public interface IWebCaptureService
{
    /// <summary>The current capture target (the selected Collection, otherwise the Library).</summary>
    Task<Result<WebCaptureTarget>> GetCurrentTargetAsync(CancellationToken cancellationToken = default);

    /// <summary>Validates explicit caller selection without consulting a desktop provider.</summary>
    Task<Result<WebCaptureTarget>> ResolveTargetAsync(WebCaptureTargetSelection target,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<WebCaptureTarget>.Failure(WebCaptureErrorCodes.UnsupportedCapability,
            "Explicit capture targets are unavailable."));
    }

    /// <summary>
    /// Maps, validates and atomically creates every item of the batch in the current target, or
    /// creates nothing. A repeated <see cref="WebCaptureBatch.SessionId"/> fails with
    /// <see cref="WebCaptureErrorCodes.SessionExists"/> without writing.
    /// </summary>
    Task<Result<WebCaptureBatchResult>> SaveBatchAsync(WebCaptureBatch batch,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Issue #59 M3: attaches a Host-staged, verified file (usually a PDF the browser uploaded)
    /// to the item the capture session created under <paramref name="request.ParentSourceKey"/>.
    /// The staged file is consumed through the one import chain — validation, managed placement,
    /// fingerprint, dedupe, atomic commit — and the caller always releases the staging lease
    /// afterwards, on success and failure alike. The metadata and the file are saved; the result
    /// never claims OCR or indexing is done.
    /// </summary>
    Task<Result<WebCaptureAttachmentResult>> SaveAttachmentAsync(WebCaptureAttachmentRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Wire format of the raw items inside a <see cref="WebCaptureBatch"/>.</summary>
public enum WebCaptureItemFormat
{
    /// <summary>Zotero Connector translator item JSON (<c>/connector/saveItems</c>).</summary>
    ZoteroConnectorItem,

    /// <summary>Zotero API item JSON returned by Translation Server, including key/version.</summary>
    ZoteroApiItem
}

/// <summary>
/// Protocol-neutral capture request. Items stay raw so that mapping and validation run on the
/// Library's Host; the element values must be detached (cloned) from any parsing document.
/// </summary>
public sealed record WebCaptureBatch(
    string Source,
    WebCaptureItemFormat Format,
    string SessionId,
    string? SourceUri,
    IReadOnlyList<JsonElement> Items,
    WebCaptureTargetSelection? Target = null);

public sealed record WebCaptureTargetSelection(LibraryId LibraryId, CollectionId? CollectionId = null);

/// <summary>A capture target with an opaque id: <c>L:&lt;libraryId&gt;</c> or <c>C:&lt;collectionId&gt;</c>.</summary>
public sealed record WebCaptureTarget(
    string Id,
    string Name,
    int Level,
    LibraryId LibraryId,
    CollectionId? CollectionId)
{
    public bool FilesEditable { get; init; } = true;

    public static string LibraryTargetId(LibraryId libraryId)
    {
        return "L:" + libraryId;
    }

    public static string CollectionTargetId(CollectionId collectionId)
    {
        return "C:" + collectionId;
    }
}

/// <summary>Selects the current capture target; the desktop snapshots the UI selection, headless uses the Library.</summary>
public interface IWebCaptureTargetProvider
{
    /// <summary>The selected Collection, or <see langword="null"/> for the Library root.</summary>
    Task<CollectionId?> GetSelectedCollectionAsync(CancellationToken cancellationToken = default);
}

/// <summary>Default target provider for hosts without a selection (headless): always the Library.</summary>
public sealed class LibraryRootCaptureTargetProvider : IWebCaptureTargetProvider
{
    public static readonly LibraryRootCaptureTargetProvider Instance = new();

    public Task<CollectionId?> GetSelectedCollectionAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<CollectionId?>(null);
    }
}

public sealed record WebCaptureBatchResult(
    string SessionId,
    WebCaptureTarget Target,
    IReadOnlyList<WebCaptureItemOutcome> Items);

/// <summary>
/// One created item. <paramref name="SourceKey"/> is the client's opaque session key (never a
/// Patchouli id); duplicate candidates are reported, never merged.
/// </summary>
public sealed record WebCaptureItemOutcome(
    int Index,
    string? SourceKey,
    ItemId ItemId,
    IReadOnlyList<ItemId> DuplicateCandidates,
    IReadOnlyList<WebCaptureWarning> Warnings);

/// <summary>A reported, non-fatal mapping decision such as a field kept only in capture provenance.</summary>
public sealed record WebCaptureWarning(string Code, string Field, string Message);

/// <summary>
/// One Host-staged upload (issue #59 M3): the verified bytes the Library-owning Host wrote by
/// streaming and checking the upload (size, declared length, magic bytes). The staging path is
/// Host-internal state, never serialized to a client; a remote session forwards the bytes and
/// the peer re-stages them under its own name.
/// </summary>
public sealed record WebCaptureStagedFile(
    [property: System.Text.Json.Serialization.JsonIgnore]
    string LocalPath,
    string FileName,
    string MediaType,
    long Length,
    string Sha256);

/// <summary>
/// Protocol-neutral attachment request: the capture session, the client's opaque parent key
/// (never a Patchouli id) and the Host-staged verified file.
/// </summary>
public sealed record WebCaptureAttachmentRequest(
    string SessionId,
    string ParentSourceKey,
    WebCaptureStagedFile File);

/// <summary>
/// One attached file. <paramref name="AlreadyPresent"/> marks the idempotent case (the same
/// content was already attached to the same item). <paramref name="SaveStatus"/> is
/// "ingested": the metadata and the file were saved — never claimed as OCR'd or indexed.
/// </summary>
public sealed record WebCaptureAttachmentResult(
    ItemId ItemId,
    DocumentInstanceId DocumentInstanceId,
    bool AlreadyPresent,
    int PageCount,
    string SaveStatus);

/// <summary>Failure details attached to a capture <see cref="Result"/> failure.</summary>
public sealed record WebCaptureFailureDetails(int? ItemIndex, string? Field) : IResultFailureDetails
{
    public string Kind => "web_capture";
}

/// <summary>Stable capture error codes; the Connector-compatible ones match upstream spelling.</summary>
public static class WebCaptureErrorCodes
{
    public const string SessionIdNotProvided = "SESSION_ID_NOT_PROVIDED";
    public const string SessionExists = "SESSION_EXISTS";
    public const string SessionCapacity = "CAPTURE_SESSION_CAPACITY";
    public const string DuplicateCheckFailed = "DUPLICATE_CHECK_FAILED";
    public const string SessionNotFound = "SESSION_NOT_FOUND";
    public const string ConnectorVersionOutdated = "CONNECTOR_VERSION_OUTDATED";
    public const string UnsupportedCapability = "UNSUPPORTED_CAPABILITY";
    public const string UnsupportedPayload = "UNSUPPORTED_PAYLOAD";
    public const string InvalidItem = "INVALID_ITEM";
    public const string TitleRequired = "TITLE_REQUIRED";
    public const string LibraryNotWritable = "LIBRARY_NOT_WRITABLE";
    public const string TargetNotFound = "TARGET_NOT_FOUND";
    public const string RequestTooLarge = "REQUEST_TOO_LARGE";

    /// <summary>Issue #59 M3: the session exists but never created an item under the given key.</summary>
    public const string ParentNotFound = "PARENT_NOT_FOUND";

    /// <summary>
    /// Issue #59 M3: the attachment format is not supported (host core rejects EPUB and generic
    /// containers; only PDF is accepted this milestone).
    /// </summary>
    public const string UnsupportedAttachment = "UNSUPPORTED_ATTACHMENT";

    /// <summary>
    /// Issue #59 M3: the uploaded content is already attached to a different item; the same
    /// spelling the attachment import reports (<see cref="Patchouli.Core.Import.PdfAttachmentImportStatuses.Conflict"/>).
    /// </summary>
    public const string FileAlreadyOwned = "FILE_ALREADY_OWNED";
}

/// <summary>Capture provenance written with the item in the same transaction (unmapped fields, source keys, citationKey).</summary>
public sealed record ItemCaptureProvenance(string Source, string? SourceUri, string PayloadJson);
