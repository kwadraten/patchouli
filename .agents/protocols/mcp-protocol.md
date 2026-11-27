# MCP / CLI 资源协议

## CP23 device MinerU preference save (not a new MCP/peer capability)

- Device settings owner exposes presented model/timeout reads, the SAME native ToConfiguration projection for a caller-supplied token, and a field-only model/timeout save. No token is added to settings or transported to a Library peer; existing credential operations stay in MainWindow.
- **Deliberate stale-presented correction:** the old save rebuilt the whole MinerU record from PRESENTED settings and could overwrite a newer Current BaseUrl/IsOcr/EnableTable/EnableFormula edit after the UI captured its model choice. The save now patches ONLY ModelVersion/PollingTimeoutSeconds into Current at call time. This preserves concurrent device endpoint/flag edits; all other settings stay unchanged. A held-save regression also pins a newer Current edit during persistence surviving the final presented refresh.
- Existing model validation/error text and token-persist → settings-save → credential UI/report ordering remain. Persistence uses the same category/store/CaptureCurrent → SaveImmediately → commit → presented-refresh path, with unchanged failure/dirty/cancellation behaviour. No new Library capability, protocol operation, synchronization/materialization rule or drain lifecycle.

## CP21 desktop virtual-address activation (not a new MCP/peer capability)

- Desktop activation resolves one pre-session device parse through the SAME authoritative McpResourceUris parser. The neutral DTO carries only kind, item/document ids, one-based page, historical revision/box selectors and plugin id/path; MainWindow retains all navigation policy. Prefix/control rejection and legacy IsValid acceptance/messages remain unchanged. One parsed DTO crosses startup/hydration; no second parse after the await.
- **Deliberate side-effect correction:** a grammar-valid URI with no supported desktop page (including unsupported plugin view depths) previously could start/hydrate a Library and its listeners only to report an error. It now rejects BEFORE Library acquisition, hydration or listener startup, with the EXACT existing `此 VFS 资源没有对应页面：{originalUri}` text. Invalid desktop activation keeps `无法解析文献虚拟链接。`; direct navigation keeps the authoritative parser's existing error. Supported routes still await full startup/hydration before navigation.
- This adds no Library capability, RPC, MCP tool/resource delivery or drain lifecycle. One-based→zero-based conversion, historical selectors, translation-tab selection and plugin-view-path policy stay in MainWindow; tab/load generation guards are unchanged.

## CP18 current delivery — local obsolete Bib fetch

- Only obsolete `items/{guid}.bib` fetch moves to session-owned `LegacyBibRead`; the SAME ExportItemForAgentAsync exporter is reused, not YAML, a second exporter or a UI-export substitute. Lifecycle/metadata preflight, keyword visibility, exact BibLaTeX bytes, line ranges/truncation and obsolete warning/error envelope remain. The URI still accepts GUID keys only; unknown valid GUID is NotFound, malformed text key keeps the existing URI error.
- Read-only trace: item/lifecycle/metadata hydration issues SELECTs; mapper is pure; BiblatexHelperClient.WriteAsync sends JSON through stdin and reads stdout; Rust write_bibliography builds/joins strings and returns JSON. That 'write' is serialization, NOT a filesystem/Library write. No import, edit session, realignment, media/render or revision call is on this path.
- Existing export failures are preserved, not repaired on read. Empty stored citation key keeps its existing helper failure and MCP internal-error envelope; the item metadata stays unchanged. General items keep the existing MCP-specific @misc projection rather than the UI mapper's forbidden-general outcome.
- Remote descriptor/client `LegacyBibRead` is FALSE. Command/protocol/unavailable port fail capability_unavailable BEFORE catalog/descriptor/ANY attempted transport, including error formatting. No peer route, new tool or write capability is added. Other fetch scopes remain on current paths; images/crops still need image/render reads, plugins need plugin-resource reads, run status needs corresponding run-read contracts.

## CP17 source-page box put through PageContent

- Canonical current `texts/{document}/page-N.xml` source put keeps the existing1–100 box batch + `source_revision` payload, decoder order/errors, MCP envelopes and one-revision rewrite semantics (including same-content rewrite). Local/negotiated remote PageContent now resolves the page and executes expected-revision begin → ONE atomic source-leaf batch → normal commit, using the SAME Core session/draft and existing MutateAsync/MutateWorkingAsync in-transaction expected-draft guard. No sequential leaf RPC loop, new SQL writer or second edit pipeline.
- The existing decoder and payload replacement validation are factored ONCE and reused by the legacy reference and delivered mutation. All entries validate before any write. Begin's expected committed revision is checked INSIDE the existing Core begin transaction; a pre-owned UI draft cannot be overwritten.
- **OCR/cleanup policy:** failed put conditionally discards ONLY its unchanged draft using the SAME expected-draft scope INSIDE the original discard transaction. If a native writer superseded it—even after the original put failure but before cleanup—cleanup returns distinct callable `page_edit_superseded_draft`, preserves durable rows and seals ownership. MCP maps stale/superseded draft to REVISION_CONFLICT5 with explicit preserved/not-abandoned detail. Remote closure is `seal-owner`, NEVER the force-discard switch path. Ordinary user Discard remains unconditional. Successful put promotes its own draft and advances exactly one Library revision with stable box ids.
- **Deliberate lifecycle correction:** source-page puts against trashed/merged-away item documents previously could succeed because page membership was checked without item lifecycle. They now fail explicitly with existing ItemInTrash/ItemMerged codes and exact texts, without box/revision writes. One shared ItemWriteLifecycleGuard is factored from item metadata writes and reused at source write admission; no duplicate lifecycle rule. A merged-away item's content belongs to its survivor; a trashed item is pending deletion, so silently editing either was unsafe. Active items and unknown document/page branches retain their existing behavior.
- Put advertising now independently describes negotiated item metadata and/or PageContent source-page box batches. Item-only descriptions/expected_updated_at behavior remain unchanged. Missing PageContent negotiation returns the capability-only code8/lib:0 envelope locally with zero command/protocol/port transport attempts. Translation, map, style, Library aggregate and other put scopes remain on their existing LOCAL paths, not implied by PageContent.

## CP16 local CSL resource and Library aggregate fetch

- Local `StyleRead` wraps the SAME existing style-store metadata and verbatim CSL content read. It does not Ensure/install/enable styles, render bibliography, open an edit or touch media. MCP retains the existing `csl_style` XML body/envelope; the typed result also retains the existing style metadata. No new metadata fields are invented in fetch.
- Local `LibraryAggregateRead` wraps the SAME existing Library projection. Canonical YAML/obsolete TOON encoding, tags/collections exposure omissions, range/truncation and existing failures stay in the existing MCP formatter. No schema/query repair or new aggregate output is introduced.
- Peer descriptor and client advertise BOTH flags false. Style/aggregate calls return capability_unavailable before catalog/descriptor/legacy fallback/ANY attempted transport at command, protocol and unavailable-port layers. No remote route or tool claim is added.
- Reads are session-owned workers with admission/drain; no writes, edit sessions, renderer/media access or Library revision changes. All other scopes and put/send keep their paths. Images/crops still need image/render reads; plugins need plugin-resource reads; run status needs run-read contracts; obsolete Bib needs bibliography-read delivery.

## CP15 local read-only map and translation fetch

- Local session groups `DocumentMapRead` and `TranslationRead` wrap the existing document-map YAML and translation status/XML/Markdown projections. Canonical translation page XML and obsolete `.md` retain the SAME MCP formatter, fields, ordering, range/truncation, status and error envelopes. No second extractor, edit session, renderer or media read is introduced. Reads do not change rows or Library revisions.
- A document translation directory is STILL NOT fetchable: `fetch translations/{doc}/` returns the SAME INVALID_ARGUMENT `Scopes cannot be fetched; use find to browse a scope.` Do not invent a status envelope. Existing document status is exposed through the typed TranslationRead port; find remains on its current path.
- **Deliberate stale-source correction:** production fetch no longer invokes persisted translation realignment. A stale canonical XML fetch returns the existing REVISION_CONFLICT5 shape (`The page translations changed while reading the XML translation.`); obsolete Markdown fetch uses the existing NOT_FOUND/no-translation shape. The status port reports `stale`. No header/translation boxes/revision are changed. The translation WORKFLOW path still performs realignment through its existing transaction; both modes share one loading/formatting implementation. Non-stale no/partial/completed translations remain byte-compatible.
- Remote delivery is explicitly FALSE for BOTH groups in peer descriptor and client. Map/translation document/page requests fail with stable capability_unavailable BEFORE catalog, descriptor, legacy fallback or ANY transport attempt, including error-envelope serialization. Ports are unavailable locally with zero I/O. CP15 adds no peer route, negotiation evidence or remote MCP tool claim.
- CP14 PageContent/manual-lifecycle delivery remains as approved; it does NOT imply MCP page put/send or native OCR/render/export delivery. See [CP14 policy](../remote-page-content-edit-capability.md). CP15 does not change any put/send or other fetch scope.

## CP13 authenticated peer data capabilities (historical; CP14/CP15 supersede later groups)

This explicitly supersedes the CP11/CP12 remote-false and Local-only ItemWrite clamp below; their local projection, strict caller token and error contracts remain unchanged.

- Existing `POST /peer/library/v1/item-read` is retained: one item by ItemId OR citation key, same local read projection and lifecycle states.
- New `POST /peer/library/v1/document-page-read`, operations `pages` and `text`, delegates to the existing document-page read port; committed current/historical revisions and box membership are transported. MCP applies ranges through its SAME existing XML/envelope formatter, including partial nested-box ancestor semantics.
- New `POST /peer/library/v1/item-write`, operation `item`, transports ItemId, exact string ExpectedUpdatedAt and replacement YAML/visibility-preservation flags to the existing single-item writer. No second CAS/validator/SQL pipeline. Shared credential/Library binding, revocation cancellation and 2MiB request/response admission apply.
- `ItemRead`, `DocumentPageRead`, `ItemWrite` are independently negotiated. Omitted flags mean false and reject locally with capability_unavailable and ZERO attempted requests, including error-envelope serialization. Native DocumentExport/PageContent editing remain false remotely.
- Remote put advertising/delivery requires authenticated negotiation evidence, not a record claiming true. That evidence interface is internal to UseCases, friended ONLY to Remote, implemented only by sealed RemoteLibrarySession after a validated authenticated descriptor. Tests/local sessions/synthetic wrappers cannot implement it by convenience. Four honesty states are local supported, local absent, genuine remote negotiated, synthetic remote misleading bit; only the first and third expose put.
- Fetch advertises iff at least one delivered read scope is negotiated; descriptions enumerate only items and/or texts accordingly. Put advertises iff actual ItemWrite negotiation is present and supports ONLY canonical item YAML. Other fetch/put domains, cite and send stay hidden/unavailable remotely where not delivered.
- Read token stays `extensions.patchouli.updated_at`, UTC exact O with seven fractional digits and +00:00. Wire safe domain codes `conflict` and `missing_precondition` map to exact MCP REVISION_CONFLICT5 and MISSING_PRECONDITION14, never generic transport failure. The peer sends codes only, not exception messages/paths.
- Security admission order for interaction POSTs: host/origin/credential/lease → bounded JSON + cheap credential/request-Library binding → ONE active Library identity read → same actual-Library grant validation and DomainError mapping → local data port. Forged/revoked/expired requests remain401; malformed400; oversized413; absent/drained lease503. All stop before identity/data work except wrong ACTUAL Library401, which necessarily costs ONE authorization identity read and zero data calls. Non-interaction route precedence is unchanged. No automatic replay/retry is added for an uncertain/revoked write acknowledgment; the existing transaction commits all metadata plus one revision or nothing.



## ADR 0058 checkpoint 9b: add migration

`patchouli.add` now consumes the session's delivered Import use case. Its MCP tool switch,
per-kind domain permissions, error mapping and v3 envelope remain authoritative in MCP.
The general `AddFileAsync` entry is alongside the unchanged PDF UI `ImportFileAsync`; both
execute the same owning Host pipeline in process locally. No supplied contract ever falls back
to a legacy service. Legacy constructor support remains only for embeddings that supply no contract.

| Add kind/session | Delivery |
| --- | --- |
| Local PDF | Migrated; host-local path and existing McpAdd placement/diagnostics preserved |
| Local CSL | Migrated; same style URI, status/body/issues and revision envelope as the old path |
| Remote PDF | Migrated; caller-device local source streams through the existing CP7 upload route; source unchanged |
| Remote CSL | Explicit UNAVAILABLE; there is no delivered CSL upload route and no local fallback |

The request carries a small origin (McpAdd versus drag-drop) and the caller's computed allowed-kind
snapshot. Missing/empty snapshots deny. The use case only enforces that snapshot through the existing
after-sniff/before-mutation authorization hook: it never widens a grant. Origin chooses the existing
Host handling setting, not arbitrary caller configuration. Local MCP and drag-drop retain their
independent movement policies and diagnostics. Core FileImportResult is reused as immutable domain
outcome data: kind, reuse/move, canonical item/text/style URIs, counts, statuses, issues, error and
optional document id/peer receipt. It contains no recovery, host-path or native-handle field.

A remote MCP handler is constructed only from DTO/use-case contracts, never a local HostServices
or database graph. Remote add descriptions are PDF-only. The subsequent items/ find slice adds a
second independently switched tool as specified below. Unported tool calls fail explicitly.

| Other MCP tool | Remaining boundary |
| --- | --- |
| cite | Existing local migrated renderer retained; remote MCP reference/evidence resolution needs a dedicated read capability |
| find | items/ browse/query migrated below; every other local scope retained, remote scopes explicitly unavailable |
| fetch | Canonical items/{guid}.yml delivered below; all other scopes and obsolete .bib remain local-only |
| put | CP12 local canonical item YAML write delivered with required expected_updated_at; remote ItemWrite=false. All other local put scopes retain their current paths pending their own write capabilities |
| send | Local-only pending processing-run/action dispatch, receipts and run-control capabilities |

No fetch/put/send migration is implied by remote add, nor does the PDF FileImport capability
advertise remote CSL upload.

## ADR 0058 checkpoint 9b-find: items/ only

A dedicated path-free `ILibraryBrowseUseCases` group, NOT Catalog, owns items/ browse and substring
query across title, citation key, creators and identifiers. It carries citation key, status, updated-at
and primary-document OCR/index status in addition to identity/title/type. MCP's existing compact/long
JSON projections, totals, permission checks, warnings and envelopes remain unchanged. No new MCP
entry fields are silently introduced. The page and both totals come from one SQLite read snapshot.
All six filters (AND), query and active-lifecycle predicates run in SQL; the count uses the SAME
matching predicate as the page, excluding only the continuation bound. At most 50 rows plus one
lookahead are fetched. No per-row API calls or production OFFSET scan is permitted.

| Migrated find scope | Behavior |
| --- | --- |
| items/ browse/query | item_type, item_status, primary_document_ocr_index_status, citable, tag, collection_id; bounded structured query; updated_at DESC / item_id ASC keyset |
| Remote root discovery | Only items/, subject to permissions; local discovery retains today's scopes |

**Cursor change for session-backed items/ only:** opaque `ib2.` continuations carry version 2,
updated-at/id keyset, Library id and the restored query/filter context. Old v1/offset item cursors
fail INVALID_ARGUMENT with `items/ v1 offset cursors are no longer supported; restart without a cursor.`
They NEVER silently start over. Other local find scopes retain their existing cursors. Tokens are live
continuations, not a frozen multi-page snapshot; RESULT_SET_MAY_HAVE_CHANGED warnings remain.

The reader reuses migration 057's existing idx_items_active_browse (updated_at DESC, item_id ASC).
An explicit updated_at range plus the ASC-id tie predicate produces an index SEARCH. No migration,
index or write cost was added. A plan test reflects the actual production PageSql, not copied SQL.
The supplied Browse contract is authoritative for production items/. A legacy-reader spy stays at zero;
embedding callers with no supplied contract keep their old API shape/offset behavior. The isolated
legacy offset query/count/projection scaffolding is retirement debt; filter/search/OCR expressions
are shared once, not divergent implementations. Remove the adapter when embedding compatibility is
retired, not by breaking it during this migration.

Remote find uses `/peer/library/v1/browse`, retaining the common credential/Library binding, short
request slots, deadlines and 2 MiB envelope bound. The peer validates every filter and limit, rejects
unknown keys/malformed values/out-of-range caps, and never clamps. Local calls construct no transport.
`ItemBrowse` advertises this group only, not resource/evidence/full-text reads.

| Local-only find scopes | Missing remote capability |
| --- | --- |
| items/{id}.yml and library.yml singletons | Resource/metadata projection read |
| texts/ directories, document/page/map/evidence singletons, full-text query | Document-tree/versioned-evidence/indexed-search read |
| images/ directories and image singletons | Document/page/source-media read |
| translations/ directories and pages | Translation progress/page read |
| csl-styles/ | Style catalog/resource read |
| runs/ and run status/control singletons | Run catalog/status/control descriptors |
| plugin/ | Plugin discovery/resource invocation |

