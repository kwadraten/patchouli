using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Patchouli.Core;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;
using Patchouli.Host.Capture;
using Patchouli.Host.Import;

namespace Patchouli.Host.ZoteroConnector;

/// <summary>
/// Zotero Connector HTTP compatibility, stages M1–M3 (issue #59): <c>ping</c>,
/// <c>getSelectedCollection</c>, <c>saveItems</c> and <c>saveAttachment</c> under
/// <c>/connector/*</c>. It only parses the protocol: every capture decision runs in
/// <see cref="IWebCaptureService"/>, obtained per request from the current Library session, and
/// attachment bodies stream through the Host's <see cref="UploadStagingService"/> — bounded,
/// length-checked and byte-sniffed, never trusting declared headers. It owns its complete request
/// policy (Host, Origin, Connector API header, per-route method/Content-Type/body limits) so it
/// can be mounted on the shared loopback interop listener ahead of the CAYW policy, which rejects
/// browser-extension origins. Every response, including errors, carries the Zotero protocol
/// headers, because the Connector treats a 4xx/5xx without <c>X-Zotero-Version</c> as
/// "Zotero is not running". No CORS headers are ever sent, and no unimplemented endpoint
/// answers with an empty success.
/// </summary>
public sealed partial class ZoteroConnectorRequestHandler
{
    public const string PathPrefix = "/connector";
    public const int ConnectorApiVersion = 3;

    /// <summary>
    /// Capability gate below 5 so that the Connector does not enable its PDF content handler
    /// (browser PDF-viewer interception → standalone attachment saves), which this milestone
    /// does not deliver. M3 attachments arrive through translator saves
    /// (<c>downloadAssociatedFiles</c>) and stream through <c>saveAttachment</c>. This is
    /// protocol negotiation, not a claim to be Zotero.
    /// </summary>
    public const string CompatibilityGateVersion = "0.4";

    public const long MaxSmallBodyBytes = 64 * 1024;
    public const long MaxSaveItemsBodyBytes = 8 * 1024 * 1024;

    /// <summary>Issue #59 M3: per-route streaming limit for attachment bodies (upstream: 2 GiB).</summary>
    public const long MaxAttachmentBodyBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>The largest per-route body limit (the attachment limit); the shared listener's
    /// global Kestrel limit must be at least this — per-route limits are still enforced locally.</summary>
    public const long MaxRequestBodyBytes = MaxAttachmentBodyBytes;

    public const string ErrorForbiddenOrigin = "FORBIDDEN_ORIGIN";
    public const string ErrorInvalidHost = "INVALID_HOST";
    public const string ErrorApiVersionRequired = "CONNECTOR_API_VERSION_REQUIRED";
    public const string ErrorUnsupportedMediaType = "UNSUPPORTED_MEDIA_TYPE";
    public const string ErrorMethodNotAllowed = "METHOD_NOT_ALLOWED";
    public const string ErrorLengthRequired = "CONTENT_LENGTH_REQUIRED";
    public const string ErrorInvalidJson = "INVALID_JSON";
    public const string ErrorInvalidMetadata = "INVALID_METADATA";
    public const string ErrorNotFound = "NOT_FOUND";
    public const string ErrorNoSyncRunner = "NO_SYNC_RUNNER";
    public const string ErrorInternal = "INTERNAL_ERROR";

    /// <summary>
    /// Upstream Connector endpoints this stage does not implement; each answers 501. M3 delivers
    /// <c>saveAttachment</c>; <c>saveStandaloneAttachment</c> stays unimplemented because a
    /// standalone attachment must create its own document item with its own metadata mapping,
    /// which is deliberately not part of this milestone's single attach pipeline.
    /// </summary>
    public static readonly IReadOnlySet<string> UnsupportedEndpoints = new HashSet<string>(StringComparer.Ordinal)
    {
        "saveStandaloneAttachment", "saveSingleFile", "saveSnapshot", "updateSession",
        "getRecognizedItem", "saveAttachmentFromResolver", "getTranslators", "detect",
        "getTranslatorCode", "import", "installStyle", "getClientHostnames", "proxies", "sendToBack",
        "document/execCommand", "document/respond"
    };

    private static readonly string[] ExtensionOriginSchemes =
        ["chrome-extension", "moz-extension", "safari-web-extension", "ms-browser-extension"];

