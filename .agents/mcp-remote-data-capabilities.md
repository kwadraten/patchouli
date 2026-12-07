# CP13 — authenticated remote data groups

## Delivery and endpoint/client shape

This explicitly supersedes CP11/CP12's remote-false DocumentPageRead/ItemWrite declarations and CP12's Local-only ItemWrite clamp. It DOES NOT replace the local projection, YAML validation, lifecycle rules, caller-token policy, CAS SQL or transaction.

| Group | Credential-scoped POST endpoint | Local reuse |
|---|---|---|
| ItemRead (retained/reverified, not duplicated) | `/peer/library/v1/item-read`, operation `item`; ItemId OR citation key | Existing local ItemRead port, same structured projection/lifecycle |
| DocumentPageRead (new transport) | `/peer/library/v1/document-page-read`; `pages` navigation, `text` page/revision/box | Existing local DocumentPageRead port / committed PageContent projection |
| ItemWrite (new transport) | `/peer/library/v1/item-write`, operation `item`; ItemId, exact ExpectedUpdatedAt string, YAML, preserve-tags/collections flags | Existing local one-item writer; same private canonical YAML/lifecycle/ReplaceItem/CAS transaction |

Shared interaction grant, Library binding, request lease, rate/capacity, linked revocation/expiry cancellation, bounded JSON and response code vocabulary are reused. Request and response bounds are2MiB; page navigation client additionally rejects more than4096 entries. No peer file path, credential or native handle is added to any DTO. Domain failures transmit safe codes, not exception messages. Rev/box are peer DTO fields; range stays in MCP's SAME existing formatter, not a second peer extractor.

## Negotiated capability evidence

Peer descriptors now publish local `ItemRead`, `DocumentPageRead`, `ItemWrite` when their implementations are delivered. Remote connect/refresh retains these negotiated flags and continues to mask native DocumentExport/PageContent editing false. Omitted optional flags mean false.

The negotiation evidence interface is INTERNAL in UseCases and friended ONLY to the Remote assembly, not Host or Tests. Only sealed RemoteLibrarySession implements it; evidence is assigned only after an authenticated descriptor passes version/identity/capability validation. A synthetic remote wrapper or plain capability record cannot implement it by convenience, and tests obtain positive evidence only through real ConnectAsync. A reflection contract pins the visibility, sole friend and sole implementer.

The evidence's only meaning is the three data groups negotiated with an authenticated peer; it is not a transport/service locator or general capability bag. DocumentPageRead/ItemWrite delivery helpers require the local capability OR an actual remote session's capability AND evidence. A synthetic wrapper claiming ItemWrite=true remains hidden/refused. Existing ItemRead's transported projection/validation is retained.

### Four honesty states (explicit CP12 test supersession)

1. **local_supported**: local port + flag true → put advertised.
2. **local_absent**: older capability constructor omits the new flag (default false), despite an underlying local port → put hidden/refused.
3. **remote_negotiated**: actual authenticated RemoteLibrarySession, descriptor ItemWrite=true → put advertised/executed. No synthetic marker.
4. **remote_misleading**: synthetic Remote facade copies a true record but has NO internal negotiation evidence → put hidden; direct protocol/command requests fail capability_unavailable with zero attempted transport.

Each state exercises all four find/add switch states and exact tool sets. The original four-state synthetic matrix and eight find/fetch/add matrix remain exact, not weakened. Eight additional REAL authenticated descriptor combinations independently toggle ItemRead/DocumentPageRead/ItemWrite; fetch appears iff at least one read group is negotiated, with truthful items/texts descriptions; put iff ItemWrite is genuinely negotiated. Missing-flag tests separately cover port, command and protocol/error serialization with a counter incrementing BEFORE SendAsync, not merely counting completed responses.

## Parity and real-loopback evidence

All new loopbacks use a real Kestrel peer and authenticated HTTP; no fake positive marker.

