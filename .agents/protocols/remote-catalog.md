# Remote Library interactions (checkpoints 5–9b canonical item fetch)

This is a bounded Catalog/change/PDF-import slice of ADR 0058. The UI calls its local Host in process.
A local Library still executes its use cases in process without constructing a peer HTTP
transport. A remote Library implements the same `ILibraryUseCases` and session-handle shape.
Catalog, changes, PDF import, citations, raw capture batches and attachments are available remotely.
Typed Translation web/search/select is available when the peer has valid device-local configuration; no remote interaction borrows local Library services.
Device-local file lookup rejects a remote session explicitly.

## Listener and authorization

The local device runtime owns an opt-in IPv4 loopback peer listener. A normal Host serving
an admitted **local** Library can share it; a Host currently passing through to another peer
cannot recursively share that remote Library. Library switches do not restart the listener.
Access across devices uses a user-managed tunnel terminating on loopback, not a Host-managed
network, proxy or peer administration channel.

The separate `ICatalogPeerControl` is an in-process, device-only sharing seam. There is no
HTTP administration or credential-minting endpoint. The UI can enable/stop sharing, choose
a port, issue a 15-minute credential, copy its one-time display, and revoke it. A stop/restart
invalidates all credentials. Sharing settings and credentials are volatile in this slice.

Credentials contain 256 random bits, independent of the MCP token. The peer keeps SHA-256
digests only and compares them in constant time; at most 256 grants are retained. Each grant
is bound to one LibraryId and Catalog-read/change-notice/PDF-import scope, with server-side expiry and revocation
checks on every request. The POST LibraryId must also match the current Library and grant.
The local issuance result has a consume-once secret and an independent random 128-bit
non-secret revocation handle. Unknown, expired and already-revoked handles all yield the
same completed result. Revocation management never needs plaintext credentials.

The UI clears an issued secret on refresh, deactivation/close and teardown. Neither the
secret nor the connection-profile credential is a JSON-serializable property. The UI status
counts **active requests**, not idle/connected clients. An open change stream counts as an
active request; there is no logical client registration or connected-client tracking.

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

- Request body: 64 KiB; JSON depth 16; page size 1 through `CatalogLimits.MaxPageSize` (500).
- At most 32 tag/filter entries, bounded query/filter lengths; oversized requests are rejected,
  never silently clamped.
- Short response or individual change-stream frame: 2 MiB, enforced while serializing and reading.
- Defaults: 60 requests per credential per minute, 240 globally per minute, four concurrent
  short requests plus two change streams, 32 TCP connections, 30-second short-request deadline.
- Client: 15-second default deadline (bounded configurable range), redirects disabled, proxies
  disabled, no application retry. `localhost` is canonicalized to 127.0.0.1 rather than resolved
  through DNS. Only plain HTTP loopback roots without userinfo/query/fragment are accepted.

Authentication failures map to `session_authentication_failed`; transport failures to
`session_disconnected`; deadline expiry to `session_timeout`; malformed/oversized/mismatched
responses to `session_invalid_response`; throttling to `session_rate_limited`. No-session and
capability failures remain explicit. A terminal connection failure never becomes an empty page
or a local fallback. Stopping a live peer produces a disconnected failure; revocation/expiry
or restarting the peer with an old credential produces authentication failure.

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
streams as disconnected with `session_authentication_failed`. Each of two concurrent subscribers
on a credential observes its own baseline, queue and monotonic watermarks. No revision is minted
by connecting, snapshotting or subscribing.

The main window and shell consume session notices instead of subscribing to the revision service.
Resync and unknown scopes request a full refresh, not a partial patch. The footer exposes the
subscription state. Refresh explicitly creates a new subscription/generation and takes a fresh
register-then-snapshot baseline; there is no automatic transport reconnect or historical replay.

## PDF import (checkpoint 7)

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
Library invalidation also cancel it. Existing request-rate and TCP limits remain in force.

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
A restored Library never resurrects or needs old peer receipts. MCP migrations remain outside this delivered boundary.

## Checkpoints 8 and 9a delivery boundary

| Interaction | Remote status |
| --- | --- |
| Citations: search/project/picker/validate/format/produce/export/render and metadata-only bibliography preview/import | Delivered through the peer's existing CitationInteropService |
| Connector/raw ZoteroApiItem capture batch forwarding | Delivered through the peer's existing WebCaptureService |
| Capture attachment upload | Delivered through the exact CP7 upload endpoint, quotas, streaming verification and staging lease |
| Typed Translation web/search/select invocation | Delivered through the peer's existing TranslationCaptureService and external Translation Server; valid peer-local configuration alone enables TranslationInvocation. Opaque credential-bound HMAC receipts are one-shot, consumed before the validated HTTP attempt. No built-in Translator runtime. |
| OCR/translation runs, plugin views, remote document/evidence/media reads and unported interactions | Unavailable; no empty success or local fallback |

