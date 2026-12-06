# 0058. One Host Library session, local or remote pass-through; every client surface stays on the local Host

- Status: Accepted by user direction for issue #84. First written 2026-11-19; rewritten in place
  2026-11-20 because the original "the UI connects directly to a remote Host" design would have
  left MCP, CAYW and other local client surfaces without a Library in remote use.
  Delivered on `wip/84-59-remote-library`:
  - Compiled-dependency ratchet (`UiBusinessBoundaryTests`) tightened from 471 to 98 edges
    (`Patchouli.Llm` = 0, `Patchouli.Infrastructure` = 0, `Patchouli.Ocr` = 0, `Patchouli.Mcp` = 0;
    direct `<ProjectReference>` to `Infrastructure`, `Ocr`, and `Mcp` removed from
    `Patchouli.UI.csproj`).
  - Host-owned `LibrarySession` and `RemoteLibrarySession` pass-through covering Catalog, Changes,
    FileImport (explicit upload + SHA-256 + deduplication/receipt replay), ItemRead, ItemWrite
    (CAS `ExpectedUpdatedAt`), PageContent (including `HostInstanceId`/`HostEpoch`/`ClientSessionId`
    disconnect draft preservation and reconnect takeover), DocumentMedia (page count, geometry,
    bounded BGRA32 render), Search (bounded full-text, context, and versioned evidence without
    storage paths), OcrPresets, OcrQueue (document enqueue and queue control), fine-grained
    `CatalogPeerScope` handshake intersection + 403/`insufficient_scope`, and MCP local policy ∩
    credential scope intersection.
  - Desktop remote workflow (browse, double-click/context actions, item edit/save, PDF render &
    search jump, OCR queue & presets, two-phase callback-free BibLaTeX preview/apply, and
    explicit loopback MCP endpoint CLI discovery) and live cross-machine E2E harness
    (`tests/Patchouli.Tests/RemotePeerLiveE2ETests.cs`).