| Therefore a remote caller cannot | Result |
| --- | --- |
| Use these scopes or singleton URIs through find | Explicit UNAVAILABLE / capability_unavailable, never empty success/not-found/fallback |
| Search full text or inspect page/evidence/image/translation/run/plugin resources | No delivered find read contract |
| Treat updated-at find as Catalog's created-at page | Different contracts/order; regression test pins the divergence |
| Use other fetch scopes, put/send or resolution-dependent cite as a shortcut | Still local-only; canonical items/*.yml fetch is the separate slice below |

Find/add retain their independent switches. With fetch off, the four advertised sets are find+add,
find, add, empty. With delivered ItemRead and fetch on, insert fetch into each set (find+fetch+add,
find+fetch, fetch+add, fetch). All eight states are tested: disabled tools invoke no supplied contract,
legacy reader or extra peer request. A remote disabled find/fetch/add rejection omits
meta.library_revision: no Library snapshot was read, so it must not fabricate lib:1 as an identity.
Local rejection behavior and put/send are unchanged. Domain/exposure denial likewise precedes item reads.

## ADR 0058 checkpoint 9b-fetch-items: canonical item YAML only

`ILibraryItemReadUseCases` reads one item from an owning-Library snapshot. The use-case assembly
references only Core. Its immutable result contains typed bibliographic metadata, explicit
active/not-found/trash/merged/purged state, timestamps, Library watermark, ordered collection IDs,
ordered document links (id/title/is_primary only), and an ordered list of name/typed-JSON-value fields.
It is not a pre-serialized JSON string and contains no resolved filesystem path or handle.

The existing Infrastructure encoder's field builder is extracted as internal Project; legacy Encode
and the delivered projection share it, including field order and the existing creator/date fallback.
Decode, CslDateParts and put are not changed. MCP alone applies its existing tag/collection exposure
and VFS fetch permissions through one shared decoration helper, then calls the generic YAML encoder.
Collections retain binary-name/id order; document links retain primary/created/id order.
The SQL reader uses a fixed number of indexed, parameterized reads in one transaction, never N+1.
Both actual id/key query plans are tested as SEARCH; no migration or new index is added.

| Fetch scope | Local | Remote |
| --- | --- | --- |
| items/{guid}.yml | Delivered item-read projection; same YAML, envelopes, ranges and lifecycle errors | Delivered |
| obsolete items/{guid}.bib | Existing BibLaTeX export and obsoleted warning unchanged | capability_unavailable; never a YAML substitute |
| texts/pages/maps/evidence, images, translations, styles, runs, plugins, library singleton, full-text query | Existing local path unchanged | capability_unavailable; never empty/not-found/local fallback |

The peer route is `/peer/library/v1/item-read`, operation item, with the existing credential/Library
scoping, admitted lease, expiry/revocation, cancellation/deadline and bounded transport. Negotiated
ItemRead=false (including older peers missing it) rejects on the client without an extra RPC.
Selectors accept exactly one nonempty id or an internal citation key (max 512 characters); the MCP
URI grammar remains GUID-only. Related arrays are capped at 4096 and the complete projection at
1 MiB inside the existing 2 MiB wire bound; excess is explicit item_read_too_large, never partial success.

Remote find root discovery still lists only items/. Fetch is not advertised separately per resource;
callers discover the items/*.yml-only restriction in tools/list's fetch description and URI schema,
and the negotiated ItemRead descriptor. Tools/list hides fetch without ItemRead or when its switch
is off. No put/send migration or UI migration is part of this checkpoint.

## Native resource profile and 0.4.0 migration

The current resource profile uses `patchouli://library.yml`, `items/{id}.yml`,
`texts/{document-id}/page-{N}.xml`, and `translations/{document-id}/page-{N}.xml`.
The response envelope remains TOON by default, with JSON available. CSL styles remain `.csl`.
This section supersedes the legacy format and whole-page-only constraints below.

All resource arguments accept `patchouli://...`, root-relative paths, a leading `/`,
or a leading `./`, with surrounding whitespace trimmed. Directories accept either trailing-slash
form. Addresses are resolved against the VFS root, normalized before domain permission checks,
and validated before data access. Local paths, other schemes, `..`, backslashes, duplicate query
parameters, and encoded path separators are rejected. New output links always use complete,
canonical URIs, including result entries, citations, cursor scopes, and continuation links.

Legacy `.bib`, translation `.md`, and `library.toon` requests retain their old content encoding and supported
write semantics. Source `.md` and historical evidence remain read-only. Every legacy request
returns `message.warnings` containing `[obsoleted]`, the explicit deprecation target `0.4.0`, and
the replacement URI. The marker is never inserted into resource content. Legacy codecs are
selected only by legacy addresses; a missing scheme by itself is not deprecated.
`fetch.content_type` identifies the actual returned body format even when `uri` is canonical.
Legacy compatibility remains implemented until a separate 0.4.0 removal change.

Item YAML uses profile `patchouli-item-1`, with native CSL fields in `csl` and application data
in `extensions.patchouli`. URI identity and citation keys cannot be changed through replacement.
Native item YAML edits membership through `extensions.patchouli.tags` and `collections` (collection UUID strings). Omitted membership fields and hidden categories are preserved; explicit [] clears membership. Categories must already exist; create them through library.yml. YAML has one document, unique mapping
keys, JSON-shaped scalar types, and no custom tags or aliases.

Item types use the CSL-JSON type values, plus Patchouli's `general` for unclassified
items. Public item creation, update/replacement, merge and type-inference writes reject
non-standard values with `ValidationFailed` and CSL-JSON guidance before changing metadata.
Type keys are case-sensitive after trimming surrounding whitespace; `newspaper` and `web`
are not aliases. Use `article-newspaper` for a newspaper article, `periodical` for a complete
issue, and `webpage` for a web page.

CSL dates retain the complete nested `date-parts` array, including both range endpoints.
Rendering and projections also accept older flat stored dates; new YAML writes normalize to
nested integer arrays and reject malformed shapes or invalid calendar dates before changing
any metadata. Integer strings are accepted as date components. Literal-only dates need no
`date-parts`; old `[[]]` wrappers with a literal remain readable as write input. Numeric CSL
fields (`edition`, `volume`, `issue`, `number`, `chapter-number`, `page`, and `season`) accept
numbers or strings and use the internal string representation. Custom CSL JSON retains its
object, array, numeric and boolean types when rendering; null fields are omitted, never rendered
as the string `null`. Core metadata wins over custom fallback fields. For multiple identifiers
of one scheme, YAML and citation rendering select the first entry in the persisted list;
replacement preserves input order, including entries sharing a creation timestamp.
The CSL `call-number` field maps to the internal `call_number` identifier scheme; the older
hyphenated scheme spelling is accepted and normalized on write.

Page XML uses profile `patchouli-page-2`. The page identifies its document, one-based page,
source revision, translation version, and completeness. Boxes retain stable IDs and source
structure; payloads wrap existing Markdown, LaTeX, code, or descriptions. Suppressed nodes,
including page footnotes, are included. Only image-formula page-region geometry is exposed; local paths, media asset locations,
and secrets are not exposed. XML processing disables DTDs and external entities.

Continuation (MinerU v4 `continues_prev`) is expressed as independent box metadata, never
mixed into payload text. A box that continues an earlier box carries
`continues_from="<source box id>"` — the stable box identity, valid for same-page,
cross-page, and chained continuations; element adjacency is never the relation. When the
source box's page can be resolved through the read revision's commit ancestry or an
unambiguous stable page identity in the document's committed history, the box also
carries `continues_from_page="<one-based page index>"` so a cross-page target can be
located even when the read range excludes the source page. Each box's payload always holds
only its own text. A legacy continuation whose per-box text was never recovered (old
empty-box inference, migrated by schema migration 054) additionally carries
`continuation_state="legacy_unrecovered"`; its payload stays empty and the source box's
full text is not duplicated into it. Continuation metadata is read-only through page XML:
`put` payloads must repeat `continues_from` and `continuation_state` exactly as read —
omitting or altering them is rejected rather than silently dropping or rewriting the
relation. Relations are created, corrected, and removed only in the PDF workbench
(`IDocumentTreeEditor.SetContinuationAsync`), which validates self-reference, cycles,
cross-document targets, and eligible box-type combinations.

Versioned HTML tables use `<payload format="html-table-v1">` containing XML-escaped
restricted HTML text, not nested XML payload elements. Their stored payload identifies
`contentFormat: "html"` and `contentFormatVersion: 1`; `html` holds the only editable
content and `markdown` is empty. Legacy payloads without these markers remain Markdown
version 0. Recoverable legacy `[Table]` HTML can be projected through the HTML contract
without rewriting its historical revision. Unknown formats or versions cannot be written
as if they were Markdown.

HTML supports validated table structure, merged cells and a restricted set of inline
formatting, formulas and safe attributes. Scripts, event handlers, external resources and
unsupported markup are rejected. Source XML box edits may change validated table content
and its internal grid; Box Tree identity and geometry remain fixed. Translation edits must
also preserve table structure, attributes and protected formula/code content. Legacy
Markdown projections cannot silently overwrite HTML authority with a flattened table.
All replacements are validated before any batch write. Markdown exports embed validated
HTML to preserve complex structure; search text is derived from the table cells.

New XML translation replacements are validated by box identity rather than Markdown position.
`translated` distinguishes a stored translation from source fallback. A page without translations
returns an editable version-zero view. UI Markdown remains an internal compiled projection.
`fetch` supports `boxes:A-B` ranges and `?box=ID`; results contain complete XML nodes and a
`next_range` when needed. Partial XML views cannot replace whole pages. A single oversized box
returns `RESPONSE_TRUNCATED` with the required response size; XML is never byte-truncated.

`put` supports either whole-resource `content` or a nonempty `boxes` array (maximum 100),
where each entry contains `box_id` and a complete replacement `<box>` XML element in `content`.
Only its payload text and translation marker may differ from the fetched box. A batch changes only
payloads on one page and commits atomically. New XML writes require the expected source
revision; translations also require their expected version. Full translation XML replacement carries
these preconditions, while box batches use `source_revision` and `translation_version`. Source XML is read-only as a whole-resource body; source changes use `boxes` with `source_revision`.
Version mismatches return `REVISION_CONFLICT` (code 5). Read-only structure cannot change.
Source box writes create new committed revisions and document commits, reject active UI drafts,
and honor the `texts.put` permission. Historical revision addresses remain read-only.


本文件承接原 PRD §3.4 的规范性参数、投影、schema 与错误语义，作为长期契约维护；产品基线见 [CONTEXT](../CONTEXT.md)，任务进度通过 [GitHub Issues](../issue-tracker.md) 维护。选择理由见 [ADR 0024](../adr/0024-adopt-structured-mcp-resource-protocol.md)，写入边界见 [ADR 0023](../adr/0023-allow-limited-writable-mcp.md)，证据身份以 [ADR 0028](../adr/0028-versioned-uri-evidence.md) 为准。外部 Agent 终端集成与内置 Agent/工作流移除见 [ADR 0047](../adr/0047-external-agent-cli-terminal-integration.md)，直接批量翻译、翻译端点 start/cancel 与 `runs/translation/` 投影见 [ADR 0046](../adr/0046-direct-batched-translation-pipeline.md)，`add`/`view` 的资源创建、路径输入、图像输出与裁剪几何边界见 [ADR 0045](../adr/0045-mcp-add-view-boundaries.md)。

实现状态（2026-11-09）：六动词（`find`/`fetch`/`add`/`put`/`cite`/`send`）、`runs/ocr` 与 `runs/translation` 两个易失运行时资源根、CLI HTTP 客户端、TOON/JSON、有限写入、本地文件导入、源图像读取、显式 OCR 任务队列入口与直接批量翻译入口，以及宿主自动发现、自启 headless、每库互斥与桌面接管均已落地（外部 Agent 与资源树变更见 ADR `0047`，直接翻译与翻译 Action 见 ADR `0046`，`add` 的资源创建与路径输入、图像输出与裁剪几何边界见 ADR `0045`（`view` 已退役，图像读取改由 `fetch` + `images/` 承担，见 ADR `0057`），`send` 的 OCR Action 显式队列启动、取消、重试与原子幂等见 Issue #16）。回归义务继续约束后续改动。

**定位**：`patchouli-cli` — access an academic literature library powered by Patchouli.NET

## 1 全局

### 按域授权

MCP 设置使用 VFS 域 × 动词的权限矩阵，覆盖 `/`、`items`、`texts`、`translations`、
`csl-styles`、`runs`、`actions`、`library.yml`、`plugin` 与 `plugin/{plugin-id}`，覆盖六个工具动词、三个 OCR Action 能力与两个翻译 Action 能力。禁止的组合返回
`PERMISSION_DENIED`；授权不扩大资源本身支持的操作。`find` 按恢复后的游标作用域检查，
根目录不列出禁止 `find` 的域；`fetch` 的混合批次包含任何禁止域时整批拒绝；`cite`
同时检查引用域、题录域和样式域。`plugin`/`plugin/{plugin-id}` 域支持 find/fetch/send/view，实际授予由设备注册 `allowed_verbs` 决定；plugin 地址上的 put/add/cite 始终拒绝。OCR/翻译/元数据端点同时检查 send 工具开关及 runs/ocr、runs/translation、runs/metadata 子域 send 显式授权；旧权限迁移不自动授予子域。父级三态及默认关闭见第 7 节。`cite` 专用入口仍按原引用权限检查，不要求 send 授权。

外部 Agent 的 MCP 客户端与 CLI 都经同一服务端权限检查；MCP listener 重载后生效。
权限矩阵的保留与迁移规则见 [ADR 0038](../adr/0038-chat-fsi-repl-and-vfs-permission-matrix.md)（其聊天/FSI 部分已由 ADR 0047 移除）。

```text
USAGE
  patchouli-cli [--json] <COMMAND> [ARGUMENTS]

COMMANDS
  find      Discover or search resources
  fetch     Retrieve known resources
  add       Import local PDF or CSL files without starting OCR
  put       Replace one writable resource
  cite      Render citations from citation-capable item/document/page/evidence refs
  send      Invoke a typed Action on a VFS resource

GLOBAL OPTIONS
  --json       Return JSON instead of the default TOON listing; does not change the unified response schema or entry projection
  --help       Show help
  --version    Show version

RULES
  Use find when the URI is unknown.
  Use fetch when the URI is known.
  Use put to replace one writable resource.
  Use cite only to render citations.
  Use send ENDPOINT ACTION TARGET with flat domain options to send a typed message.
  Discover domain endpoints with find runs/ocr/ or fetch runs/ocr/control.

  Empty find queries browse a scope.
  Non-empty find queries search the same scope.
  Resources are always identified by URI.
```

**Help 与初次握手**：每个响应必须在 `meta.outcome` 显式返回 `success` 或 `error`，并以 `meta.summary` 简短说明实际结果。成功不能依靠缺少 `message` 推断；warning 不改变成功状态。失败可以保留可用 entries 或安全截断的内容，但仍是 error，MCP `isError=true`、CLI 非零退出。超限应明确要求缩小范围或使用返回的续读位置。握手、帮助和 Skill 必须说明相同规则。

**三个操作界面、一个 Library runtime host**：桌面 UI、`patchouli-cli` 和 MCP 是同一 Library 的不同操作界面；Library 数据库、cursor、revision 与领域规则的唯一运行时权威是 .NET **宿主**。桌面宿主承载全功能人类 UI 与本地 MCP HTTP 端点；MCP 是供 agent 在本地或远程协作时使用的网络前端；CLI 同时面向人类和 agent，是该本地 MCP HTTP 端点的瘦客户端。三者因此在构造上共用同一次服务端 URI 解析、投影、校验、revision、错误和写入语义。

CLI 先发现选定 Library 的本地宿主并调用其 MCP HTTP 端点；桌面未运行时，CLI 必须自启同一二进制的无 UI headless 宿主，待其就绪后再执行同一请求。headless 宿主以后台守护程序持续运行。每个 Library 同时只能有一个宿主，由持久化发现记录和互斥锁保证；桌面启动同一 Library 时必须终止 headless 宿主、取得数据库所有权后接管服务。CLI 不得直连 SQLite、另建领域实现或绕过宿主写服务。`--from`/`--stdin` 与 `--boxes-from`/`--boxes-stdin` 是 CLI 客户端本地读取输入的适配器，随后分别形成内联 MCP `content` 或 `boxes` 请求。

所有 UI、CLI 和 MCP 写入均流经宿主的单一写服务；成功提交会发布资源变更通知，桌面 UI 据此刷新。桌面与 headless 宿主共用 MCP 设置；headless 监听 `0.0.0.0` 时同样必须有 token，且 bind、CORS、工具开关和认证策略与桌面宿主一致。宿主生命周期命令（例如显式 `serve-mcp`）可以提供给 CLI，但不属于 `find` / `fetch` / `put` / `cite` / `send` 五个资源动词，也不映射为 MCP 工具。

## 2 资源树

```text
RESOURCE TREE
  patchouli://items/
  patchouli://items/{item-id}.yml

  patchouli://texts/
  patchouli://texts/{document-instance-id}/
  patchouli://texts/{document-instance-id}/page-{page-index}.xml
  patchouli://texts/{document-instance-id}/page-{page-index}.xml?rev={tree-revision-id}&box={box-id}
  patchouli://texts/{document-instance-id}/map.yml

  patchouli://translations/
  patchouli://translations/{document-instance-id}/
  patchouli://translations/{document-instance-id}/page-{page-index}.xml

  patchouli://csl-styles/
  patchouli://csl-styles/{style-id}.csl

  patchouli://runs/
  patchouli://runs/ocr/control
  patchouli://runs/translation/control
  patchouli://runs/metadata/control
  patchouli://runs/ocr/
  patchouli://runs/ocr/{task-id}/status
  patchouli://runs/translation/
  patchouli://runs/translation/{run-id}/status
  patchouli://runs/metadata/
  patchouli://runs/metadata/{task-id}/status

  patchouli://plugin/
  patchouli://plugin/{plugin-id}/plugin.yml
  patchouli://plugin/{plugin-id}/README.md
  patchouli://plugin/{plugin-id}/views/
  patchouli://plugin/{plugin-id}/views/{view-id}
  patchouli://plugin/{plugin-id}/files/
  patchouli://plugin/{plugin-id}/files/{path}
  patchouli://plugin/{plugin-id}/{declared-path}

  patchouli://library.yml
```

无参数 `find` 是 VFS 根目录发现，返回 `/items`、`/texts`、`/translations`、`/csl-styles`、`/runs` 五个既有 directory 与 `/library.yml` file 条目及各自的 canonical URI；存在已启用 Plugin 挂载时还返回 `/plugin` directory。根目录不暴露 `/evidence`、`/AGENTS.md`、`/collections`、`profiles` 或其他虚拟 skill 文件；集合与标签只通过 `patchouli://library.yml` 投影暴露，没有独立的 collection URI 或 VFS 目录。Evidence 仅通过 text page URI 的 `?rev={tree-revision-id}&box={box-id}` 访问。该 VFS/URI 发现层不恢复 Bashkit 或 `patchouli_shell`。

Plugin 的 `plugin.yml`、README 和动作端点描述由宿主根据已验证静态清单生成，读取它们不启动插件进程。声明的插件自有目录与文件通过固定 stdio MCP 工具执行 find/fetch/send；运行时不能扩大声明范围，结果仍校验对应 Schema 和 URI 归属。

`views` 与 `plugin.yml`、`README.md`、`files` 同为宿主保留挂载路径，插件不能自行声明。清单的 `[[ui.views]]` 段声明插件视图：`id`（插件内唯一，`^[a-zA-Z][a-zA-Z0-9_-]{0,63}$`）、`title`、`placement`（`tab`/`window`/`pdf-sidebar`）与 `source`（一个已声明 `kind="file"` 且 `verbs` 含 `fetch` 的 VFS 节点路径）。存在 views 声明时，`find` 在挂载内列出 `views/`（type `directory`）与 `views/{view-id}`（type `view`）条目，`plugin.yml` 包含 views 数组；`fetch` 作用于 `views/{view-id}` 返回宿主合成的 JSON 描述符 `{uri, plugin_id, view_id, title, placement, source_uri}`，同样不启动插件进程。`view` 动词由此加入设备 `allowed_verbs` 与社区 `requested_verbs` 的合法集合，并在存在 views 时计入清单 `DeclaredVerbs`；桌面宿主按 placement 在保留工作区标签页、非模态弹窗或 PDF 侧栏的 WebView 容器中打开视图（容器与上下文注入契约见 ADR `0056`）。视图 HTML 由宿主经 `patchouli.plugin.fetch` 向声明的 source 节点读取，不直接读包文件、不缓存 HTML；插件离线、停用或未授权时容器显示明确的不可用状态。

清单根的 `[[files]]` 段声明宿主托管文件（issue #8）：`path`（必填，插件相对、不可穿越、非目录非模板文件路径）、`download_url`（可选，绝对 http/https）、`bytes`（可选正整数）、`sha256`（可选 64 位 hex，规范化为小写）与 `version`（可选非空字符串）。`files` 与 `plugin.yml`、`README.md`、`views` 同为宿主保留挂载路径，插件不能自行声明同名 VFS 节点。存在 files 声明时，`find` 在挂载内列出 `files/`（type `directory`）与各声明的 `files/{path}`（type `file`）条目，根目录清单同时列出 `files/`；`fetch` 作用于 `files/` 返回全部声明的就绪状态 JSON，作用于 `files/{path}` 返回单个声明的 `{path,ready,exists,bytes,sha256,expected_bytes,missing,mismatch,download_url,version}`，读取它们不启动插件进程，响应永远不携带本地路径。托管文件下载到宿主数据目录 `models/plugins/{plugin-id}/{declared-path}`，只在桌面宿主经用户确认后进行（`IPluginManagedFileInteraction`），校验声明的 bytes/sha256 后以 `.part` 原子安装，跨进程按文件命名信号量互斥；缺失或校验失败的文件在无 UI 交互时返回可操作错误，绝不自动下载。声明了 files 的插件进程启动时获得宿主注入参数 `--patchouli-managed-files {managedRoot}` 与逐个声明的 `--patchouli-managed-file {relative}|{absolute}`（置于插件自身 runtime args 之前）；启动本身不触发确认或下载。files 声明不改变清单 `DeclaredVerbs`、设备 `allowed_verbs` 或 `requested_verbs`。当前不支持 Plugin put/add/cite、后台动作或插件主体书库 grants。社区商店安装记录、来源和启停状态按设备保存，不进入书库快照。

`patchouli://library.yml` 是固定单例，内容始终包含 `library_id` 与 `display_name`；当设备本地 MCP 设置 `ExposeLibraryTags` / `ExposeLibraryCollections` 开启（默认开启）时，分别追加按名称/标签排序的 `tags` 与 `collections` 数组，并带 item count。`collections` 包含空集合；标签按 ordinal 排序。该资源内容使用 YAML，外层 MCP envelope 仍使用 TOON（或请求的 JSON）。MCP 设置页的回显预览使用已保存设置调用同一投影（未保存草稿不影响预览），因此预览与实际输出不会漂移。`patchouli://library.yml` 支持原子 put 来替换集合与标签目录，受 library.yml.put 和工具 put 权限控制。省略一个类别会保留它，[] 明确清空该类别。新集合省略 collection_id，现有集合保留其 ID；同 ID 改名保留成员。删除集合只解散关系，不删除题录。标签按名称识别，改名视为删除旧标签并新建，旧标签关系移除。题录归属通过题录 YAML 修改。library_id 与 display_name 不可编辑，item_count 是派生输出。legacy library.toon 仍只读。

`ExposeLibraryTags` / `ExposeLibraryCollections` 是设备本地的暴露策略，而不是数据作用域。关闭标签暴露时，`library.yml` 不返回 `tags`，native item YAML 不暴露 `extensions.patchouli.tags`，legacy BibLaTeX 不输出 `keywords`，agent `put` 保留既有标签并忽略传入 tags/keywords，且 `tag` 过滤返回 `PERMISSION_DENIED`。关闭集合暴露时，library.yml 和题录 YAML 都不返回 collections，put 保留集合目录与既有成员并忽略传入 collections，且 collection_id 过滤返回 PERMISSION_DENIED。固定的 `library_id` 与 `display_name` 永不被隐藏。

`page-index` 是指定 DocumentInstance 内与物理 PDF 页对应的**一基**页码。DocumentInstance 的物理页顺序稳定，不因 UI、CLI 或 MCP 的访问而重排；因此 `page-1.xml` 是人类报告和程序调用共用的第一页。Legacy `page-1.md` 地址仍可用于兼容请求，并在响应中给出 canonical `.xml` URI 与 `[obsoleted]` warning。`?rev=&box=` 是 evidence 的规范消费形式：服务在 `fetch` 或 `cite` 消费它时必须验证 `tree_revision_id`/`box_id` 实际归属所声明的 DocumentInstance 和 page；不存在或不归属时返回 `NOT_FOUND`，不得把其他页面的 evidence 作为成功结果返回。

`patchouli://translations/` 是页面翻译的派生资源树，形态与 `texts/` 一一对应并共享同一套一基物理页码。目录条目携带翻译进度：`patchouli://translations/` 返回每个 DocumentInstance 的 `page_count`、`translated_page_count`、`partial_page_count`、`untranslated_page_count`、`stale_page_count`；`patchouli://translations/{document-instance-id}/` 返回每页的 `translation_status`（`untranslated`/`partial`/`translated`/`stale`）与 `translated_box_count`/`total_box_count`。翻译不是独立事实，而是当前 committed Box Tree 的派生数据：任何内容变更都会产生新 revision，页面上一次写入的翻译因而变为 `stale`，读取时先做懒重对齐（保留 `box_id` 与源 payload 均未变的行，删除过期行）。Canonical XML page views expose stable box IDs, translated markers, and a `translation_version`; without a stored view, `fetch` returns version 0 with source payload fallback. Partial writes replace selected box payloads by ID and validate against `source_revision` and `translation_version`, preserving all page structure. Full XML replacement must preserve current box identity and structure. A mismatch returns `INVALID_CONTENT`; version mismatch returns `REVISION_CONFLICT`. Legacy translation `.md` requests retain whole-page Markdown validation and compatibility write behavior, but return a canonical XML URI plus `[obsoleted]`, `0.4.0`, and replacement URI warning. The translation tree does not expose bboxes, trigger OCR, rebuild indexes, or return local paths; external agents and the direct translation pipeline write through the same `put`-equivalent storage contract. See ADR `0034` for historical rationale and ADR `0044` for the current profile.

`patchouli://texts/{document-instance-id}/map.yml` 是该文档的章节结构与印刷页码映射（profile
`patchouli-page-map-1`，见 ADR `0045`）；文件名固定，不接受查询参数。数据库持有权威结构化模型，
YAML 只是 MCP 虚拟文件投影：不持久化逐页完整映射，也不复制 `Page.PageLabel` 的权威（PDF 内嵌页标签仍是
outline 的标签来源；map 的 `page_labels` 只覆盖 map 自身计算出的显示值）。

导航位置是 `pdf_page`（一基物理页）+ 可选 `logical_page`（Box ID，永不用序号）。
分页规则：`physical_page` 用 `printed = printed_start + pdf_page - start`（两端包含）；
`logical_page` 在范围内按“物理页序 + 调用方给定的阅读顺序”逐个 `+1`（解析器永不按 Box ID 或几何排序）；
`page_labels` 用显式字符串覆盖同一目标的计算值，同一目标上不得有冲突重复。章节只存目标位置，
显示用的印刷页码在读取时解析，未知则退化为物理页（章节保留并附诊断）。

范围外不外推，只用步长 1 的整数；插入页/缺页/重编号用拆分后的多个 range 表达；
同一物理页不得混用两种规则；`logical_page` 范围内没有逻辑页的物理页必须拆分或补齐逻辑划分。
`find` 在文档作用域可发现 `map.yml`（即使尚无 map 也可发现、可首次 `put`）；
`fetch` 对无 map 的文档返回可发现的**空映射投影**（`map_present: false`），普通 `fetch` 不触发 OCR/AI；
map 本身不可被 `cite` 引用。`put` 接收完整 YAML，做全量解析与校验后原子替换（空定义清空映射），
需要 texts 域的 `put` 权限与 put 总开关；成功后 Library revision 递增并在事务提交后发布变更。
超限截断必须显式（`RESPONSE_TRUNCATED` + `next_range`），绝不呈现为完整可提交资源。

逻辑页失效：写入时保存每个 `logical_page` 范围内逻辑页的结构签名（identity + order，
即写入时的阅读顺序），纯文本变更不使签名失效；删除、新增、跨页移动（重排）、端点消失会将受影响的
rule 标记为待修复——该 rule 的计算暂停但保留原定义，map 其余部分继续解析，单个坏引用不会让整个
map 不可读；逻辑目标失效的章节保留章节并退化到物理页 + 诊断。

桌面章节侧栏直接编辑和 Markdown 标题扫描预览与此资源共享同一份数据。侧栏写入仅替换章节树，
保留页码规则、标签及未修改的失效引用；新建或改变的目标仍需严格校验。映射版本冲突或扫描来源
页面版本变化会阻止应用。扫描只读取已提交的文本，不触发 OCR；MCP `put` 仍遵守完整 YAML
替换与严格校验契约，不受桌面章节编辑的局部更新语义影响。

**`runs/` 是 VFS 首个易失运行时资源树**：`patchouli://runs/` 只投影运行时任务的实时状态，不进任何快照、不可 `put`、不属 canonical 资源——`meta.library_revision` 不因其变化，宿主的资源变更通知也不因它发布。它在宿主进程生命周期内有效，宿主退出或重启后其中的运行时投影不承诺保留，也不属于 `cite.refs` 可引用对象。`runs/` 根下只有 `ocr/`、`translation/` 与 `metadata/` 三个独立子树：OCR 任务、直接翻译运行与元数据 enrich_batch 任务各自有各自的 status 语义，**不强行统一为一个通用 run 模型**。内置 Agent 会话与工作流不在其中，它们已在 0.3.13 移除（ADR `0047`）。

`patchouli://runs/ocr/{task-id}/status` 是单个 OCR 任务的运行状态投影，也是只读的最终状态快照，`fetch` 返回当前值。`patchouli://runs/translation/` 列出当前宿主内存中的翻译运行，`patchouli://runs/translation/{run-id}/status` 返回单次翻译运行的实时状态与逐页结果；其字段、生命周期和取消语义见第 11 节。`patchouli://runs/metadata/` 列出宿主内存中的元数据 enrich_batch 任务，`patchouli://runs/metadata/{task-id}/status` 返回任务实时状态与逐项 `{item_id, state, source_id?, error_code?, error_message?}` 结果；lookup/apply/enrich 是同步消息，不创建任务实例。三者都是易失的：不进快照、不被 `put`、不属于 canonical 资源，也不参与 `meta.library_revision`；只在宿主运行期间保留，宿主重启后旧 URI 不保证存在。

TOON 使用 MIT `Corvus.Toon.SystemTextJson` NuGet 包作为唯一编码/解码实现，并遵循 TOON specification **v3.0**；不得维护自定义 TOON parser 或 encoder。协议编码固定使用 UTF-8/LF、`ToonWriterOptions` 的字面 TAB delimiter 与 `KeyFolding=Off`；默认 uniform entries 使用 TOON v3 tabular form，声明的 `[N]` 必须与实际行数一致。`text/toon` 是其媒体类型。本资源发现与格式决策已由 ADR `0024` 的 2026-08-01 修订同步；后续改变 URI 根、evidence 消费形式、TOON 库或默认编码时，必须同时更新本契约、ADR 与运行时契约。

## 3 `find`

```text
USAGE
  patchouli-cli find [QUERY] [OPTIONS]

ARGUMENTS
  QUERY                Optional search query

OPTIONS
  --in <URI>           Scope to search or browse
  --where <KEY=VALUE>  Filter structured metadata; repeatable
  --literal            Disable query rewriting
  --limit <N>          Maximum results; default: 20
  --cursor <CURSOR>    Continue a previous real-time result page
  --long               Return the detailed entry projection

BEHAVIOUR
  Without QUERY: lists resources directly inside --in.
  With QUERY: searches resources inside --in.
  The root scope (`patchouli://`) is discovery-only: it accepts no QUERY or --where;
  choose a returned VFS directory before searching or filtering.
  Text search defaults to ranked SearchUnit search with query rewriting (library-configured search behaviour; not exposed as profile URIs in v3); item and style search use the scope matrix below.
  --literal: direct plain-text matching in the declared scope's supported fields, with no query rewriting.
  --literal requires a non-whitespace QUERY.
  A null, empty, or whitespace-only QUERY is browse, like POSIX `ls`; a non-whitespace
  QUERY is search, like POSIX `find`. A supplied whitespace-only QUERY is normalized
  to browse and returns `WHITESPACE_QUERY_TREATED_AS_BROWSE`.
  Regular-expression search is not part of the CLI/MCP protocol. Agents that need it
  must match the returned text locally after find/fetch.
  Cursors are opaque, stateless, real-time continuation tokens. They bind the
  declared scope, query, filters, ordering, and continuation position, but do not
  retain a materialized result set or server-side handle.
  A cursor resumes its embedded normalized scope, query, filters, and order. If a
  continuation request supplies conflicting values, cursor context wins and the
  response returns `CURSOR_CONTEXT_RESTORED`; an invalid cursor still returns
  INVALID_ARGUMENT. limit is not bound and may change the next page size.
  A text search in `patchouli://texts/` returns one file entry per matching
  SearchUnit. Its default `uri` is the canonical evidence-consumption page URI:
  `patchouli://texts/{document-instance-id}/page-{page-index}.xml?rev={tree-revision-id}&box={box-id}`.
  The `rev`/`box` query parameters are therefore present in the default three-field entry projection,
  not only in --long metadata or a separate match field.
  Browsing a document scope (`patchouli://texts/{document-instance-id}/`) returns the document
  entry plus its fixed `map.yml` child (`patchouli://texts/{document-instance-id}/map.yml`,
  the chapter/pagination map). The map entry is always discoverable — even when the document
  has no stored map yet — so agents can fetch the empty-map projection and first-put it.

DEFAULT SCOPE
  patchouli://

DEFAULT RESULTS
  A root object with meta, continuation, optional message, and entries.
  meta.domain_total: all directly discoverable entries in the current VFS scope,
                       before QUERY/--where, evaluated when this page is read.
  meta.filtered_total: all QUERY/--where matches before pagination, evaluated
                       when this page is read.
  meta.shown_total: entries returned in this page.
  meta.library_revision: the current persistent Library revision.
  continuation: next cursor or null.
  meta.outcome: success or error; meta.summary describes the actual result. message contains warnings and/or an error.
  entries: exactly uri, title, type; type is file or directory.

DETAILED RESULTS (--long)
  Preserve uri, title, type and add only metadata that is applicable to the
  returned resource. URI already identifies the DocumentInstance, physical
  page and (when present) versioned evidence URI, so long entries never repeat
  document_instance_id, page_index or rev/box. The only public status
  fields are item_status, document_status and source_status; each reflects
  the original status of Item, DocumentInstance or FileAsset respectively.
  OCR/search-index readiness is an independent shared FSM value, not a
  fourth status or an alternate document_status. The stable English values
  are no_primary_document, ocr_failed, ocr_running, no_ocr, ocr_not_indexed
  and indexed; the UI renders the same value as a concise Chinese label plus
  an explanatory detail.
  Because detailed fields differ by resource, detailed entries use TOON list
  form rather than a uniform table; default entries always remain the compact
  table.
```

| `--in` scope | 无 QUERY | 普通 QUERY | `--literal` | 可用 `--where` |
|---|---|---|---|---|
| `patchouli://` | 仅发现根条目；`--limit`/`--cursor` 按普通分页处理并返回 `ROOT_DISCOVERY_PAGINATED` | `INVALID_ARGUMENT` | `INVALID_ARGUMENT` | `INVALID_ARGUMENT` |
| `patchouli://items/` | 浏览题录资源 | 题名、作者、identifier 元数据搜索 | 相同字段的直接字面匹配 | `item_type`、`item_status`、`primary_document_ocr_index_status`、`citable`、`tag`、`collection_id` |
| `patchouli://texts/` | 浏览 text document 资源 | 带 query rewrite 的 SearchUnit 全文搜索；每个命中 SearchUnit 一项 | canonical indexed SearchUnit text 的直接字面匹配 | `item_id`、`item_type`、`item_status`、`document_status`、`source_status`、`ocr_index_status`、`citable` |
| `patchouli://translations/` | 浏览文档级翻译进度投影 | document title 大小写不敏感包含匹配 | 相同字段的直接字面匹配 | `item_id`、`item_type`、`item_status`、`document_status`、`source_status`、`ocr_index_status`、`citable` |
| `patchouli://translations/{document-id}/` | 浏览该 document 的页面清单与每页翻译状态 | page label 大小写不敏感包含匹配 | 相同字段的直接字面匹配 | 同上，作用于所属 document |
| `patchouli://csl-styles/` | 浏览 CSL style 资源 | style id、display name 搜索 | 相同字段的直接字面匹配 | `style_enabled` |
| `patchouli://runs/` | 浏览当前运行的 OCR 任务、直接翻译运行与元数据 enrich_batch 任务投影 | 不支持 QUERY | `INVALID_ARGUMENT` | `INVALID_ARGUMENT` |
| `patchouli://plugin/` | 发现已启用且有 find 授权的插件挂载 | `INVALID_ARGUMENT` | `INVALID_ARGUMENT` | `INVALID_ARGUMENT` |
| `patchouli://plugin/{plugin-id}/` 及声明子目录 | 浏览声明的 VFS 节点与宿主保留资源（`plugin.yml`、`README.md`、`views/`、`views/{view-id}`） | QUERY 经声明 find 转交插件处理 | QUERY 经声明 find 转交插件处理 | `INVALID_ARGUMENT` |
| 已知 file URI | 当作单资源 scope 返回该 entry，并返回 `FILE_URI_SINGLETON_SCOPE` | 仅在该资源的矩阵内搜索字段上匹配，并返回同一 warning | 相同的单资源直接字面匹配 | 使用其所属 scope 的 filter 键（item file URI 因此接受 `tag` 与 `collection_id`） |

`--in` file URI 的单资源处理只返回 discovery entry，不自动 fetch 内容或改写为父目录 scope。scope、flag 或 filter 不在矩阵中的组合必须返回 `INVALID_ARGUMENT`，不得回退为成功空列表。`--regex` 是未知选项并返回 `INVALID_ARGUMENT`；它不会被当作 literal query 或由服务端解释。

`--where` 每个 clause 在**第一个** `=` 分割，余下的 `=` 全部属于 value；发生此归一化时返回 `WHERE_VALUE_CONTAINS_EQUALS`。同一 key 重复出现时按 CLI 常见的最后一项覆盖先前项，而不是 AND/OR；发生覆盖时返回 `DUPLICATE_WHERE_KEY_LAST_WINS`。这些 warning 只说明输入被隐式处理，不改变成功响应或 exit/error code。

默认列表是导航视图，不返回 `path`、`kind`、`label`、`revision`、`writable`、匹配片段、关系字段或能力字段。翻译目录是唯一例外：`patchouli://translations/` 的文档条目必须带翻译进度计数，`patchouli://translations/{document-id}/` 的页面条目必须带 `translation_status` 与 box 计数，因为“哪些页面仍需翻译”就是该 scope 的导航信息。`meta` 与 `continuation` 是导航协议，不属于 entry 详细字段，始终返回；`message` 仅在有 warning 或 error 时出现。CLI 普通输出和 MCP 默认文本结果均为 TOON；CLI `--json` 和 MCP `format=json` 可以选择 JSON，但不会隐式返回详细字段。`format=json` 是 agent 批量读取、爬取或交给其他编程语言处理时的等价回退格式：它必须完整表达相同的统一外壳、entry projection、分页、message 与 error 语义，调用方无需解析 TOON。格式选择只改变编码，不改变 query、filter、权限、返回字段或默认/详细投影。MCP 以 `detail=long` 选择与 CLI `--long` 相同的详细投影。

**TOON 确定性 profile**：TOON 和 JSON 先共享同一份严格类型化的 JSON data model，再编码为各自文本。`Corvus.Toon.SystemTextJson` 是唯一的 encoder/strict decoder；它按 TOON v3 词法规则对 string 进行引用和 escape，数值 string、enum 与 bare token 均不得通过自定义字符串后处理改变语义。协议固定 UTF-8/LF、literal TAB 与 `KeyFolding=Off`；`integer`/`number` 保持 JSON number 类型，`boolean` 为无引号小写 `true`/`false`，null 为无引号 `null`。升级依赖或改变 profile 必须提高协议 revision，并以 JSON↔TOON round-trip 与逐字 golden fixture 验证。

**实时分页与计数**：cursor 不创建服务端快照、结果集句柄、TTL 或 agent 专属命名空间。每一页都对当前 Library 状态重新求值；只要响应发出 continuation，或请求消费 cursor，响应必须包含 `RESULT_SET_MAY_HAVE_CHANGED` warning，表示后续页面的 entries、`domain_total`、`filtered_total` 可能因 UI、CLI 或其他 agent 的修改而与此前页面不同，也可能出现遗漏或重复。调用方需要稳定结果时，应在无并发修改的时段自行完成遍历；v3 不提供跨页快照一致性保证。

`citable` 的含义是“该 URI 可以直接作为 `cite.refs` 输入”，不等同于资源可写，也不等同于资源本身就是 Item。只读资源可以是 citable；协议不暴露 `citation_target`。`cite` 在宿主内部按持久化关系解析 document、page 和 evidence 到所属 Item。全文搜索默认条目中的 `?rev=&box=` page URI 本身就是可直接交给 `fetch` 或 `cite.refs` 的 canonical URI，不需要先请求 `--long` 来发现 evidence。

默认根目录响应示例：

```toon
meta:
  library_revision: "lib:42"
  domain_total: 6
  filtered_total: 6
  shown_total: 6
continuation: null
entries[6	]{uri	title	type}:
  "patchouli://items/"	"/items"	"directory"
  "patchouli://texts/"	"/texts"	"directory"
  "patchouli://translations/"	"/translations"	"directory"
  "patchouli://csl-styles/"	"/csl-styles"	"directory"
  "patchouli://runs/"	"/runs"	"directory"
  "patchouli://library.yml"	"/library.yml"	"file"
```

端点在各自 runs 子域中发现；根目录不再公开 actions/。

`--where` 可重复，但只接受上表中当前 scope 的键。`item_status` 保留 `items.status` 的用户自定义值，并将 null 显式映射为 `unset`；`document_status` 原样反映 `document_instances.status`（`active`、`deprecated`、`partial`、`missing_source`）；`source_status` 原样反映关联 `file_assets.status`，无 FileAsset 时映射为 `unavailable`。`primary_document_ocr_index_status` 与 `ocr_index_status` 接受共享 FSM 的 English value；前者检查 Item 的 `is_primary=1` DocumentInstance，后者检查当前 text DocumentInstance。它们是可实时重算的能力，不是 status。`tag` 是大小写敏感的精确标签匹配，`collection_id` 是精确 Collection id 匹配（不是名称）；两者与其他 filter 以 AND 相交。所有过滤可在默认视图使用；需要解释状态或能力时再请求详细视图。公共协议中不存在裸 `status` 字段、过滤键、别名、重定向或兼容层。

## 4 `fetch`

```text
USAGE
  patchouli-cli fetch <URI>... [OPTIONS]

OPTIONS
  --range <RANGE>      Restrict textual content
  --limit-bytes <N>    Maximum serialized response size per URI; over-limit responses are returned as explicit partial results

RANGES
  lines:<START>-<END>
  pages:<START>-<END>

CANONICAL REPRESENTATIONS
  item URI             CSL/application YAML profile `patchouli-item-1`
  text document URI    Document outline, owning item link, and page links
  text page URI        Page XML profile `patchouli-page-2`, box metadata and payloads
  text page ?rev=&box= URI  Versioned evidence text, source mapping, and owning item link
  text page-map URI    Page-map YAML profile `patchouli-page-map-1` (or the empty-map projection)
  translation document URI  Page list with per-page translation status
  translation page URI  Page XML, translated markers, payloads and version metadata
  library URI          YAML projection with library identity and optional tags/collections
  style URI            CSL XML
  run status URI       Current OCR task or direct translation run runtime status

BEHAVIOUR
  fetch never searches.
  fetch never follows links automatically.
  fetch never returns another representation of the same URI.
  `limit_bytes` remains a hard safety cap, but an over-limit response is not all-or-nothing.
  Text/YAML responses return the largest safe prefix at a UTF-8/line boundary. XML pages are
  never byte-truncated: they return complete box ranges or a minimal `RESPONSE_TRUNCATED`
  error (including required size when one box cannot fit). A partial response must never be
  presented as a complete resource.
  For `fetch <URI>...`, each URI has an independent result; one missing or oversized URI
  must not discard successful results for the other URIs.
  Fetch always returns the current resource projection unless the URI carries `rev`,
  in which case it returns the immutable revision named by `rev`. Historical selection
  by `rev` is authoritative; there is no separate pinned/current/compare mode.
```

`pages` range 的 START/END 是包含端点的一基物理 PDF 页码，与 `page-{page-index}.xml` 使用同一编号；`boxes` range 按页面 XML 中的显示顺序定位完整 box 节点；不得在 API 边界使用零基页码。

## 5 `put`（有限写入）

### CP12：条目乐观并发（破坏性变更，未发布）

本地会话的 canonical `items/{id}.yml` put 必须携带调用方提供的 `expected_updated_at`。
先 fetch item，读取 YAML 的 `extensions.patchouli.updated_at`（UTC、精确 `O` 格式、七位小数和 `+00:00`），原样传回：
`patchouli.put {"uri":"items/<id>.yml","content":"...","expected_updated_at":"<fetch emitted timestamp>"}`；
CLI 对应 `put <URI> --from <PATH> --expected-updated-at '<fetch emitted timestamp>'`。
该字段是 Patchouli extension 的只读版本元数据，不属于 CSL profile，不是 CSL 的 `version`。
这是此前 item-fetch 字节兼容性的显式 supersession：仅在 `extensions.patchouli` 增加 `updated_at`，其他内容/顺序/字段不变；旧代理缺失参数现在返回 **MISSING_PRECONDITION（14）**，格式不精确也返回该错误，均不写入。
有效但过期的令牌原样交给现有 `UpdateItemRequest.ExpectedUpdatedAt`，由原条目更新事务返回 **REVISION_CONFLICT（5）**，而不是验证失败或 NOT_FOUND。
同内容 put 仍执行原有重写并推进一次 Library revision；本 checkpoint 不引入 no-op 优化。
远程 `ItemWrite=false`，在任何 catalog/descriptor/transport 访问前以 `capability_unavailable` 拒绝；其他 put 域保持原路径。
MCP 没有扩展 `min_host_version` 式的宿主版本门禁；调用方必须按运行时工具 Schema 使用新参数。本变更已先记入 Unreleased changelog，尚未提升应用版本。


```text
USAGE
  patchouli-cli put <URI> --from <PATH>
  patchouli-cli put <URI> --stdin
  patchouli-cli put <URI> --boxes-from <PATH>
  patchouli-cli put <URI> --boxes-stdin

MCP INPUT
  patchouli.put { "uri": "<URI>", "content": "<complete replacement>" }
  patchouli.put {
    "uri": "<URI>", "source_revision": "<revision>",
    "translation_version": 0,
    "boxes": [{ "box_id": "<stable-box-id>", "content": "<complete box XML with edited payload>" }]
  }
  Each request uses `content` or a non-empty `boxes` array, never both.

WRITABLE
  patchouli://items/*.yml        (includes general items, mapped to @misc)
  patchouli://csl-styles/*.csl
  patchouli://texts/*/map.yml    (chapter/pagination map; whole-resource YAML only)
  patchouli://texts/*/page-*.xml
  patchouli://translations/*/page-*.xml

