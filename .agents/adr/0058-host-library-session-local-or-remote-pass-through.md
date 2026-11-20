# 0058. One Host Library session, local or remote pass-through; every client surface stays on the local Host

- Status: Accepted by user direction for issue #84. First written 2026-11-19; rewritten in place
  2026-11-20 because the original "the UI connects directly to a remote Host" design would have
  left MCP, CAYW and other local client surfaces without a Library in remote use.
  Delivered so far: the compiled-dependency ratchet for business UI (2e51697) and the Host-owned
  `LibrarySession` for local Libraries (63e0cab). No use-case contract, remote session, remote
  adapter or migrated view model exists yet; everything else under "Decision" is target contract.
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
