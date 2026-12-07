# PdfWorkspace next capability slice (checkpoint 9c-8 source assessment)

Checkpoint10 implements the **manual single-page** subset as one coherent content/edit-lifecycle capability; see [delivery boundary, invariants and retained operations](page-content-edit-capability.md). Document-wide/multi-page reads/operations, native/OCR/render/media/translation remain explicitly outside that group. Application shutdown seals/drains but preserves adopted durable working drafts; it is distinct from switch/orphan discard and does not change the existing owned-host startup abandoned-draft policy.

## Scope and delivered boundary

The starting PdfWorkspace ratchet has 26 implementation references. This checkpoint implements ONLY
committed document Markdown export: one document id plus Source/Translation/Bilingual mode returns
text rendered by the existing TranslationDocumentExporter. The save dialog, destination and file
write remain device-side, with generation/document checks before writing. No edit session or native
page snapshot is opened. Empty/missing/unknown documents and formatter failures fail explicitly.
Local delivery is advertised; the peer descriptor and remote session mask this capability false and
use capability_unavailable without a HostServices fallback. There is no remote export transport.
The two export references are separate from the remaining content/editor/rendering/OCR/plugin work.

The public ILibraryUseCases surface already delivers Catalog, Browse, ItemRead, Changes, Import,
Citations, capture and translator invocation. ItemRead supplies path-free DocumentInstanceIds and
primary-document links; Catalog/Browse supply item selection/identity/watermarks; Changes supplies
session invalidation/resync machinery. None of those delivers page-tree snapshots, editing, revision
history, in-document hit locations, rendering, OCR execution or PDF document translation. In
particular TranslationInvocation is translator capture, NOT the PDF page-translation workflow.

Core IDocumentTreeService/IDocumentTreeEditor and their local implementations already contain the
business operations. They are NOT delivered session capabilities merely because they are Core
interfaces. Wrap those operations once on the Library owner; do not reimplement their policies.

## Recommended next checkpoint: ONE document content + edit-lifecycle capability group

A read-only facade while mutations/readback still use HostServices is the forbidden split. Do not
claim the workspace's content/edit unit migrated until ALL its read, write, cleanup and readback
paths use the same captured Library-owned capability. Rendering/media may remain on their existing
paths and are not part of this group.

### Reads

- Resolve document/page identity and page ordering by document id; current committed revision or
  explicitly requested historical revision; edit-session/draft lookup by session id.
- Return revision-keyed boxes, ordered tree projection, compiled Markdown/preview metadata and
  overlap projection together. Keep the same box/revision/page provenance; no peer filesystem path,
  native buffer lease, PDF handle, decoded image or UI object in the result.
- Read current translation text/status needed by the content panel, including stale/incomplete
  translation markers; distinguish that from executing translation jobs.
- List committed revision history/document commits and their page-to-revision mapping.
- Read the active draft/baseline for dirty detection and leave-guard decisions. Reading alone MUST
  NOT create a working revision or begin an edit session.

### Writes and cleanup

- Explicit BeginPageEdit, including readback of the untouched baseline before UI adoption.
- Existing insert/draw/update leaf, update bbox, move/reorder, delete, indent/outdent, split/merge,
  logical-page insertion and continuation link/unlink operations with their original validation.
- Accept a path-free Core local-OCR candidate/atomic expected-draft replacement when appropriate;
  OCR recognition/rendering/native execution remains outside this capability. Do not pass a raw
  OcrRegionCandidate, immutable preset version, model path or renderer object through the group.
- CommitPageEdit and DiscardPageEdit; clean up a successfully created session if navigation supersedes
  Begin or baseline readback. Cleanup must use its ORIGINAL owner, never reacquire the new Library.
- Revert to a historical revision by creating a new commit, not moving HEAD backward.
- Refresh the same revision-keyed content/overlap/history views after successful mutation; invalidation
  and readback belong to this unit, not an old HostServices side door.

## Ordering and atomicity that must be characterized and retained

1. Capture Library owner, document/page ids and UI generation before work. After EVERY await that
   publishes UI state, recheck workspace cancellation, render generation, page id and (for drafts)
   draft revision/session id. A superseded page must not publish boxes, warnings, Markdown or history.