READ-ONLY
  patchouli://texts/**           (except texts/*/map.yml, which is writable)
  patchouli://texts/*/page-*.xml?rev=*&box=* (historical evidence)
  patchouli://translations/ 和 patchouli://translations/*/ 目录（只能浏览，不能 `put`）
  patchouli://runs/**            （易失运行时资源，永远不可 `put`）

BEHAVIOUR
  put replaces exactly one resource.
  put replaces one resource atomically. library.yml replacement may create, rename, or dissolve catalog entries; it never deletes Items.
  For item YAML, the URI is authoritative: item identity and citation_key remain fixed;
  native CSL fields and permitted tag/collection membership fields are editable. Collection membership uses stable collection IDs, never names.
  `content` and `boxes` are mutually exclusive. A `boxes` array contains 1–100 objects with
  `box_id` and the complete fetched `<box>` XML element with edited payload in `content`;
  it cannot replace page structure or change identity and structural attributes.
  A complete translation XML body is validated against current box identity and structure; source XML is not a whole-resource write format.
  Canonical source XML writes require `source_revision`; canonical translation XML writes
  require both `source_revision` and `translation_version`. Box batches use the same checks.
  Version mismatch returns `REVISION_CONFLICT` (code 5), and failed validation writes nothing.
  Source writes atomically create a committed page-tree revision and document commit; they
  honor `texts.put` permission and are refused while a UI draft is active. Translation writes
  atomically update selected derived box payloads and increment the translation version.
  Page-map writes parse and validate the whole `map.yml` YAML, then atomically replace the
  stored definition (an empty definition clears the map); they honor `texts.put` permission
  and the put switch, advance the Library revision, and publish the change after the
  transaction commits. Validation failures (shape, ownership, range bounds, logical-page
  box type and current committed revision ownership) write nothing.
  Legacy `.bib` and `.md` whole-resource writes keep their old format and semantics during
  migration, but report `[obsoleted]`, the 0.4.0 deprecation target, and the canonical URI.
  Legacy source `.md` and evidence addresses remain read-only. A translation XML view without
  stored translations is editable at version 0 and falls back to source payloads.
  put never accepts a partial or truncated fetch result as a complete replacement.
  After every successful put, the host write service emits a resource-changed notification;
  a connected desktop UI refreshes affected library rows, open item editors, and CSL style
  views without requiring a process restart.
  failed validation never modifies the library.
