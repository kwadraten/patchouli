# CP18 — local obsolete Bib fetch

## Scope / exact reuse

Only `items/{guid}.bib` GET moves to session-owned LegacyBibRead. LocalLibraryUseCases owns/admission-drains the local wrapper and marks capability true; remote descriptor/client mask it FALSE and expose the unavailable port. There is no peer route, new tool, exporter, YAML stand-in, import or edit session. Raw local embeddings retain the previous path; normal local factories/device/Library roots inject this same owned read.

The wrapper preserves the legacy sequence: lifecycle validation → existing IMcpReadApi.GetItemMetadataAsync preflight → SAME IBiblatexImportService.ExportItemForAgentAsync(itemId,includeKeywords). The existing pure active-item lifecycle validator is reused, not any write service. The MCP layer retains original canonical/obsolete URI metadata, item_bib resource type, exact text, keyword visibility, line range/invalid-range/truncation formatting, warnings and error envelopes.

GUID-only keys remain: unknown valid GUID → existing NotFound; malformed textual key → existing URI syntax error. No citation-key alias lookup is invented.

## Why this read cannot mutate/realign

This claim follows the executed code, not the misleading word Write:

1. ItemService.GetItemLifecycleAsync runs SELECTs over items/purge records. GetItemMetadataAsync uses CreateReadConnection and the existing active metadata SELECT projection. ItemService.GetItemAsync hydrates item/creator/date/identifier SELECTs, with legacy in-memory conversion only.
2. ExportItemForAgentAsync maps the loaded value with existing pure BiblatexExportMapper (or existing MCP-specific general→@misc mapper). includeKeywords=false replaces only the IN-MEMORY DTO Keywords list; it never changes stored tags.
3. BiblatexHelperClient.WriteAsync serializes `op=write,entries` into the helper process's STANDARD INPUT, then reads STANDARD OUTPUT/ERROR. It does not write a .bib file or Library database.
4. Rust write_bibliography builds each Entry and joins returned strings into Response.Text. Its path has no fs/File/OpenOptions/filesystem API. stdout write_json is JSON response serialization, not a Library/file mutation.

No Ensure/install, revision advance, writeback, realignment, edit session, media/render or attachment operation appears on the path. If export fails it returns the existing failure; GET does not repair the stored metadata or invent an export.

## Delivered versus still local-only

- Existing delivered local reads remain: item YAML, document/page source, map, translation, CSL style, Library aggregate; CP18 adds obsolete Bib locally.
- Existing negotiated remote item/document/page reads and manual PageContent/source-box put remain unchanged. Remote LegacyBibRead is FALSE; map/translation/style/aggregate/obsolete Bib still need their own remote contracts.
- Images/crops remain existing LOCAL image/render resource paths: not implied by item/page text/Bib reads.
- Plugins remain existing LOCAL plugin-resource paths: no plugin execution/resource transport is inferred.
- Run status remains existing LOCAL OCR/translation/metadata run resource paths: not inferred from read/export/import capabilities.
- No additional put migration: item metadata/source boxes retain their existing delivery; remaining writes stay on prior local paths.

## Evidence

Five actual exporter parity cases cover the requested four plus an important compatibility guard:

- Full item: creators, dates, identifiers, title/subtitle/short title, publisher/place/edition/volume/pages/language/note/abstract/tags.
- Sparse item: missing optional fields stays sparse; no backfilled metadata.
- Existing failing export / PRE-EXISTING DEBT: a stored item with empty citation_key cannot be fetched as Bib. Pin direct exporter/port `biblatex_write_failed` + exact `entry key is required`, and the existing sanitized MCP `INTERNAL [code 1]: The host could not complete the request.` failure entry. Do NOT repair the key, substitute YAML, change the error mapping or invent export text during this migration.
- Unknown valid GUID: exact existing NotFound shape; malformed textual key syntax parity separately.
- General item: preserve existing agent-specific @misc, not UI-export forbidden-general and not YAML.

Each compares full legacy/local serialized results and error details, keywords on/off, exact bytes, line ranges and invalid range. Direct port result compares with actual existing exporter. The spy forbids every exporter method except ExportItemForAgentAsync, and every metadata method except existing GetItemMetadataAsync; no mutation/render/media/extractor substitute can sneak in. Before/after snapshots cover item metadata/creators/dates/identifiers/collections/tags/Library metadata and existing page/tree/map/translation state; Library revision stays exactly unchanged, including failed export. Stop drains admission, then fails before another export call.

Remote actual authenticated descriptor and client flag are false. Known/unknown GUID calls fail at COMMAND, real PROTOCOL and unavailable PORT, before any catalog/descriptor/transport attempt. HTTP SendAsync counter stays unchanged for all calls, including error formatting; capability failure is code8/lib:0/empty entries and capability_unavailable.

## Gate status

Final focused wide gate `verify84-59-cp18-bib-read-gate-3`: **1809passed,0failed,1pre-existingPTYskip (1810total)**, including **ProjectBoundary5/5**, Core-only contracts, MCP/remote/BibLaTeX/exporter/CSL/translation/page-map/local-tree/architecture regressions. Cleanup2026.1.4/UI-thread gates pass; build **0warnings,0errors**. Actual sparse Bib PROTOCOL fetch is also a permanent positive case, asserting the same exported content from the real entry point.

Gate1's only compile issue was a test fixture property typo (General→GeneralItem). Gate2's only failure was a test literal erroneously saying internal code4; observed existing code1 was pinned, with NO product error mapping change. Stored empty-key failure remains explicit pre-existing debt.

No Full; lead owns acceptance Full/inspection/commit.