    private readonly Func<IWebCaptureService?> _captureAccessor;
    private readonly UploadStagingService? _uploads;
    private readonly TranslatorStore? _translators;
    private readonly Action<Exception, string>? _reportUnexpected;
    private readonly CancellationToken _shutdownToken;

    /// <param name="captureAccessor">
    /// Returns the capture use case of the current Library session, or <see langword="null"/>
    /// when no session is admitted (no Library, disconnected remote, draining switch).
    /// </param>
    public ZoteroConnectorRequestHandler(
        Func<IWebCaptureService?> captureAccessor,
        Action<Exception, string>? reportUnexpected = null,
        CancellationToken shutdownToken = default)
        : this(captureAccessor, reportUnexpected, shutdownToken, null)
    {
    }

    /// <param name="uploads">
    /// The Host-owned upload staging service for attachment bodies. When null the attachment
    /// endpoint is not delivered and answers 501 instead of pretending to save.
    /// </param>
    internal ZoteroConnectorRequestHandler(
        Func<IWebCaptureService?> captureAccessor,
        Action<Exception, string>? reportUnexpected,
        CancellationToken shutdownToken,
        UploadStagingService? uploads, TranslatorStore? translators = null)
    {
        _translators = translators;
        _captureAccessor = captureAccessor;
        _uploads = uploads;
        _reportUnexpected = reportUnexpected;
        _shutdownToken = shutdownToken;
    }

    /// <summary>True when the request belongs to this adapter (mount point for the shared listener).</summary>
    public static bool Matches(HttpRequest request)
    {
        return request.Path.StartsWithSegments(PathPrefix, StringComparison.Ordinal);
    }

    public async Task HandleAsync(HttpContext context)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;
        response.OnStarting(static state =>
        {
            IHeaderDictionary headers = ((HttpResponse)state).Headers;
            headers["X-Zotero-Version"] = CompatibilityGateVersion;
            headers["X-Zotero-Connector-API-Version"] = ConnectorApiVersion.ToString(CultureInfoInvariant);
            headers["X-Patchouli-Version"] = BuildInfo.Version;
            headers.CacheControl = "no-store";
            return Task.CompletedTask;
        }, response);

        if (_shutdownToken.IsCancellationRequested)
        {
            // Stop-admission is already in effect: do not start a new capture against a Library
            // that is switching or shutting down.
            await WriteUnavailableAsync(context);
            return;
        }