```

`--from <PATH>`/`--stdin` 与 `--boxes-from <PATH>`/`--boxes-stdin` 是两组互斥的 CLI 本地输入适配器；前一组提交 `content`，后一组读取 JSON batch `{source_revision, translation_version?, boxes:[{box_id,content}]}` 并提交同一 MCP `boxes` schema。路径不进入领域命令、响应或 MCP。`patchouli.put` 只接受网络请求中的内联 `uri`、`content`/`boxes` 与版本字段；MCP schema 不存在 `from`、`stdin`、`path`、multipart、streaming 或 file-reference 参数。

为限制网络写入请求，MCP host 必须配置 `max_mcp_request_bytes`，默认 1 MiB、硬上限 4 MiB；超过当前上限的 HTTP 请求在调用工具前以 HTTP `413 Payload Too Large` 拒绝，不产生部分写入。宿主写服务还必须以同一当前上限检查请求内的 UTF-8 replacement content 和 box batch，因此 CLI 从路径/stdin 读取的内容与 MCP 内联请求有相同的可接受大小、校验、原子提交和响应语义。

**`general` 题录的 agent 可访问性**：为消除 agent 与人类之间的信息不对称，`general` 类型题录对 CLI/MCP 可读可写。Canonical YAML 用 `patchouli.item` extension 显式保留 `general` 类型，CSL 字段仍可按 profile 修改；legacy `.bib` fetch/put 继续以 `@misc` 投影表示并保留原 `general` 类型。若 agent 明确将 CSL `type` 或 legacy BibLaTeX 类型改为受支持的非 general 类型，这是显式类型修正，应按新类型映射并持久化；不受支持或仍映射为 `general` 的类型必须失败。Legacy `@misc` 投影路径不得改变 UI 的 `general` 导出/导入限制。`general` 可以在具备最低可渲染字段时通过显式 `@misc` fallback 参与 `cite`，响应必须带有 `general_as_misc` warning；字段不足或 renderer 拒绝时返回 `NOT_CITABLE`，不得静默把它当作 `book`、`article` 或其他类型。`put` 不得绕过该限制把它当作可渲染类型。

**可写 MCP 产品意图**（ADR `0023`，经 ADR `0044` 修订）：`put` 保持窄范围和原子性；library.yml 目录替换可建立、重命名和删除分类，其余资源写入不创建或删除资源，也不触发 OCR、编辑 bbox 或重建索引。Item YAML、CSL styles 和 legacy `.bib`/`.md` whole-resource aliases use complete replacements; canonical page XML additionally supports same-page box payload batches. Canonical source and translation XML writes use `source_revision`; translations also use `translation_version`, while item/style and legacy whole-resource compatibility writes do not use page CAS. Source box writes create committed page history and a document commit; active UI drafts block them. Settings can disable writes and preserve the text-only, no-path/secret/image boundary. Directories, evidence, legacy library.toon and runs remain read-only; document/page `cite` behavior is unchanged.

## 6 `cite`

```text
USAGE
  patchouli-cli cite <REF>... [--style <URI>] [OPTIONS]

