# Checkpoint 11 — local MCP committed texts and document pages

## Delivered scopes and boundary

`ILibraryUseCases.DocumentPageRead` is a Core-only typed read contract: `GetPagesAsync(DocumentInstanceId)` and `ReadTextAsync(CommittedPageTextRequest)`. The local `DocumentPageRead` flag covers BOTH operations. No edit/native/render/media handles or HostServices graph cross the contract.

Only canonical fetches move:

- `patchouli://texts/{document}/` — the existing document page list/navigation envelope, unchanged ordering, labels, links and pagination/range/fitting behaviour.
- `patchouli://texts/{document}/page-N.xml` — existing committed page/box XML, including optional `rev`/`box` evidence locators and `boxes:` ranges. This is source text, not translation execution or a rendered page.

Text resolution uses CP10's delivered `PageContent.ReadAsync`, without beginning/adopting an edit. Historical-selection errors retain the old current-page/history/box error mapping. The returned committed snapshot is immutable and revision-specific: MCP does not consume the UI's latest-publication cursor, since an independent read of the same revision must not invalidate another fetch. **Cross-Library safety comes from the request lease/drain, not that UI cursor:** the real MCP server retains its admitted Library lease through `result.ExecuteAsync`, so Library B cannot be admitted while a response for Library A is still being computed/encoded/published. Both adapter source files positively forbid any `IsCurrent` reference, and the runtime PageContent read whitelist also rejects that member.

Navigation reuses `McpReadApi.GetDocumentOutlineAsync` exactly. The existing XML/continuation projection is extracted ONCE as `ProjectCommittedPageXmlAsync`; both legacy reads and the new local use case call the same PageXmlCodec/continuation logic. No second extractor, new SQL, or new envelope formatter is introduced. The MCP adapter only converts typed DTO shapes back into the existing protocol shapes. Standalone Library session MCP wiring and device-admitted local handler wiring both pass the typed port; all other operations retain their legacy dependencies.

## Remote is not delivered

The new optional capability bit defaults false and is omitted when false for strict version1 descriptor compatibility. Both the real peer descriptor and remote session mask it false. Direct remote port calls return `capability_unavailable` without transport.

MCP rejects these scopes at `FetchAsync` BEFORE catalog state, descriptor refresh or any transport work. A mixed item+undelivered-page request is also rejected at that boundary. The remote test records transport **attempts before SendAsync**, not merely response bodies, and asserts no increment at construction or for any document/page/versioned-box/mixed request; descriptor=false agrees with client=false and local=true.

## Parity evidence and lifecycle characterization

`McpCommandContractTests.Delivered_texts_and_pages_are_byte_compatible_and_read_only` has seven named cases. Each compares the complete serialized command result and JSON/TOON bytes against the existing implementation, then compares every revision identity/status/edit-session/committed-time row, box/payload row and Library revision before/after.

| Named case | Characterization |
|---|---|
| `document_with_pages` | Existing page list order/labels/URIs and committed page text envelope |
| `page_without_text` | Both empty committed XML AND a physical page with no text revision yet; preserve existing success/error envelopes |
| `page_mid_ocr` | A stored unpublished OCR working revision exists; fetch still returns the prior committed content and never leaks the unpublished OCR text |
| `unknown_document` | Existing document-not-found mapping/envelope |
| `unknown_page` | Existing page-not-found mapping/envelope after a valid outline |
| `trashed_owner` | Outline/page fetch remains readable and points to the original owner, as before |
| `merged_owner` | Outline/page fetch remains readable with the original owner; no redirect to merge target |

**Known lifecycle-exposure debt:** the existing outline query ignores trashed/merged owner lifecycle; CP11 knowingly preserves that access behaviour for parity, not as an endorsement. A lifecycle-aware document-read policy requires a separately authorized semantic change.

Additional pins cover historical revision/box/range/error parity and other fetch scopes unchanged. A guarded legacy read API throws if the new MCP path tries its old outline/XML methods; a guarded PageContent permits only read methods (no edit/native calls). Exact local constructor dependencies and the shared projection source pin exclude snapshot/render/media execution. `Production_local_handler_uses_the_delivered_page_read_and_opens_no_render_sessions` exercises the actual Host handler factory: navigation/navigation/text typed calls, zero open render sessions, unchanged revision/box/Library state. The fixture has no source file asset, so successful text/navigation does not require opening one.

`Mcp_committed_text_response_lease_blocks_B_admission_until_A_publication_finishes` drives the real HTTP server plus device admission runtime. It pauses AFTER A's fetch envelope exists, at the encoding/publication boundary, then starts a switch. B admission waits, new requests return503, and A's request lease is released only after result execution/publication. After B is admitted, A's URI returns the exact existing **NOT_FOUND** entry (not a capability error or fallback), while B's URI returns only the B-specific payload. Thus an A response cannot be published while B is admitted; independent committed reads need no UI-cursor coupling.

## Retained local-only fetch paths and required capability

| Existing fetch scope/path | Needed capability; NOT delivered in CP11 |
|---|---|
| `map.yml` | Document map/structure read projection |
| `translations/` pages | Translation status/content read capability |
| `images/` | Rendering/media/native snapshot lifetime capability |
| CSL styles | Device/Library CSL style read capability |
| Plugin resources | Plugin resource/VFS permission capability |
| OCR/translation/metadata run descriptions/status | Job/run status and execution capability groups |
| Library aggregate fetch | Library aggregate fetch projection beyond the already delivered Catalog/Browse interactions |
| Legacy Bib/page/evidence aliases | Existing legacy export/evidence projections; canonical item YAML delivery remains unchanged |

Canonical item YAML was already delivered; it is not a new CP11 scope. Remote sessions still only deliver their already advertised groups; the two new scopes remain unavailable. No other fetch scope is silently rerouted to PageContent or given a HostServices fallback.

## Proof and gate

Final recorded `verify84-59-cp11-fetch-gate-4`: **939 passed,0 failed,1 pre-existing PTY skip (940 total)**. Includes MCP, document/box tree, PageContent, PdfWorkspace, LibraryDeviceRuntime, remote/contract/ItemRead, architecture and **ProjectBoundaryTests5/5**. Both UI-thread collection cleanup gates are clean. Fixed-profile JetBrains2026.1.4 cleanup and build: **0 warnings,0 errors**. Gates2/3 were934 passed+the same1skip; gate4 adds the HTTP publication/switch pin and all4 LibraryDeviceRuntime cases. No Full is run by this agent. `.tmp/architecture/cp11-proof.fsx` verifies unchanged fetch-core/envelope fitting and every unmigrated fetch member, unchanged navigation SQL/projection, and identical original XML/continuation projection body after only parameter renames/whitespace normalization. Compiled UI ratchet remains310→310 with no additions/removals.
