using System.Text.Json;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Time;

namespace Patchouli.Host.Capture;

/// <summary>
/// Local implementation of the web capture use case (issue #59, ADR 0058). One instance belongs
/// to one Library session: its connector session map (sessionID → created items, TTL, bounded)
/// dies with the session, so a Library switch invalidates every capture session. Writes go
/// through <see cref="IItemService.CreateItemsAsync"/> (one transaction, one revision); duplicate
/// candidates come from one bounded exact identifier probe and are reported, never merged.
/// Attachments (M3) resolve the session's parent item and consume the staged upload through the
/// one shared import chain; the caller always releases the staging lease afterwards.
/// </summary>
public sealed class WebCaptureService : IWebCaptureService
{
    public const int MaxItemsPerBatch = 200;
    public const int MaxSessionIdLength = 128;
    public const int MaxParentSourceKeyLength = 128;
    public const int DefaultMaxSessions = 256;
    public static readonly TimeSpan DefaultSessionTtl = TimeSpan.FromMinutes(10);

    private static readonly HashSet<string> DuplicateSchemes = new(StringComparer.Ordinal)
    {
        BuiltInIdentifierSchemes.DOI, BuiltInIdentifierSchemes.ISBN, BuiltInIdentifierSchemes.ISSN,
        BuiltInIdentifierSchemes.Pmid, BuiltInIdentifierSchemes.Pmcid, BuiltInIdentifierSchemes.ArXiv,
        BuiltInIdentifierSchemes.URL
    };

    private readonly IItemService _items;
    private readonly ICollectionService _collections;
    private readonly ILibraryIdentityService _library;
    private readonly IItemIdentifierLookup _identifiers;
    private readonly IFileImportService _imports;
    private readonly IWebCaptureTargetProvider _targets;
    private readonly IClock _clock;
    private readonly TimeSpan _sessionTtl;
    private readonly int _maxSessions;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CaptureSession> _sessions = new(StringComparer.Ordinal);

    public WebCaptureService(
        IItemService items,
        ICollectionService collections,
        ILibraryIdentityService library,
        IItemIdentifierLookup identifiers,
        IFileImportService imports,
        IWebCaptureTargetProvider targets,
        IClock clock,
        TimeSpan? sessionTtl = null,
        int maxSessions = DefaultMaxSessions)
    {
        _items = items;
        _collections = collections;
        _library = library;
        _identifiers = identifiers;
        _imports = imports;
        _targets = targets;
        _clock = clock;
        _sessionTtl = sessionTtl ?? DefaultSessionTtl;
        _maxSessions = Math.Max(1, maxSessions);
    }

    public async Task<Result<WebCaptureTarget>> GetCurrentTargetAsync(CancellationToken cancellationToken = default)
    {
        Result<LibraryMetadata> library = await _library.GetCurrentLibraryAsync(cancellationToken);
        if (library.IsFailure)
        {
            return Result<WebCaptureTarget>.Failure(WebCaptureErrorCodes.LibraryNotWritable,
                "No writable Library is open.");
        }

        CollectionId? selected = await _targets.GetSelectedCollectionAsync(cancellationToken);
        return await ResolveTargetCoreAsync(library.Value, selected, cancellationToken);
    }

    public async Task<Result<WebCaptureTarget>> ResolveTargetAsync(WebCaptureTargetSelection target,
        CancellationToken cancellationToken = default)
    {
        Result<LibraryMetadata> library = await _library.GetCurrentLibraryAsync(cancellationToken);
        if (library.IsFailure || library.Value.LibraryId != target.LibraryId)
        {
            return Result<WebCaptureTarget>.Failure(WebCaptureErrorCodes.TargetNotFound,
                "The capture target is not in this Library.");
        }

        return await ResolveTargetCoreAsync(library.Value, target.CollectionId, cancellationToken);
    }

    private async Task<Result<WebCaptureTarget>> ResolveTargetCoreAsync(LibraryMetadata library, CollectionId? selected,
        CancellationToken cancellationToken)
    {
        bool filesEditable = await _imports.HasManagedDestinationAsync(cancellationToken);
        LibraryId libraryId = library.LibraryId;
        if (selected is not { } collectionId)
        {
            return Result<WebCaptureTarget>.Success(new WebCaptureTarget(
                    WebCaptureTarget.LibraryTargetId(libraryId), library.DisplayName, 0, libraryId, null)
                { FilesEditable = filesEditable });
        }

        Result<IReadOnlyList<Collection>> collections = await _collections.ListCollectionsAsync(cancellationToken);
        if (collections.IsFailure)
        {
            return Result<WebCaptureTarget>.Failure(collections.ErrorCode!, collections.ErrorMessage!);
        }

        Collection? collection =
            collections.Value.FirstOrDefault(c => c.CollectionId == collectionId && c.LibraryId == libraryId);
        return collection is null
            ? Result<WebCaptureTarget>.Failure(WebCaptureErrorCodes.TargetNotFound,
                "The selected collection no longer exists.")
            : Result<WebCaptureTarget>.Success(new WebCaptureTarget(
                    WebCaptureTarget.CollectionTargetId(collectionId), collection.Name, 1, libraryId, collectionId)
                { FilesEditable = filesEditable });
    }