OPTIONS
  --style <URI>        optional CSL style URI override; omitted uses the user's configured default style
  --locale <LOCALE>
  --bibliography
  --html

RESTRICTIONS
  Item, document, page, and evidence URIs are accepted citation references.
  A document resolves through `document_instances.item_id`; a page first validates
  ownership by its document and then resolves through the owning Item.
  A general Item may cite only through the explicit `@misc` fallback described above.
  Inspection-only .bib projections are not formal exports.
  Run status URIs are volatile runtime projections and are never citable; citing them
  returns NOT_CITABLE.
```

If `--style` is omitted, `cite` first uses the CSL style configured by the user as
the library default. If that style is unavailable, it may use a deterministic built-in
fallback style or another explicitly designated enabled default, and must return the
effective style URI plus a fallback warning. It must never silently produce an unstyled
result. If no configured or fallback style is available, citation rendering fails with
an actionable error.

For multiple `REF` arguments, resolution and rendering are independent per reference.
Successful references should be returned with per-reference results while invalid,
unresolvable, or non-citable references are reported in warnings/errors. The whole
request fails only when the request is invalid, the citation style cannot be loaded,
or no reference can be rendered.

## 7 `send`（领域端点消息）

领域协议修订：`endpoint-v1`（2026-10-20）。标准 MCP transport protocolVersion 不变。

```text
patchouli-cli [--json] send <ENDPOINT> <ACTION> <TARGET> [领域选项] [--args <JSON-object>] [--request-id <ID>]
patchouli.send { "endpoint": "runs/ocr/control", "action": "start", "target": "texts/{document-id}/", "args": {}, "request_id": "r1", "format": "json" }
```

endpoint 是类似 Unix socket 的虚拟消息接收地址，target 是被操作的资源。MCP 必须显式提供 endpoint/action/target/args，args 为对象；request_id 是可选外层字段，不能放入 args。CLI 用三个位置参数和按同一端点 Schema 转换的 --pages、--engine、--target-language、--force true/false 等平铺选项；复杂值可用 --args JSON。平铺选项与 JSON 的重复字段或冲突、未知/重复字段、错误类型均拒绝，不静默覆盖。CLI 无领域参数时生成 `{}`。

原生领域端点为 `patchouli://runs/ocr/control`、`patchouli://runs/translation/control` 与 `patchouli://runs/metadata/control`。find 领域目录可发现当前有 send 授权且服务可用的 control；fetch control 返回 `{ endpoint, domain, messages, implementations }`，messages 按 action 排序，各项包含 action、target_types、input_schema、result_schema、execution_mode、side_effects、required_capabilities。implementations 实时枚举该域可用的内部实现（来自宿主真实注册表而非静态表）：OCR 域为适配器引擎列表（含字面量 `default` 别名条目与当前配置默认引擎的 `is_default` 标记），翻译域为翻译扩展列表（当前设置引擎标记 `is_default`），元数据域为来源列表（id、名称、`identifier_schemes`、声明默认启用状态）；内置包恒列出，第三方包在首次激活后出现；宿主未接目录服务时省略该字段，目录读取失败时 fetch 明确失败而不返回缺失列表的描述。描述不能截断为成功 Schema。未授权端点不可发现，直接 fetch 也拒绝；状态读取另按既有 find/fetch 权限。

start 的合法 target 是 DocumentInstance 文档目录；cancel/retry 是同领域实例目录或其 status 定位形式。端点动作仅在本领域解释，不公开 ocr.start 等组合动词；错误目标、跨领域实例、非法 UUID 在进入执行前拒绝。轻量注册表只校验和分发，执行复用宿主服务，不新增通用调度器、持久邮箱或工作流。

send meta 为 `{ library_revision, endpoint, action, state }`；成功 entries 为单项 `{ state: "completed", result }` 或 `{ state: "started", result, run_uri }`。受理不等于完成，fetch run_uri 查询进度；cancel 的 completed 只确认处理了取消请求，不保证 worker 已退出。拒绝 state 为 rejected、entries 为空，携带标准错误。task、幂等记录均进程内易失，HTTP 断连不取消任务。

OCR start/retry、翻译 start 与元数据 enrich_batch 支持外层 request_id 原子去重；同端点同 ID 同规范化消息返回原受理快照并标记 reused，同 ID 不同消息冲突。默认配置变化不改变已接受的重放；最新状态通过 fetch 查询，有意重跑用新 ID。

权限必须同时允许 send 总开关与 runs/ocr、runs/translation 或 runs/metadata 子域 send；子域授权涵盖其 Schema 中全部合法消息，不再逐 start/cancel/retry/lookup/apply 授权。必要的目标资源读取授权（lookup/apply/enrich 的 Item 读取按既有 fetch 权限检查）及 Core 结构、事务、版本校验仍执行：lookup 不写本地题录但会把 DOI/ISBN 等标识符发给外部来源，apply 由 Core 校验结构、乐观并发（expected_updated_at）并原子提交。旧 send/workflow/组合 Action 授权不能扩大为新子域授权，迁移默认关闭。

元数据端点消息（target 与 args 均按 Schema 校验）：

- `lookup`：target `items/{item-id}.yml`，args `{scheme, value}`（必填）。同步返回只读 proposal `{item_id, expected_updated_at, candidate, attempts}`，state 为 completed，不创建任务、不写题录。candidate 为统一候选结构（source_id/title/identifiers/creators/dates 等）。
- `apply`：target `items/{item-id}.yml`，args `{expected_updated_at, candidate, attempts}`。Core 校验候选结构、标识符规范化与题录乐观版本后原子提交；成功返回 `{item_id, source_id, added_identifiers, attempts}`（completed），版本冲突返回标准冲突错误。
- `enrich`：target `items/{item-id}.yml`，args `{}`。Core 组合 lookup+apply：按来源优先级尝试题录已有标识符并应用首个成功候选（completed）。
- `enrich_batch`：target `items/`，args `{item_ids: [...]}`（必填，至少一项）。后台受理，返回 `started + {task_id, status_uri, state, total, reused}`，逐项结果经 `runs/metadata/{task-id}/status` 投影；取消保留已提交项，未开始项标记 cancelled。
- `cancel` / `retry`：target `runs/metadata/{task-id}/` 或其 `/status` 定位形式。cancel 返回 completed 与任务投影；retry 仅对失败项发起新任务（started，新 task_id）。

UI 在权限矩阵的 runs 行旁用三角按钮展开/收起子行，不另建独立区域；父级及子域 send 复选框均对齐 send 列。父级为三态聚合：全部选中/部分选中/全部未选中。点击未选中或部分态选中所有子域，点击全选取消所有；子项变更即时重算，折叠不改变权限。只持久化子域勾选，父级不是独立授权或继承项。新增子域默认关闭，原全选父级变部分态。

旧 Agent 请求与旧组合 Action 的 MCP/CLI 格式、actions/ 发现树已移除，明确返回 INVALID_ARGUMENT 并引导到端点格式。patchouli.cite/CLI cite 保留独立只读入口、既有引用/来源/样式检查与结果，不要求 send，也不强制创建 Run。


## 8 `add`（本地文件导入）

`add` 将宿主机上的本地文件导入文库，返回新建或复用的资源 URI。请求：`{"path": "D:/papers/paper.pdf", "kind": "pdf"}`。

- 只接受本地路径，不接受 URL：模型先用自己的能力下载，再把宿主机可访问的本地路径传给 `add`。v1 没有 URL、上传引用、base64、内联 XML 第二导入通道。
- `kind` 可省略（按内容嗅探）；显式给出时必须与实际内容一致（检查文件内容，不只看扩展名）。
- 校验：路径存在、是常规文件、可读、格式受支持（v1 为 PDF 与 CSL）；目录与不受支持的格式被拒绝；云占位/不可用文件显式失败；永不报告虚假成功。
- **路径输入例外**：`add` 是 MCP 接受本地路径的唯一显式例外（旧约束"MCP 不接受本地路径"自此更新）；输出绝不暴露宿主源路径、缓存路径或未脱敏异常。调用方不能经本地路径参数绕过权限：只有受支持的资源会被导入。
- 授权与配置检查在触碰/移动文件之前完成。PDF 检查 `items.add` + `texts.add`，CSL 检查 `csl-styles.add`；MCP 调用方不能按请求覆盖文件处理行为。
- PDF 导入复用宿主导入核心：默认保留在原位置，计算 BLAKE3 后登记 FileAsset；也可按"文件处理行为"设置移动到第一个文件搜索根（先移动、后计算 BLAKE3 并登记；无搜索根、首根不可写/不可用则显式失败，绝不悄悄换用其他目录或回退为原地）。成功返回 `patchouli://items/{item-id}.yml` 与 `patchouli://texts/{document-instance-id}/`，以及新建/复用结果、页数、导入问题、当前正文/索引状态。导入成功 ≠ OCR/索引完成；v1 不隐式启动 OCR。
- CSL 安装：解析本地 XML 的 style ID、标题、依赖；新 ID 安装、同 ID 同内容复用、同 ID 不同内容冲突（后续经 `put` 更新）；不改变默认引用样式；缺失父样式时报告依赖与可渲染状态，不悄悄下载父样式。
- `add` 有独立的工具开关与域权限；已有 `put` 授权不会自动扩展为 `add`。图像读取是 `images` 域的 `fetch` 权限（迁移不扩大授权，见 ADR `0057`），不是独立工具开关。

CLI：`patchouli-cli add <PATH> [--kind pdf|csl]` 解析相对路径为绝对路径后调用同一 MCP 工具；没有第二套导入逻辑。

## 9 `fetch` 图像读取（`patchouli://images/`）

`fetch` 给定 `patchouli://images/{document-id}/page-{n}.png[?rev={revision-id}][&box={box-id}][&overlay=boxes][&max_edge={pixels}]`，返回用于模型图文对照的源图像。`box=` 的默认含义是裁剪到该框（不是独立的 `context=region` 参数）；`overlay=boxes` 叠加编号框；`max_edge` 默认 2048。`rev`、`box`、`overlay`、`max_edge` 均参与 URI 归一化：不同参数就是不同 canonical URI。单次 fetch 含 images/ URI 时只能含该一个 URI，不可混批文本、不可用 range；`limit_bytes` 不适用于图像，图像永不按文本规则截断。

- 目标：一页 URI 返回整页源图像；`?box=` 返回带小边距的 bbox 裁剪；`?rev=` 读历史修订的图像；目录 URI（`patchouli://images/`、`patchouli://images/{document-id}/`）不可 fetch，用 `find` 浏览。一次调用一张图；v1 不接受任意坐标输入，没有 `translations/` 的图像镜像——译文页的图像就是源文档页的图像，取文本页时 `image_uri` 直接给出。
- **Plugin view URI**：`fetch` 作用于 `patchouli://plugin/{plugin-id}/views/{view-id}` 时不返回图像，而是返回宿主合成的 JSON 描述符 `{uri, plugin_id, view_id, title, placement, source_uri}`，内容为纯文本信封（无 ImageContent 块）；描述符不启动插件进程。`fetch` 作用于任何其他 plugin 路径按插件声明的动词处理；images/ 域不适用于 plugin 路径。桌面容器按描述符的 placement 打开视图（见 ADR `0056`）。
- 无框树页面：页面尚无已提交 revision 时，整页 URI 仍返回整页源图像（与 PDF 工作台直接显示页面图的人机对等），canonical URI 不带 `rev` 锁定；box 目标此时明确以目标不存在失败。显式指定不存在的 revision 仍是过期 revision 失败，绝不替换。
- `overlay=boxes` 时，页面全部 box 以序号描边叠加在返回图像上；序号按页面 XML 文档顺序（先序、兄弟链顺序）编号，即第 n 号就是 fetch 到的页面 XML 中第 n 个 `<box>` 元素，文本元数据的 `boxes` 字段给出序号→box id 对照。裁剪视图只绘制与裁剪范围相交的 box，序号保持全页稳定编号；无框树页面该字段为空数组。
- 图像来自原始 PDF，不从 OCR 文本重渲染，不做桌面导航，不触发 OCR，不修改正文。
- 未指定 revision 时锁定为本次调用实际使用的 revision；历史 box 使用其自身 revision 的 bbox；源缺失/变化、目标缺失、坐标过期一律显式失败，绝不悄悄替换为最新 revision、其他页面或未校验来源。
- **几何例外**：裁剪范围使用页面归一化坐标（可复现）；这是图像读取对"不暴露几何"旧约束的显式例外（原见 ADR `0045`，现归属 ADR `0057`）。
- 成功返回混合 content：content[0] 为文本（现有 TOON/JSON 信封 + 图像元数据：锁定实际 revision 的 canonical URI、`view_type`、MIME、实际宽高、实际裁剪范围、`image_index` 固定 0，`boxes` 对照仅在 `overlay=boxes` 时出现），content[1] 为 MCP 原生 ImageContent（`{"type":"image","data":"<raw base64>","mimeType":"image/png"}`；base64 不在 TOON/JSON 文本字段内、无 data-URL 前缀；`format=json` 只影响文本块）。v1 PNG，像素/编码字节设上限（8 MiB），超限显式失败，不返回截断图像。
- 失败用统一错误信封 + `isError` 语义，绝不伪造成功的图像条目。
- `fetch` 图像检查 `images` 域的 `fetch` 权限；plugin view 描述符检查 `plugin`/`plugin/{plugin-id}` 域的 fetch 授权与设备注册 `allowed_verbs`。
- 外部 Agent 与 MCP 客户端的推荐对照流程：`fetch`（文本+版本，条目带 `image_uri`）→ `fetch`（`image_uri`，同 revision/box 源图像）→ `put`（带原 `source_revision`）；版本变化走正常 revision 冲突。图像以 MCP 原生 ImageContent 返回，由客户端自行提供给它自己的模型；Patchouli 不保存会话媒体区，也不伪造无视觉能力客户端的对照结果。

CLI：`patchouli-cli fetch patchouli://images/<document-id>/page-<n>.png --output image.png [--overwrite]` 调用同一 MCP 工具，完整接收并校验后经目标目录临时文件 + 最终移动写入 PNG；`--output` 是 images/ 取图的必填项（缺失直接报用法错误）；默认不覆盖已有文件（显式覆盖旗标见 CLI 契约）；stdout 打印 TOON/JSON 元数据与客户端侧绝对 `output_path`；写失败非零退出。

## 10 OCR Actions（通过 send 调用）

`send` 的 `start`、`cancel`、`retry` 直接控制宿主 OCR 队列。

### 10.1 指令动作与参数

外层固定为 `endpoint/action/target/args`，领域参数均嵌套于 args：

```json
{"target":"patchouli://texts/{document-id}/","endpoint":"patchouli://runs/ocr/control","action":"start","args":{"pages":"1,3-5","engine":"default"},"request_id":"client-1"}
{"target":"patchouli://runs/ocr/{task-id}/status","endpoint":"patchouli://runs/ocr/control","action":"cancel","args":{}}
{"target":"patchouli://runs/ocr/{task-id}/status","endpoint":"patchouli://runs/ocr/control","action":"retry","args":{},"request_id":"client-2"}
```


