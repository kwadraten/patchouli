# Literature Library

Patchouli is a personal literature manager that treats user-owned source files as evidence-bearing documents. The domain language centers on stable bibliographic identity, relocatable files, immutable page-local Document Box Trees, searchable units, and text-only evidence references.

The **AI 集成 → 模型连接** settings hold shared provider connections and the global default model.
**文献加工 → 文献翻译** selects a complete FSX translation engine; its extension configuration
declares language, batching, limits and engine-specific options through static typed bindings.
An absent or blank translation engine selection defaults to Microsoft Edge
(`translation.microsoft-free`); explicitly saved engines, including LLM, remain unchanged.
The LLM capability resolves an empty selection through the translation default and then the
global default. A run freezes its engine generation, resolved configuration and capabilities.
Translation uses complete responses without streaming or provisional content previews.
Runs do not use an Agent or chat session. The in-progress target compiles trusted FSX extensions
to cached DLLs and executes them in a per-generation collectible host `AssemblyLoadContext`; this
is not yet an acceptance claim. The host retains authorization, HTTP resources and credential
resolution. See [ADR 0053](adr/0053-trusted-compiled-fsx-extensions.md) and
[extension contracts](protocols/extension-contracts.md).
OCR has its own provider, model and reasoning selection.

The selectable provider list is owned entirely by the pinned ModelsDev snapshot catalog; retired host-only provider ids stay resolvable through a non-selectable fallback map. Persisted provider rows are never pruned — only the UI hides legacy default-only rows that have no credential, so unkeyed old connections keep their data until the user removes them. Connection readiness requires credentials, a resolved endpoint and an implemented protocol (openai-chat, anthropic-messages, gemini), never a provider-row model. Provider cards use masked password inputs to load saved API keys from `ICredentialStore`. A saved baseline distinguishes loading from replacement edits, so reopening does not rewrite credentials and in-flight saves preserve newer input. Secret values stay out of the `Llm` configuration, translation run state and diagnostics. Provider authentication and subscription-model selectors use guarded selection properties; null selections during control creation, detachment or list refresh cannot overwrite stored configuration. Async headless UI tests must explicitly use `Dispatch<T>(Func<Task<T>>, ...)` (or unwrap the returned nested task) so assertions after awaited operations actually execute.

## Standing Product Boundaries

The delivered desktop baseline includes type-aware bibliographic editing and CSL rendering,
one-level collections, trash/restore/merge/purge, metadata and full-text search, PDF/Box editing,
OCR queues, explicit snapshot branch import and desktop single-instance activation.
CSL general is not silently mapped to document, and rendering failure is not empty success.
Page/document history uses working revisions and in-place commit; restoring history creates
a new commit. Bibliographic records and CSL styles do not share document-version history.
Product progress is maintained through [GitHub Issues](issue-tracker.md).

These boundaries are not backlog items. They are durable constraints that future issues should inherit unless an ADR explicitly replaces them.

**Storage and sync**:
The active runtime SQLite database stays outside sync roots. Sync publishes validated snapshot artifacts rather than syncing WAL/SHM files. Published snapshots use manifests plus SQLite shards; runtime caches, render images, and active working files are not snapshot payloads.

**User-owned source files**:
Original PDFs/images remain in user-managed folders. Patchouli stores FileAsset identity, fingerprints, known locations, pages, OCR/layout/search artifacts, and evidence metadata. A missing or moved source file does not delete Item metadata, OCR history, SearchUnits, or versioned evidence URIs. Ordinary permanent Item purge preserves original source files; the explicit 永久删除（含本地文件） action physically deletes verified available, unshared local locations after purge, including cloud-placeholder files rather than merely releasing their local space. Shared or snapshot-referenced files remain, and physical deletion failures are reported honestly.

**Cache boundary**:
Page renders, thumbnails, OCR intermediate images, and overlays are local rebuildable caches. `page_renders` is a local cache namespace only. MCP never returns cached images or image paths. The on-disk page-render cache is bounded by a device-local LRU budget (default 512 MiB) and PNG quality setting (default 100); Settings → 数据 → 本机存储 exposes its usage, budget, quality and confirmed clearing. Cache and OCR-work maintenance never follows reparse points.

**Desktop storage and PDF rendering**:
Mutable application state uses platform application-data locations rather than an application bundle or sync root. FileSearchRoot paths and authorization payloads are device-local. PDFiumCore is the sole native page-rendering backend; its version is part of the renderer basis so page-render caches can be invalidated safely.

**OCR adoption**:
OCR output and manual edits produce a working revision. Only the committed current DocumentTreeRevision of each physical page feeds default search, evidence resolution, and MCP reads. Failed or cancelled OCR working revisions are deleted; only `OcrRun.status=failed` remains as audit. Cancelling page OCR inside a manual edit preserves that edit session and its draft. Saving or discarding ends the edit only after the database operation succeeds; closing a PDF tab and switching libraries await the corresponding draft cleanup using its original Host services. Whole-UI shutdown stops page OCR without bulk-deleting manual drafts, and hiding to tray keeps sessions alive. The next Desktop or Headless Host, after acquiring exclusive database ownership and applying migrations, transactionally removes only non-current `working` revisions with an `edit_session_id` and their boxes before serving requests. Recovery failures abort startup; committed history and ordinary OCR working revisions remain intact.