    public async Task<Result<WebCaptureBatchResult>> SaveBatchAsync(WebCaptureBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (string.IsNullOrWhiteSpace(batch.SessionId))
        {
            return Failure(WebCaptureErrorCodes.SessionIdNotProvided, "A capture session id is required.");
        }

        if (batch.SessionId.Length > MaxSessionIdLength)
        {
            return Failure(WebCaptureErrorCodes.InvalidItem,
                $"The session id exceeds {MaxSessionIdLength} characters.");
        }

        if (batch.Format is not (WebCaptureItemFormat.ZoteroConnectorItem or WebCaptureItemFormat.ZoteroApiItem))
        {
            return Failure(WebCaptureErrorCodes.UnsupportedPayload, $"Unsupported capture format '{batch.Format}'.");
        }

        if (batch.Items.Count == 0)
        {
            return Failure(WebCaptureErrorCodes.InvalidItem, "The batch contains no items.");
        }

        if (batch.Items.Count > MaxItemsPerBatch)
        {
            return Failure(WebCaptureErrorCodes.RequestTooLarge,
                $"A batch may contain at most {MaxItemsPerBatch} items.");
        }

        // Map and validate the whole batch before touching session state or the database.
        DateTimeOffset now = _clock.UtcNow;
        List<ZoteroMappedItem> mapped = new(batch.Items.Count);
        HashSet<string> sourceKeys = new(StringComparer.Ordinal);
        for (int index = 0; index < batch.Items.Count; index++)
        {
            Result<ZoteroMappedItem> item = batch.Format == WebCaptureItemFormat.ZoteroApiItem
                ? ZoteroItemMapper.MapApi(batch.Items[index], now)
                : ZoteroItemMapper.Map(batch.Items[index], now);
            if (item.IsFailure)
            {
                return Failure(item.ErrorCode!, $"Item {index}: {item.ErrorMessage}",
                    index, (item.Details as WebCaptureFailureDetails)?.Field);
            }

            if (item.Value.SourceKey is { } key && !sourceKeys.Add(key))
            {
                return Failure(WebCaptureErrorCodes.InvalidItem, $"Item {index}: duplicate item id '{key}'.", index,
                    "id");
            }

            mapped.Add(item.Value);
        }

        Result<WebCaptureTarget> target = batch.Target is { } explicitTarget
            ? await ResolveTargetAsync(explicitTarget, cancellationToken)
            : await GetCurrentTargetAsync(cancellationToken);
        if (target.IsFailure)
        {
            return Failure(target.ErrorCode!, target.ErrorMessage!);
        }

        // Reserve the session id before writing so a concurrent retry cannot write twice.
        string? admissionError = TryReserve(batch.SessionId);
        if (admissionError is not null)
        {
            return Failure(admissionError, admissionError == WebCaptureErrorCodes.SessionExists
                ? "This capture session was already saved."
                : "All capture session slots are busy; retry after an in-flight capture completes.");
        }

        bool committed = false;
        try
        {
            Result<Dictionary<string, List<ItemId>>> candidates = await FindCandidatesAsync(mapped, cancellationToken);
            if (candidates.IsFailure)
            {
                return Failure(candidates.ErrorCode!, candidates.ErrorMessage!);
            }

            Dictionary<string, List<ItemId>> candidatesByIdentifier = candidates.Value;
            IReadOnlyList<CollectionId>? collections =
                target.Value.CollectionId is { } collectionId ? [collectionId] : null;
            CreateItemRequest[] requests = mapped.Select(item => item.Request with
            {
                Collections = collections,
                CaptureProvenance = new ItemCaptureProvenance(batch.Source, batch.SourceUri, item.ProvenanceJson)
            }).ToArray();

            Result<IReadOnlyList<ItemId>> created = await _items.CreateItemsAsync(requests, cancellationToken);
            if (created.IsFailure)
            {
                int? index = (created.Details as ItemBatchFailureDetails)?.RequestIndex;
                return created.ErrorCode switch
                {
                    AppErrorCodes.NotFound => Failure(WebCaptureErrorCodes.TargetNotFound,
                        "The capture target collection no longer exists; nothing was saved."),
                    AppErrorCodes.ValidationFailed => Failure(WebCaptureErrorCodes.InvalidItem,
                        index is null ? created.ErrorMessage! : $"Item {index}: {created.ErrorMessage}", index),
                    _ => Result<WebCaptureBatchResult>.Failure(created.ErrorCode!, created.ErrorMessage!)
                };
            }

            WebCaptureItemOutcome[] outcomes = mapped.Select((item, index) => new WebCaptureItemOutcome(
                    index,
                    item.SourceKey,
                    created.Value[index],
                    (item.Request.Identifiers ?? [])
                    .SelectMany(identifier => candidatesByIdentifier.TryGetValue(Key(identifier), out List<ItemId>? ids)
                        ? ids
                        : [])
                    .Distinct()
                    .ToArray(),
                    item.Warnings))
                .ToArray();
            Commit(batch.SessionId, target.Value, outcomes);
            committed = true;
            return Result<WebCaptureBatchResult>.Success(
                new WebCaptureBatchResult(batch.SessionId, target.Value, outcomes));
        }
        finally
        {
            if (!committed)
            {
                Release(batch.SessionId);
            }
        }
    }

