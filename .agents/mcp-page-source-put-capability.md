# CP17 — MCP source-page box put over delivered PageContent

## What moved (and what did not)

Canonical current `texts/{document}/page-N.xml` source-box put now uses delivered PageContent locally and across the authenticated peer. Existing1–100 box replacements and source_revision payload, source decoding order/error text, stable ids and single-revision rewrite semantics remain. Same-content source rewrite still commits a new revision (+1); no no-op shortcut is introduced. Item metadata put/expected_updated_at remains independent and unchanged.

No translation/map/style/Library aggregate/Bib write migration. They retain existing local paths and need their own write contracts before remote advertising. Obsolete source page Markdown is still not made writable. PageContent manual UI delivery does not widen MCP put to arbitrary page operations.

## One batch seam, no second edit pipeline

- Existing PageXmlCodec decoder loop is factored ONCE into PageBoxPayloadDecoder, reused by legacy McpWriteApi and the delivered source batch; request order, duplicate/missing/nonleaf errors and BoxContentFailureDetails remain.
- Existing payload replacement validation is factored ONCE into DocumentTreeService.ApplyBoxPayloadReplacements, reused by legacy reference and ReplaceWorkingBoxPayloadsAsync. It preserves equation image flags, media asset ids, authoritative table HTML, annotations and legacy continuation normalization exactly as before.
- Local PageContent calls ONE atomic batch under existing MutateAsync → MutateWorkingAsync and its IN-TRANSACTION expected-draft guard. Every box is decoded/validated before ApplyWorkingBoxChangesAsync; no sequential UpdateLeaf RPC loop or partial batch write. Existing manual commit promotes the SAME Core session/draft id. No new direct SQL writer or parallel CAS/validation pipeline.
- BeginPageEditAtRevisionAsync factors the existing Core begin method: expected committed revision is checked INSIDE its original writer transaction after loading current head, before any draft row is inserted. Preflight current checks do not authorize creation. An existing UI-owned draft rejects begin untouched.

PageContent resolves document/page and owning-item lifecycle through the existing outline/item reads, so source put does NOT require ItemRead/DocumentPageRead transport negotiation to borrow metadata. Core-only DTOs carry strong ids and raw bounded box fragments; no native handle/path graph escapes. Peer uses the same page-content/control-owner endpoints, credential/Library/generation/draft binding and bounded admission.

## Conditional cleanup and native-winner policy

Ordinary user Discard remains unconditional. MCP AbandonPagePutAsync passes its SAME expected snapshot into the EXISTING discard transaction:

- If unchanged, discard only the MCP-owned orphan/failed draft, without a committed revision.
- If a native writer superseded it, discard fails its guard BEFORE any deletion. Local cleanup detaches/seals only, preserving durable rows and reporting distinct callable `page_edit_superseded_draft` (not a silent success). MCP maps stale/superseded to REVISION_CONFLICT5 and explicitly says preserved/NOT abandoned.
- This check occurs inside the discard transaction, not an earlier read: a native writer arriving AFTER put failure but BEFORE cleanup also survives.
- Remote cleanup closes with `seal-owner`, never force-discard `end-owner`. The C14 single lexical Library lease/table/finally invariants remain. Stopped/superseded owner is inactive and is not later force-closed by ordinary client disposal. Peer Library shutdown/invalidation retains its previously approved higher-priority active-owner force-discard policy.

No automatic replay of an uncertain commit acknowledgment. Preserved recovery remains the explicit stale/preserved branch, not silently opening another draft over it.

## Deliberate lifecycle correction — BOTH source paths

Legacy source put previously checked only page membership and could write boxes into a trashed or merged-away item's document. That was unsafe: trash is pending deletion and merged content belongs to the survivor. Both the LEGACY MCP source path and delivered local/remote source admission now use ONE ItemWriteLifecycleGuard factored from item metadata put, with the exact existing ItemInTrash/ItemMerged codes and texts (and purged/not-found mapping). The legacy path is not left unfixed. Active items still succeed; unknown document/page keep their existing resolution branches.