- **Item read:** active, trashed, merged, unknown; EACH by ItemId and citation key. Entire structured result/ordering equals the local port.
- **Page read:** ordered navigation, empty committed page, unpublished mid-OCR working text, unknown document, unknown page. Navigation and committed XML match local; unpublished OCR text never appears.
- **Historical/box/range:** full MCP envelope and XML byte equality for historical rev, box selection and document page range. Nested `boxes:2-2` retains the ancestor outside the requested flat range, includes the selected child, omits the outside sibling; a box selector conflicting with `boxes:3-3` retains the same existing box-selection precedence. No second range/extraction pipeline.
- **Item write:** success, same-content rewrite, stale, unknown, trashed, merged. Exact starting DB is cloned; both reference and actual use the same clock and real revision service, differing only in local versus remote entry. Success receipts equal; failure codes equal. Same-content still commits +1 revision; original item/library/citation identity retained. Failed/stale calls leave all snapshot tables and revision unchanged.
- **Wire token:** actual remote MCP fetch emits `extensions.patchouli.updated_at`; exact invariant O, seven fractional digits, +00:00, same instant and offset are asserted, then that SAME string is observed in the actual peer write request and succeeds.
- **Wire error codes:** raw peer errorCode is exactly `missing_precondition` or `conflict`, mapped as CODE assertions to MCP14/5. MCP command result codes are also exactly14/5. Missing/malformed and stale calls preserve state; domain errors do not disconnect/poison the connection as transport failures. No message-text inference.
- **Revocation:** injected clock pauses the existing item update INSIDE its transaction; revoke credential, resume, await result, assert either the ENTIRE original state/revision or the FULL changed metadata with exactly +1 revision and stable identity. Never a half state. A commit can precede loss of acknowledgment; no automatic replay/retry or stronger post-commit acknowledgment guarantee is introduced.
- **Wire safety:** recorded request/response JSON is parsed and all string leaves are checked against peer DB/settings paths and credential; no native-handle fields. JSON escaping cannot hide a path from this assertion.

## Security-sensitive admission reorder and precedence

The old outer identity query was NOT initially redundant: it validated the grant against the ACTUAL active Library and used DomainError mapping. The inner code originally compared request/identity and returned a different status. We stopped, identified that difference, then moved the exact actual-Library authorization and DomainError semantics inside the interaction admission path rather than silently dropping it.

Final interaction POST order:

1. Unchanged host/origin, credential authentication and request-lease admission.
2. Bounded content type/body/JSON and cheap credential/request-Library binding; preserve legacy401 for forged bindings.
3. Exactly ONE identity read from the SAME `lease.UseCases.Catalog.GetIdentityAsync` source.
4. Same `_credentials.Validate(grant, actualIdentity.LibraryId)` check, same DomainError mapping; final request/actual mismatch is401, never retryable503.
5. Only then the existing data port.

The test routes through guarded Catalog, ItemRead, DocumentPageRead and ItemWrite ports, and snapshots items, creators, dates, identifiers, memberships, tag definitions and Library metadata. Both NEW interaction paths are tested separately. Raw fixtures use Expect:100-continue, just like the production interaction client, so early rejection is tested rather than racing an unaccepted multi-MiB socket upload.

| Rejection, BOTH new interaction paths | Status / wire code | Catalog calls | Item/page read + item-write calls | DB state |
|---|---|---:|---:|---|
| Oversized body | 413 REQUEST_TOO_LARGE |0|0|unchanged|
| Malformed JSON |400 peer_invalid_request|0|0|unchanged|
| Forged/mismatched request Library binding |401 peer_unauthorized|0|0|unchanged|
| Revoked credential |401 peer_unauthorized|0|0|unchanged|
| Expired grant |401 peer_unauthorized|0|0|unchanged|
| Drained/absent lease |503 session_unavailable|0|0|unchanged|
| Wrong ACTUAL active Library |401 peer_unauthorized|**1 authorization read, unavoidable**|0|unchanged|
| Identity validation failure |400 peer_invalid_request|1|0|unchanged|
| Identity not-found/unavailable |503 session_unavailable|1|0|unchanged|
| Identity internal/database failure |503 peer_internal_error|1|0|unchanged|