    /// <summary>The items created by a still-live capture session (M3 attachment/session-update lookups).</summary>
    public IReadOnlyDictionary<string, ItemId>? TryGetSessionItems(string sessionId)
    {
        lock (_gate)
        {
            Prune(_clock.UtcNow);
            return _sessions.TryGetValue(sessionId, out CaptureSession? session) && session.Committed
                ? session.ItemsBySourceKey
                : null;
        }
    }

    /// <summary>
    /// Issue #59 M3: attaches a Host-staged, verified file to the item the capture session created
    /// under the parent key. The session map is the only resolver — a Connector item key never
    /// becomes a Patchouli id. The staged file is consumed through the one shared import chain
    /// (validation, managed placement in the first file search root, fingerprint, dedupe, atomic
    /// commit): same parent + same content is idempotent, another parent owning the same content
    /// is an explicit conflict. The staging lease stays with the caller and is always released,
    /// so no temporary file survives the request.
    /// </summary>
    public async Task<Result<WebCaptureAttachmentResult>> SaveAttachmentAsync(
        WebCaptureAttachmentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return AttachmentFailure(WebCaptureErrorCodes.SessionIdNotProvided, "A capture session id is required.");
        }

        if (request.SessionId.Length > MaxSessionIdLength)
        {
            return AttachmentFailure(WebCaptureErrorCodes.InvalidItem,
                $"The session id exceeds {MaxSessionIdLength} characters.");
        }

        if (string.IsNullOrWhiteSpace(request.ParentSourceKey) ||
            request.ParentSourceKey.Length > MaxParentSourceKeyLength)
        {
            return AttachmentFailure(WebCaptureErrorCodes.ParentNotFound,
                "A parent item key created by this capture session is required.");
        }

        if (request.File is null || string.IsNullOrWhiteSpace(request.File.LocalPath))
        {
            return AttachmentFailure(WebCaptureErrorCodes.InvalidItem, "A staged upload is required.");
        }

        IReadOnlyDictionary<string, ItemId>? session = TryGetSessionItems(request.SessionId);
        if (session is null)
        {
            return AttachmentFailure(WebCaptureErrorCodes.SessionNotFound,
                "The capture session has expired or was never saved.");
        }

        if (!session.TryGetValue(request.ParentSourceKey, out ItemId parent))
        {
            return AttachmentFailure(WebCaptureErrorCodes.ParentNotFound,
                "The capture session did not create an item under this parent key.");
        }

        Result<FileImportResult> imported = await _imports.ImportAsync(
            new FileImportRequest(
                request.File.LocalPath,
                "pdf",
                FileImportTrigger.WebCaptureAttachment,
                AttachToItemId: parent,
                // The staging port validated this name for path safety; GetFileName is defense
                // in depth so an uploaded attachment never lands under an opaque temporary name.
                TargetFileName: string.IsNullOrWhiteSpace(request.File.FileName)
                    ? null
                    : Path.GetFileName(request.File.FileName.Trim())),
            cancellationToken);
        if (imported.IsFailure)
        {
            if (imported.ErrorCode == FileImportErrorCodes.FileAlreadyOwned)
            {
                return AttachmentFailure(WebCaptureErrorCodes.FileAlreadyOwned,
                    imported.ErrorMessage ?? "The same file content is already attached to another item.");
            }

            return Result<WebCaptureAttachmentResult>.Failure(
                imported.ErrorCode ?? AppErrorCodes.InvalidState,
                imported.ErrorMessage ?? "The attachment could not be imported.");
        }

        FileImportResult value = imported.Value;
        if (value.DocumentInstanceId is null)
        {
            return AttachmentFailure(AppErrorCodes.InvalidState,
                "The attachment import did not report a document instance.");
        }