Citation and capture JSON RPC endpoints are `/peer/library/v1/citations` and `/peer/library/v1/capture`.
Envelopes bind LibraryId, operation and typed payload. Requests and responses are bounded to 2 MiB,
with at most four global short requests and two active interaction requests per credential, the
existing request-rate/TCP limits and cancellation/deadlines. Capacity is explicit throttling.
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
Listener restart still revokes credentials; this does not promise persistent capture sessions.
Forced-managed uploads plan against full BLAKE3 identities and use the existing managed candidate,
never the ephemeral staging source, when content is identical. Ordinary user-owned imports keep
their previous source/quick-hash planning semantics and cost. An exact same-parent attachment
commits no location/timestamp update and no revision; changed/recovery observations retain the
existing shared writer. Pre-CP8 uncommitted local attachment code could leave deleted staging paths
as auxiliary known-location hints. This boundary adds no cleanup migration: those absent paths are
inert, must pass existing file/fingerprint verification before use, and normal reconciliation may
mark them missing. Primary managed FileAsset locations are not changed by that historical bug.

For an admitted remote Library the device CAYW listener uses the LOCAL desktop bridge for picker,
selection, clipboard and window actions, while the peer executes citation business work. Connector
requests likewise resolve the admitted remote capture group. No peer UI or Translation Server
configuration is administered remotely, and no MCP-tool/UI-baseline migration is part of CP8.

## Typed Translation (checkpoint 9a)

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

## MCP add boundary (checkpoint 9b, first slice only)

Local MCP add now routes PDF AND CSL through the owning session's general Import entry, retaining
McpAdd-versus-drag/drop policy, kind permissions, diagnostics and existing envelopes. The permission
snapshot defaults to deny and is enforced only after read-only sniffing and before mutation.
The existing PDF UI entry is unchanged. No supplied contract falls back to a legacy service.

Remote add's switch independently gates patchouli.add. Remote add supports PDF through the
existing verified CP7 upload; caller-device files stay
unchanged. Remote CSL upload is explicitly unavailable, not a local install or an advertised wire
capability. No HostServices/database graph is constructed on the caller for a remote Library.

## Item find (checkpoint 9b-find)

`ILibraryBrowseUseCases` delivers ONLY items/ browse/query and its six existing item filters:
item_type, item_status, primary_document_ocr_index_status, citable, tag and collection_id. The
path-free page carries the missing citation-key/status/updated-at/OCR fields and SQL-consistent
domain/filtered totals from the same read snapshot. MCP JSON entry/envelope shape is unchanged.
Query matches title/key/creators/identifiers. Ordering is updated_at DESC / item_id ASC, NOT Catalog's
created-at order. Local discovery retains all its scopes; remote root discovery offers only items/.

The bounded `/peer/library/v1/browse` items operation reuses the common interaction machinery;
all filters and caps are validated on the peer. It returns at most 50 items plus a keyset continuation.
MCP emits opaque `ib2.` v2 tokens carrying updated-at/id, Library and query/filter context. Old v1
offset tokens for migrated items/ fail INVALID_ARGUMENT with an explicit restart-without-cursor
message; no silent reset. Other local find cursor formats are unchanged. An index-range SEARCH
uses the existing 057 idx_items_active_browse and exact ASC-id tie predicate. No migration/index
was added. Shared filter/search/OCR SQL is one implementation; old embedding-only offset query
scaffolding remains compatibility debt, never a supplied-contract production path.

With fetch off, find/add retain the four sets find+add, find, add, empty. With fetch on and negotiated
ItemRead, the sets become find+fetch+add, find+fetch, fetch+add, fetch. All eight states are explicit;
disabled calls invoke no contract, legacy reader or extra RPC. These remote rejection envelopes omit
meta.library_revision rather than fabricating lib:1 without an identity read; local and put/send error
behavior is unchanged. ItemBrowse remains distinct from ItemRead.

## Canonical item fetch (checkpoint 9b-fetch-items)

The only remotely delivered fetch form is `items/{guid}.yml`. `/peer/library/v1/item-read` returns the
ordered, typed path-free exchange-profile fields plus bibliographic metadata, lifecycle outcome,
updated-at, watermark, ordered collections and document links (id/title/is_primary). This is not a
JSON string blob. One SQL snapshot owns the fixed number of indexed item/child/membership reads.
The internal citation-key selector is not a new MCP URI grammar. MCP keeps all existing YAML order,
error/envelope shapes and its single exposure/permission decoration policy.

ItemRead is independently negotiated. An older peer without it returns client-side
capability_unavailable without an extra wire call. Existing Library-scoped credentials, request lease,
expiry/revocation, bounded 2 MiB transport, cancellation and deadlines apply. One selector, citation
key length at most 512, related arrays at most 4096 and a 1 MiB complete projection are bounded;
excess returns an explicit error. Local reads construct no transport.

Root find discovery still lists only items/. tools/list's fetch description and URI schema explicitly
say items/*.yml only; without the flag or with the fetch switch off the tool is not advertised.
The obsolete .bib alias remains a local BibLaTeX export, with the same warning, and fails capability
remotely rather than returning YAML. Decoder/date parsing/put are unchanged.

## Not delivered here

Other find scopes remain local-only: item/library singletons need metadata/resource reads; texts
and full-text search need document/evidence/index reads; images need source-media reads;
translations need progress/page reads; CSL needs style-catalog reads; runs need run-status/catalog
reads; plugin scopes need plugin resource invocation. Remote calls fail capability_unavailable,
not empty success/not-found/fallback, while identical local calls retain their behavior.
Resolution-dependent cite, every fetch scope other than canonical items/*.yml, put and send
remain local-only: document/evidence/media reads, versioned writes and processing/action
contracts are missing. Existing local cite rendering remains on its migrated service. Unported remote
tool calls fail explicitly even when called despite not appearing in tools/list.