Do NOT claim zero identity reads for wrong ACTUAL Library: identifying it necessarily costs one authorization read. No rejected request reaches data work or commits a partial state.

Non-interaction Catalog browse precedence is separately pinned and NOT reordered: host/origin403 before invalid credential401; valid credential with wrong actual identity401 before oversized-body413; valid identity then oversized413 or malformed400 after one identity read; absent lease503 before size. Same status/error codes, zero data work and unchanged DB throughout. No known status semantics intentionally change from the preceding implementation.

## Complete capability/advertisement fixture updates

Normal genuine peer/client complete record:

`(CitationInterop:true, BibliographyImport:true, WebCapture:true, Catalog:true, Changes:true, FileImport:true, TranslationInvocation:false, ItemBrowse:true, ItemRead:true, DocumentExport:false, PageContent:false, DocumentPageRead:true, ItemWrite:true)`.

Translation-configured peer differs ONLY with TranslationInvocation:true. Descriptor flipping fixtures preserve the new delivered fields while explicitly disabling native/export or FileImport as appropriate. Old/missing capability fixtures continue to assert false rather than fabricate delivery.

Genuine remote device-MCP and local→remote→local listener fixtures now pin the FULL negotiated set `find,fetch,put,add`, not a count. They explicitly assert authenticated ItemWrite delivery evidence. Disabling PDF add pins `find,fetch,put`: it does not revoke the independent negotiated item writer. Synthetic misleading-bit fixtures still exclude put.

## Delivered versus still local-only

Delivered remotely: existing item browse/query/resync, PDF import, prior citation/capture use cases as separately negotiated; now reverified item metadata read and newly transported document navigation/committed page text and strict one-item metadata write. MCP exposes only the delivered find/items, fetch/items, fetch/texts/{document}/ and put/items slices; remote cite/send remain unported where protocol resolution/action contracts are absent.

| Still local-only scope | Capability needed |
|---|---|
| Global texts discovery/find, document aggregate browsing/query | Document catalog/query |
| Images/renders/crops/overlay | Image/render read |
| File export/materialization | DocumentExport delivery |
| Page/source XML/boxes edits | Versioned PageContent write delivery/MCP projection |
| Document maps | Document map/structure write |
| Translation page read/write | Translation content/version capability |
| CSL styles | Style read/install/update |
| Plugin resources | Plugin/VFS read/write policy |
| Library aggregate YAML/category replacement | Catalog replacement/membership write |
| Legacy Bib aliases | Legacy bibliography/export compatibility |
| MCP cite reference/evidence resolution | Citation/evidence protocol read capability |
| MCP processing/send | Run/action dispatch/receipts/control |

## Verification

Gate2:128 passed,0 failed,0 skips (new parity, wire, revocation, evidence/matrices and boundaries). Final `verify84-59-cp13-data-gate-5`: **835 passed,0 failed,1 pre-existing PTY skip (836 total)**; includes MCP/remote-wide regressions, original and negotiated advertisement matrices, full security rejection/precedence tests, PageContent, Core-only contracts/architecture and **ProjectBoundaryTests5/5**. Fixed-profile JetBrains2026.1.4 cleanup and rebuild: **0 warnings,0 errors**. UI-thread cleanup gates and final diff whitespace checks clean. Earlier wide failures were deliberately updated complete genuine-negotiated tool sets, and raw early-rejection fixtures were aligned with production Expect:100-continue; exact status/code/count/state assertions were not relaxed. No Full, no default-mode inspection, no detached build. Final post-CP13 Full/inspection acceptance belongs to the integrating lead.