- **`start`**：针对文档目录 URI（`patchouli://texts/{document-id}/`）发起 OCR 识别任务。
  - 参数：
    - `target`（必需）：`patchouli://texts/{document-id}/` 或 `texts/{document-id}/`。
    - `pages`（可选）：物理页码范围（1-based，如 `"1,3-5"`）。省略表示全文档。
    - `engine`（可选）：指定引擎名称（如 `"rapidocr"`、`"mock"`）或 `"default"`（由当前宿主配置的默认引擎解析）。不能传空字符串。
    - `preset`（可选）：显式选择当前书库的 Preset UUID；不能传空字符串。未知、已归档或不属于当前书库的 Preset 明确失败，不改选同引擎的其他预设。若同时指定非 `default` 的 `engine`，必须与所选版本的引擎一致。
    - `preset_version`（可选）：固定该 Preset 的某个不可变版本 UUID，必须同时提供 `preset`，且版本确实属于它。省略时在受理时固定所选 Preset 的当前版本；后续编辑不改变已受理任务。
    - 外层 `request_id`（可选）：客户端生成的原子幂等去重 key。
  - 授权：必须同时开启 `patchouli.send` 工具开关并具备 `runs/ocr × send` 显式权限。
- **`cancel`**：取消一个未完成的 OCR 任务。
  - 参数：
    - `target`（必需）：`patchouli://runs/ocr/{task-id}/status` 或 `patchouli://runs/ocr/{task-id}/`。
  - args 必须为 `{}`，禁止携带 `pages`、`engine`、`preset` 或 `preset_version`（否则返回 `INVALID_ARGUMENT`）。
  - 授权：必须同时开启 `patchouli.send` 工具开关并具备 `runs/ocr × send` 显式权限。
- **`retry`**：重试一个 failed、blocked 或 cancelled 的 OCR 任务。公开重试限于会提交正文的全文/选页任务；旧区域、图像或 working-only 任务返回 UNAVAILABLE。已有识别 run 沿用该 run 的实际版本与结果；未识别任务在重试受理时固定版本。
  - 参数：
    - `target`（必需）：`patchouli://runs/ocr/{task-id}/status` 或 `patchouli://runs/ocr/{task-id}/`。
    - 外层 `request_id`（可选）：客户端生成的原子幂等去重 key。
  - 禁止携带 `pages`、`engine`、`preset` 或 `preset_version`（否则返回 `INVALID_ARGUMENT`）；显式按新配置重新识别应发起新的 `start`，不能冒充原任务的采纳／索引重试。
  - 授权：必须同时开启 `patchouli.send` 工具开关并具备 `runs/ocr × send` 显式权限。

### 10.2 响应契约与生命周期

- **响应 Envelope**：
  - `meta`: `{ library_revision, endpoint, action, state }`（通用 send 契约）。
  - `entries`: 单元素 send result，start/retry 为 `started + run_uri`，cancel 为 `completed`。其 `result` 为 OCR 受理回执：
    - `task_id`: 任务 UUID 字符串
    - `status_uri`: 规范任务状态 URI `patchouli://runs/ocr/{task-id}/status`
    - `state`: 队列状态（`queued`、`running`、`succeeded`、`failed`、`cancelled`、`blocked`、`paused`）
    - `engine_id`: 实际绑定的引擎 ID
    - `preset_id`: 实际绑定的 preset ID
    - `preset_version_id`: 实际执行的 preset version GUID 字符串（`preset_version_id`，绝非整数）
    - `reused`: 布尔值。为 `true` 表示通过 `request_id` 原子去重命中了先前已受理的相同请求，未创建新任务。
- **三阶段生命周期（Three Stages）**：
  1. **识别（Recognition）**：引擎抽取页面文本与 bounding box。
  2. **提议与提交（Commit / Adoption）**：将识别候选树原子写入数据库；事务内校验当前页面 revision 与是否存在未提交手写草稿（Manual Draft）或更新的提交版本；若有冲突返回 `REVISION_CONFLICT`（code 5）并保留手写修改，绝不静默覆盖。
  3. **全文索引（Indexing）**：更新 FTS 检索索引。若索引步骤异常但 DB 提交已成功，公开状态必须忠实反映已提交的正文事实，不能报告虚假丢失。
- **原子幂等性（Idempotency）**：
   - 相同 `request_id` 且归一化参数相同（文档、页码范围、引擎、显式 Preset／版本选择）的并发或重放请求，宿主在同步边界内去重并返回原始任务（`reused: true`），不产生多余队列项；若输入参数发生变动，返回冲突错误。省略的默认选择保持原始受理语义，不能因当前配置变动而把重放改成新任务。
- **错误脱敏与安全性**：
  - 任务状态查询与错误诊断一律经过白名单脱敏（`McpOutputSanitizer`），绝不暴露宿主本地文件路径、凭证或未过滤异常堆栈。

受理回执只表示任务已被接受，不表示识别、正文提交或索引完成。重复请求的
`state` 是原始受理回执的快照；查询 `status_uri` 获取最新状态。HTTP 请求断连
不取消已接受的任务，取消必须显式调用 `cancel`。运行中的取消请求可先返回
`running`，待 worker 观察取消并退出后再变为 `cancelled`。已接受请求的幂等记录
在宿主进程内保留，源文件、默认引擎或 preset 后续变化不影响相同输入的回执重放。
任务及幂等记录均非持久化调度状态；宿主重启后旧任务 URI 不保证存在。

`fetch(status_uri)` 的 JSON 状态在既有任务字段之外，按持久化数据返回：

| 字段 | 语义 |
|---|---|
| `task_kind` | 执行范围：`document`、`pages`、`region`；页面任务不再用 `mock_pages`。编辑会话中的页面草稿由 `pages` + `commit_on_completion=false` 承载，`working_page`、`image_page`、`rendered_pdf_page` 已移除。公开 `start`／`retry` 仍只开放其契约规定的范围。 |
| `source` | 实际触发来源（如 `mcp`、`ui-document`、`ui-pages`、`ui-region`、`ui-working`、`batch`、`retry`、`unknown`），与调度优先级分离。`UserStartedDocument` 优先级不代表人类触发。 |
| `recognition_state` | 对应持久化 OCR run 的状态；未取得 run 时省略。 |
| `committed` | 该 run 是否已有候选采纳记录；即使任务随后失败也可为 `true`。 |
| `committed_page_count` | 历史上成功采纳的页面数，不由队列终态推断。 |
| `index_state` | 已提交结果的索引状态：`indexed`、`stale`、`partial`、`unavailable`、`not_indexed`；采纳的修订已被较新正文替代时为 `superseded`。未提交时省略。 |

模型或引擎环境未就绪等 readiness 错误返回 `UNAVAILABLE`；未注册引擎、源文件缺失或未配置的已命名凭据记录返回 `NOT_FOUND`（凭据诊断只说明需配置，不回传 secret）；源文件变化或请求/正文修订冲突返回 `REVISION_CONFLICT`。错误说明
保留操作所需的诊断信息，移除路径、缓存位置和凭据；未知内部或数据库错误仍为
`INTERNAL`，不将底层异常直接返回给调用方。

## 11 翻译领域端点（通过 send 调用）

`send` 的 `start`、`cancel` 启动和取消宿主侧的直接批量全文翻译（ADR `0046`）。它们不创建 Agent 会话或工作流，也没有持久任务账本：运行只存在于宿主内存中，宿主退出即消失；已提交的页面翻译仍然持久。

### 11.1 指令动作与参数

外层与其他端点消息相同，固定为 `endpoint/action/target/args`：

```json
{"target":"patchouli://texts/{document-id}/","endpoint":"patchouli://runs/translation/control","action":"start","args":{"pages":"1,3-5","target_language":"zh-CN","force":false},"request_id":"client-1"}
{"target":"patchouli://runs/translation/{run-id}/status","endpoint":"patchouli://runs/translation/control","action":"cancel","args":{}}
```

- **`start`**：针对文档目录 URI（`patchouli://texts/{document-id}/`）启动一次直接翻译运行。
  - `target`（必需）：`patchouli://texts/{document-id}/` 或 `texts/{document-id}/`。
  - `pages`（可选）：一基物理页码范围，语法与 OCR 相同（如 `"1,3-5"`）；空白或省略表示全文档。显式页码会去重并按文档顺序解析；非正数、越界或不属于该文档返回 `INVALID_ARGUMENT`。
  - `target_language`（可选）：仅覆盖本次运行的目标语言；空白表示使用「模型与翻译」中保存的默认值（默认 `en`）。
  - `force`（可选，布尔）：为 `true` 时，即使页面已有同语言且无过期 box 的当前译文也重新翻译；否则跳过该页。
  - 外层 `request_id`（可选）：客户端幂等标识；同 ID 同规范化消息复用运行并返回 reused=true，不同消息返回冲突。
  - 授权：必须同时开启 `patchouli.send` 工具开关并具备 `runs/translation × send` 显式权限。
- **`cancel`**：取消一个尚未结束的翻译运行。
  - `target`（必需）：`patchouli://runs/translation/{run-id}/`，或其 `/status` 定位形式。
  - `args` 必须为空对象；携带任何字段返回 `INVALID_ARGUMENT`。
  - 授权：必须同时开启 `patchouli.send` 工具开关并具备 `runs/translation × send` 显式权限。
  - 取消停止新 batch 派发并取消在途请求；已提交页面保持已提交，未完成页面在运行快照中标记为 `cancelled`。
- `run-id` 必须是 UUID；格式非法返回 `INVALID_ARGUMENT`，不存在或宿主重启后丢失返回 `NOT_FOUND`。

### 11.2 响应契约与生命周期

- **响应 Envelope**：`meta` 为 `{ library_revision, endpoint, action, state }`（通用 send 契约）；`entries` 为单元素 send result：`start` 为 `started + run_uri`，`cancel` 为 `completed`。其 `result` 是运行受理回执：
  - `task_id`：翻译运行 UUID 字符串，等同于 run id。
  - `status_uri`：规范状态 URI `patchouli://runs/translation/{run-id}/status`。
  - `state`：受理时的运行状态（`running` 或 `cancelled`）。
  - `total_pages`：本次运行解析后的总页数。
  - `reused`：是否重放同 request_id 的原始受理回执。
- **启动语义**：`start` 立即返回受理快照，不等待翻译完成；客户端通过 `fetch(status_uri)` 轮询进度。页级翻译与提交在后台继续。
- **状态投影**：`fetch(status_uri)` 返回 JSON 对象，字段为：

| 字段 | 语义 |
|---|---|
| `task_id` | 运行 UUID。 |
| `document_id` | 所属 DocumentInstance id。 |
| `state` | 运行状态：`running`、`completed`、`cancelled` 或 `failed`。 |
| `total` | 请求解析后的总页数。 |
| `completed` | 已落定页数（含 skipped/committed/partial/failed/cancelled）。 |
| `succeeded` / `partial` / `failed` / `skipped` / `cancelled` | 各终态页数；`succeeded` 对应 `committed`。 |
| `pages` | 每个已落定页的 `{ page_index, state, committed_box_count, error_code?, error_message? }`；没有结果的请求页不出现在数组中。 |
| `error_code` / `error_message` | 仅运行级失败或取消时出现；逐页失败只出现在对应页上。 |

页状态为 `skipped`（已有当前目标语言译文，或页面没有可翻译的 leaf box）、`committed`（所有可翻译 box 已提交）、`partial`（部分 batch 失败，但成功 box 已整页原子提交）、`failed`（没有任何可提交结果或提交失败）或 `cancelled`（运行取消前未提交）。

- **生命周期**：`running` 在全部请求页落定后进入 `completed`；请求取消后为 `cancelled`；引擎级意外失败为 `failed`。逐页失败不会把整个运行变成 `failed`，必须在 `pages` 与计数中检查。
- **原子性与冲突**：每页只通过一次原子写提交；提交前校验源 revision 与翻译 version。冲突时整页重新读取后重试，至多两次；仍冲突则标记该页 `failed`，绝不覆盖并发写入。
- **跳过规则**：页面已有同目标语言、无过期 box 且源 revision 当前的译文时标记 `skipped`；`force=true` 强制重译。切换目标语言会使旧语言行不再命中跳过规则。
- **易失性与 revision**：运行、页结果和状态 URI 都只存在于宿主进程内；它们不进快照、不可 `put`、不参与 `meta.library_revision`，也不发资源变更通知。页面翻译提交属于正常 Library 写入，仍会推进 Library revision 并触发资源变更通知。宿主重启后旧状态 URI 返回 `NOT_FOUND`；已提交译文通过 `patchouli://translations/` 查询。
- **数据边界**：状态投影只返回页号、状态、计数和脱敏后的错误，不返回图像、本地路径、file URL、提示词、模型凭据或原始 provider 响应。

## 12 MCP 映射与共享契约

```text
CLI                                             MCP
patchouli-cli find                              patchouli.find
patchouli-cli fetch                             patchouli.fetch
patchouli-cli add <PATH> [--kind pdf|csl]       patchouli.add { path, kind }
patchouli-cli fetch <images-URI> --output <PNG>   patchouli.fetch { uris: [images/...png] }
patchouli-cli put <URI> --from <PATH>|--stdin   patchouli.put { uri, content }
patchouli-cli put <URI> --boxes-from <PATH>|--boxes-stdin
                                                patchouli.put { uri, source_revision, translation_version?, boxes }
patchouli-cli cite                              patchouli.cite
patchouli-cli send <ENDPOINT> <ACTION> <TARGET> [领域选项] [--args <JSON>] [--request-id <ID>]
                                                patchouli.send { endpoint, action, target, args, request_id? }

```

CLI 是本地 MCP HTTP 端点的客户端，七个 CLI 动词分别映射为七个 MCP tool request；因此服务端的默认值、URI 格式、校验规则、资源投影、revision、响应语义与错误码只有一份实现。CLI 契约测试验证参数解析与 MCP request 的映射，而不是维护两套领域实现的一致性。`find --long` 与 `patchouli.find(detail=long)` 是同一详细投影；MCP `format=json` 与 CLI `--json` 是同一 JSON 回退格式。CLI 的 `put` 输入适配器如上表：它读取本地内容后发送内联 `content`，或读取 JSON batch 后发送版本字段与 `boxes`；`add` 是 MCP 接受本地路径的唯一显式例外（`{"path", "kind"}`，只接受宿主机本地路径、不接受 URL），其他工具既不接受也不暴露本地路径。所有工具的输出都绝不暴露宿主源路径、缓存路径或未脱敏异常。宿主统一执行 bind、CORS、token、工具开关与所有写入策略；本地 CLI 也不得绕过这些服务端规则。

共享响应外壳：CLI 的 JSON、MCP `format=json` 与默认 TOON 使用**同一**逻辑 schema；TOON 仅是该对象的确定性编码，不能省略、提升或重命名字段。干净成功的 JSON 例如：

```json
{
  "meta": { "library_revision": "lib:42", "outcome": "success", "summary": "Returned 0 matching entries." },
  "continuation": null,
  "entries": []
}
```

### 8.1 统一响应 schema（规范性）

以下 schema 是 CLI `--json`、MCP `format=json` 与默认 TOON 的唯一逻辑模型。每个工具响应严格由 `meta`、`continuation`、可选 `message` 与 `entries` 组成；object 不得出现未声明字段。`String` 是 Unicode string，`Uri` 是 canonical `patchouli://` string，`NonNegativeInt` 是非负 JSON integer，`PositiveInt` 是大于零的 JSON integer；它们在 TOON 中分别按 string 与 integer 规则编码。`message.error` 与 `message.warnings` 都是紧凑的终端诊断文本：错误固定为 `NAME [code N]: detail`，其中 `NAME` 与非零 `N` 必须来自同一错误码表；仅内部错误可在方括号追加 `; ref <correlation-id>`。warning 固定为 `NAME: detail`。诊断 detail 必须由宿主白名单模板生成并脱敏，不得直接输出 exception、stack、路径、file URL、secret 或原始 content。

```text
Response<TMeta, TEntry> = {
  meta: TMeta & { library_revision: LibraryRevision, outcome: "success" | "error", summary: String },
  continuation: String | null,
  message?: {
    error: String | null,
    warnings: String[],
  },
  entries: TEntry[]
}
```

`LibraryRevision` 是 `"lib:<positive decimal integer>"`。`meta.outcome` 严格二分为 `success` / `error`，`meta.summary` 必须简短描述实际完成的操作或失败及补救方式。没有 `message` 只表示没有诊断，不能代替显式成功结果。任何一个请求项失败或因大小限制截断，整次调用均为 error；保留的成功 entries 或安全截断内容不构成 partial success。`message.error` 为稳定错误行；MCP 必须 `isError=true`，CLI 保留 stdout 内容并非零退出。warning 本身不改变 outcome。同步写入仍原子提交；允许分批提交、后台执行和业务部分完成的操作归 runs，由 send 控制，任务状态与本次调用结果独立。

**旧 envelope 清理**：实现必须删除 `McpEnvelope<T>.Revision` 及其序列化顶层 `revision` 字段，并将 CLI、MCP transport、契约测试和所有调用方迁移为读取 `meta.library_revision`。依照 ADR `0027`/`0028`，不得以旧字段替代或重新引入 `fetch --revision`、`resource_revision` 或其他资源级历史版本选择字段。

只有 `find` 可以在顶层 `continuation` 中返回 cursor；`fetch` 的继续读取信息只属于其单个 entry，`put`/`cite`/`send` 的顶层 continuation 必须为 null。