        return Result<WebCaptureAttachmentResult>.Success(new WebCaptureAttachmentResult(
            parent,
            DocumentInstanceId.Parse(value.DocumentInstanceId),
            value.Reused,
            value.PageCount,
            // "ingested": the metadata and the file were saved — never claimed as OCR'd or indexed.
            value.BodyStatus));
    }

    private static Result<WebCaptureAttachmentResult> AttachmentFailure(string code, string message)
    {
        return Result<WebCaptureAttachmentResult>.Failure(code, message);
    }

    private async Task<Result<Dictionary<string, List<ItemId>>>> FindCandidatesAsync(List<ZoteroMappedItem> mapped,
        CancellationToken cancellationToken)
    {
        ItemIdentifierInput[] probe = mapped
            .SelectMany(static item => item.Request.Identifiers ?? [])
            .Select(static identifier => identifier with
            {
                Scheme = BuiltInIdentifierSchemes.Normalize(identifier.Scheme), Value = identifier.Value.Trim()
            })
            .Where(static identifier => DuplicateSchemes.Contains(identifier.Scheme))
            .DistinctBy(Key)
            .ToArray();
        Dictionary<string, List<ItemId>> result = new(StringComparer.Ordinal);
        // Keep every probe bounded, including batches with many ISBN/ISSN values per item.
        foreach (ItemIdentifierInput[] chunk in probe.Chunk(IItemIdentifierLookup.MaxIdentifiers))
        {
            Result<IReadOnlyList<ItemIdentifierMatch>> matches =
                await _identifiers.FindActiveItemsAsync(chunk, cancellationToken);
            if (matches.IsFailure)
            {
                return Result<Dictionary<string, List<ItemId>>>.Failure(WebCaptureErrorCodes.DuplicateCheckFailed,
                    "Duplicate candidate lookup failed; nothing was saved. Retry the capture later.");
            }

            foreach (ItemIdentifierMatch match in matches.Value)
            {
                string key = Key(new ItemIdentifierInput(match.Scheme, match.Value));
                if (!result.TryGetValue(key, out List<ItemId>? ids))
                {
                    result[key] = ids = new List<ItemId>();
                }

                ids.Add(match.ItemId);
            }
        }

        return Result<Dictionary<string, List<ItemId>>>.Success(result);
    }

    private static string Key(ItemIdentifierInput identifier)
    {
        return BuiltInIdentifierSchemes.Normalize(identifier.Scheme) + "\0" +
               identifier.Value.Trim().ToUpperInvariant();
    }

    private string? TryReserve(string sessionId)
    {
        lock (_gate)
        {
            // Only real expiry frees a slot. Evicting a live committed session here would let the
            // same client session id create a second batch before its TTL, so a lost 201/409
            // response could no longer be retried idempotently.
            DateTimeOffset now = _clock.UtcNow;
            Prune(now);
            if (_sessions.ContainsKey(sessionId))
            {
                return WebCaptureErrorCodes.SessionExists;
            }

            if (_sessions.Count >= _maxSessions)
            {
                return WebCaptureErrorCodes.SessionCapacity;
            }

            _sessions[sessionId] = new CaptureSession(now + _sessionTtl, false, null,
                new Dictionary<string, ItemId>(StringComparer.Ordinal));
            return null;
        }
    }

    private void Commit(string sessionId, WebCaptureTarget target, IReadOnlyList<WebCaptureItemOutcome> outcomes)
    {
        lock (_gate)
        {
            // TTL starts at commit, not at request mapping: a long in-flight capture must not
            // hand back a session that is already about to expire.
            _sessions[sessionId] = new CaptureSession(_clock.UtcNow + _sessionTtl, true, target,
                outcomes.Where(static outcome => outcome.SourceKey is not null)
                    .ToDictionary(static outcome => outcome.SourceKey!, static outcome => outcome.ItemId,
                        StringComparer.Ordinal));
        }
    }

    private void Release(string sessionId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out CaptureSession? session) && !session.Committed)
            {
                _sessions.Remove(sessionId);
            }
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (string expired in _sessions
                     .Where(pair => pair.Value.Committed && pair.Value.ExpiresAt <= now)
                     .Select(static pair => pair.Key)
                     .ToArray())
        {
            _sessions.Remove(expired);
        }
    }

    private static Result<WebCaptureBatchResult> Failure(string code, string message, int? index = null,
        string? field = null)
    {
        return Result<WebCaptureBatchResult>.Failure(code, message,
            details: new WebCaptureFailureDetails(index, field));
    }

    private sealed record CaptureSession(
        DateTimeOffset ExpiresAt,
        bool Committed,
        WebCaptureTarget? Target,
        IReadOnlyDictionary<string, ItemId> ItemsBySourceKey);
}