This is a documented correction, not claimed parity with the unsafe success. Tests compare the corrected legacy reference with local/remote and assert no box/revision change for trash/merge.

## Advertisement / zero attempts

Put advertising is independently scoped by ItemWrite and authenticated PageContent evidence:

| ItemWrite | PageContent | Advertised put scopes |
|---|---|---|
| false | false | No put |
| true | false | Item metadata ONLY, old description/preconditions unchanged |
| false | true | Current source-page box batches ONLY |
| true | true | Item metadata + current source-page box batches |

Eight local/real-remote combinations test the exact claims. The authenticated descriptor matrix expands from three to FOUR independent flags (ItemRead, DocumentPageRead, ItemWrite, PageContent): all16 combinations assert complete17-field capability records, exact advertised tool sets and exact full put description for item-only/page-only/both/none. The CP14 negotiation fixture now asserts source-box put ONLY when PageContent is negotiated and retains the original item-only claim and zero-attempt gates when omitted. Missing PageContent denies commands/protocol/ports BEFORE catalog/descriptor/transport, including error serialization. Failure uses the existing capability-only lib:0/empty entries/top-level code8 envelope; SendAsync attempt counter stays exactly unchanged. Synthetic misleading remote bits still cannot earn authenticated delivery evidence.

## Evidence

- Initial gate19/19 green: local/remote success, same-content+1 rewrite, stable ids, invalid batch/no residual edit and stale-head failure; existing native-resource contracts and PB5/5.
- Three cloned actual databases preserve identical starting ids/content. Corrected legacy/local/real-loopback envelopes compare exactly, normalizing ONLY the newly generated successful revision GUID (never arbitrary content/error fields). Cases: success, same content, invalid payload, stale revision, unknown doc/page, trashed, merged. Revision deltas and residual working-session counts are independently pinned.
- A held process-wide SQL writer gate queues native OCR and the actual remote MCP batch in BOTH orders; neither task completes while held. Exactly one wins its in-transaction guard. OCR-first preserves the SAME working draft/native payload and no MCP committed revision; manual-first promotes that same draft,+1 revision, and OCR loses its existing CAS validation.
- Actual failed remote MCP put pauses at cleanup; native writes the same draft in that window; conditional cleanup returns superseded, winner rows/id/current committed revision survive, deletion audit0, owner closes without force-discard, single-holder counters equal with0double release.
- Held-writer begin CAS test advances head before queued begin's transaction: begin fails conflict and creates no draft. Pre-owned manual UI draft stays byte-identical and active after rejected put.

## Gate status

Final wide focused `verify84-59-cp17-page-put-gate-5`: **1698passed,0failed,1pre-existingPTYskip (1699total)**, including **ProjectBoundaryTests5/5**, Core-only contracts, architecture, all source-put/race/CAS/lifecycle/advertisement cases and MCP/remote/CSL/translation/page-map/local-tree regressions. Fixed JetBrains2026.1.4 cleanup/UI-thread gates; rebuild **0warnings,0errors**.

Gate3 found a REAL protocol-entry bug: CallAsync's pre-gate still recognized only itemPut, so page put was rejected generically and queried Catalog for an error revision even though direct commands worked. It now recognizes canonical source page put alongside itemPut, including disabled-tool early rejection. A permanent local/remote REAL-protocol same-content rewrite test asserts success,+1 revision and normal source_revision output. Missing negotiation command/protocol/port gates now all0attempts. Gate4's9failures were stale item-only advertisements (8three-flag cases+1CP14description), superseded by the complete four-flag records/exact descriptions above, not by removing honesty assertions.

No Full; integrating lead owns Full/inspection/commit. Protocol note explicitly records source lifecycle correction on BOTH paths and native-winner cleanup policy.
