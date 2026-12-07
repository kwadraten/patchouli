using System.Text.Json;
using Patchouli.Core.CitationInterop;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Remote;

public static class PeerInteractionProtocol
{
    public const string CitationsPath = "/peer/library/v1/citations";
    public const string CapturePath = "/peer/library/v1/capture";
    public const string BrowsePath = "/peer/library/v1/browse";
    public const string ItemReadPath = "/peer/library/v1/item-read";
    public const string DocumentPageReadPath = "/peer/library/v1/document-page-read";
    public const string ItemWritePath = "/peer/library/v1/item-write";
    public const int MaxRequestBytes = 2 * 1024 * 1024;

    public static bool IsPath(string path)
    {
        return path is CitationsPath or CapturePath or BrowsePath or ItemReadPath or DocumentPageReadPath
            or ItemWritePath or PeerPageContentProtocol.Path;
    }

    public static bool SafeError(string code)
    {
        return code is
            "missing_precondition" or "page_edit_stale_draft" or "page_edit_session_ended"
            or "page_edit_superseded_draft" or "item_read_too_large"
            or "validation_failed" or "invalid_argument" or "invalid_state" or "not_found"
            or "not_citable" or
            "library_mismatch" or "unsupported_operation" or "conflict" or "mapping_required" or
            "biblatex_parse_failed" or "biblatex_write_failed" or "biblatex_helper_failed" or "biblatex_verify_failed"
            or
            "biblatex_missing_title" or "biblatex_encoding_error" or "biblatex_general_export_forbidden"
            or "item_merged" or "item_in_trash" or
            "database_error" or "cayw_translator_unsupported" or "cayw_key_not_found" or "cayw_format_unsupported" or
            "bibliography_attachment_unavailable" or "csl_style_not_found" or "csl_render_failed" or
            "SESSION_ID_NOT_PROVIDED" or "SESSION_EXISTS" or "CAPTURE_SESSION_CAPACITY" or "DUPLICATE_CHECK_FAILED" or
            "SESSION_NOT_FOUND" or "CONNECTOR_VERSION_OUTDATED" or "UNSUPPORTED_CAPABILITY" or "UNSUPPORTED_PAYLOAD" or
            "INVALID_ITEM" or "TITLE_REQUIRED" or "LIBRARY_NOT_WRITABLE" or "TARGET_NOT_FOUND" or "REQUEST_TOO_LARGE" or
            "PARENT_NOT_FOUND" or "UNSUPPORTED_ATTACHMENT" or "FILE_ALREADY_OWNED" or
            "session_unavailable" or "capability_unavailable" or "session_rate_limited" or
            TranslationCaptureErrorCodes.InvalidConfiguration or TranslationCaptureErrorCodes.InvalidInput or
            TranslationCaptureErrorCodes.Unavailable or TranslationCaptureErrorCodes.Timeout
            or TranslationCaptureErrorCodes.HttpFailure or
            TranslationCaptureErrorCodes.InvalidResponse or TranslationCaptureErrorCodes.ResponseTooLarge
            or TranslationCaptureErrorCodes.NoResults or
            TranslationCaptureErrorCodes.SelectionExpired or TranslationCaptureErrorCodes.InvalidSelection
            or TranslationCaptureErrorCodes.SelectionCapacity;
    }
}

public sealed record PeerInteractionRequest(LibraryId LibraryId, string Operation, JsonElement Payload);

public sealed record PeerDocumentPages(DocumentInstanceId DocumentId);

public sealed record PeerItemMetadataWrite(
    ItemId ItemId,
    string? ExpectedUpdatedAt,
    string? Yaml,
    bool PreserveTags = false,
    bool PreserveCollections = false);

public sealed record PeerCitationQuery(string? Query, int Limit = 500);

public sealed record PeerCitationItem(ItemId ItemId);

public sealed record PeerCitationFormat(
    CitationPick Pick,
    string? Format,
    CitationFormatOptions Options,
    string? StyleId = null,
    string? Locale = null,
    bool PreferHtml = false);

public sealed record PeerCitationExport(IReadOnlyList<string> Keys, string? Translator);

public sealed record PeerCitationText(string Text);

public sealed record PeerCaptureAttachment(string SessionId, string ParentSourceKey);

public sealed record PeerTranslationInput(string Input, WebCaptureTargetSelection? Target);

public sealed record PeerTranslationSelect(
    string Receipt,
    IReadOnlyList<string>? Keys = null,
    string? Identifier = null);

internal interface IPeerInteractionClient
{
    Task<Result<T>> InvokeAsync<T>(string path, string operation, object payload, CancellationToken cancellationToken)
        where T : class;
}