| Tool | `meta` 与 `entries` schema | 成功与逐项失败规则 |
|---|---|---|
| `find` | `meta` 为 `{ library_revision: LibraryRevision, domain_total: NonNegativeInt, filtered_total: NonNegativeInt, shown_total: NonNegativeInt }`；`entries` 为 `FindEntry[]` | 默认 `FindEntry` **严格只有** `{ "uri": Uri, "title": String, "type": "file" \| "directory" \| "view" }`；`"view"` 仅用于 plugin `views/{view-id}` 条目（`views/` 本身为 `directory`）。`detail=long` 使用按资源种类判别的精确投影：`ItemLongEntry = { uri, title, type: "file", item_status, primary_document_ocr_index_status, citable }`；`TextLongEntry = { uri, title, type: "file"\|"directory", item_uri, item_status, document_status, source_status, ocr_index_status, citable, image_uri? }`；`TranslationPageEntry = { uri, title, type: "file", translation_status, translated_box_count, total_box_count, image_uri? }`；`StyleLongEntry = { uri, title, type: "file", style_enabled }`。除 `item_status` 可为 `"unset"` 外，三个 `*_status` 均为对应实体的原始持久化值；没有关联 FileAsset 的 text 资源使用 `source_status: "unavailable"`。字段只在其适用 variant 中出现，严禁用 null 填充其他 variant，也不得重复 URI 已表达的 document/page/evidence locator。`meta.shown_total` 必须等于 entries 长度。 |
| `fetch` | `meta` 为 `{ library_revision: LibraryRevision }`；`entries` 为 `FetchResult[]` | 每个输入 URI 产生一个同序 `FetchResult`，不得因其他 URI 失败而丢失。见下方 discriminated variant。 |
| `put` | `meta` 为 `{ library_revision: LibraryRevision }`；成功时 `entries` 为单元素 `PutResult[]`，批次内容校验失败可保留 `committed: false` 与 `box_errors` 诊断；其他失败、取消或超限写入时为 `[]` | `PutResult = { uri: Uri, resource_type: "item_yaml" \| "item_bib" \| "csl_style" \| "text_page" \| "translation_page", committed: Boolean, content_bytes: NonNegativeInt, source_revision?: String, translation_version?: NonNegativeInt, modified_box_ids?: String[], box_errors?: { box_id: String, message: String, structure_diff?: { block_index: NonNegativeInt, expected: String, actual: String }[] }[] }`。`item_bib` 表示显式 legacy `.bib` 请求；失败详情由 `message.error` 表达。`content_bytes` 是本次提交 content 或完整 box XML 片段的实际 UTF-8 字节数。 |
| `cite` | `meta` 为 `{ library_revision: LibraryRevision, effective_style_uri: Uri, effective_locale: String, render_format: "text" \| "html", bibliography: String\|null }`；`entries` 为 `CitationResult[]` | 每个输入 REF 产生一个同序 result；可渲染 result 与不可解析/不可引用 result 可以共存。`bibliography` 仅在请求时为 String，否则为 null；其去重不影响 entries 长度与顺序。 |
| `send` | `meta` 为 `{ library_revision, action, state }`；成功 entries 为单元素，失败为空 | `SendResult = { state: "completed" | "started", result?: typed action result, run_uri?: Uri }`。仅后台受理返回 run_uri；见第 7、10 节。 |

上述 long entry 由固定宽表改为资源专属 variant 是协议 schema 变更：实现该条款时必须提升 MCP protocol revision，并在同一变更中更新 MCP tool schema、CLI help、DTO、TOON/JSON fixture 与所有调用方；不得保留输出旧 null 填充字段的兼容分支。

```text
FetchResult = CompleteFetch | TruncatedFetch | FailedFetch

CompleteFetch = {
  uri: Uri, resource_type: ResourceType,
  item_uri: Uri | null, content: String,
  complete: true, truncated: false,
  returned_bytes: NonNegativeInt, limit_bytes: PositiveInt,
  continuation: null, next_range: null, error: null
}

TruncatedFetch = {
  uri: Uri, resource_type: ResourceType,
  item_uri: Uri | null, content: String,
  complete: false, truncated: true,
  returned_bytes: NonNegativeInt, limit_bytes: PositiveInt,
  continuation: String | null, next_range: String | null,
  error: "RESPONSE_TRUNCATED [code 7]: detail"
}

FailedFetch = {
  uri: Uri, resource_type: null, item_uri: null,
  content: null, complete: false, truncated: false,
  returned_bytes: 0, limit_bytes: PositiveInt,
  continuation: null, next_range: null, error: "NAME [code N]: detail"
}

CitationResult = {
  ref: String, item_uri: Uri | null, citation: String | null, error: String | null
}
```

`ResourceType` 含 Action 描述投影及 `item_yaml`、legacy `item_bib`、`text_document`、`text_page`、`evidence`、`csl_style`、`library_yaml`、legacy `library_toon` 或 `run_status`。`patchouli://library.yml` fetch 返回 YAML 投影全文（受 `limit_bytes` 限制；外层 MCP envelope 仍是 TOON/JSON）。`CompleteFetch.returned_bytes` 必须等于 content 的 UTF-8 字节数且不超过 `limit_bytes`；`TruncatedFetch` 有相同字节约束，且 `continuation` 与 `next_range` 至少一个为非 null。任一 `TruncatedFetch` 使顶层 `message.error` 为 `RESPONSE_TRUNCATED [code 7]: …`，但仍保留完整 `entries`；通常 `FailedFetch.error` 不包含 `[code 7]`，唯一例外是 XML 内容不可安全分片（例如单个 box 超过响应上限），此时该 entry 可用 `FailedFetch` 携带 `RESPONSE_TRUNCATED [code 7]` 与所需大小，且不返回部分 XML。`CitationResult` 成功时 `item_uri`、`citation` 非 null 且 `error` 为 null，失败时前两者为 null 且 `error` 为终端错误行。任一 citation result 失败，或请求的 bibliography 渲染失败，整次调用均为 error 并设置 `message.error`，同时保留已渲染引用。错误码、schema 或类型新增/变更均为协议 revision 变更。历史文本只由 URI 的 `rev` 选择；独立 `fetch --revision` 不属于协议（ADR `0028`）。

`meta.library_revision` 是当前 Library 的宿主权威 revision，格式固定为 `lib:<十进制正整数>`；它持久化于该 Library，且每次成功、会改变协议可见资源或关系的 Library 写入后严格单调递增，即使桌面/headless 宿主交接也不得回退或复用。它不是默认 `find` entry 的资源 revision，也不是 `put` 的写前置条件。客户端保存的 fetch 内容只是该 revision 时的本地快照；v3 不推送或撤回其已交付内容。cursor 继续按实时语义读取，且其创建 revision 与当前 revision 不同时继续在 `message.warnings` 返回 `RESULT_SET_MAY_HAVE_CHANGED`。MCP 会话中宿主发现上一次已观察 revision 已落后于当前 revision 时，也必须在 `message.warnings` 追加 `LIBRARY_CHANGED_SINCE_LAST_RESPONSE`；无会话或断线客户端可通过 `meta.library_revision` 自行检测陈旧性并按需重新 fetch。

`patchouli://` 始终解析到处理请求的宿主当前 Library。当前 UI 尚不支持切换 Library，但宿主的生命周期内仍必须固定一个 `library_id`。cursor、versioned evidence URI（按当前 Library 校验 revision/box 归属）或未来显式 Library 上下文若与该 `library_id` 不匹配，解析器必须丢弃已经准备的内容，以 `NOT_FOUND` 返回，不得混入旧 Library 的 entries、partial entries 或 citation 结果。

`find` 的 warning 使用稳定名称：`RESULT_SET_MAY_HAVE_CHANGED`（实时分页可能漂移）、`WHITESPACE_QUERY_TREATED_AS_BROWSE`、`CURSOR_CONTEXT_RESTORED`、`ROOT_DISCOVERY_PAGINATED`、`FILE_URI_SINGLETON_SCOPE`、`WHERE_VALUE_CONTAINS_EQUALS` 与 `DUPLICATE_WHERE_KEY_LAST_WINS`。所有工具还可在 `message.warnings` 返回 `LIBRARY_CHANGED_SINCE_LAST_RESPONSE`。OCR request_id 重放通过 result.reused 标识；翻译 start 的 request_id 同样做进程内原子去重。每一项按 `NAME: detail` 输出，使 agent 可立即知道宿主如何解释或调整了请求；warning 是成功响应的一部分，不改变 exit/error code；没有 warning/error 时不返回 `message`。

Exit / error codes：

| Code | Name | 含义 |
|---|---|---|
| 0 | OK | 成功（含空 find） |
| 1 | INTERNAL | 未预期的宿主、数据库或内部 helper 异常；只返回稳定错误码及可选 correlation id，绝不泄露异常详情、堆栈、本地路径或 secret |
| 2 | INVALID_ARGUMENT | 非法或冲突参数（含未知 Action、错误目标、非法 args 或旧 send 字段） |
| 3 | NOT_FOUND | URI 不存在 |
| 4 | PERMISSION_DENIED | 资源权限或策略禁止当前操作（含用户工具开关关闭 `put`/`send` 后的写入/指令调用） |
| 5 | REVISION_CONFLICT | `put` 的 `source_revision` 或 `translation_version` 与当前页面版本不一致；未写入任何内容 |
| 6 | INVALID_CONTENT | YAML item、BibLaTeX legacy、CSL 或 page XML 校验失败 |
| 7 | RESPONSE_TRUNCATED | 响应超过安全大小上限，已返回显式 partial 内容 |
| 8 | UNAVAILABLE | Patchouli 服务不可用；CLI 诊断必须引导用户确认所选 Library 可打开、runtime host 正在运行，并检查 MCP bind、端口、防火墙与 token 设置，不得只透传 socket 异常或“连接被拒绝” |
| 9 | NOT_CITABLE | 资源存在，但无法解析为可渲染的引用目标 |
| 10 | DEADLINE_EXCEEDED | 宿主在请求 deadline 前未能完成；不返回 timeout 导致的 partial data |
| 11 | CANCELLED | 调用方取消且宿主在原子提交前停止了操作；不产生写入 |
| 12 | ITEM_IN_TRASH | 题录在回收站，拒绝 fetch/put |
| 13 | ITEM_MERGED | 题录已合并，拒绝 fetch/put；诊断说明重定向目标 |
| 14 | MISSING_PRECONDITION | canonical item put 缺少或无法精确解析 expected_updated_at；先 fetch 取得 extensions.patchouli.updated_at，未写入 |

内置 Agent/工作流错误码 14–17 随 0.3.13 的移除而消失；新 surface 不再定义或返回这些码。

推荐探索顺序：裸 `find` 发现 `/items`、`/texts`、`/translations`、`/csl-styles`、`/runs` 与 `/library.yml` → 先 fetch `patchouli://library.yml` 获取库身份、可选标签与集合目录 → 进入一个返回的 URI，以小 `limit`、query、`--where` 和 `continuation` 缩小范围 → 对 Item 以 `primary_document_ocr_index_status=indexed` 筛选可全文检索的主文档，对 text 以 `ocr_index_status=indexed` 筛选可全文检索文本 → 仅 `fetch` 已返回或契约明确提供的 URI → 按需以 `--long`/`detail=long` 检查状态、关系与引用能力 → 本地处理 → 仅对最终合法 `.yml`/`.xml`/`.csl` 执行 `put`；legacy `.bib` 仅用于显式兼容请求，并返回 obsoleted warning。全文搜索返回的 `?rev=&box=` page URI 可直接 `fetch` evidence 或作为 `cite.refs` 输入；其他资源引用前使用 `where citable=true`。发送领域消息前先 find 对应 runs 子域并 fetch control 端点的授权契约；OCR 或翻译受理后通过返回的 run_uri 查询。

**数据边界**：`runs/` 与 `send` 的所有响应都遵守 text-only 边界——不返回图像、本地路径、file URL、密钥或原始 secret；诊断 detail 由宿主白名单模板生成并脱敏。`fetch` 的 images/ 图像是图像输出的显式例外（MCP 原生 ImageContent，见第 9 节），`add` 是本地路径输入的显式例外（见第 8 节）；两者输出仍不暴露宿主源路径、缓存路径或未脱敏异常。`put` 与 `send` 可被用户工具开关关闭；`add` 另有独立的工具开关，关闭后对应工具返回 `PERMISSION_DENIED`。已有 `put` 授权不会自动扩展为 `add`；图像读取另受 `images × fetch` 域权限约束。

## 13 Agent 可用性与关系解析

- `citable=true` 必须与 `cite.refs` 实际接受的 URI 类型一致。Item、Document、Page 和 Evidence 可以是 citable；CSL style 仅可作为 `cite.style` 使用，绝不是 citable，因此 StyleLongEntry 不包含 `citable`。`runs/` 的 run status URI 是易失运行时投影，永远不是 citable。`writable` 与 `citable` 是两个独立维度。可引用资格由单一确定性规则计算；协议不返回 `citation_target`，宿主在 `cite` 内部解析到所属 Item。
- Document、Page 和 Evidence 的详细 `find`/`fetch` 结果应返回 `item_uri` 或等价的 `parent_uri`。这是关系元数据，不构成自动 link following。
- `cite` 对 text document/page 的解析只使用持久化的 `document_instances.item_id` 关系，不通过标题、文件名或全文搜索猜测 Item。Page URI 必须先验证 page 属于 URI 中声明的 text document。
- 如果多个 REF 解析到同一个 Item，bibliography 默认去重，但响应应保留每个 REF 的解析结果。
- `find` 带 query 时应搜索所声明的 `--in` scope。Item 至少支持题名/作者/identifier 等 metadata search，CSL style 至少支持 id/display name search；`item_status`、`document_status`、`source_status` 与 `style_enabled` 分别按其 Item、DocumentInstance、FileAsset 或 style 配置的权威记录读取，不能以派生索引/布局状态替代原始实体 status。`primary_document_ocr_index_status` 与 `ocr_index_status` 是共享 FSM 的独立能力：前者按 Item 的 primary DocumentInstance 关系解析，后者按 text document/page/evidence URI 所属 DocumentInstance 解析。Evidence 不是可浏览根资源；它只在 text 搜索中通过已含 `?rev=&box=` 的 page URI 表示，long 投影不得再次输出 `rev`/`box`、页码或 document ID。尚未支持的 scope/filter 必须返回明确的 `INVALID_ARGUMENT`，不得以成功的空数组代替“不支持”。
- `find` 在 `patchouli://texts/` 中带 query 时按 SearchUnit 命中逐项返回，不聚合为缺少 evidence 身份的 document 条目；每个默认 entry 的 `uri` 都必须内嵌该命中的 canonical `?rev=&box=`，因此 agent 仅凭 `uri`、`title`、`type` 就能继续 `fetch` 或 `cite`。
- `fetch <URI>...` 和 `cite <REF>...` 均采用逐项结果语义。单个资源的 `NOT_FOUND`、`NOT_CITABLE` 或 `RESPONSE_TRUNCATED` 不得丢弃同一请求中其他成功结果。
- `limit_bytes` 的默认值可以由服务配置，但必须有服务端硬上限；调用者请求超过硬上限时可以钳制并返回 warning，不得因此取消已可安全返回的 partial 内容。
- `general` 的 `@misc` cite fallback 与无默认 style 时的 deterministic style fallback 已同步记录到 ADR `0023`/`0024`；后续实现变更必须同时维护本契约、ADR 与运行时契约，避免三者分叉。
- `runs/` 是易失运行时资源，`send` 是类型化领域 Action 调用入口。运行时状态及 send 的任务受理/取消控制本身不推进 `meta.library_revision`，也不发出资源变更通知；OCR 后续正文采纳或翻译页面提交属于领域写入，必须按原事务规则推进 Library revision 并通知。运行进度、页状态与计数只存在于易失投影，不以 Library revision 表达（D11）。

## 14 超时与取消

宿主必须实施较宽松的服务端 deadline：`find`、`fetch`、`cite` 默认最多 60 秒，`put`（含完整内容校验）默认最多 120 秒，`send` 默认最多 30 秒（仅覆盖 Action 执行或任务受理，不覆盖已受理的后台任务）；部署可配置更严格的上限，但不得让客户端无限等待。deadline 到期返回 `DEADLINE_EXCEEDED`，不把因超时而中断的资源伪装为 `RESPONSE_TRUNCATED` partial 成功。

MCP cancellation、HTTP 断连和 CLI 中断必须传播到宿主的取消令牌。`find`、`fetch`、`cite` 取消后停止工作；`put` 在进入原子提交点之前被取消时返回 `CANCELLED` 且 Library 不变。提交点之后宿主必须完成该原子提交或回滚，绝不留下部分资源；已断连的调用方不得推断结果，必须重新 `fetch` 确认当前内容与 `meta.library_revision`。`send` 在任务受理前取消可停止处理；OCR 已受理后由宿主继续执行，HTTP 断连或 CLI 中断不取消任务。停止 OCR 必须显式 `send TARGET ocr.cancel`，worker 退出前状态可以仍为 running。取消不停止后台 headless 宿主。

## 回归义务（保留原验收编号）

旧 Agent send、会话事件与工作流启动条款已由第 7 节的 Action 契约和第 11 节的翻译 Action 契约替代；相应内置系统已在 0.3.13 移除（ADR `0047`）。根发现增加经授权过滤的 actions 目录，其余资源边界不变。