        if (!IsLoopbackHost(request.Host.Host))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ErrorInvalidHost,
                "Only loopback Host headers are accepted.");
            return;
        }

        bool hasApiHeader = TryReadApiVersion(request, out int apiVersion);
        if (!IsOriginAllowed(request, hasApiHeader))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, ErrorForbiddenOrigin,
                "This origin may not use the connector endpoint.");
            return;
        }

        string method = request.Path.Value!.Length > PathPrefix.Length + 1
            ? request.Path.Value[(PathPrefix.Length + 1)..]
            : string.Empty;

        if (HttpMethods.IsOptions(request.Method) || HttpMethods.IsHead(request.Method))
        {
            // Upstream answers OPTIONS/HEAD with 200 and no CORS grant, so cross-origin
            // preflights from web pages fail.
            response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        switch (method)
        {
            case "ping":
                await HandlePingAsync(context, hasApiHeader, apiVersion);
                return;
            case "getTranslators":
            case "getTranslatorCode":
                if (GetTranslatorSnapshot() is { Hash: not null } snapshot)
                {
                    await HandleTranslatorAsync(context, hasApiHeader, apiVersion, method, snapshot);
                    return;
                }

                break;
            case "getSelectedCollection":
                await HandleGetSelectedCollectionAsync(context, hasApiHeader, apiVersion);
                return;
            case "hasAttachmentResolvers":
                if (await ValidateSmallObjectAsync(context, hasApiHeader, apiVersion))
                {
                    await WriteJsonAsync(context, StatusCodes.Status200OK, JsonValue.Create(false));
                }

                return;
            case "saveItems":
                await HandleSaveItemsAsync(context, hasApiHeader, apiVersion);
                return;
            case "saveAttachment":
                await HandleSaveAttachmentAsync(context, hasApiHeader, apiVersion);
                return;
            case "delaySync":
                await WriteErrorAsync(context, StatusCodes.Status501NotImplemented, ErrorNoSyncRunner,
                    "Patchouli has no Zotero sync runner.");
                return;
        }

        if (UnsupportedEndpoints.Contains(method))
        {
            await WriteJsonAsync(context, StatusCodes.Status501NotImplemented, new JsonObject
            {
                ["error"] = WebCaptureErrorCodes.UnsupportedCapability,
                ["capability"] = method,
                ["message"] = "This connector capability is not supported by Patchouli yet."
            });
            return;
        }

        await WriteErrorAsync(context, StatusCodes.Status404NotFound, ErrorNotFound, "Unknown connector endpoint.");
    }

    private static readonly IFormatProvider CultureInfoInvariant = System.Globalization.CultureInfo.InvariantCulture;

    private async Task HandlePingAsync(HttpContext context, bool hasApiHeader, int apiVersion)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(
                "<!DOCTYPE html><html><head><title>Patchouli</title></head><body>" +
                "Patchouli is running and accepts Zotero Connector metadata saves.</body></html>",
                context.RequestAborted);
            return;
        }

        if (!await CheckPostAsync(context, hasApiHeader, apiVersion, MaxSmallBodyBytes, true))
        {
            return;
        }

        // The ping body ({activeURL}) is not used: reportActiveURL is off.
        if (await ReadBodyAsync(context, MaxSmallBodyBytes) is null)
        {
            return;
        }

        JsonObject response = PingResponse(_uploads is not null);
        if (GetTranslatorSnapshot()?.Hash is { } hash)
        {
            response["prefs"]!["translatorsHash"] = hash;
            response["prefs"]!["sortedTranslatorHash"] = hash;
        }

        await WriteJsonAsync(context, StatusCodes.Status200OK, response);
    }

    public static JsonObject PingResponse()
    {
        return PingResponse(true);
    }

    private static JsonObject PingResponse(bool attachments)
    {
        return new JsonObject
        {
            ["prefs"] = new JsonObject
            {
                ["automaticSnapshots"] = false,
                ["downloadAssociatedFiles"] = attachments,
                ["supportsAttachmentUpload"] = false,
                ["supportsTagsAutocomplete"] = false,
                ["canUserAddNote"] = false,
                ["googleDocsAddNoteEnabled"] = false,
                ["googleDocsAddAnnotationEnabled"] = false,
                ["googleDocsCitationExplorerEnabled"] = false,
                ["reportActiveURL"] = false
            },
            ["patchouli"] = new JsonObject
            {
                ["stage"] = "M3",
                ["connectorApiVersion"] = ConnectorApiVersion,
                ["capabilities"] = new JsonObject
                {
                    ["saveItems"] = true,
                    ["getSelectedCollection"] = true,
                    ["attachments"] = attachments,
                    ["snapshots"] = false,
                    ["sessionUpdate"] = false,
                    ["translationServer"] = false
                }
            }
        };
    }

    private TranslatorSnapshot? GetTranslatorSnapshot()
    {
        try
        {
            return _translators?.Current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or InvalidDataException)
        {
            ReportUnexpected(ex, "translator-registry");
            return null;
        }
    }

    private async Task HandleTranslatorAsync(HttpContext context, bool hasApiHeader, int apiVersion, string method,
        TranslatorSnapshot snapshot)
    {
        if (!await CheckPostAsync(context, hasApiHeader, apiVersion, MaxSmallBodyBytes, false) ||
            await ReadBodyAsync(context, MaxSmallBodyBytes) is not { } body)
        {
            return;
        }

        using JsonDocument? request = await ParseObjectAsync(context, body);
        if (request is null)
        {
            return;
        }

        if (method == "getTranslators")
        {
            try
            {
                await _translators!.RefreshOfficialIfDueAsync(context.RequestAborted);
            }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested &&
                                       ex is HttpRequestException or IOException or InvalidDataException
                                           or JsonException
                                           or UnauthorizedAccessException or OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning("Using cached translator metadata: {0}", ex.Message);
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(_translators!.Current.Metadata, context.RequestAborted);
            return;
        }

        if (!request.RootElement.TryGetProperty("translatorID", out JsonElement id) ||
            id.ValueKind != JsonValueKind.String || !Guid.TryParseExact(id.GetString(), "D", out _))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ErrorInvalidMetadata,
                "Invalid translatorID.");
            return;
        }

        TranslatorScript? script = snapshot.State.Scripts.FirstOrDefault(item => item.Id == id.GetString());
        if (script is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, ErrorNotFound, "Translator not installed.");
            return;
        }

        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(script.Code, context.RequestAborted);
    }

    private async Task<bool> ValidateSmallObjectAsync(HttpContext context, bool hasApiHeader, int apiVersion)
    {
        if (!await CheckPostAsync(context, hasApiHeader, apiVersion, MaxSmallBodyBytes, false) ||
            await ReadBodyAsync(context, MaxSmallBodyBytes) is not { } body)
        {
            return false;
        }

        using JsonDocument? document = await ParseObjectAsync(context, body);
        return document is not null;
    }

    private async Task HandleGetSelectedCollectionAsync(HttpContext context, bool hasApiHeader, int apiVersion)
    {
        if (!await ValidateSmallObjectAsync(context, hasApiHeader, apiVersion))
        {
            return;
        }

        IWebCaptureService? capture = await RequireCaptureAsync(context);
        if (capture is null)
        {
            return;
        }

        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _shutdownToken);
        Result<WebCaptureTarget> target;
        try
        {
            target = await capture.GetCurrentTargetAsync(linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            await WriteUnavailableAsync(context);
            return;
        }
        catch (Exception exception)
        {
            ReportUnexpected(exception, "zotero-connector-getSelectedCollection");
            await WriteInternalErrorAsync(context);
            return;
        }

        if (target.IsFailure)
        {
            await WriteCaptureFailureAsync(context, target.ErrorCode!, target.ErrorMessage!);
            return;
        }

        WebCaptureTarget value = target.Value;
        bool filesEditable = _uploads is not null && value.FilesEditable;
        await WriteJsonAsync(context, StatusCodes.Status200OK, new JsonObject
        {
            // libraryID is the upstream numeric compatibility field, never a real Zotero id.
            ["libraryID"] = 1,
            ["libraryName"] = value.Level == 0 ? value.Name : null,
            ["libraryEditable"] = true,
            ["editable"] = true,
            ["filesEditable"] = filesEditable,
            ["id"] = value.Id,
            ["name"] = value.Name,
            ["targets"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = value.Id,
                    ["name"] = value.Name,
                    ["filesEditable"] = filesEditable,
                    ["level"] = value.Level
                }
            },
            ["tags"] = new JsonObject()
        });
    }

    private async Task HandleSaveItemsAsync(HttpContext context, bool hasApiHeader, int apiVersion)
    {
        if (!await CheckPostAsync(context, hasApiHeader, apiVersion, MaxSaveItemsBodyBytes, false) ||
            await ReadBodyAsync(context, MaxSaveItemsBodyBytes) is not { } body ||
            await ParseObjectAsync(context, body) is not { } root)
        {
            return;
        }

        using (root)
        {
            JsonElement payload = root.RootElement;
            string? sessionId = payload.TryGetProperty("sessionID", out JsonElement session) &&
                                session.ValueKind == JsonValueKind.String
                ? session.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    WebCaptureErrorCodes.SessionIdNotProvided, "sessionID is required.");
                return;
            }

            if (!payload.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, WebCaptureErrorCodes.InvalidItem,
                    "items must be an array.");
                return;
            }

            string? uri = payload.TryGetProperty("uri", out JsonElement uriElement) &&
                          uriElement.ValueKind == JsonValueKind.String
                ? uriElement.GetString()
                : null;
            // `proxy` is deliberately not read: M1 does not deproxify, and proxy data may hold credentials.

            IWebCaptureService? capture = await RequireCaptureAsync(context);
            if (capture is null)
            {
                return;
            }

            WebCaptureBatch batch = new("zotero-connector", WebCaptureItemFormat.ZoteroConnectorItem, sessionId, uri,
                items.EnumerateArray().Select(static item => item.Clone()).ToArray());
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _shutdownToken);
            Result<WebCaptureBatchResult> saved;
            try
            {
                saved = await capture.SaveBatchAsync(batch, linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                await WriteUnavailableAsync(context);
                return;
            }
            catch (Exception exception)
            {
                ReportUnexpected(exception, "zotero-connector-saveItems");
                await WriteInternalErrorAsync(context);
                return;
            }

            if (saved.IsFailure)
            {
                await WriteCaptureFailureAsync(context, saved.ErrorCode!, saved.ErrorMessage!);
                return;
            }

            if (saved.Value.Items.Any(item => item.Warnings.Any(w => w.Code == ZoteroItemMapper.WarningChildNotes)))
            {
                context.Response.Headers["X-Patchouli-Warning"] = ZoteroItemMapper.WarningChildNotes;
            }

            context.Response.StatusCode = StatusCodes.Status201Created;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = 0;
        }
    }

    /// <summary>
    /// Issue #59 M3: <c>saveAttachment</c>. The session id comes from the query string and the
    /// parent item key from the <c>X-Metadata</c> header; the
    /// body is the raw file stream. The staging service enforces the declared length, the bound
    /// and the PDF magic bytes — declared headers are never trusted — and the capture use case
    /// resolves the parent through the session's source-key map and attaches the verified file
    /// through the one import chain. The staging lease is always released, so no temporary file
    /// survives the request on any path.
    /// </summary>
    private async Task HandleSaveAttachmentAsync(HttpContext context, bool hasApiHeader, int apiVersion)
    {
        if (_uploads is null)
        {
            // No staging surface was composed for this listener: never fake a save.
            await WriteJsonAsync(context, StatusCodes.Status501NotImplemented, new JsonObject
            {
                ["error"] = WebCaptureErrorCodes.UnsupportedCapability,
                ["capability"] = "saveAttachment",
                ["message"] = "This connector capability is not supported by Patchouli yet."
            });
            return;
        }

        if (!await CheckPostAsync(context, hasApiHeader, apiVersion, MaxAttachmentBodyBytes, false,
                "application/pdf"))
        {
            return;
        }

        string sessionId = context.Request.Query["sessionID"].ToString();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                WebCaptureErrorCodes.SessionIdNotProvided, "sessionID is required.");
            return;
        }

        if (sessionId.Length > WebCaptureService.MaxSessionIdLength)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, WebCaptureErrorCodes.InvalidItem,
                $"The session id exceeds {WebCaptureService.MaxSessionIdLength} characters.");
            return;
        }

        AttachmentMetadata? metadata = await ParseAttachmentMetadataAsync(context);
        if (metadata is null)
        {
            return;
        }

        IWebCaptureService? capture = await RequireCaptureAsync(context);
        if (capture is null)
        {
            return;
        }

        string? title = metadata.Title?.Trim();
        string fileName = string.IsNullOrEmpty(title) ||
                          title.Equals("application/pdf Attachment", StringComparison.OrdinalIgnoreCase)
            ? "attachment.pdf"
            : title;
        if (!fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) &&
            !fileName.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".pdf";
        }

        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _shutdownToken);
        StagedUpload? staged = null;
        try
        {
            Result<StagedUpload> staging = await _uploads.StageAsync(
                context.Request.Body,
                new UploadDescription(fileName, "application/pdf", context.Request.ContentLength!.Value, null),
                linked.Token);
            if (staging.IsFailure)
            {
                await WriteStagingFailureAsync(context, staging);
                return;
            }

            staged = staging.Value;
            Result<WebCaptureAttachmentResult> attached = await capture.SaveAttachmentAsync(
                new WebCaptureAttachmentRequest(sessionId, metadata.ParentItem,
                    new WebCaptureStagedFile(staged.LocalPath, staged.Description.FileName,
                        staged.Description.MediaType, staged.Description.Length, staged.Sha256)),
                linked.Token);
            if (attached.IsFailure)
            {
                await WriteCaptureFailureAsync(context, attached.ErrorCode!, attached.ErrorMessage!);
                return;
            }

            // Upstream expects an empty 201 here; the saved-not-OCR'd wording lives in the
            // capture result ("ingested"), never in this body.
            context.Response.StatusCode = StatusCodes.Status201Created;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength = 0;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // A client disconnect cannot receive a response; a Library switch/shutdown still can.
            await WriteUnavailableAsync(context);
        }
        catch (Exception exception)
        {
            ReportUnexpected(exception, "zotero-connector-saveAttachment");
            await WriteInternalErrorAsync(context);
        }
        finally
        {
            if (staged is not null)
            {
                try
                {
                    await staged.DisposeAsync();
                }
                catch (IOException cleanupFailure)
                {
                    // The temporary upload could not be removed. Report it; when the response has
                    // not started, answer with the cleanup failure instead of a fake success.
                    ReportUnexpected(cleanupFailure, "zotero-connector-saveAttachment-cleanup");
                    if (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
                    {
                        await WriteErrorAsync(context, StatusCodes.Status500InternalServerError,
                            "STAGING_CLEANUP_FAILED",
                            "The attachment was saved but a temporary upload file could not be removed.");
                    }
                }
            }
        }
    }

    private sealed record AttachmentMetadata(string ParentItem, string? Title);

    private async Task<AttachmentMetadata?> ParseAttachmentMetadataAsync(HttpContext context)
    {
        // X-Metadata is a header, not a body; upstream may RFC 2047-encode non-ASCII titles.
        string raw = context.Request.Headers["X-Metadata"].ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ErrorInvalidMetadata,
                "The X-Metadata header is required.");
            return null;
        }

        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 64 });
            JsonElement root = document.RootElement;
            if (root.ValueKind is not JsonValueKind.Object)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ErrorInvalidMetadata,
                    "The X-Metadata header must be a JSON object.");
                return null;
            }

            string? parent = root.TryGetProperty("parentItemID", out JsonElement parentElement) &&
                             parentElement.ValueKind == JsonValueKind.String
                ? parentElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(parent))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, WebCaptureErrorCodes.ParentNotFound,
                    "X-Metadata.parentItemID is required.");
                return null;
            }

            string? contentType = root.TryGetProperty("contentType", out JsonElement contentTypeElement) &&
                                  contentTypeElement.ValueKind == JsonValueKind.String
                ? contentTypeElement.GetString()
                : null;
            if (contentType is not null &&
                !string.Equals(contentType.Trim(), "application/pdf", StringComparison.OrdinalIgnoreCase))
            {
                await WriteErrorAsync(context, StatusCodes.Status415UnsupportedMediaType,
                    WebCaptureErrorCodes.UnsupportedAttachment,
                    "Only PDF attachments are supported by this milestone.");
                return null;
            }

            string? title = root.TryGetProperty("title", out JsonElement titleElement) &&
                            titleElement.ValueKind == JsonValueKind.String
                ? DecodeRfc2047Words(titleElement.GetString()!)
                : null;
            return new AttachmentMetadata(parent.Trim(), title);
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ErrorInvalidMetadata,
                "The X-Metadata header is not valid JSON.");
            return null;
        }
        finally
        {
            document?.Dispose();
        }
    }

    /// <summary>
    /// Upstream encodes non-ASCII <c>X-Metadata</c> values as RFC 2047 encoded words
    /// (<c>=?charset?B|Q?…?=</c>) embedded inside the header's JSON. .NET has no built-in
    /// decoder; B and Q words with a loadable charset are replaced in place, and any
    /// unrecognized word is kept verbatim rather than guessed.
    /// </summary>
    private static string DecodeRfc2047Words(string value)
    {
        if (!value.Contains("=?", StringComparison.Ordinal))
        {
            return value;
        }

        return Rfc2047Word().Replace(value, match =>
        {
            string charset = match.Groups["charset"].Value;
            string encoding = match.Groups["encoding"].Value;
            string payload = match.Groups["payload"].Value;
            byte[]? bytes = null;
            try
            {
                bytes = encoding.Equals("B", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromBase64String(payload)
                    : encoding.Equals("Q", StringComparison.OrdinalIgnoreCase)
                        ? DecodeQuotedPrintable(payload)
                        : null;
            }
            catch (FormatException)
            {
            }

            if (bytes is null)
            {
                return match.Value;
            }

            try
            {
                return Encoding.GetEncoding(charset).GetString(bytes);
            }
            catch (ArgumentException)
            {
                return match.Value;
            }
        });
    }

    private static byte[] DecodeQuotedPrintable(string payload)
    {
        List<byte> bytes = [];
        for (int index = 0; index < payload.Length; index++)
        {
            char current = payload[index];
            if (current == '_')
            {
                bytes.Add(0x20);
                continue;
            }

            if (current == '=' && index + 2 < payload.Length &&
                Uri.IsHexDigit(payload[index + 1]) && Uri.IsHexDigit(payload[index + 2]))
            {
                bytes.Add(Convert.ToByte(payload.Substring(index + 1, 2), 16));
                index += 2;
                continue;
            }

            bytes.Add((byte)current);
        }

        return [.. bytes];
    }

    [GeneratedRegex("=\\?(?<charset>[^?]+)\\?(?<encoding>[BbQq])\\?(?<payload>[^?]*)\\?=")]
    private static partial Regex Rfc2047Word();

    /// <summary>Maps the staging port's stable failures to upstream-compatible statuses.</summary>
    private static async Task WriteStagingFailureAsync(HttpContext context, Result<StagedUpload> staging)
    {
        int status = staging.ErrorCode switch
        {
            UploadErrors.TooLarge => StatusCodes.Status413PayloadTooLarge,
            UploadErrors.LengthMismatch or UploadErrors.InvalidFileName or UploadErrors.MimeMismatch
                => StatusCodes.Status400BadRequest,
            UploadErrors.UnsupportedAttachment => StatusCodes.Status415UnsupportedMediaType,
            UploadErrors.Busy => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError
        };
        if (status == StatusCodes.Status500InternalServerError)
        {
            // Unexpected staging failures are sanitized; their messages may hold host details.
            await WriteErrorAsync(context, status, ErrorInternal,
                "The attachment could not be stored; retry the save.");
            return;
        }

        await WriteErrorAsync(context, status, staging.ErrorCode!,
            staging.ErrorMessage ?? "The attachment upload was rejected.");
    }

    private async Task<bool> CheckPostAsync(HttpContext context, bool hasApiHeader, int apiVersion, long limit,
        bool allowTextPlain, string? requiredMediaType = null)
    {
        HttpRequest request = context.Request;
        if (!HttpMethods.IsPost(request.Method))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ErrorMethodNotAllowed,
                "This endpoint only accepts POST.");
            return false;
        }

        if (!hasApiHeader)
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, ErrorApiVersionRequired,
                "The X-Zotero-Connector-API-Version header is required.");
            return false;
        }

        if (apiVersion < ConnectorApiVersion)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                WebCaptureErrorCodes.ConnectorVersionOutdated,
                $"Connector API version {ConnectorApiVersion} or newer is required.");
            return false;
        }

        string mediaType = (request.ContentType ?? string.Empty).Split(';', 2)[0].Trim();
        bool mediaTypeAllowed = requiredMediaType is not null
            ? string.Equals(mediaType, requiredMediaType, StringComparison.OrdinalIgnoreCase)
            : string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
              (allowTextPlain && string.Equals(mediaType, "text/plain", StringComparison.OrdinalIgnoreCase));
        if (!mediaTypeAllowed)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ErrorUnsupportedMediaType,
                "Unsupported Content-Type for this endpoint.");
            return false;
        }

        if (request.ContentLength is not { } length)
        {
            await WriteErrorAsync(context, StatusCodes.Status411LengthRequired, ErrorLengthRequired,
                "Content-Length is required.");
            return false;
        }

        if (length > limit)
        {
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge,
                WebCaptureErrorCodes.RequestTooLarge, "The request body exceeds the limit for this endpoint.");
            return false;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = limit;
        }

        return true;
    }

    private async Task<byte[]?> ReadBodyAsync(HttpContext context, long limit)
    {
        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _shutdownToken);
        using MemoryStream buffer = new();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, linked.Token)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge,
                        WebCaptureErrorCodes.RequestTooLarge, "The request body exceeds the limit for this endpoint.");
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // A client disconnect cannot receive a response; a Library switch/shutdown still can.
            await WriteUnavailableAsync(context);
            return null;
        }
        catch (BadHttpRequestException)
        {
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, WebCaptureErrorCodes.RequestTooLarge,
                "The request body exceeds the limit for this endpoint.");
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return buffer.ToArray();
    }

    private static async Task<JsonDocument?> ParseObjectAsync(HttpContext context, byte[] body)
    {
        try
        {
            JsonDocument document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
        }
        catch (JsonException)
        {
        }

        await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ErrorInvalidJson,
            "The request body must be a JSON object.");
        return null;
    }

    private async Task<IWebCaptureService?> RequireCaptureAsync(HttpContext context)
    {
        IWebCaptureService? capture;
        try
        {
            capture = _captureAccessor();
        }
        catch (Exception exception)
        {
            ReportUnexpected(exception, "zotero-connector-session");
            capture = null;
        }

        if (capture is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                WebCaptureErrorCodes.LibraryNotWritable, "No Library is open for capture.");
        }

        return capture;
    }

    /// <summary>
    /// A Library switch or shutdown is not a client disconnect: answer with a stable 503 instead
    /// of letting the request fall through to an empty 200. A disconnected client cannot read any
    /// response, so nothing is written in that case.
    /// </summary>
    private Task WriteUnavailableAsync(HttpContext context)
    {
        return context.RequestAborted.IsCancellationRequested
            ? Task.CompletedTask
            : WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable,
                WebCaptureErrorCodes.LibraryNotWritable, "No Library session can accept capture right now.");
    }

    private void ReportUnexpected(Exception exception, string operation)
    {
        _reportUnexpected?.Invoke(exception, operation);
    }

    private Task WriteInternalErrorAsync(HttpContext context)
    {
        // Never echo an unexpected exception: its message may contain host paths or SQL details.
        // Do not claim nothing was written: a post-commit failure can still have persisted rows.
        return WriteErrorAsync(context, StatusCodes.Status500InternalServerError, ErrorInternal,
            "Capture could not be confirmed; check the Library before retrying.");
    }

    private static Task WriteCaptureFailureAsync(HttpContext context, string code, string message)
    {
        int status = code switch
        {
            WebCaptureErrorCodes.SessionExists => StatusCodes.Status409Conflict,
            WebCaptureErrorCodes.TargetNotFound => StatusCodes.Status409Conflict,
            WebCaptureErrorCodes.FileAlreadyOwned => StatusCodes.Status409Conflict,
            WebCaptureErrorCodes.SessionIdNotProvided or WebCaptureErrorCodes.SessionNotFound
                or WebCaptureErrorCodes.InvalidItem or WebCaptureErrorCodes.TitleRequired
                or WebCaptureErrorCodes.UnsupportedPayload or WebCaptureErrorCodes.ParentNotFound
                => StatusCodes.Status400BadRequest,
            WebCaptureErrorCodes.UnsupportedAttachment => StatusCodes.Status415UnsupportedMediaType,
            WebCaptureErrorCodes.RequestTooLarge => StatusCodes.Status413PayloadTooLarge,
            WebCaptureErrorCodes.LibraryNotWritable or WebCaptureErrorCodes.SessionCapacity
                or WebCaptureErrorCodes.DuplicateCheckFailed => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError
        };
        // Unexpected codes (database errors) are not echoed: their messages may contain host details.
        // The message must not claim that nothing was written: the failure can happen after commit
        // (for example revision publication), so retry safety relies on SESSION_EXISTS instead.
        return status == StatusCodes.Status500InternalServerError
            ? WriteErrorAsync(context, status, ErrorInternal,
                "Capture could not be confirmed; check the Library before retrying.")
            : WriteErrorAsync(context, status, code, message);
    }

    private static Task WriteErrorAsync(HttpContext context, int status, string code, string message)
    {
        return WriteJsonAsync(context, status, new JsonObject { ["error"] = code, ["message"] = message });
    }

    private static async Task WriteJsonAsync(HttpContext context, int status, JsonNode body)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        try
        {
            await context.Response.WriteAsync(body.ToJsonString(), Encoding.UTF8, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
    }

    private static bool TryReadApiVersion(HttpRequest request, out int version)
    {
        version = 0;
        string value = request.Headers["X-Zotero-Connector-API-Version"].ToString();
        return !string.IsNullOrWhiteSpace(value) &&
               int.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer, CultureInfoInvariant,
                   out version);
    }

    private static bool IsOriginAllowed(HttpRequest request, bool hasApiHeader)
    {
        string origin = request.Headers.Origin.ToString();
        if (string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        {
            return IsLoopbackHost(uri.Host);
        }

        // Extension origins only prove a local extension client, and only together with the
        // Connector API header; this is not authentication.
        return hasApiHeader && ExtensionOriginSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address);
    }
}
