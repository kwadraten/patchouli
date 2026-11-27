# CP16 — local StyleRead and LibraryAggregateRead

## Scope and implementation

Two Core-only session-owned contracts wrap the EXISTING read services, not a second extractor:

- StyleRead → existing McpReadApi.GetCslStyleAsync → CslStyleStore.GetStyleAsync/GetStyleContentAsync. The typed result preserves style id/title/locale/enabled/source URL/content hash and verbatim XML. MCP fetch still emits the SAME csl_style XML body/envelope: no invented metadata fields. GET does not call EnsureBuiltInStyles/Install/Enable or bibliography rendering. Setup/install occurs before invariant snapshots only.
- LibraryAggregateRead → existing GetLibraryProjectionAsync. Existing identity/tags/collections projection, nullable exposure fields, SQL errors and ordering are unchanged. SAME canonical YAML and obsolete TOON formatter, range/truncation and errors remain in McpCommandService; no query/schema repair or invented aggregate body.

LocalUseCaseExecution supplies worker admission/drain; production session and device/listener factories pass the owning groups. An explicitly supplied port never falls back to legacy extraction. A resource-only facade with ItemRead/DocumentPageRead/PageContent absent proves scope independence.

## Remote honesty and zero attempts

Both StyleRead and LibraryAggregateRead are FALSE in raw authenticated peer descriptor and RemoteLibrarySession. No route/transport/earned negotiation evidence is added. Static unavailable ports return capability_unavailable with no I/O. Remote command and protocol reject canonical/unknown styles, library.yml and obsolete library.toon before catalog/descriptor/legacy fallback or ANY HTTP attempt, including error formatting. Existing empty-entries/top-level code8 envelope is retained. SendAsync attempt counters stay exactly equal before/after command, protocol and port calls.

Other fetch scopes keep their paths; no put/send change and no new remote MCP tool claim.

## Parity and read-only evidence

Real Host/style-store/SQLite fixtures compare serialized full McpCommandResult envelopes through legacy, injected-port and resource-only session constructors, including URI, fields/order, content, line ranges, metadata, errors and Library revision.

Four style cases: built-in; installed custom; installed-but-disabled custom (enabled metadata false does NOT silently remove readable content); unknown style id. Typed metadata+XML exactly equals the old response, while the MCP envelope stays unchanged.

Two aggregate states: empty Library and populated Library. All four includeTags/includeCollections combinations are exercised, along with canonical YAML/obsolete TOON and line-range forms. Current populated projection succeeds. Hidden tags/collections remain null/omitted rather than replacement empty fields. Visible tags retain binary order `Alpha`, `beta`; collections retain `Empty List`(count0), `Reading List`(count1), including the empty collection rather than silently hiding it. Empty Library must retain empty visible arrays. Any existing error is mapped unchanged; no query/schema repair is part of the slice.

Strict projection spies admit only GetCslStyleAsync/GetLibraryProjectionAsync. The legacy-reader spy admits only Library-state metadata: no extraction fallback and no edit/render/media API can enter. The resource-only facade exposes no PageContent/renderer/media service. Before/after snapshots cover style records/settings/install operations, Library metadata/tags/memberships/collections/items, trees/boxes and zero active edit_session_id; revision is independently unchanged. Stopped groups deny new reads without invoking the underlying projection.

## Remaining capabilities

Local item YAML (ItemRead), committed source/evidence XML/navigation (DocumentPageRead), map YAML (DocumentMapRead), and translation content/status (TranslationRead) remain as previously delivered. Only ItemRead/DocumentPageRead among those fetch groups have peer data delivery; map/translation/style/aggregate remain explicitly local-only pending their own authenticated read transports. CP14 remote PageContent is not MCP page put/send.

Images/crops need ImageRead/render transport; plugins/resources need PluginResourceRead; run status needs the corresponding run-read capability; obsolete Bib needs bibliography-read delivery. Native export/materialization and execution capabilities are not implied. Style writes and Library aggregate writes are NOT introduced by these read flags.

## Gates

Final wide focused `verify84-59-cp16-resource-gate-4`: **1667passed,0failed,1pre-existingPTYskip (1668total)**, including **ProjectBoundaryTests5/5**, Core-only contracts, architecture, all new resource cases and MCP/remote/CSL/translation/page-map/local-tree regression suites. Build is0warnings/0errors after fixed JetBrains2026.1.4 cleanup/UI-thread gates. Gate2:36passed/1empty-fixture setup failure (credential was issued before Library identity; test-only initialization now runs first). Gate3:1665passed/2legacy honesty-matrix failures/1existingPTYskip. The two old styles/library branches expected per-entry errors; CP16 deliberately supersedes those with the existing EARLY capability-only empty-entries/lib:0/top-level code8 envelope. Explicit IsSuccess=false, Unavailable code and capability detail remain asserted BEFORE the shape; all other scope branches unchanged. No validator/query/schema/product-error repair. No Full; acceptance belongs to the integrating lead.