| 编号 | 标准 |
|---|---|
| V3-AC1 | 存在可运行的 A/B 评测基准与任务集，结果可重复；外部 UUID-chain 证据已完成 |
| V3-AC2 | ADR `0024` 形成 B 择优结论，含迁移策略 |
| V3-AC3 | B 迁移完成：生产默认 MCP 表面单一；shell/sidecar 已从 main 彻底移除（不再启动、不再打包、不保留实现），仅历史分支 `feature/mcp-ab-benchmark` 存有评测证据 |
| V3-AC4 | 若 B 胜出：CLI 是本地 MCP HTTP 客户端，五个 CLI 命令到五个 MCP tool request 的参数映射、共享 JSON 与错误码有契约测试；未预期宿主/数据库/helper 异常统一映射为 `INTERNAL`，不泄露内部详情；不存在第二套 CLI 领域实现 |
| V3-AC5 | 安全锚点测试仍通过；`put` 若启用则仅限规定 URI、完整内容校验与原子提交，不接受 partial/truncated 内容 |
| V3-AC6 | `general` 可在满足字段要求时通过显式 `@misc` fallback cite，否则返回 `NOT_CITABLE`；只读资源 put 返回 `PERMISSION_DENIED`，但 document/page/evidence cite 可解析到所属 Item |
| V3-AC7 | 超过 `limit_bytes` 的 fetch 返回安全边界内的 partial 内容、`complete=false`/`truncated=true`、continuation 或 next range，以及 `RESPONSE_TRUNCATED`；XML 仅返回完整 box 范围，绝不按字节截断；不得静默呈现为完整内容 |
| V3-AC8 | Document、Page、Evidence 的资源响应暴露所属 Item 关系；`citable` 与 cite 实际接受的 URI 类型一致；document/page cite 验证关系后成功解析 |
| V3-AC9 | 多 URI fetch 与多 REF cite 采用逐项结果语义；单项失败不丢弃同一请求中的成功结果，并对实际使用的 CSL style 返回 effective style |
| V3-AC10 | 裸 `find` 返回 `/items`、`/texts`、`/translations`、`/csl-styles`、`/runs` 五个既有 VFS 根 directory、存在已启用挂载时的 `/plugin` directory，以及 `/library.yml` 根 file 条目；不存在 `/collections` 等集合/标签根、旧 `AGENTS.md`、evidence 根、`/workflows` 和 shell 入口，均不可发现或访问 |
| V3-AC11 | 经 UI、CLI 或 MCP 成功写入的宿主写服务均发出资源变更通知；连接到该宿主的桌面书库列表、打开的题录编辑器和 CSL 样式视图无需重启即可显示最新数据 |
| V3-AC12 | 默认 `find` 的 TOON/JSON 条目严格只有 `uri`、`title`、`type`（`patchouli://translations/` 与其 document 目录例外，见 ADR `0034`：它们必须携带翻译进度/状态）；所有工具的 TOON/JSON 响应均严格使用 `meta`、`continuation`、可选 `message`、`entries` 外壳，每次响应显式返回 `meta.outcome` 与 `meta.summary`；无诊断时可省略 `message`。`meta` 三项计数反映各页读取时的当前 Library 状态、`shown_total` 与 entries 行数一致、continuation 可继续读取。实时 cursor 的跨页 entries 或计数可能漂移，必须在 `message.warnings` 有 `RESULT_SET_MAY_HAVE_CHANGED`，不承诺 `filtered_total` 跨页稳定 |
| V3-AC13 | `--long` / `detail=long` 才返回状态、能力与必要关系元数据（翻译目录条目例外，见 ADR `0034`）；默认和详细的 CLI/MCP/JSON 输出、schema、help 与示例均不存在 `citation_target`、`preview` 或裸 `status`。Long 投影按 Item、Text、Style 资源种类精确省略不适用字段，绝不重复 URI 已表达的 DocumentInstance、页码或 `rev`/`box`；Style 不包含 `citable`。`image_uri` 是例外：它命名另一个资源（该页修订的源图像），并锁定文本实际来源的 revision，不是定位符的重复 |
| V3-AC14 | `find` 对声明支持的 scope/query/`--literal`/filter 执行搜索或过滤，严格遵循 scope × flag 合法矩阵；不支持的组合返回 `INVALID_ARGUMENT`，不以成功空数组代替 |
| V3-AC15 | `patchouli-cli` 先连接同 Library 的本地 MCP HTTP 宿主；桌面未运行时自动启动后台 headless 宿主后执行五个资源命令。UI、CLI 与 agent MCP 都经同一宿主服务；CLI 不直连 SQLite。每个 Library 同时只有一个宿主，桌面启动时接管并终止该 Library 的 headless 宿主；headless 的 `0.0.0.0` 监听同样要求 token |
| V3-AC16 | MCP `format=json` 与 CLI `--json` 为批量机器处理返回等价 JSON；无需解析 TOON，且三种编码均使用相同的 `meta`、`continuation`、可选 `message`、`entries` schema。格式切换不改变默认/详细投影、字段、分页、warning 或 error 语义 |
| V3-AC17 | `patchouli://texts/{document-instance-id}/page-{page-index}.xml` 和 `pages:` range 均以一基、稳定的物理 PDF 页码寻址；带 `?rev=&box=` 的 fetch/cite 必须校验 `tree_revision_id`/`box_id` 与所声明 document/page 的归属，不归属时返回 `NOT_FOUND` |
| V3-AC18 | cursor 不持有服务端快照、结果集句柄、TTL 或 agent 命名空间，并绑定原 scope/query/filter/order；消费或发出 continuation 的响应在 `message.warnings` 包含 `RESULT_SET_MAY_HAVE_CHANGED` |
| V3-AC19 | `find QUERY --in patchouli://texts/` 的每个全文命中在默认 `uri` 中内嵌 canonical `?rev=&box=` page URI，不依赖 `--long` 或独立 evidence 字段；该 URI 可直接 fetch evidence，并可作为 `cite.refs` 输入 |
| V3-AC20 | CLI/MCP 的 TOON 输出仅使用 `Corvus.Toon.SystemTextJson` 产生，符合 TOON v3.0；契约 fixture 验证 UTF-8/LF、literal TAB、`KeyFolding=Off`、tabular `[N]` 计数、`text/toon`、TOON v3 词法引用/escape、number/boolean/null 的严格类型与 JSON↔TOON round-trip。不得存在自定义 TOON encoder/parser 或字符串后处理 |
| V3-AC21 | `--regex` 不出现在 CLI help、MCP schema 或协议示例；传入时返回 `INVALID_ARGUMENT`，服务端不执行正则搜索，agent 可在 find/fetch 的返回内容上自行匹配 |
| V3-AC22 | MCP `patchouli.put` schema 接受内联 `uri`，以及互斥的 whole-resource `content` 或 1–100 个 `{box_id, content}` 对象组成的 `boxes`，并可携带 `source_revision`/`translation_version`；不含 `from`、`stdin`、`path`、streaming、multipart 或 file reference。CLI `--from`/`--stdin` 与 `--boxes-from`/`--boxes-stdin` 读取后均进入同一写服务，拥有相同的大小检查、校验、原子提交和响应。Source XML `content` is rejected; source edits must use `boxes`. MCP 超过 `max_mcp_request_bytes`（默认 1 MiB、硬上限 4 MiB）的请求在工具调用前返回 HTTP 413，且不写入 |
| V3-AC23 | find 的边界输入按契约归一化并带稳定 warning：whitespace QUERY 等同 browse；root `--limit`/`--cursor` 可分页；file URI 是单资源 scope；cursor 冲突时恢复其绑定上下文；where 在第一个 `=` 分割且重复 key 最后一项覆盖。无效 cursor 或矩阵外组合仍返回 `INVALID_ARGUMENT` |
| V3-AC24 | `meta.library_revision` 是持久化、严格单调的 `lib:<十进制正整数>` Library revision；每次成功的协议可见 Library 写入及桌面/headless 交接均不重置它。已 fetch 内容仅为客户端快照；cursor 或 MCP 会话观察到 Library 变化时继续执行并在 `message.warnings` 给出相应 warning，不提供服务端推送式内容撤回 |
| V3-AC25 | `patchouli://` 只解析到宿主固定的当前 `library_id`；含有不匹配 Library 绑定的 cursor、versioned evidence URI 或显式上下文必须丢弃已准备 entries 并以 `NOT_FOUND` 失败，不得返回跨库内容。当前 UI 不能切库不构成省略该校验的理由 |
| V3-AC26 | `runs/` 是 VFS 首个易失运行时资源：不进任何快照、不可 `put`、不属 canonical 资源，不推进 `meta.library_revision`、不发资源变更通知；根下只有 `ocr/`、`translation/` 与 `metadata/` 三个独立子树，各自投影 status，不强行统一为一个通用 run 模型；`runs/agent/` 与 `workflows/` 已随内置 Agent 移除 |
| V3-AC29 | 元数据端点 `runs/metadata/control` 提供 lookup/apply/enrich/enrich_batch/cancel/retry：lookup 返回只读候选 proposal 且零写入；apply 由 Core 校验结构与乐观版本后原子提交；enrich 为 Core 组合的 lookup+apply；enrich_batch 后台受理并投影 `runs/metadata/{task-id}/status` 逐项结果，取消保留已提交项；request_id 原子去重与冲突语义与其他端点一致；权限需 runs/metadata 子域 send 显式授权，默认关闭 |
| V3-AC30 | Plugin 只暴露静态声明的 find/fetch/send，以及声明 `[[ui.views]]` 时宿主合成的 `views/` 列表与 view 描述符；读取自描述、端点说明与 view 描述符不启动进程，运行时 URI、输入与结果不能越出声明。商店在线/缓存索引均需 minisign 验签，包需匹配平台、大小与 SHA-256，握手成功后才切换注册；安装与回滚不撤销书库数据，也不把进程隔离或 WebView 描述为沙箱 |
| V3-AC27 | 翻译端点 start 针对 Document 启动、cancel 针对 `runs/translation/{run-id}/status` 取消，均返回通用 send envelope；状态投影给出 `state`、页计数与逐页 `{page_index, state, committed_box_count, error_code?, error_message?}`；启动立即返回 `running`，取消保留已提交页，运行只存在于宿主内存且不构成持久任务账本 |
| V3-AC28 | `runs/` 与 `send` 均不返回图像、本地路径或密钥；用户工具开关关闭 `put`/`send` 后 MCP 回到只读，`put`/`send` 返回 `PERMISSION_DENIED` 而 `find`/`fetch`/`cite` 不受影响（D1）。`fetch` 的 images/ 图像是图像输出的显式例外、`add` 是本地路径输入的显式例外（见第 8、9 节），两者输出仍不暴露宿主路径；`add` 有独立工具开关，已有 `put` 授权不自动扩展；图像读取另受 `images × fetch` 域权限约束 |

## Historical Agent/workflow resources (removed in 0.3.13)

The built-in Agent, chat, FSI and workflow system — including the `runs/agent/` and
`workflows/` resource trees, session event streams and the legacy `send` instruction DTOs —
was removed in **0.3.13** (ADR `0047`). There is no compatibility dispatcher, launch path or
data export surface for them, and the old workflow/session error codes are no longer defined
or emitted. Old snapshot payloads (agent sessions and workflow definitions) are still
tolerated on import and ignored rather than failing the Library. This section is kept only as
a migration note; the current runtime roots are `runs/ocr/` and `runs/translation/` (section
11).


## Canonical box types and image formulas

Box XML no longer has a `base_type` attribute. `sub_type` has type-scoped semantics:
`code` supports `code` / `algorithm`, lists support `text` / `ref_text`, and image/chart
subtypes describe their visual category. Other box types have no subtype. Algorithm
payloads use `format="markdown"`; literal code uses `format="code"`.

An equation always has `payload format="latex"`, which may be empty when its source
has an image. Its immutable `image kind="page-region"` sibling identifies `page_id`
and normalized `x`, `y`, `width`, `height` in the application's page coordinate system.
This is a region descriptor, not an image file endpoint or inline binary data. It
must be preserved exactly in a source/translation box replacement. Native readers
render that region from their existing page bitmap. Typed `annotation` siblings carry
caption/footnote Markdown and are also preserved exactly during payload writes.
No image paths or OCR producer identity are exposed or added to canonical storage.

## Explicit call receipts

This receipt schema supersedes the former Unix silence convention. Every tool shares
`meta.outcome: success|error` and a nonempty `meta.summary` in TOON and JSON. No third
partial outcome exists. Diagnostic-free responses may still omit `message`; explicit
success lives in meta. Any failed requested read/citation or size-truncated response is
an error with usable content, never partial success. Explicit range reads and find pages
may succeed when their requested scope was fully returned. XML size fallback returns
whole boxes, `truncated: true`, an error, and a next range when possible.

Receipts describe completed facts: add reports committed/reused resources and their URIs;
put reports the saved resource and box count when known; find reports the effective scope,
counts and continuation; fetch reports completed reads (including a returned image for images/ URIs); cite reports rendered references
and requested bibliography. Send distinguishes accepted
or replayed background work, read-only lookup, committed metadata, and processed cancellation.
A cancellation receipt never promises worker termination; poll the task state. Reading a
failed or partially completed run may itself succeed. Add and synchronous metadata writes
report the post-operation Library revision. Summaries never expose local paths or secrets.

## Page-write diagnostics revision: page-write-diff-v1 (2026-11-05)

Canonical translation box batches and full XML writes retain every rejected box's
Markdown structure mismatches in `box_errors[].structure_diff` as
`{ block_index, expected, actual }`. `block_index` is zero-based within that box's
rendered Markdown; `end of markdown` represents an added or missing block. A failed
batch writes nothing. JSON and TOON carry the same diagnostics; this revision does
not change the negotiated MCP transport protocolVersion.

Before rejecting paragraph-to-list mismatches, the host may escape the candidate's
accidental line-leading `*`, `+`, `-`, `N.` or `N)` list punctuation. It preserves
text, whitespace and inline markup and accepts the normalized payload only after
the complete original structure validates. Actual source lists are not flattened;
code, headings, tables and remaining mismatches keep their ordinary validation.
Failed normalization returns the original candidate's diff and writes nothing.

MinerU v3's empty continuation followers are automatically skipped during translation
writes, including when a client submits a candidate for them. Their original payload,
box identity and continuation metadata remain intact. They are excluded from translation
totals and stale/missing-box lists in page fetches, compiled reads and directory progress.
Nonempty continuations retain ordinary validation. This compatibility policy does not
require rebuilding historical source text and will disappear with the legacy data.

## Collection and tag catalogs

Edit `patchouli://library.yml` to manage categories. Fetch it first; retain `library_id`,
`display_name`, and the IDs of existing collections. Add `{name: ...}` without an ID to
create a collection; remove an entry to dissolve it. Read the updated library.yml for
generated collection IDs. Malformed collection IDs and UUIDs absent from the current
Library are ignored and treated as omitted IDs; new collections always receive host-generated
IDs. Duplicate existing IDs remain invalid. Item membership still rejects unknown collection
IDs. `tags` keeps the existing `{tag, item_count}` projection;
new tags need only `{tag: ...}`. item_count is derived and is never written. Declared tags
persist even without members and are included in snapshots. Existing item tags remain
discoverable, including inactive-only names with an active item_count of zero.

Omitted categories are preserved; [] clears the visible category. Hidden categories are
preserved even if supplied. A single transaction validates names, identities and unique
collection IDs, replaces the catalog, removes dissolved collection relationships and
deleted tag relationships (including trash/merged Items), and publishes one LibraryRevision.
Items, documents and source files are never deleted. Errors roll the whole replacement back.

Edit native item YAML `extensions.patchouli.tags` (strings) and `.collections` (collection
UUID strings) to replace that item's membership. [] clears membership; an omitted field
preserves it. Unknown categories are rejected before committing metadata or relationships.
Native and legacy MCP item writes cannot create unknown tags. Desktop/import tag creation
retains its existing behavior. The legacy collections_json mirror is never authoritative.
Library put receipts report category/relationship counts; item put receipts report the
saved Item and supplied collection-membership count. Both use explicit success/error outcomes.

## Plugin view descriptor revision: plugin-views-v1 (2026-11-07)

`patchouli-plugin.toml` may declare `[[ui.views]]` entries (`id`, `title`, `placement`,
`source`), making `views` a host-reserved mount path alongside `plugin.yml`, `README.md`
and `files`. `patchouli://plugin/{plugin-id}/views/{view-id}` is a host-synthesized view
resource: `find` lists `views/` as `directory` and `views/{view-id}` as `view`, `plugin.yml`
carries the declared views array, and `fetch` on a view URI returns the JSON
descriptor `{uri, plugin_id, view_id, title, placement, source_uri}` — never starting
the plugin process. `view` joins the device `allowed_verbs` and community
`requested_verbs` sets and the manifest `DeclaredVerbs` when views exist;
`plugin`/`plugin/{plugin-id}` domains accept `view`, while `put`/`add`/`cite` remain
rejected on plugin addresses. Library page images are read through `fetch` on
`patchouli://images/` (see §9); a plugin view URI returns the descriptor as a text-only
envelope with no image block, and the images/ domain never applies to plugin paths. Desktop containers
(retained `tab` workspace tab, non-modal `window` popup, `pdf-sidebar` sidebar tab) and
the host→view theme/page context injection contract are specified in ADR `0056`. Plugin
`put`/`add`/`cite`, URI resolve, plugin library grants and background
actions remain undelivered.