**Online multimodal OCR**:
The online recognizer has two modes in the multimodal OCR settings. Local layout detection is the default, using either the official PP-DocLayoutV3 ONNX export or the DocStructBench DocLayout-YOLO ONNX export. Weights are not bundled. The Local Files settings page provides the same confirmed download, progress, directory opening and clearing workflow as other local OCR models. Downloads use pinned upstream revisions with size and SHA256 verification, and install atomically into fixed directories below the application models root. The OCR settings page only selects mode and model. Missing weights produce an actionable configuration error rather than silently switching to direct recognition. The local detector supplies region geometry; the multimodal model orders the numbered regions and recognizes each crop. Reading order must be a complete permutation of detected region IDs; one invalid reply gets one correction attempt. Region recognition asks only for JSON text, never redundant coordinates or confidence; its text is anchored to the already known box. Region requests run with bounded concurrency (default 4, range 1–16) and results retain the LLM reading order even when calls finish out of order. Multimodal OCR has its own reasoning-effort setting (provider default, none, low, medium, high, max), defaulting to none; it applies to both ordering and recognition and leaves translation requests unchanged. Reasoning effort is one shared setting sent through the FSharp.ModelsDev transport, which maps it onto each protocol's fields (including provider/model-specific budget handling); the UI exposes no extra provider-specific toggle. Any explicit region crop, including an already bounded logical-page target, skips local detection and reading-order calls and uses direct recognition. Region preset readiness checks only the online recognizer, so missing layout weights never block user-drawn regions. Direct mode bypasses local detection and uses the model's own boxes and text. Both modes use the shared document-tree import/commit pipeline and do not invoke MinerU for layout.

**OCR interchange schema**:

The document model is provider-neutral: only canonical box types and meaningful type-scoped subtypes are stored. There is no `base_type` or newly persisted OCR producer metadata. Unknown import types block adoption instead of silently becoming text. The shared Middle JSON 2.0 import adapter accepts `docvortex.middle`; legacy content-list adapters normalize aliases into the same leaf model. `code/algorithm` uses a Markdown algorithm payload (including inline math), while ordinary code retains literal code and its language. Visual annotations are typed payload data, not extra geometry inferred from parent regions.

Equations carry LaTeX and/or `HasImage`, which denotes the box's existing page region. Empty LaTeX is valid only with an image. Sidebar and whole-book reading crop the existing page bitmap. Agent XML includes an immutable `<image kind="page-region" page_id="…" x="…" y="…" width="…" height="…"/>` descriptor alongside the LaTeX payload; annotations are immutable siblings. XML carries no binary pixels, local paths or producer information. Migration 048 removes the old fallback column and normalizes historical type/payload representations while retaining revision IDs, box IDs, geometry and sibling links. Missing historical LaTeX cannot be reconstructed; reimport is needed. See ADR 0045.

OCR text and list Markdown may contain literal HTML-looking placeholders such as `<option>` in research prompts. The shared document-tree importer escapes forbidden raw HTML tags in these payloads before validation, preserving code spans, code blocks and typed code/LaTeX. Markdown validation distinguishes actual HTML nodes from escaped literals and code; raw complex-table HTML retains its validation boundary. Native preview and reading models decode Markdown entity nodes once into plain text, so escaped placeholders display as `<option>` without a WebView or a second HTML interpretation.
MinerU v4's shared Middle JSON 2.0 model defines OCR content semantics; other engines normalize to the same model. Its JSON is an import representation rather than the database schema. The shared mapper produces a short-lived `OcrDocumentTreeCandidate`; the importer validates and creates working page-local `DocumentTreeRevision`/`DocumentBox` records. Provider JSON, table-cell records, reading-order integers, and Markdown ASTs are not canonical storage. Valid HTML table content can use the explicit HTML/version-1 payload with no parallel editable Markdown. Legacy `[Table]` diagnostic payloads remain readable; unsupported new HTML is retained in the candidate with a blocking diagnostic rather than flattened into GFM. Historical reads do not migrate stored rows. Verified OCR mode and style boundaries are in [OCR normalization](protocols/ocr-normalization.md); the table decision is ADR 0050. A physical page on which the engine succeeded but returned no text is likewise not a failure: the importer creates a `DocumentBoxType.LogicalPage` placeholder (payload `Blank page (OCR returned no content).`, diagnostic `blank_page_placeholder`), the page result counts as `Succeeded`, and the run can complete and commit normally.

**PDF import fault tolerance**:
A PDF import is atomic: FileAsset registration, Item creation, DocumentInstance attachment, every `pages` row, and the placeholder page revisions are built in memory and committed together under one write lease in a single transaction (pages inserted with batched multi-row `INSERT ... VALUES`), so a failed import leaves no partial rows. A physical page whose import-time page-info extraction (width/height/rotation) fails is likewise not a failure: the page still receives its `pages` row so page order stays complete, and a committed `DocumentBoxType.LogicalPage` placeholder (payload `Import failed for this page: <reason>`, diagnostic `import_page_placeholder`) records the failure on the page itself — the same product principle as `blank_page_placeholder`. Only when `failedPages / pageCount` exceeds `MaxFailedPageRatio` does the whole import fail and write nothing; at or below the threshold the book imports normally. The threshold defaults to 0.2 with range [0, 0.9], stored as `ImportAppSettings.MaxFailedPageRatio` in the settings JSON `"Import"` section and edited as a percentage in the settings 导入 section. Startup maintenance additionally runs `ImportResidueGcService` to remove pre-atomic half-imported residue (zero-page DocumentInstances, orphaned Item/FileAsset pairs) under a conservative all-rows-older-than-one-hour rule, delegating remaining unreferenced FileAssets to `FileAssetGcService`.

**Search and evidence**:
SearchUnits are persisted derived text units generated one per non-suppressed leaf DocumentBox in sibling-pointer order. SearchUnit metadata is synced; the local FTS index is a rebuildable local cache. Evidence identity is part of the versioned URI `patchouli://texts/{document-instance-id}/page-{page-index}.xml?rev={tree_revision_id}&box={box_id}`; a URI with `rev` reads that immutable revision, and a URI without `rev` reads HEAD. Legacy `.md` evidence addresses remain readable during migration and resolve to canonical `.xml` response URIs with an `[obsoleted]` warning.