- Product scope: [issue #84](https://github.com/kwadraten/patchouli/issues/84), executed together
  with the Zotero-compatible capture work of
  [issue #59](https://github.com/kwadraten/patchouli/issues/59). Compatible with ADR `0024` (one Host
  per Library), ADR `0033` (UI reactivity), ADR `0051` (CAYW / TexPile adapter) and the #46
  execution boundary, which this ADR amends only for migrated entries (see "Background boundary").

## Context

Business view models obtain the whole `HostServices` graph and touch Infrastructure, MCP, OCR and
LLM types directly. Per-Library runtime resources (MCP listener, citation interop, root watchers,
import orchestration, runtime-host lease) have moved into the Host-owned `LibrarySession`, but it
still hands `HostServices` to its consumers.

The user requires both a remote mode and a performance-first local desktop. The earlier version
of this ADR put the remote implementation between the UI and the Host, so in remote use the UI
alone reached the remote Library while MCP, CAYW and the planned Zotero Connector receiver (#59),
all served by the local Host, had nothing to serve. Agents, editors and browsers on the local
device only reach local loopback endpoints, so these surfaces must stay on the local Host and the
Library must become switchable beneath them.

## Decision

### The local Host holds at most one Library session, local or remote

- The desktop process always runs its own Host. That Host holds **at most one Library session at
  a time**. A session is either:
  - **local**: the Library lives on this device and the session executes its use cases in
    process, as today; or
  - **remote**: the Library lives on a peer Host, and the session passes every Library operation
    through to that peer.
- Every client surface of the local Host consumes the same session contract, never the session's
  implementation: business UI (in process), MCP, CAYW / Better BibTeX, the Zotero Connector
  receiver of #59, and the CLI as an MCP client. Whether the current session is local or remote is
  invisible to them, except for explicit capability and connection states.
- The UI and the local Host always call each other **in process**. The UI never connects to a
  peer Host itself.

### Local sessions pay no transport cost

- A local session never goes through HTTP or loopback, JSON or other serialization round trips,
  remote authentication, upload staging or media transport. Results are the in-process objects the
  use case produced; no per-call proxy, copy or re-validation layer is added "for uniformity".
- Local performance is measured on this path. A remote session is never used as, or substituted
  for, the local implementation, including in tests that claim local behaviour.

### A remote session is pure pass-through to an existing peer

- The peer is an existing, separately run Patchouli Host that owns the Library under ADR `0024`.
  The local Host does not start, install, update or configure it. The peer listens on loopback
  only; reaching it from another device needs an explicit tunnel (for example SSH). Patchouli
  opens no LAN or Internet listener by default.
- The connection uses its own revocable credential issued by the peer. It does not inherit the
  local MCP token or MCP permissions.
- **Library data, processing tasks and the device capabilities they need are provided by the
  peer.** This covers catalog reads and writes, documents, page editing and edit sessions, media
  rendering, imports, OCR, translation and metadata tasks, the provider credentials, engines and
  extensions those tasks run with, Translation Server calls (#59 M2), deduplication and
  Zotero-model mapping. The local Host forwards requests and re-exposes results, progress and
  changes through its interfaces. It runs none of this business logic for a remote Library and
  keeps no authoritative copy of remote state.
- **The local Host does not manage the peer's settings.** Peer configuration, credentials,
  extensions, engines and administration are changed on the peer itself (SSH, RDP or similar).
  The remote protocol carries no administration surface; the local settings UI shows peer-owned
  settings as unavailable rather than editable.
- OCR managed defaults continue to materialize from the **Library-owning Host's device engine
  configuration**, rather than exclusively from already stored Library presets. In a remote
  session that device is the peer, never the local Host. This product decision does not grant the
  local Host access to peer settings or change the existing validation, materialization and
  stored-selection precedence; the corresponding UI boundary extraction remains a separate slice.
- Local files enter a remote Library only through an explicit, bounded, cancellable, verified
  upload, distinct from importing a path the Host already owns. MCP `add` of a local path, UI
  drag-and-drop and #59 M3 Connector attachments share this one upload path in remote sessions.
- Losing the connection closes nothing on the peer. Local surfaces report a stable
  "disconnected" or "unavailable" state instead of empty successes, and clients re-read after
  reconnecting because a lost connection does not prove a write did not happen.

### Capabilities that depend on local resources stay local

- Capabilities bound to this device or this process are never provided by the peer: application
  update, protocol and file-type registration, single-instance activation, opening local folders,
  the local MCP / CAYW / Connector listeners and their device-local settings, the remote connection
  profile and its credential, UI preferences and layout, file pickers, clipboard and window
  activation.
- **MCP data comes from the peer, but MCP callers are local.** The Agent (ACP) that calls MCP, its
  panels, terminals and PTY run on the local device. In a remote session they work on local files
  and reach the remote Library only through the local Host's MCP surface.
- The effective MCP permission in a remote session is the local MCP policy intersected with the
  scope of the peer credential. MCP remains the restricted Agent interface of ADR `0024`; making
  sessions switchable widens nothing.

### Application use-case contract

- Business UI and the other client surfaces depend on use-case entries grouped by interaction
  (catalog, document, media, processing, changes, capture), not on `HostServices`,
  Infrastructure, MCP, OCR or LLM implementation types. Names and grouping are settled per
  migration slice.
- An entry is not a one-to-one proxy of an existing service. #46's prohibition of generated or
  hand-written `HostServices` proxies stands; an entry that merely forwards a service table is
  rejected in review.
- Each domain rule keeps a single execution point in the Host that owns the Library. Local
  sessions call it in process, remote sessions reach it on the peer; no surface or pass-through
  layer re-implements it. Infrastructure keeps its transactions and in-transaction concurrency
  checks.
- Queries are bounded and paged, and aggregate one meaningful interaction so that remote sessions
  do not multiply round trips. The local session returns the same results without remote costs.
- Capabilities are explicit per session. An operation that is unavailable in the current session
  fails with a stable error rather than an empty success.

### Resource ownership

- `LibrarySession` owns per-Library runtime resources with explicit start, stop-admission, drain
  and dispose. Listeners belong to the local Host and survive a switch between local and remote
  sessions; switching drains in-flight requests of the old session before the new one is admitted.
- Library-bound resources (runtime-host lease, root watchers, revision monitoring, import
  orchestration) exist only for local sessions. A remote session owns the connection, the change
  subscription and the upload staging instead.
- View models subscribe to and render session state; they do not create or dispose session
  resources. Desktop and headless hosts use the same session implementation.

### Completion, versions and consistency

- Results distinguish *accepted*, *business-complete*, *background drained* and, on the client,
  *applied to the view*. A single `RefreshAsync` must not stand for all of them.
- Cancellation requests, business terminal states and drained work are separate facts.
- Library revision is an observation watermark. It does not replace item versions
  (`ExpectedUpdatedAt` today), page revisions or edit-session preconditions. Writes through
  use-case entries carry an explicit version precondition and fail with a stable conflict error.
- A composite query returns one snapshot taken at one semantic watermark. Snapshot plus change
  subscription must not leave a gap: changes after the watermark are delivered, bounded replay is
  used, or `resync_required` is returned. A remote session forwards the peer's watermarks and
  never mints its own Library revision. Progress, settings and layout use their own sequences.
- Edit-session ownership, reconnect, abandon and recovery are decided by the Library's Host. A
  disconnect is not a discard.
- Remote payloads never contain peer paths, credentials, database connections, native handles or
  render-buffer leases. Media crosses the wire as authorized binary resources with size, rotation
  and coordinate basis; local sessions may keep direct buffers.

### Background boundary (amends #46 placement for migrated entries only)

- Unmigrated calls keep the current rule in `.agents/domain.md`: the view model captures immutable
  inputs and explicitly offloads Host work from the Dispatcher. Existing `Task.Run` calls are not
  removed in bulk.
- A migrated use-case entry owns its background boundary: whichever thread calls it, SQLite,
  inference and network work do not run on the Dispatcher. Its callers only capture inputs, await,
  validate the current session context and apply the snapshot; they do not wrap it again.
- There is still no dedicated database thread, and whole async commands are not wrapped in
  `Task.Run`. SQLite read concurrency, write leases and atomic transactions do not regress.
  `ModalOperationRunner` blocking, progress, cancellation and real-work draining are preserved.

### Enforcement

- `tests/Patchouli.Tests/Architecture/UiBusinessBoundaryTests.cs` reads compiled `Patchouli.UI` IL
  and metadata and lists every dependency from a top-level UI type to a type in `Patchouli.Host`,
  `Patchouli.Infrastructure`, `Patchouli.McpServer`, `Patchouli.Mcp`, `Patchouli.Ocr`,
  `Patchouli.Ocr.Engines`, `Patchouli.Llm` or `Patchouli.Extensions`.
  `UiBusinessDependencyBaseline.txt` is the reviewed existing set; it may only shrink. Permanent
  exceptions are limited to `Patchouli.UI.Program`'s headless and diagnostic bootstrap types.
- Remote transport adapters use the reserved `Patchouli.Remote` / `Patchouli.Remote.*` assembly
  names. `Patchouli.UI` must not reference them: the UI reaches a remote Library only through the
  local Host's session. The Host's session composition may reference them.
- Contract tests for a use case are written once and run against both the local session and a
  remote session backed by a real peer over loopback. Passing remote runs do not replace local
  tests, and local performance is checked against the local session.

## Consequences

- MCP, CAYW and the #59 Zotero Connector receiver keep working in remote use, so a local Agent,
  editor or browser can use a remote Library. They must move onto the session contract; MCP and
  citation interop currently consume `HostServices` directly.
- #59 is built on the session contract from the start: Zotero-model mapping, capture writes and
  Translation Server calls run on the Library's Host, and Connector attachments share the remote
  upload path.
- #84 is not complete until the baseline contains no business UI entries, `Patchouli.UI` no longer
  needs project references to Infrastructure or McpServer outside the startup composition
  location, and MCP and citation interop consume the session contract.
- Not decided here: contract names and project layout, the wire protocol (HTTP JSON + SSE + binary
  responses is a starting hypothesis), where plugin views run in a remote session, and the order
  relative to the 0.6.0 Dock work (#79–#83), which keeps its own gate. Zotero Local API and
  Word / LibreOffice integration are out of scope and need their own issues.

## Device app-settings owner (checkpoint 9c-4)

The owner composes the existing store: authoritative Current delegates to that sole store, while
an explicitly named presented snapshot preserves AppOptions' legacy read view. Public device
projections exclude secrets and peer/Library filesystem identity; full settings snapshots remain in Host
compatibility glue. Checkpoint 9c-7 clarifies that this device's own executable overrides may cross its
device-only configuration contract, but never a Library/session/peer contract.
No settings page is claimed migrated by this owner checkpoint.

RefreshPresentedFromCurrent copies the draft. Post-credential ReloadPresentedFromDisk replaces
only the presented view: dirty edits, category revisions and pending writes survive in Current.
A store-only/debounced commit does not refresh the presented view. An explicit update/save
continuation does; an in-flight save completing after reload may make the surviving draft visible again.
These behaviours are preserved, not flattened into immediate visibility of Current.

The presented value can contain an uncommitted draft because it is silently captured before awaiting
the save. The narrower invariant is that the presentation-changed/toolbar callback follows the store's
committed notification, not that all draft visibility is delayed until commit. Credential notifications
retain their position after id-based credential mutation and before configuration save. Existing
store debounce/write gating, dirty/category revisions and commit-sequence ordering are unchanged.

Library MetadataLookup overlays are caller-supplied id/generation-scoped values applied only during
effective-read projection. They never dirty or enter device settings, including when a legacy deferred
closure captures an effective view. Captured edits retain their original values across reloads instead
of rebinding to a newer presented snapshot. A different Library or generation cannot see the overlay.

MainWindow delegates category merge, updates/saves, sync-binding completion refresh, initialization,
credential reload and credential notification to the owner; it holds no separate app-settings snapshot.
The owner can be tested with a fake IAppSettingsStore (Current/Update/Save/Flush/events), a fake disk
read delegate and recording callbacks, without HostServices, a Library session or database.

Runtime startup preferences, including the database path and sync/staging/log/search roots, are
device-local paths; they do not cross a Library or peer contract. The existing device settings owner
materializes the default database path from the injected device paths and presents the stored runtime
preferences. Startup's remember-last choice and a successfully opened database path are narrow
Runtime-category writes against authoritative Current, preserving newer edits to the other roots.
A failed open never becomes the next-launch remembered path; a failed path save leaves the opened
Library usable but reports the persistence error rather than overwriting it with a ready message.

A completed credential-only change is not a settings commit. The presentation owner publishes a
typed settings-store notification carrying a fresh, value-equal LLM snapshot of the presented read
view, so MainWindow passes no LLM callback through the settings composition. The Host's settings
observation subscribes once per observed store, replaces the runtime snapshot instance once per
notification so cached clients re-resolve credentials, and unsubscribes when the observed store is
replaced or the host shuts down. Committed Llm categories keep their existing commit-sequence path;
a credential notification never fakes a commit, replaces Current and never rewrites configuration.

## LLM configuration page boundary (checkpoint 9c-5)

The LLM page uses the device owner's typed Llm/provider/translation configuration DTOs: initial
reads are from PresentedSettings.Llm (the legacy AppOptions source), while SaveLlmAsync merges the
Llm category into authoritative Current and performs the same presented-view completion update.
Defaults, normalization, provider lookup/update/removal, readiness and validation bounds delegate to
the existing Llm implementations inside the owner, not a second policy implementation in DTOs/UI.

The page has a constructor taking owner/catalog contracts, its existing Core credential-store factory
and a generation callback. It needs no MainWindow, Library or database for configuration. Production
passes the same LibraryGeneration callback as before; late credential saves/refreshes are guarded at
the same points. A completed id-based credential write is not rolled back when the UI generation
changes; its stale UI notification/configuration save is skipped exactly as before.

The split is explicit: contract for configuration; old paths for credential CRUD/subscriptions,
extension-source discovery and navigation. No new contract for those blocked concerns was invented.
HostServices/HostHttpPurpose remain for the existing credential resolver and proxy-aware subscription
transport; TranslationExtensionCatalog remains for source discovery/configuration; subscription
service/account/model/catalog/provider types remain for login, model refresh, logout and row metadata.
Navigation still needs the existing UI settings/dialog context. Local layout model values in the new
DTO are logical model IDs only, never installer/weight paths. OCR/agent/local-file pages are not
migrated by this boundary.

## OCR scope-configuration boundary (checkpoint 9c-6)

OCR settings are explicitly split. Scope selections and different-preset parallelism use the device
owner with a caller-supplied current-Library configuration capability. Registry/default/picker metadata
is path-free. The owner never obtains a Library session or returns HostServices. Selection validation
and persistence still call the existing OcrPresetSelectionService: every chosen id is validated before
one canonical shared-file gated mutation of the existing settings-path.ocr-presets.json file and its
Libraries/LibraryId keys. The app-settings Current snapshot is not another OCR-selection store.

The processing-menu and enqueue path uses a separate Library-owned OCR preset use-case lane. Menu
refresh **writes** managed defaults before reading raw stored selections and active preset names;
the reads retain independent failures, and the menu's validating one-scope save does not wake the
queue. A stored selection remains authoritative, including an invalid or unavailable one that must
fail visibly. With no stored selection, the Library-owning Host resolves and materializes the
default from its own **live** device engine configuration (including in-memory unsaved edits), not
its startup snapshot or an engine id supplied by the client. Remote sessions advertise this lane
as unavailable until the peer operation is delivered; the local Host never uses local engine
settings to resolve a peer Library's preset. These contracts carry identities and names, not
model paths, frozen preset versions or peer configuration.

Unavailable stored choices remain omitted from unrelated writes. A successful mutation updates the
page's persisted baseline before queue wake; failed validation changes no selection/app-settings keys
and does not wake the scheduler. Generation guards and parallel edits during a read are preserved.
The scope page can be constructed with the owner, fake app-settings store and fake typed scope alone.

Composition rows remain on the legacy path: component capture freezes model paths and other resolved
configuration into an immutable preset version, saves metadata plus version pointer atomically, then
reads back before refreshing selections. Archive retains history and refreshes afterward. No frozen
version, composition payload, ModelPath, installer/storage root or native handle crosses the device
configuration contract. Those operations still require a typed Library-preset composition capability
before they can leave the existing context. Agent/local-file pages are not migrated by this boundary.

## Agent configuration boundary and deliberate merge correction (checkpoint 9c-7)

The entire Core AgentIntegrationAppSettings edit unit is device configuration: Enabled, selected
catalog id and CustomPaths travel together. These executable paths belong to THIS device, not a peer;
no Library/session/peer contract carries them. There are no installer URLs, credentials, Host types,
opaque draft handles or additional storage. The existing Agents section/file remains authoritative.
Normalization and path handling delegate to the existing Core implementation.

The page retains its single save gate and edit-revision outcomes. One owner save commits the whole
Agents category atomically. Failed writes retain both edits dirty in Current/presented state while
leaving disk and committed runtime notifications unchanged (no new in-memory rollback). Discard and
sync reload flags and paths together from the presented snapshot. Standalone contract construction,
load and path edits do not start runtime detection/installer/skill probes.

Intentional semantic correction: category merging now has an explicit AGENTS arm. The legacy default
branch copied an entire presented snapshot and could silently discard another page's newer dirty
in-memory edits. An Agent save now changes ONLY Current.Agents. No other category merge arm changed.
The owner requests only Agents persistence using SaveCategoriesImmediatelyAsync; unrelated dirty
categories remain dirty and pending and are later saved by debounce/flush instead of being saved
incidentally by the Agent page. The generic set-filtered operation reuses the existing snapshot,
write gate, revision and commit-notification algorithm. Null means all dirty categories; existing
SaveImmediately/Flush cancellation/wait logic and unfiltered behaviour remain unchanged. A filtered
write does not cancel/replace unrelated debounce state or clear the all-fields-dirty sentinel.

Detection, skill status/install/clear, downloads, confirmation UI and native agent installation stay
on their existing runtime paths. They need explicit device runtime/skill/download capabilities before
another migration, not a new contract invented merely to shrink the ratchet. Local-file management
is not migrated by this checkpoint.

## Local-file preference and document-export slices (checkpoint 9c-8)

Only the local-file page's RenderCache limit/PNG-quality preference unit is migrated. Initial/load
reads, normalization and deferred writes go through the device owner. The old spinner rounding and
clamping expression is moved into RenderCacheAppSettings.FromPreferenceValues, which delegates to
its unchanged Normalize policy. The shared DTO contains only byte limit and quality, no policy.
The owner intentionally compares against normalized PRESENTED settings, not dirty Current, then
uses the same deferred UpdatePresented/RenderCache category path. No immediate save, early committed
notification or reordered debounce is introduced. Contract-only construction/load never starts
inventory scans, download probes or shell operations. Inventory/directory identity, authorization
plans, cache usage/deletion/open and managed downloads remain on their existing paths.

The approved extension to Part B adds only a document-export use case. DocumentInstanceId plus
Source/Translation/Bilingual returns the existing TranslationDocumentExporter payload with no second
formatter. The local adapter owns its worker/admission/drain, validates document existence and returns
distinct no-document/unknown-document/export-failed/no-content errors rather than an empty success.
No edit session, working revision or native page snapshot is opened. The UI retains save dialog,
destination and File.WriteAllText; it checks generation/document identity before writing. Only the
export member changes in PdfWorkspace; rendering, media and all editing paths are untouched.
Local DocumentExport capability is true; peer descriptor and RemoteLibrarySession explicitly mask it
false and return capability_unavailable without a request or local fallback. No remote transport was
added. The false bit is omitted on the version-1 wire to preserve strict older descriptor readers.

The next coherent unit is content reads PLUS the complete edit lifecycle, not a read facade with
HostServices writes. Its scope, ordering/atomicity and tests are documented in
[the source assessment](../pdf-workspace-capability-assessment.md).
