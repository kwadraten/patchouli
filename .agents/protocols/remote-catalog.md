# Remote Library protocol

Under [ADR 0058](../adr/0058-host-library-session-local-or-remote-pass-through.md), the UI calls its
local Host in process. A local Library executes without peer HTTP; a remote session implements
the same `ILibraryUseCases` through the peer, never by opening a local database or borrowing local
Library services. The narrower Agent-facing surface is defined in [the MCP protocol](mcp-protocol.md#local-and-remote-library-sessions).

## Listener and authorization

The local device runtime owns an opt-in IPv4 loopback peer listener. A normal Host serving
an admitted **local** Library can share it; a Host currently passing through to another peer
cannot recursively share that remote Library. Library switches do not restart the listener.
Access across devices uses a user-managed tunnel terminating on loopback, not a Host-managed
network, proxy or peer administration channel.

The separate `ICatalogPeerControl` is an in-process, device-only sharing seam. There is no
HTTP administration or credential-minting endpoint. The desktop can configure sharing and issue
short-lived credentials with a selected expiry and one-time secret display. Short-lived grants
are volatile. A configured long-term token is device-local settings data and may be loaded again
by the configured listener; rotation invalidates the replaced grant. Neither is a Library setting.

Generated short-lived credentials contain 256 random bits and are independent of the MCP token.
Authentication compares SHA-256 digests in constant time. Each grant is bound to one LibraryId
and an explicit `CatalogPeerScope`; the peer enforces expiry, revocation and scope on requests.
The POST LibraryId must also match the current Library and grant. A valid credential missing
the required scope receives HTTP 403 / `insufficient_scope`.
The local issuance result has a consume-once secret and an independent random 128-bit
non-secret revocation handle. Unknown, expired and already-revoked handles all yield the
same completed result. Revocation management never needs plaintext credentials.

Listener status counts **active requests**, including open change streams, not idle clients.

## HTTP surface

- `GET /peer/catalog/v1/session`: protocol version, Library identity/display name/revision,
  and the admitted session's live capability descriptor (retained by the remote session, not replaced by protocol constants).
- `POST /peer/catalog/v1/browse`: `{ libraryId, request }`, where `request` has the existing
  `LibraryCatalogBrowseRequest` keyset cursor and filter semantics.
- `POST /peer/catalog/v1/changes`: the same bound request, but its cursor must be null;
  returns `application/x-ndjson` as described below.
- Authorization: `Authorization: Bearer <credential>`. Credentials never appear in URLs or
  response bodies. Requests with a browser Origin or non-loopback Host are refused; no CORS.

Short-request replies are `{ value, errorCode }`, exactly one non-null. Errors carry stable generic codes,
not exception messages, SQLite details, paths or credentials. Identity comes from the existing
Library metadata snapshot; browse delegates to the existing Catalog use case and retains its
page snapshot watermark. Connecting, issuing credentials and switching do not mint Library
revisions. Device admission and client connection generations are distinct from that revision.

### Bounds

- Catalog browse/change request body: 64 KiB; JSON depth 16; page size 1 through `CatalogLimits.MaxPageSize` (500).
- At most 32 tag/filter entries, bounded query/filter lengths; oversized requests are rejected,
  never silently clamped.
- Short response or individual change-stream frame: 2 MiB, enforced while serializing and reading.
- Short requests queue for one of 64 slots under a 30-second deadline; change streams have a
  separate pool of eight slots. The listener allows up to 128 concurrent TCP connections. Upload
  and page-owner admission have independent bounds.
- Client: 15-second default deadline (bounded configurable range), redirects disabled, proxies
  disabled, no application retry. `localhost` is canonicalized to 127.0.0.1 rather than resolved
  through DNS. Only plain HTTP loopback roots without userinfo/query/fragment are accepted.

Authentication failures map to `session_authentication_failed`; transport failures to
`session_disconnected`; deadline expiry to `session_timeout`; malformed/oversized/mismatched
responses to `session_invalid_response`; throttling to `session_rate_limited`. No-session and
capability failures remain explicit. A terminal connection failure never becomes an empty page
or a local fallback. Stopping a live peer produces a disconnected failure; revocation/expiry
or reconnecting with an invalidated short-lived credential produces authentication failure.

## Wire hygiene versus local diagnostics

The peer uses a wire whitelist rather than serializing the local Catalog row directly.
OCR state crosses as a canonical value and Chinese label only: free-text `Detail` is omitted.
The client reconstructs the state through `PrimaryDocumentOcrIndexState.FromValue`. IndexStatus
is also treated as a machine value: current/stale/partial/unavailable/not_indexed are retained;
unknown or free-form diagnostic text becomes unavailable at the wire boundary. The local
Catalog and desktop `OcrStatus`/`OcrIndexStateDetail` retain their original raw diagnostic text.

Bibliographic title, author, year, publication title and publisher are Library content and
remain unchanged, not interpreted as runtime diagnostics. Device locations, file identities,
handles, credential state and raw service errors are not Catalog wire fields.

## Changes: bounded snapshot-then-stream, not historical replay

`Changes.SubscribeAsync(snapshotRequest)` registers the notification handler FIRST, then takes
exactly one bounded first Catalog page, suppresses pending notices at or below its watermark R,
and delivers newer notices in revision order. The returned `InitialSnapshot` is NOT the whole
Library; consumers fetch further pages through Catalog. A cursor/non-first-page request and an
out-of-range page size fail explicitly. Arbitrary replay from an older watermark is not supported.

Local subscriptions attach directly to `ChangeCommitted` (and existing abnormal-recovery monitor
signals), without HTTP, serialization, a new polling loop or another worker/offload wrapper.
Each subscription has an independent queue of 64 notices, state and generation. Only at most
128 item ids may form a patch scope; document/style/collection/unknown or oversized scopes become
full-refresh notices with no truncated id list. Notice fields are watermark, kind, item ids and
safe error code only: no document identities, names, paths, handles or runtime diagnostic prose.

The peer sends a safe Catalog snapshot frame first, then notice frames or five-second heartbeat
frames. Registration/snapshot holds the short device admission lease, but the stream releases it
and separately observes its invalidation token: Library switching never waits for an open stream
to unsubscribe. A stream has a bounded handshake, a five-second per-frame write bound and a
20-second client idle-read deadline. Heartbeats validate only in-memory credentials, not SQLite.

A full queue is terminal: unsafe queued patches are discarded, a `resync_required` notice replaces
them, the state changes and the queue completes. Gaps/regressions, EOF, malformed frames, overflow,
peer stop/restart or lost continuity also require resync, never silent resume. Revocation ends live
streams as disconnected with `session_authentication_failed`. Each subscriber observes its own
baseline, queue and monotonic watermarks. No revision is minted
by connecting, snapshotting or subscribing.

The main window and shell consume session notices instead of subscribing to the revision service.
Resync and unknown scopes request a full refresh, not a partial patch. The footer exposes the
subscription state. Refresh explicitly creates a new subscription/generation and takes a fresh
register-then-snapshot baseline; there is no automatic transport reconnect or historical replay.

## PDF import

`Import.ImportFileAsync` imports one caller-local PDF. Local sessions execute the existing
FileImportService in process (no HTTP); its configured local file-handling behavior is unchanged.
Remote sessions stream a read-only file handle, hashing SHA-256 in a bounded first streaming pass,
then uploading that same locked handle. They never move/delete the caller's file and always return
`SourceDisposition.Unchanged`. There is no automatic retry.

`POST /peer/catalog/v1/import/pdf` accepts raw bytes plus a bounded Base64 JSON
`X-Patchouli-Upload` header: LibraryId, GUIDv7 OperationId, FileName, Length and Sha256.
The server sanitizes the original name to a safe basename and never trusts its extension/MIME:
UploadStagingService enforces PDF content sniffing, exact declared byte length and SHA-256.
The existing FileImportService PeerUpload trigger always places verified bytes in the managed
root before the same atomic PDF pipeline runs. The outcome explicitly reports that placement,
item/document ids, page count/reuse, and committed Library watermark; no peer/staging paths,
native handles, raw diagnostics or credentials are response fields. Staging is disposed on success,
rejection, cancellation, disconnection and failure. Library admission is not pinned during upload.

Bounds: 64 MiB/file, two uploads globally, one active upload per credential, and 256 MiB admitted
bytes per credential per rolling fixed one-hour window. Failed/aborted attempts consume admitted
quota. The complete upload/import deadline is two minutes; revocation, expiry, listener stop and
Library invalidation also cancel it. The listener's TCP limit still applies.

Replay is explicit: the caller retains one GUIDv7 id and reuses it only for the same request.
The fingerprint binds version, Library id, sanitized name, length and SHA-256. Receipts commit
inside the SAME item/document/revision transaction, including content-dedupe outcomes. A matching
replay returns the identical committed outcome without another import; a different fingerprint
is `import_operation_conflict`. GUIDv7 time is derived from the id, not a separate client timestamp.
The window is seven days (inclusive boundary), with at most five minutes future clock skew.
Late replay is `import_operation_expired` rather than a fresh import; malformed/future ids are
`invalid_import_operation`. **Residual limitation: after seven days, replay fails; it never
silently re-imports.**

At most 4096 receipts are retained. Prune deletes only expired receipts through the creation-time
index; live receipts are never evicted to admit another operation. A full live window returns
`import_receipt_capacity` (HTTP 429 / retry later), distinct from `upload_quota_exceeded`.
Other explicit failures include `REQUEST_TOO_LARGE`, `CONTENT_LENGTH_MISMATCH`,
`CONTENT_HASH_MISMATCH`, `UNSUPPORTED_ATTACHMENT`, `session_authentication_failed` and
`session_disconnected`. Callers may explicitly retry a lost response using the same operation;
changing the operation id is a new import request, not retry semantics.

Receipts and the durable restore cutoff are peer-local, not Library data: snapshot schema/data
publishing excludes both tables. Before a restored database can become live, one transaction
recreates an empty ledger and records a fresh restore cutoff (migration 064's singleton state).
That cutoff survives process/listener restart. GUIDv7 operation times **at or before** the cutoff
fail explicitly with `import_operation_invalidated_by_restore`, distinct from expiry/conflict/capacity.
Clearing receipts invalidates prior replay history: for the entire retention window, pre-restore
ids are refused rather than treated as new imports. Clients must mint a post-restore operation id.
A restored Library never resurrects or needs old peer receipts.

## Citations and capture

| Interaction | Remote status |
| --- | --- |
| Citations: search/project/picker/validate/format/produce/export/render and metadata-only bibliography preview/import | Delivered through the peer's existing CitationInteropService |
| Connector/raw ZoteroApiItem capture batch forwarding | Delivered through the peer's existing WebCaptureService |
| Capture attachment upload | Uses the same PDF upload endpoint, verification, quotas and staging lease |
| Typed Translation web/search/select invocation | Delivered through the peer's existing TranslationCaptureService and external Translation Server; valid peer-local configuration alone enables TranslationInvocation. Opaque credential-bound HMAC receipts are one-shot, consumed before the validated HTTP attempt. No built-in Translator runtime. |

Citation and capture JSON RPC endpoints are `/peer/library/v1/citations` and `/peer/library/v1/capture`.
Envelopes bind LibraryId, operation and typed payload. Requests and responses are bounded to 2 MiB
and share the short-request admission, cancellation and deadlines.
Formatting, resolution, mapping and export are not reimplemented: only wire projection and generic
safe diagnostic codes are added. Local rich diagnostics remain local. Opaque CSL extension bags
are not transported; ordinary bibliographic text stays Library content, as on the Catalog wire.

A remote capture batch MUST include an explicit Library-root or Collection selection. The client
snapshots this device's UI selection; the peer verifies Library ownership and collection existence.
The peer never consults its desktop provider for an explicit target. Missing, foreign and deleted
targets fail. Local batches without an explicit target retain their existing provider behavior.

Transport session keys are SHA-256(credential digest || original session id), deterministic for a
credential and collision-resistant across credentials; neither the digest nor internal key is
returned. The original client session id remains in results. Attachments apply the SAME namespace
at the actual WebCaptureService parent lookup, not merely in metadata. The existing capture TTL,
capacity, duplicate detection, session conflicts and same-parent attachment semantics are unchanged.
Capture sessions are not persistent.
Forced-managed uploads plan against full BLAKE3 identities and use the existing managed candidate,
never the ephemeral staging source, when content is identical. Ordinary user-owned imports keep
their previous source/quick-hash planning semantics and cost. An exact same-parent attachment
commits no location/timestamp update and no revision; changed/recovery observations retain the
existing shared writer. Auxiliary known-location hints require normal file/fingerprint verification before use.

For an admitted remote Library the device CAYW listener uses the LOCAL desktop bridge for picker,
selection, clipboard and window actions, while the peer executes citation business work. Connector
requests likewise resolve the admitted remote capture group. No peer UI or Translation Server
configuration is administered remotely.

## Typed Translation

`ILibraryUseCases.Translation` exposes web, search, select-web and select-search on the same bounded
capture RPC endpoint, quotas and lifecycle as other interactions. The peer owns the optional
`TranslationServer` application-settings section (`BaseUrl`, `AllowNonLoopback`); it is device-local,
not Library-synced or snapshotted and never accepted over the wire. No remote configuration API is
provided. Reopen the local session after changing configuration. Missing/invalid configuration
advertises `TranslationInvocation=false` and returns `TRANSLATION_SERVER_CONFIGURATION_INVALID`;
an older/unsupported group returns `capability_unavailable`. A valid endpoint advertises true
without probing reachability. HTTP(S), no embedded credentials/query/fragment, and loopback or
explicit opt-in plus HTTPS are required. The remote session retains the live negotiated flag.

One TranslationServerClient belongs to each configured local session. Its existing 64-entry map
retains the explicit originating target and expires receipts after 60 seconds from request start,
pruning on access. The peer authenticates its independent random opaque receipt id using
HMAC-SHA256 under the credential digest, with constant-time verification before lookup. The
upstream session id and server address never enter the receipt. Another credential cannot consume
it; revocation immediately rejects its next use and cancels an in-flight select. The selected target
is validated again; a deleted collection fails rather than falling back to root.

A validated selection is removed atomically BEFORE its HTTP attempt. HTTP failure, cancellation,
disconnect or uncertain import outcome never re-arm it: repeating select returns selection-expired,
and the caller must start a new web/search request. Invalid choices or an invalid/deleted target
fail before that network attempt and cannot consume an unrelated receipt. Both web and search
selection responses must finish before the original expiry. Translation drains before capture
admission closes, then its HTTP client is disposed. Only metadata is imported through the existing
WebCaptureService; no built-in Translator runtime, external-server launch/download, automatic
attachments, search pagination or fallback source is provided.

## Session capabilities and data routes

The authenticated descriptor intersects the active Library's capabilities with the credential's
scope. Older descriptors may omit a capability; the client treats absence as false, and gated
ports return `capability_unavailable` without probing or falling back to local services.

| Capability | POST path / operation | Contract |
| --- | --- | --- |
| `ItemBrowse` | `/peer/library/v1/browse`, `items` | Validated item filters, at most 50 rows plus keyset continuation, ordered by updated-at descending then Item ID ascending (not Catalog's created-at order). |
| `ItemRead` | `/peer/library/v1/item-read`, `item` | Select exactly one Item ID or internal citation key (at most 512 characters). Typed fields include lifecycle, timestamp, watermark, collections and document links. Related arrays are capped at 4096 and the whole projection at 1 MiB; no partial success. |
| `DocumentPageRead` | `/peer/library/v1/document-page-read`, `pages` / `text` | Committed document outline, current/historical page and box evidence; same read projection without rendering or draft creation. |
| `ItemWrite` | `/peer/library/v1/item-write`, `item` | Item ID, exact `ExpectedUpdatedAt` and replacement YAML/visibility flags. Uses the existing atomic version-checked writer. `conflict` and `missing_precondition` remain domain errors, not transport failures. |
| `PageContent` | `/peer/library/v1/page-content` | Revision-keyed content and edit lifecycle (below). |
| `DocumentMedia`, `Search` | `/peer/catalog/v1/media/{page-count,page-geometry,page-image}`, `/peer/catalog/v1/search/{full-text,context,evidence}` | Bounded page image responses carry BGRA32 bytes and metadata, not paths or native handles. Search returns bounded hits, context and versioned evidence. |

The bounded `/peer/library/v1/` interaction envelope binds `libraryId`, `operation` and typed
`payload`. After host/origin, credential, lease and applicable scope checks, JSON decoding and
request-Library binding precede the active Library identity read. The peer validates that identity
against the grant before calling the use case. Invalid credentials are 401, insufficient scope 403,
malformed JSON 400, oversized body 413, absent admission 503. Revocation and Library invalidation
cancel admitted work. Uncertain write acknowledgements are not automatically replayed.

Dedicated Library routes also serve taxonomy, item lifecycle/BibLaTeX import, and OCR presets
and queue operations under their respective authorization rules. Device settings, document
Markdown export, and Snapshot publication/package actions do not have peer routes.

Local Snapshot status/publication uses the device's configured binding; the Library status and
publish result contain identities, state and warnings, not package or filesystem paths. Import
review, explicit apply and package destinations belong to the device-local Sync Center. A remote
session must reject these operations without touching the local binding or attempting transport.

The OCR queue is independent of the Downloads, Translation and Metadata lanes of the desktop task
page. Reading OCR queue rows does not start or resume work or change a Library revision. Queue
controls act on the Library owner's scheduler and do not authorize engine configuration or expose
model paths. The MCP/CLI-facing `runs/ocr/` resources are a separate contract.

## Page content and edit ownership

Page content reads return one revision's boxes, compiled Markdown, source mapping/diagnostics and
overlaps. Committed reads and history do not create an edit. The peer reuses the local editor,
typed box payloads, per-page authority and in-transaction expected-draft checks. Mutations share
the same validation and transaction with local callers. Commit promotes the working revision in
place with stable box IDs; revert creates a new commit, not a backwards move of HEAD.

Manual edits and native OCR share the same draft identity. The expected-draft check compares
revision/document/page identity and the canonical stored box set inside the write transaction,
including for empty drafts. An intervening OCR write rejects stale manual edits; when the manual
edit wins, native OCR retains its own compare-and-set failure. A failed commit/discard preserves
the prior draft and committed HEAD. The UI applies results only to the captured Library/page/draft
generation; a superseded begin is cleaned up with its original owner.

For local edits, Library switch stops admission, drains and discards owned drafts; application
shutdown preserves adopted working rows. The first close intent wins. Unadopted begins are cleaned
up, and cleanup already admitted runs its atomic discard to completion despite caller cancellation.
Preservation across shutdown does not guarantee recovery when a new Host opens the Library.

`GET /peer/library/v1/page-owner?owner=<guid>&library=<id>` opens an authenticated NDJSON owner
stream. Its handler alone holds the Library lease through cleanup. The table binds each owner to
the credential, Library/generation, optional client-session ID and at most one edit session. It
never takes over the lease. Owner IDs are not reusable after sealing. The control stream has
1 KiB client frame limits, two-second heartbeats, a ten-second client loss threshold, at most two
owners per credential and eight globally, a 64-owner issuance budget per grant, and an absolute
server lifetime of 120 seconds (shorter if the grant expires). Client loss detection does not
mean the server immediately detects a black-holed transport.

The `page-content` envelope supports revision reads, `begin`, `adopt`, manual box edits, data-only
OCR candidate adoption, `commit`, `discard`, `revert`, and source-put/recovery operations. Edit
commands require the original owner and session identities. The client publishes an edit only
after baseline and adoption are acknowledged. Synchronous current/active/adopt/invalidate calls
are cached local gates, not blocking HTTP or authorization for writes. Loss of continuity or a
rejected operation invalidates cached hints; authoritative checks are always peer-side.

| Event | Draft and lease outcome |
| --- | --- |
| Stream loss, grant revocation or owner expiry | Drain admitted work. Discard an unadopted begin; detach an adopted draft without deleting durable rows. |
| Orderly client Library switch/close, peer Library invalidation or listener shutdown with a live owner | Cancel/drain, then explicitly discard through the original owning Library; do not wait for a heartbeat to start cleanup. |
| Failed source put with a superseded draft | End ownership with `seal-owner`, not `end-owner`; preserve the winning rows (see [MCP put](mcp-protocol.md#5-put有限写入)). |

The listener advertises `HostInstanceId` and `HostEpoch` to clients sending
`X-Patchouli-Client-Session-Id`. Reconnecting with the same grant to the still-running Library
can take over a matching detached draft by opening a fresh owner and beginning the same page.
After a listener restart with the Library still live, `recover-draft` explicitly names the
preserved session and can check the current committed revision. Recovery validates the current
working draft, rejects live owners and never creates a new draft as a fallback. Old owners and
client-session IDs cannot mutate the recovered draft. This does not promise recovery across a
Library unload or process restart.