**MCP surface**:
The virtual Library filesystem is resolved on demand through bounded runtime-host domain RPCs. One desktop or headless .NET host is the only authority for a Library database, cursors, revisions, projections and writes. The desktop host includes the UI and local MCP HTTP endpoint; `patchouli-cli` is a thin local client of that endpoint and auto-starts the same binary headlessly when no host exists. There is never a direct-SQL CLI path or second domain implementation. Directory paging, traversal and batch limits, command/output limits, and bounded rebuildable compiled-page caches constrain reads.
MCP is a first-class human-machine collaboration interface, not a read-only inspection surface (ADR `0036`, as retained by ADR `0047`, amending `0010`). The production surface is the structured `patchouli.find`, `patchouli.fetch`, `patchouli.add`, `patchouli.put`, `patchouli.cite`, and `patchouli.send` contract from ADR `0024` (as extended by ADR `0034`, ADR `0036`, ADR `0044`, ADR `0045`, ADR `0046` and ADR `0057`, with the resource tree narrowed by ADR `0047`). **Capability boundaries are user-controlled**: the tool/write policy lets the user switch `put` and `send` off, returning MCP to read-only, and `add` has its own independent switch; **data boundaries are developer invariants** that no setting relaxes—MCP never edits bbox, triggers OCR, rebuilds indexes, reveals file URLs, or leaks provider secrets/configuration. Two explicit exceptions exist: `add` accepts a host-local file path as its input (never a URL) (ADR `0045`), and `fetch` returns the source image from `patchouli://images/` as a native MCP image block (ADR `0057`); neither exposes host source paths, cache paths, or geometry beyond the image crop range. Enabled plugin mounts add `patchouli://plugin/{id}/` resources: statically declared find/fetch/send plus, when `[[ui.views]]` is declared, host-synthesized `views/` entries whose `fetch` returns a JSON descriptor instead of an image (ADR `0056`); plugin `put`/`add`/`cite` remain rejected. Native item and Library resources use YAML; source and translation pages use box XML. Canonical page `put` operations atomically replace payloads by box ID and use `source_revision`, plus `translation_version` for translations, as optimistic concurrency checks. Source edits create committed page-tree history and a document commit; active UI drafts block them. CSL style writes remain atomic whole-resource replacements. The tool/write policy still gates every write. The Bashkit virtual shell implementation has been removed from `main`; it exists only on the `feature/mcp-ab-benchmark` branch as historical benchmark evidence and is not the production MCP path. Unrelated metadata mutation remains out of scope.

MCP capability settings use a VFS domain × verb matrix (ADR [0038](adr/0038-chat-fsi-repl-and-vfs-permission-matrix.md), whose chat/FSI part is removed by ADR `0047`); every shared command checks its requested domain, including restored cursor scopes. Native task messages use runs/ocr/control and runs/translation/control with flat endpoint/action/target/args and optional outer request_id fields. Send requires the tool switch and explicit runs subdomain send grants, covering all legal messages in that domain. The collapsible runs parent is a three-state selection aggregate, not an inherited grant; new children default off. The direct translation Actions and `runs/translation/` status projection are described in [ADR 0046](adr/0046-direct-batched-translation-pipeline.md).

MCP settings are excluded from the settings page's automatic-save pipeline. Leaving the MCP subpage, changing workspace tabs, closing settings, or exiting with pending MCP changes requires an explicit choice to discard or save and restart the listener. Dismissing the dialog, invalid settings, or a failed restart keeps the user on the current page. Discard restores the running listener's configuration when a previous save has not yet been applied. Reload detection compares configuration values rather than persistence revision numbers.


**Snapshot branches**:
Snapshot divergence creates a Snapshot Branch. Branches are inspected and imported explicitly; v1 does not perform automatic object-level merge or silent last-writer-wins conflict resolution.

**Provider credentials**:
ProviderCredential values are user-owned secrets for OCR/HTR providers. They may be present in trusted-user-device sync only through the mutable sensitive credential path, never in immutable historical content shards, never in MCP, and never in logs.