2. Begin is explicit. If navigation supersedes its response OR the following baseline read, discard
   the orphan on the captured owner before returning. Do not leave a half-adopted edit session.
3. All mutations retain the existing service transactions, tree/sibling/parent validation, continuation
   rules and expected-draft checks. No client-side mutation followed by a later independent persist.
4. Working revision promotion is in-place: TreeRevisionId and BoxIds remain stable when committed;
   status/is_current/committed_at and downstream indexing/publication retain their existing atomic
   ordering. History is append-only. Revert creates a new revision whose parent is the former HEAD.
5. Pending drawn bbox/split/OCR candidate/merge UI state blocks commit with the current message.
   A failed commit/discard keeps the edit session and draft intact. Only successful commit/discard
   clears session state. Dirty detection compares the same captured baseline/fingerprints.
6. Snapshot boxes, Markdown and overlap policy basis must refer to the same revision. Preserve cache
   invalidation and readback order; do not let a mixed-revision convenience DTO conceal separate reads.
7. Session close stops admission and drains accepted work. Cancellation/disconnection is NOT proof a
   write was rolled back: retries/readback must use session/revision identity, not blind duplicate writes.
8. Characterize existing failure presentation (including helpers currently displaying empty content
   for failed reads) before changing it; explicit transport errors must not silently become success.

## Evidence required before accepting that group

- Contract-only read/construct test: no Host graph, no database dependency in the UI test, no edit or
  rendering/snapshot side effects from reads. Unavailable sessions fail explicitly with no fallback.
- Delayed A/B page and Library-switch races at snapshot, Begin, baseline, mutation, commit, history
  and revert awaits: stale results cannot publish; orphan Begin gets exactly one owner-bound cleanup.
- Full begin → baseline → each edit family → readback → commit/discard parity against existing services,
  including same error codes/messages and stable ids through in-place promotion.
- Failure injection for validation and writes: no partial tree/HEAD/history/index publication, no UI
  teardown on failed commit/discard, and edits during an await are not lost by stale responses.
- Expected-revision/draft conflicts, overlapping requests and close/drain tests; cancellation after a
  successful write must support truthful readback instead of an automatic duplicate mutation.
- Revision/Markdown/overlap consistency, continuation links, split/merge ordering, historical-view
  restrictions and append-only revert tests. Pin pending UI-state save guards and leave prompts.
- Existing PdfWorkspace edit-navigation/reactivity/link/search/translation/tab tests, tree editor,
  page-tree revision/history/continuation/overlap tests, ProjectBoundaryTests and exact compiled ratchet.
  Native rendering/media suites remain relevant regressions, not evidence that those paths migrated.

## Explicitly outside the next group

PDF preview rendering/prefetch/native PdfPagePixelBufferLease lifetime, physical file-asset resolution,
media/image loading, OCR presets/default routing/queue/run coordination and recognition, document
translation job execution, MCP plugin mounting/view discovery/resource routing, UI navigation/dialogs
and device reading/font preferences. Each needs its own correctly owned capability, not extra fields
on the content snapshot. The next group must not pretend to remove all remaining implementation refs.

## Sources inspected

- [Session capability surface](../src/Patchouli.UseCases/LibraryUseCases.cs)
- [Item/document identity projection](../src/Patchouli.UseCases/ItemRead/LibraryItemReadUseCases.cs)
- [Workspace content snapshot and generation guards](../src/Patchouli.UI/ViewModels/Ocr/PdfWorkspaceViewModel.cs#L3077-L3140)
- [Begin and orphan cleanup](../src/Patchouli.UI/ViewModels/Ocr/PdfWorkspaceViewModel.cs#L4185-L4227)
- [Commit/discard ordering](../src/Patchouli.UI/ViewModels/Ocr/PdfWorkspaceViewModel.cs#L4334-L4382)
- [Existing tree/edit contracts and in-place commit semantics](../src/Patchouli.Core/Documents/IDocumentTreeService.cs)
- [Existing export formatter](../src/Patchouli.Host/Translation/TranslationDocumentExporter.cs)
