# CP15 — local map and translation reads

## Delivered surface and honesty

| Scope | Local | Remote / capability needed |
|---|---|---|
| Document `map.yml` fetch | Session-owned DocumentMapRead: SAME stored/empty YAML map projection, navigation, formatter/ranges/errors | NOT delivered; DocumentMapRead=false until a dedicated authenticated read transport exists |
| Canonical translation `page-N.xml` | Session-owned TranslationRead, existing shared XML/continuation projection and MCP box/range formatter | NOT delivered; TranslationRead=false |
| Obsolete translation `page-N.md` | Session-owned TranslationRead, existing whole-page Markdown/status and legacy-warning envelope | NOT delivered; TranslationRead=false |
| Translation document status | Typed local TranslationRead.GetStatusAsync wraps the existing status/outline read; find UNCHANGED | NOT delivered; TranslationRead=false |
| Fetch translation document directory | UNCHANGED rejection, not newly delivered output | No invented envelope. Local INVALID_ARGUMENT remains `Scopes cannot be fetched; use find to browse a scope.` |

Core-only map/translation contracts contain immutable projection DTOs and strong ids, not HostServices/MCP/native objects. Each owns its existing navigation projection too, so neither needs PageContent or source-text reads to open a page. One shared outline adapter is reused by source, map and translation navigation; one translation loading/formatting implementation per format serves workflow and read-only paths. No new extractor/validator/edit session/SQL projection is introduced. Local UseCaseExecution supplies worker admission/drain. Production session/listener factories pass the owning groups.

No peer route or remote negotiation evidence is added. Peer descriptor and RemoteLibrarySession explicitly mask both new flags false; unavailable ports return stable capability_unavailable with no I/O. Command/protocol reject map and translation document/page scopes BEFORE catalog, descriptor, legacy extraction or even an attempted HTTP request. Other fetch scopes retain their paths. Remote MCP tool descriptions remain item/text read-only as before; this checkpoint changes no put/send.

## Deliberate stale-source behaviour correction (not hidden parity)

Previously the translation service's apparent reads could call RealignIfNeededAsync and persist re-anchored header/box rows. A fetch that silently writes violates the read-only invariant and gives the caller no indication that the Library changed.

Now BOTH the original MCP reader and the session-owned reader call the explicit read-only mode. It loads the existing header only and never invokes the realignment transaction. For a header bound to an older source revision:

- Canonical XML fetch returns the SAME existing REVISION_CONFLICT5 shape and text: `The page translations changed while reading the XML translation.`
- Obsolete Markdown fetch uses the existing NOT_FOUND3/no-translation shape (including the same source-page guidance and obsolete-URI warning).
- The typed document-status read reports `stale`.
- No header/translation-box/map/tree row or Library revision changes; no draft opens, no renderer/media work runs.

The existing translation WORKFLOW API keeps realignment exactly as before. Its public GetPageXmlAsync/GetPageTranslationAsync call the SAME private projection with realignment enabled; the new read-only APIs call it with the write step disabled. Both use the same box loading, compiler, PageXmlCodec and status construction. This is a deliberate behaviour change ONLY for stale-source fetches, not a claim of byte parity for a formerly mutating GET. The protocol note records the same change.

## Evidence map

`McpAuxiliaryReadMigrationTests` uses actual Host services/SQLite data, comparing serialized full McpCommandResult envelopes for legacy, injected-session and owned-only local paths. It pins:

1. Document with stored chapter map.
2. Document without stored map (discoverable empty map; no row created).
3. Page with no translation (canonical XML and obsolete Markdown).
4. Partial/in-progress translation (one of two boxes translated).
5. Completed translation (both boxes translated).
6. Unknown document and unknown page, with unchanged errors.
7. Document translation fetch rejection, same code/text and no invented status envelope.

Comparisons include field names/order, status metadata, canonical/obsolete URI handling, content, ranges/error envelopes and Library revision. Status-port parity also compares document/title/item identity and every ordered page/status/count/URI field against the existing projection.

A strict legacy-reader spy admits ONLY current-Library state after the groups are injected: migrated scopes cannot fall back to a legacy extractor. A projection spy admits ONLY the existing outline/map/status/read-only XML/Markdown reads, so any edit/render/media API is rejected. A PageContent trap rejects ANY call; count stays0. Before/after snapshots pin tree revisions, boxes, maps, translation headers/boxes and no active edit_session_id; Library revision is independently equal. Setup writes occur BEFORE the read invariant snapshot.

`McpAuxiliaryReadBoundaryTests` creates a stale translation by changing/committing its source after translating it. BOTH MCP constructor paths return documented conflict/no-translation output, snapshots/revision remain byte-identical, and status stays stale. Calling the workflow API then demonstrably changes/re-anchors the stored header to the new source revision and returns current status; fetch becomes ordinary byte-compatible again. Realignment was NOT disabled globally.

The remote test opens a REAL loopback peer, asserts Local flags true but RAW peer descriptor and Remote flags false, then counts at HttpMessageHandler.SendAsync BEFORE sending, not just successful responses. For map, translation document, canonical XML, obsolete MD and unknown identities:

- command capability error + no state lookup,
- protocol capability error + no error-serialization lookup,
- unavailable navigation/map/status/XML/Markdown port calls,

all leave the attempt count EXACTLY unchanged. Reads of an unavailable scope do not first query catalog or refresh a descriptor. No local fallback exists.

## Other scopes / still local-only

Previously delivered item YAML (ItemRead), committed source/evidence XML and document navigation (DocumentPageRead) remain unchanged locally and remotely. CP14 PageContent editing is NOT MCP page put/send.

Styles need StyleRead; images/render/crops need ImageRead/render transport; aggregate Library YAML needs an aggregate Library-read contract; plugins/resources need PluginResourceRead; run status needs the corresponding run-read capability; obsolete Bib projection needs a bibliography-read contract. Translation/map writes need their separate write contracts and are NOT implied by these read flags. Native OCR execution/export/materialization stay on their existing capability paths. Translation root/find browsing remains on its old path; document-directory fetch remains rejected.

## Gate status

Initial compile: production built;5 test-setup errors fixed (Begin/Commit belong to DocumentTrees and codec namespace import). Focused gate2:403passed/2 fixture failures. Those were a logical-only chapter anchor mistakenly using a TEXT box id (changed to the existing valid physical-page anchor), and inspecting a rejected fetch's empty entries instead of its established top-level error envelope. No validator or error shape was weakened. Final wide focused `verify84-59-cp15-auxiliary-gate-3`: **1316 passed,0failed,1 pre-existing PTY skip (1317 total)**. Includes all new parity/stale/zero-attempt/independent-contract cases, MCP/remote/translation/page-map/local-tree regressions, Core-only contracts, architecture and **ProjectBoundaryTests5/5**. Fixed-profile JetBrains2026.1.4 cleanup/UI-thread gates clean; rebuild **0warnings,0errors**. Includes the independent map/translation-only ILibraryUseCases facade with ItemRead/DocumentPageRead/PageContent absent: exact fetch parity still holds, with no legacy graph. No Full; lead owns acceptance.