**Desktop settings**:
The settings sidebar has nine groups: 显示, 行为, 书库, 数据, 文献加工, AI 集成, 搜索, 引用, and 同步. 显示 owns 主题与阅读. 行为 contains 启动 (remember the last database), 链接与系统 (patchouli:// registration, foreground-window activation, CLI PATH registration and the device-local network proxy), and 更新. 书库 owns library paths, exclusion rules and file search roots. 数据 contains 导入 (failure threshold and file handling) and 本机存储 (managed model/extension/plugin files plus the bounded page-render cache); the export tab appears only when #49 delivers it. 文献加工 contains OCR 预设, OCR 组件 (layout models, OCR engines and text-layer providers as three cards in one tab), 翻译 and 元数据来源. AI 集成 contains 模型连接, Agent, MCP 服务 and 访问权限; the MCP service and permission tabs share one draft owner and keep the explicit save-and-restart flow. 搜索 contains 搜索重写, 页面感知 and 链接解析. 引用 contains 本地化, 已安装样式, 在线样式 and Cite As You Write. 同步 is one page. Stable section ids route menu shortcuts and callers independently of icons. A flat section registry owns loading, dirty state, save, and discard so navigation grouping never hides a draft from auto-save. Agent 集成 lists the compiled catalog's detection status, the default agent, per-agent custom paths and the OpenCode install action; the terminal itself lives in the Agent workspace tab.

Incomplete provider connections persist with an explicit `IsAdded` flag; API keys remain in the credential store. Invalid library exclusion patterns, OCR engine choices, search rules, and incomplete sync bindings are saved as typed device-local drafts beside the user settings file (`.drafts.json`), with visible completion errors. They do not replace executable configuration until valid. Auto-save isolates failures per section and drains newer edits without falsely clearing their dirty state. Permission cells are disabled for unsupported resource verbs. Opening the Agent workspace tab and pressing start re-runs detection and probes the executable before launching it in the embedded terminal.

Settings writes preserve their ownership boundaries: ordinary preferences use `AppSettingsStore` field-level saves; device-root bindings and snapshot checkpoints update only their target entry under the shared settings-file write gate. Sync form edits use the explicit target-binding path, while unrelated saves preserve the latest persisted bindings and checkpoints. The full settings writer is internal fixture initialization only. Successful commits notify the Host of changed LLM, metadata-lookup, and file-scanning preferences; credentials and Library-synced metadata retain their own update paths. Other startup settings keep their existing application timing, and MCP listener changes retain their explicit restart flow.

Settings navigation accepts only the registered section ids, including `startup`, `system_integration`, `ocr_components`, `translation`, `permissions` and `search_links`. Removed ids have no aliases or redirects; unknown ids fail. The toolbar's Settings mode is available only on the settings workspace, searches without query rewrite, and navigates to a briefly highlighted card rather than a results tab. Enabled `patchouli://` parsing retains priority.

**Chapter navigation editing**:
PDF chapter controls live inside the chapters sidebar and work independently of OCR text
edit mode. The page Box Tree is the only sidebar in OCR edit mode; chapter switching is disabled until leaving that mode. Users can add, rename, retarget, reorder and nest chapters, or explicitly scan
committed OCR/manual Markdown headings into an editable preview. Scans do not run OCR.
Applying a preview appends by default or explicitly replaces chapters; it preserves printed
pagination rules and labels. Physical pages remain the fallback for stale logical targets.
Map tokens and scanned page revision expectations reject concurrent changes. See the
chapter-map ADR `0045` for ownership and consistency rules.

## Language

**接续 (`continues_prev`)**:
“接续”是 `continues_prev` 的标准中文译名，后续代码注释、产品文案和文档统一使用该术语；“续接”等旧称仅在历史材料或兼容说明中保留。接续表示阅读顺序中的后框延续前框内容，允许跨栏或跨页；每个物理框分别保存自己的文字和几何信息，前后框通过显式关系关联，不能以搬空后框或后框为空来表达或推断标准接续关系。所有 OCR 引擎的新结果均应采用 MinerU v4 的这一语义；完整段落由消费或渲染环节按关系组合。旧版 MinerU（v3 及更早）“首框保存合并文字、后框为空”的方式仅作为明确标记弃用的兼容导入路径保留：其推断入口以编译器 `[Obsolete]` 属性标记，标准路径不得引用。PDF 工作台支持建立、纠正和解除接续关系（`IDocumentTreeEditor.SetContinuationAsync`）；旧数据库的空框接续数据已由迁移 054 分类：本框无自有文字的接续显式标记 `continuation_state = 'legacy_unrecovered'`，全文保留在源框，等待人工在工作台重新分配文字，不得按字符数或几何比例猜拆。页面 XML 以 `continues_from`（源框稳定 ID）、`continues_from_page`（跨页定位）与 `continuation_state` 三个只读属性表达接续，put 往返必须原样保留。实现与剩余验收范围跟踪 [#29](https://github.com/kwadraten/patchouli/issues/29)，MCP XML 展示见 [#28](https://github.com/kwadraten/patchouli/issues/28) 与 `.agents/protocols/mcp-protocol.md`。

消费边界：页内 Markdown 组合保留每个物理框的来源映射，结构不兼容时保留原片段并给出 `continuation_structure_preserved` 诊断，不猜拆或压平复杂表格。整书阅读仅组合已加载的正文链，保留分段页码和框定位；原译对比保持物理行对齐。原文导出可组合跨页链；跨页译文导出暂按页保留并明确提示，不宣称已完成译文逻辑合并。搜索和证据仍按物理框消费自有文字。改接续来源或幂等重设关系不会恢复旧空框的文字，只有实际写入本框内容才清除未恢复状态。

提交边界：批量页面提交先对完整未来快照校验一次接续关系，不在逐页提交时重复扫描整批；单页提交仍执行同一关系校验。ID 集合通过有界参数查询，不能因文档规模增大而超过 SQLite 变量上限。逐页结构校验、删除源框防护及整批事务回滚仍须保留。

**Library**:
The durable boundary for metadata, document instances, OCR/layout/search artifacts, versioned evidence URIs, snapshots, credentials, and MCP resolution. A library keeps the same identity when renamed or moved.

**Item**:
The bibliographic identity that a researcher cites, such as a book, article, edition, translation, preprint, or manuscript witness. An Item is the meeting point of its ItemMetadata (bibliographic projection) and zero or more DocumentInstances (evidence-bearing documents); an Item with identifiers and metadata but no DocumentInstance is a legitimate bibliographic resource whose document Patchouli does not yet hold.
User-facing Chinese term: 题录. It has the same product meaning as citation: the citable bibliographic record, not the PDF file itself.
_Avoid_: Book, PDF, file, attachment

**ItemMetadata**:
The persistent, editable bibliographic projection of an Item, produced through human, agent, document-derived, or identifier-derived description for retrieval, sorting, citation, deduplication, and browsing (ADR `0026`). It is derived epistemically from evidence but is not mechanically rebuildable: deleting it loses user knowledge such as normalized creators, CitationKeys, and Tags.
_Avoid_: Rebuildable cache, derived data, materialized view, metadata assertion
**Item language**:
The optional source-language metadata for an Item. Recognized language names and ISO 639-2 aliases normalize to ISO 639-1; valid region/script subtags are preserved in normalized BCP 47 form. Empty language is null and unknown values remain available as entered. CSL rendering may choose a different output locale on a render copy, but does not rewrite the source-language metadata.
_Avoid_: Output locale, translated language

**CSL language locale mapping**:
A device-local fallback preference from an Item's primary language to a CSL output locale. Matching bibliography locale selectors and their reachable macros take precedence. If no source-language branch matches, configured mappings are tried; default rules map `ja` and `ko` to `zh-CN`. Unmapped languages and unavailable mapping targets use the style's default layout, rather than forcing English or a special Chinese fallback. The saved/requested locale controls the root default for unqualified CSL terms and layouts. Rendering keeps the selected items in one processor invocation so whole-list ordering and citation behavior remain coherent.

Desktop CSL management lives in Settings → 引用, with 本地化, 已安装样式, and 在线样式 subpages. The default-localization picker defaults to 使用样式默认 (a null locale override); explicit existing locales remain selectable. Localization and language mappings auto-save together without changing the default style. Installed-style actions and online catalog operations share one manager, and legacy style-management entry points and CSL resource links open the installed-styles settings subpage. Removing or disabling the default style clears that preference while retaining localization settings. The built-in 历史研究杂志社规定样式 renders monograph publication years only in Chinese, English and Japanese, preserves type-appropriate full dates for newspapers, diaries and archives, and never appends the CSL `note` field to an entry. Japanese editor-only monographs retain the editor in full and short forms. Other supported responsibility/relationship roles without a dedicated pattern are retained as labeled supplementary contributors in full citations and bibliographies, not silently promoted to the current work's author; short forms omit this supplementary block. This covers the 15 roles accepted by the current database; `holder` is still an undelivered Core/BibLaTeX role (the database CHECK and standard CSL name-variable set do not support it), and must not be relabeled as `author` or `authority`.
_Avoid_: Persisted item-language rewrite, per-item independent render

**Tag**:
A user-editable label attached to an Item for organization and filtering. Tags originate from the `keyword` field in metadata sources (e.g. CSL JSON, BibTeX), but are an extension that allows arbitrary user editing — they are not tied to the original metadata keyword after import. The Item model stores membership as a JSON string array in `tags_json`; explicit Library-level names in `library_tag_definitions` allow empty tags; `keyword` is NOT stored independently. When importing literature metadata, the `keyword` field should be ingested into tags rather than kept as a separate field.
User-facing Chinese term: 标签.
_Avoid_: Keyword, subject, category

**Collection**:
A one-level user playlist inside a Library: a named many-to-many relation over Items (集合). Collections sort by name, may be empty, and cannot nest. Membership lives in `item_collections` keyed by stable `collection_id`; the legacy `items.collections_json` mirror is cleared and never authoritative. Dissolving a Collection removes only its membership rows and never deletes Items. Memberships survive Item trash/restore, follow the target on merge, and are removed on purge.
_Avoid_: Folder, tag, nested collection, `collections_json` as authority

**FileAsset**:
The identity and verification record for an original user-owned file, independent of where that file currently lives.
_Avoid_: PDF, attachment, path

**KnownFileLocation**:
A remembered local path where a FileAsset has been seen.
_Avoid_: File identity, canonical path

**FileSearchRoot**:
A user-approved directory tree that can be scanned to relocate missing or moved FileAssets.
_Avoid_: Sync root, library root

**DocumentInstance**:
A concrete manifestation of an Item, such as a scan, OCR PDF, partial file, supplement, or alternate digitization. It owns physical pages, page-local Document Tree revisions, search units, and versioned evidence URIs. It is an evidence-bearing digital surrogate: its page images, front matter, layout, and pagination usually carry enough evidence to distinguish manifestations of the same work, but a cropped or incomplete file loses physical-form evidence and is not the original physical object itself.
_Avoid_: File, item, attachment

**Page**:
An ordered page within a DocumentInstance, with coordinate basis metadata used to interpret layout and evidence regions.

**DocumentTreeRevision**:
An immutable, page-local revision of a physical Page's Box Tree. Revisions are either `working` or `committed`; only one committed revision per page is current. Legacy `staging`/`draft`/`discarded` rows remain in user databases but are never read.
_Avoid_: LayoutRevision, document-wide OCR text blob

**DocumentCommit**:
A document-wide commit that groups one `DocumentTreeRevision` per page of a `DocumentInstance`. HEAD is the latest commit; history is append-only and revert is recorded as a new commit. Distinct from `LibraryRevision`, which remains a whole-library change counter.
_Avoid_: Library-wide version, global revision

**DocumentBox**:
A stable-ID node inside one DocumentTreeRevision. Sibling pointers are the only canonical order. A Box has a normalized bbox, type, optional typed leaf payload, and `suppressed`; only `logical_page` may have children.
_Avoid_: LayoutNode, reading-order row, table cell

**Logical Page**:
An optional `logical_page` root used only when one scanned physical Page contains multiple page regions. Logical pages are ordered siblings inside the physical page and are not rows in `pages`.

**Compiled Markdown**:
The deterministic, ephemeral Markdown projection of a DocumentTreeRevision. The central Markdig pipeline produces validation, plain text, and native-preview nodes; AST and UI SourceMap are never persisted or synced.

**Page Translation**:
The box-derived full-text translation of one physical Page. It is stored per content box (`translation_boxes`) under a per-page header (`page_translations`) and compiled on demand into a whole-page Markdown that shares the source page's box ids and SourceMap, so a partially translated page is still one structurally valid document and UI source-map linkage is unchanged. It is derived data over the current committed DocumentTreeRevision: a tree change expires only the boxes whose source payload changed or disappeared, and reading a stale page realigns it first. The canonical `patchouli://translations/{document-id}/page-{index}.xml` view carries source and translation versions and exposes each box's translated flag. An agent submits selected `{box_id, content}` replacements where `content` is the complete fetched `<box>` XML element; its id and structural attributes stay fixed while translated state and payload text change. The host validates both versions and commits the batch atomically. A page with no translation returns an editable version-zero view that falls back to source payloads. Legacy `.md` requests retain whole-page Markdown behavior during migration and return a canonical XML URI with an `[obsoleted]` warning naming the 0.4.0 deprecation target. Translation never becomes the source of record for page text (ADR `0034`); see ADR `0044`.
_Avoid_: Bilingual blob, translated revision, machine-translation provider, translation of a logical page

**Book Reading Mode**:
A full-tab reading surface inside the PDF workspace tab, entered from the toolbar's 阅读模式 button and left via 退出. A `ReadingView` control renders the DocumentInstance's compiled Markdown pages as `ReadingScene`s loaded on demand through `IBookReadingStream` (list indices + per-page compile): the workspace keeps a window around the current page (initial ±2/+8, batches of 8 when the reader scrolls near either edge), never the whole book. The session caches delivered pages so a view recreated by a tab switch replays them (`ReplayBookReading`); the cache dies on exit so fixes made in the workbench show up on re-entry. Page boundaries are not in-flow headings: the page rail is part of the reading scroller's content and pins one 第 N 页 badge per page at the measured top of that page's first block (`GetMeasuredBlocks`), so a badge stays block-aligned at every scroll offset; clicking a badge exits reading mode and navigates the workbench to that page. Its font family and size are device-local `UiPreferences` (`ReadingFontFamily`/`ReadingFontSize`), adjustable from the reading toolbar and Settings → 显示 → 阅读. It is text-only reading: no box-level traceability, no editing.
_Avoid_: replacing the library-shell IsReadingMode concept (a different, page-level mode); unloading far-away pages (the window only grows — offsets and badge geometry assume loaded pages stay put)

**OCR Preset**:
A user-facing reusable OCR/HTR configuration. Presets are selected manually and are distinct from Search Profiles.
_Avoid_: OCR Profile

**OCR Preset Version**:
An immutable version of an OCR Preset used for OCR provenance. Rebinding paths, models, endpoints, or parameters creates a new version.

**OCR Run**:
An attempt to produce OCR/HTR output for a DocumentInstance, page set, or region using a specific OCR Preset Version.

**Translation Run**:
One in-product full-text translation execution over a document or a one-based page set. The Host keeps a volatile run registry; the selected FSX engine owns segmentation, batching and translation policy, while the Host validates candidates and commits each page atomically through the same box-derived storage used by external-agent writes. A run reports `running`/`completed`/`cancelled`/`failed` plus per-page outcomes; runs disappear with the host process, while committed translations persist. See ADR `0049` and ADR `0034`.
_Avoid_: Agent session, workflow run, durable task, page blob

**Agent Catalog**:
The compiled set of supported external terminal agents: OpenCode (default), Claude Code, Codex, Kimi Code, Google Antigravity, Gemini CLI, GitHub Copilot CLI, Qwen Code and Cline. `AgentCatalog.g.cs` is generated from the ACP registry directory layer plus a curated TUI adapter table; ACP launch arguments are deliberately not used. Each entry supplies a stable id, command, TUI arguments, per-OS candidate paths and a version probe.
_Avoid_: Agent plugin, bundled model runtime, ACP server list

**Agent Integration Page**:
The workspace page that hosts the selected agent in an embedded PTY terminal. It also provides four editable preset prompts, the Zed-style searchable item reference picker, copy/terminal injection, and the confirmed generation of a restricted, revocable MCP connection document. It does not proxy the agent conversation or auto-send prompts.
_Avoid_: Chat page, workflow editor, built-in agent UI

**Agent Workspace**:
The per-Library directory `<runtime database directory>/agent-workspace/` used as the external agent's current directory. It is created on first launch, is owner-only on Unix, is not snapshot content, and never contains a user source folder or Library database path. Generated MCP configuration and any managed Skill copy live here.
_Avoid_: Library root, source folder, synced workspace

**Patchouli Agent Skill**:
The single bundled `patchouli` skill with five on-demand reference documents. Settings →
AI 集成 → Agent shows one button per Agent for its external user-level directory. That
button installs or clears only the user-level target. Before each eligible Agent launch,
Patchouli prepares the per-Library workspace copy unless an Agent-readable user-level copy exists;
in that case launch selection leaves the user copy untouched and removes readable managed copies;
it does not inspect its contents/version or repair it. Application startup may replace a still-
existing, explicitly registered user-level install when its version marker is older. Same-version
and unmarked installs are not repaired, and unregistered directories are untouched. Clear then
explicitly inject to reset. Upgrade maintenance does not stop/restart a running Agent, though it
may replace files on disk; Skill changes do not revoke MCP authorization or unload already-loaded
context. See [distribution contract](protocols/agent-skills.md).

**Run**:
The volatile runtime projection of an OCR task or a direct translation run, observed through `patchouli://runs/`. `runs/ocr/` and `runs/translation/` report their own status and do not share a queue, scheduler, or state machine; `runs/` does not unify their states. A Run is not part of snapshots and cannot be `put`. The built-in Agent session projection was removed in 0.3.13.
The desktop 任务队列 is a presentation over independent OCR, translation and metadata batch services;
it does not unify their lifecycle or persist their volatile runs. Desktop batch metadata lookup uses
the same Host `MetadataRunService` registry as MCP, with cancellation and failed-item retry, but
no metadata pause/resume operation. Metadata extensions still receive individual identifier lookups;
this Host task projection does not establish a whole-job metadata extension contract.
_Avoid_: Job, unified run state, agent session

**Working Revision**:
A previewable page-local revision produced by OCR import or manual editing. It becomes visible to search, evidence, and MCP only after in-place commit. A failed or cancelled working revision is deleted.
_Avoid_: Staging result, candidate result

**SearchUnit**:
A persisted derived text unit generated from one non-suppressed leaf DocumentBox for search, evidence, and page context. SearchUnit metadata is synced; the FTS index is rebuildable local cache.
_Avoid_: FTS row, snippet

**SearchProfile**:
A search-time bundle of rewrite rules, aliases, and recall behavior. Rewriting is gated per library by the `search_settings.rewrite_enabled` flag (default enabled): disabling it skips plan building in full-text search, while an explicitly requested preview still works. `simplified_traditional` rewrite rules use an OpenCC configuration name (for example `s2t`) as their pattern and expand Simplified↔Traditional, Taiwan, Hong Kong, and Japanese variants; `bidirectional` also adds the reverse configuration's conversion. It is unrelated to OCR Presets.
_Avoid_: OCR Profile, OCR Preset

**Versioned Evidence URI**:
A long-term parseable text reference whose canonical identity is the URI `patchouli://texts/{document-instance-id}/page-{page-index}.xml?rev={tree_revision_id}&box={box_id}`. A URI with `rev` resolves to the immutable revision; a URI without `rev` resolves to HEAD. Legacy `.md` addresses remain readable during migration and return the canonical URI with a deprecation warning. SearchUnit is the discovery surface, not the evidence identity.
_Avoid_: Citation, file URL, local path, evref

**Snapshot**:
A published sync artifact for a Library, represented by a manifest and content-addressed SQLite shards.
_Avoid_: Backup, runtime database

**Snapshot Branch**:
A divergent published snapshot lineage created when multiple writers publish from different parents.
_Avoid_: Last-writer-wins conflict

**ProviderCredential**:
A user-owned token, key, or credential used by OCR/HTR providers. It is never exposed through MCP.
_Avoid_: Provider config, secret in shard

API LLM providers use one active key per provider through ICredentialStore. OCR and translation
share provider connections and credential storage. OCR, the default translation model and an
optional translation-specific provider/model are selected independently. Translation's target
language, window radius and previous-window backfill are LLM extension configuration fields
(ADR `0049`). Subscription authentication follows ADR 0037.

MultimodalLlmOcrAdapter sends page/region images directly to the selected vision model and normalizes
the response to OcrEnginePageResult. OcrRunEngine converts it to OcrDocumentTreeCandidate for the
shared import/commit path; providers never directly write document_boxes. Environment/preset
checks validate provider, credential metadata and model configuration. Failures retain the existing
OcrRetryPolicy classification. Text-only subscription backends cannot serve vision OCR.
OCR remains independent of translation runs and external agents; it keeps its own queue, scheduler and activity tracking.

**MCP surface**:
A first-class human-machine collaboration interface for library exploration, evidence retrieval, citation rendering, local file import, source-image collation, and controlled OCR and translation Actions (ADR `0036` as retained by ADR `0047`, amending `0010` and `0023`; ADR `0046`). Production uses `patchouli.find`, `patchouli.fetch`, `patchouli.add`, `patchouli.put`, `patchouli.cite`, and `patchouli.send` under ADR `0024` (as extended by ADR `0034`, ADR `0036`, ADR `0044`, ADR `0045`, ADR `0046` and ADR `0057`, with the resource tree narrowed by ADR `0047`), served by the one desktop or headless runtime host for the Library. CLI is a local MCP client of that host; remote/local agent clients use the same service. All agents can fetch the fixed `patchouli://library.yml` projection (`library_id`, `display_name`, and—when the device-local `ExposeLibraryTags`/`ExposeLibraryCollections` policy allows—sorted tags and collections with item counts; collections include empty ones). Item filtering supports exact `collection_id` and exact case-sensitive `tag` clauses intersecting with AND; hiding a category returns `PERMISSION_DENIED` for that filter and removes it from relationship output. There is no `/collections` VFS directory and no collection URI, and Native library.yml atomically manages collection/tag catalogs; native item YAML manages membership using collection IDs and tag names. Dissolving collections never deletes Items. Hidden and omitted categories/memberships are preserved; unknown category references fail atomically. Explicit empty tags persist in library_tag_definitions and snapshots. A fourth root, `patchouli://translations/`, exposes the derived page translations: document directories list translation progress and per-page status (`untranslated`/`partial`/`translated`/`stale`); canonical page XML uses box IDs, payloads, and version checks, with atomic selected-box writes. Legacy `.md` translation requests retain their Markdown format and receive an `[obsoleted]` warning naming the 0.4.0 deprecation target and canonical XML URI. Item metadata and the Library projection use YAML; legacy `.bib` and `library.toon` requests retain their encodings with the same migration warning. The `patchouli://runs/` root exposes volatile OCR and direct translation run observation (see **Run**); `runs/agent/` and `workflows/` were removed in 0.3.13 (ADR `0047`). Capability boundaries are user-controlled: `put` and `send` are switchable tool/write-policy entries that return MCP to read-only when disabled (ADR `0036`); `add` has its own independent switch. Data boundaries are developer invariants regardless of that policy: MCP never exposes local paths, provider secrets, file URLs, or OCR/index actions, and it cannot read provider keys. The two explicit exceptions are `add` accepting a host-local file path as input (ADR `0045`) and `fetch` returning the source image from `patchouli://images/` as a native MCP image block (ADR `0057`); neither exposes host source paths, cache paths, or unsanitized errors. `.NET` remains the sole domain authority for Library data.


## Library Lifecycle And Search UI

**Item Lifecycle**: Active, Trash (回收站), Merged (合并重定向墓碑), and Purged (永久删除，仅保留 purge record). Trash and Merged retain Item rows; Purged does not. These are lifecycle states, separate from the user-editable bibliographic `item_status`. See [ADR 0030](adr/0030-item-lifecycle-merge-and-purge.md) for merge, purge, snapshot remapping, tags and GC.

**Bibliographic Search / 元数据筛选**: title/creator/identifier matching plus structured Item filters through `LibraryItemQueryService.SearchRowsAsync`. Structured keys include exact `collection_id` and exact case-sensitive `tag` filters that intersect with the other filters by AND. Results exclude trash/merged Items and use the library's columns and persisted grid preferences.

**Full-text Search / 全文搜索**: SearchUnit/FTS search grouped by Item, with child snippets and navigation through versioned evidence URIs. Snippets normalize line breaks, emphasize matches and truncate around matches with CJK display width considered. New results expand by default; Settings → 搜索 → 搜索框页面感知 provides a device-local default expanded/collapsed preference. The results grid offers the library Item commands after its own 全部展开/全部收起 command and a separator. Index readiness remains a derived capability, not an Item/Document/FileAsset status.

**Search Filters / 筛选条件**: the toolbar funnel opens a panel of removable filter rows combined with AND. Structured keys align with MCP Item filters (`item_type`, `item_status`, `primary_document_ocr_index_status`, `citable`), with title/creator/identifier contains filters. Metadata search applies the keyword and rows to the paged Library list together with the sidebar's selected tags and collection. The panel displays those sidebar selections in metadata mode. Library-wide full-text search uses `SearchRequest.ItemFilters` and opens the full-text results tab. The MCP texts scope also accepts `item_id`.

Switching modes keeps input and filter rows. Enter and the search button submit the query and recognize `patchouli://` navigation. Empty full-text input prompts for terms. Submitting metadata search with an empty keyword and no filled rows clears the toolbar's criteria. Opening the filter panel leaves the active workspace and results in place.

## Desktop View And Dialog Vocabulary

External agents run as separate user-installed CLI processes in the embedded terminal; Patchouli
does not host an agent model loop, session store or persistent workflow engine (ADR `0047`).
ADR `0053` defines trusted compiled extensions as the in-progress target. Translation engines and
the volatile run service are owned as described in [domain](domain.md).

- **Library / 书库**: the ProDataGrid Item list, tag and collection sidebars and selected-Item inspector. The collection section lists one-level playlists sorted by name, filters the grid to a selected collection, and accepts Item drag/drop, rename, and dissolve actions. Source fields are type-aware; column visibility, width, order and sorting use persisted UI preferences. Search grids follow the library column settings.
- **Trash / 回收站**: a library section with restore and two permanent-purge actions: preserve original files, or explicitly purge including verified unshared local files; tag navigation and content-edit/OCR entry points are hidden.
- **PDF Workspace / PDF 工作台**: page navigation, raster, Box Tree, text preview and page revision history. Document commit history is also available from the Item editor's file-management area. History restoration creates a new commit, never rolls HEAD backward.
- **Agent Integration Page / Agent 集成**: the workspace page with the selected external agent in an embedded terminal, four editable preset prompts, the searchable item reference panel and the confirmed MCP-config write action. Closing the tab asks whether to stop the terminal or keep it running in the background.
- **Task Queue / 任务队列**: the existing OCR queue view also displays volatile translation runs. A type selector filters both active and finished lists. Global task controls apply to both services; translation supports cooperative pause/resume, cancellation and idempotent failed-page retry. In-flight model requests settle when paused, while subsequent dispatches wait. Individual pauses survive a global resume. OCR and translation retain independent execution and can run concurrently. The default filter is all tasks; filtering changes display only. Closing the page does not stop either service. Processing settings group import, OCR engines, multimodal OCR and translation; shared model connections remain under AI integration.
- **Plugin View / 插件视图**: a `patchouli://plugin/{id}/views/{view-id}` surface declared by a plugin's `[[ui.views]]` manifest entries — a retained PluginView workspace tab (`tab`), a non-modal popup (`window`), or a selectable pdf-sidebar tab in the PDF workspace right sidebar (`pdf-sidebar`, sharing the existing show/hide and 200–800 px splitter and hidden in box-edit mode). Rendered through `Avalonia.Controls.WebView` with host-injected `window.patchouli.theme` context (all views) and `window.patchouli.page` canonical page links (pdf-sidebar). View HTML comes only through the plugin's declared `fetch` node; offline, disabled or unauthorized plugins show an explicit unavailable state. See [ADR 0056](adr/0056-plugin-webview-containers.md).
- **ConfirmDialog**: shared confirmation window; danger mode is used for destructive local-file/tag operations.
- **ItemMergePreviewDialog**: explicit target and field-conflict selection before merging Items.
- **PurgeConfirmDialog**: blocking permanent-delete confirmation with expandable dependency details.

These names identify existing UI surfaces, not new persisted domain entities. More elaborate annotation storage and Markdown preview component selection require future issue-driven design.


## Native MCP resources and migration

MCP resources now use CSL/application YAML for items and `library.yml`, and page-local box XML
for source text and translations. The tool envelope stays TOON/JSON. New resource links use
`.yml`/`.xml`; legacy BibLaTeX, Markdown and `library.toon` addressing retains its encoding and
compatibility writes, with an `[obsoleted]` warning naming the 0.4.0 deprecation target and new
URI. `put` accepts either complete `content` or 1–100 complete `<box>` XML element replacements, never both.
Canonical XML writes use source revision checks and translation version checks; source writes
create committed page history and a document commit. Root-relative VFS paths normalize before
permission checks.
See [MCP protocol](protocols/mcp-protocol.md) and ADR 0044 for the normative current contract.
