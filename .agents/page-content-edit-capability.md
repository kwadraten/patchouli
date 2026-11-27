# Checkpoint 10 — coherent manual page content/edit capability

## Boundary

`ILibraryUseCases.PageContent` is one page-scoped manual content/edit group. It reads a revision-keyed snapshot (boxes, existing compiler's parsed Markdown/source map, existing overlap projection), begins an edit **with its untouched baseline**, supplies the workspace's eleven manual editor operations, commits, discards, reverts, lists page history, and owns orphan cleanup and shutdown/drain. It does not expose HostServices, native/render leases, files, or a second formatter. Reading/constructing it does not begin editing.

The local implementation owns request admission plus the **entire edit lifetime**, not merely each HTTP-like request. A Library switch first rejects admission, drains accepted requests, then discards still-open owned edits before services/Library disposal. **Application shutdown is different**: it seals admission/publication and drains, but preserves adopted working rows and payloads. The UI explicitly acknowledges adoption after its stale-result guards; manual writes also establish adoption. Unadopted/failed Begin results are still orphan-cleaned exactly once. First close intent wins deterministically: switch→shutdown cannot re-preserve deleted drafts; shutdown→switch cannot later delete the retained working rows, including after the one teardown task has completed. The Core seam's default for implementations without manual drafts merely invokes ordinary `DisposeAsync`; it does not invent draft storage/preservation. Cleanup uses the original owner, is idempotent after a successful discard, and reports a cleanup failure rather than pretending an orphan was removed. Commit failures retain the same working revision and prior committed head. Cleanup owns a worker boundary even after ordinary admission has stopped. Caller cancellation may stop waiting before cleanup admission, but admitted cleanup deliberately passes `CancellationToken.None` to the existing atomic transaction: it either fully deletes the working revision/boxes or returns failure with the prior working state intact, never marks a half-discarded session ended. A real abort trigger after the revision delete pins rollback of the earlier box delete; a delayed cleanup pin cancels the caller after admission and still requires exactly one complete discard.

**Durability is NOT a recovery guarantee.** The pre-existing owned-host startup policy separately discards abandoned manual revisions (`DocumentTreeServiceTests.New_owned_host_recovers_manual_drafts_and_preserves_other_revisions`). CP10 does not alter or claim to fix that policy. The shutdown regression pin proves rows/payloads survive clean shutdown on a fresh connection and the old capability is sealed; it deliberately does not start a new owned Host or claim the UI restores the draft on next launch.

Only local delivery is advertised. The optional `PageContent` capability bit defaults false and is omitted when false for version-1 descriptor compatibility. Both descriptor and remote session explicitly mask it false. The remote port returns `capability_unavailable` without transport or local fallback.

## Shared manual/OCR draft identity and CAS

There is intentionally **one Core PageEditSessionId and one DraftRevisionId**, not a second draft or an OCR wrapper session. Native `LogicalPageOcr.RunPageEditAsync` and its internal CAS apply remain on their original path. Native recognition/execution bodies are unchanged.

A Host/Infrastructure-only expected-draft lease carries the last observed/manual-written box set into the **existing SQLite transaction**. `DocumentTreeService.MutateWorkingAsync`, the custom `SetContinuationAsync` transaction, and `CommitPageEditAsync` compare the already-loaded revision/document/page identity plus exactly the same `SequenceEqual` stored-box comparison as the existing native OCR CAS, before validation or writes. This includes empty drafts: equality of two empty box sets is not a substitute for matching the revision/document/page tuple. There are **two draft-mutation transaction entry points**: generic `MutateWorkingAsync` and custom `SetContinuationAsync`, both calling the **same expectation helper**. Commit is a separately guarded lifecycle publication transaction. A future third mutation transaction must join that helper/capture protocol rather than silently bypass it. No outside-transaction read-then-write window is substituted. The existing writer transaction captures the rows actually written **in the reader's existing canonical document order (`InDocumentOrder`)**, so middle insertion/reordering followed by another command does not conflict with its own writes, and sequential manual actions do not silently adopt an intervening native write. This reuses the existing ordering policy and adds no SQL/readback window.

- OCR first: an old manual mutation/commit returns `page_edit_stale_draft` and writes nothing. This is distinct from `validation_failed`, `not_found`, and `page_edit_session_ended`, and remains a stable code for future MCP adapters.
- Manual first: native OCR fails with its existing validation error/message, unchanged.
- After discard/end: manual requests are rejected; existing native CAS can reject the ended/discarded Core session.

Snapshots carry owner-local publication stamps; newer reads, mutations, known conflicts, discard/commit/revert and shutdown invalidate old responses. Explicit historical reads are distinguished from accidentally requesting an obsolete current revision. Draft readback verifies it did not assemble boxes/Markdown/overlaps across a native replacement. UI publication also checks captured Library owner epoch, page/render generation, draft identity and capability stamp; stale Begin responses discard on the original owner.

## Acceptance tests

All new backend cases are in `tests/Patchouli.Tests/PageContentUseCaseTests.cs` as a partial of the existing real-store `DocumentTreeServiceTests` fixture (no second database fixture/policy implementation).

| Invariant | Pin |
|---|---|
| 1. Old revision/ended Library/session results never apply | `Page_group_manual_first_preserves_existing_OCR_CAS_error_and_rejects_ended_session`; `Page_group_commit_failure_is_atomic_and_success_promotes_one_revision_with_stable_ids`; `Closing_an_adopted_session_rejects_all_late_responses_and_cleans_the_same_core_identity`; UI `Manual_content_response_cannot_publish_after_newer_revision_ended_session_or_Library_switch` (three cases) |
| 2. Failed/abandoned sessions discarded exactly once, no history leak | `Failed_baseline_cleans_orphan_exactly_once_and_creates_no_history`; `Library_close_or_cancellation_during_baseline_drains_and_discards_exactly_once` (two cases) |
| 3. Atomic commit, stable ids, unchanged draft and committed head after failure | `Page_group_commit_failure_is_atomic_and_success_promotes_one_revision_with_stable_ids` (real SQLite abort trigger, then successful one-revision promotion) |
| 4. Exact baseline including Markdown and overlaps after discard/revert | `Page_group_discard_and_revert_restore_baseline_markdown_boxes_and_overlap_state` (nonempty overlapping baseline, changed draft, discard, later commit and append-only revert) |
| 5. Admission/drain covers full lifetime | `Library_close_or_cancellation_during_baseline_drains_and_discards_exactly_once`; `Closing_an_adopted_session_rejects_all_late_responses_and_cleans_the_same_core_identity`; `Switch_discards_but_shutdown_seals_and_preserves_adopted_durable_working_payload` (two cases); `App_shutdown_preserves_uncommitted_working_payload_on_fresh_connection_and_seals_old_capability`; existing workspace shutdown test retains both durable draft survival assertions (no startup recovery) |
| 6. No manual VM Host graph operations | `Manual_workspace_members_never_reach_the_Host_service_graph` enumerates all 21 migrated read/write/lifecycle members; UI stale-response cases assert no runtime database is opened; existing Core-only exact interface-contract test includes the typed group |
| Cleanup cancellation / rollback | `Admitted_cleanup_ignores_caller_cancellation_completes_transaction_and_discards_exactly_once`; `Failed_cleanup_reports_failure_and_rolls_back_already_deleted_boxes_before_retry` |
| First close intent and default fallback | `Host_session_first_close_intent_deterministically_wins_for_switch_and_shutdown` (both orders, repeated opposite intent after completion); `Core_shutdown_default_for_session_without_manual_drafts_is_exactly_ordinary_disposal` |
| Canonical self-write expectations | `Sequential_manual_reorder_and_middle_insert_use_canonical_written_rows_without_readback` reuses the reader's existing document-order projection for captured writes and pins insert-middle → bbox → reorder → leaf → commit, with no intervening readback. |
| Every transaction entry point | `Continuation_custom_transaction_checks_the_same_CAS_and_captures_rows_for_the_next_manual_write` checks the second write entry point with real insert/update/delete audit triggers (zero rows written on stale continuation), unchanged box state, then valid continuation + next manual write without readback. `Empty_draft_CAS_pins_the_same_revision_document_and_page_columns_as_native_OCR` (three mismatches) checks identity even with no boxes. Future independent writer transactions must call the shared expectation helper and capture the written rows too. |
| Shared-draft OCR-first | `Page_group_OCR_first_rejects_stale_manual_inside_transaction_without_writes` |
| Shared-draft manual-first | `Page_group_manual_first_preserves_existing_OCR_CAS_error_and_rejects_ended_session` |
| No read-triggered edits/native snapshots | `Page_group_construct_and_committed_read_never_begin_an_edit_or_open_a_native_snapshot` |
| Descriptor/remote parity, no transport/fallback | `DocumentExportCapabilityTests.Local_export_is_not_advertised_by_peer_or_remote_and_unavailable_requests_do_no_transport_or_fallback` now also asserts PageContent local=true/descriptor=false/remote=false and unavailable read/begin with unchanged request count |

## Explicitly retained old paths (not delivered by this group)

| Interaction | Capability it needs |
|---|---|
| ChapterSidebar document-wide ordering/chapters and tree reads | Document structure/navigation and multi-page content/commit capability |
| `CreatePageOcrPlanAsync` and document OCR planning | Document OCR planning / page-order and multi-page read capability |
| Cross-page continuation source discovery/labels (the two loops plus their legacy box-loader helper) | Document-wide continuation/navigation read capability; the actual single edited page link/unlink mutation is in PageContent |
| Whole page-edit OCR button, recognition **and its internal CAS apply** | Native/OCR execution capability; unchanged operation deliberately shares the Core draft and can reject ended/discarded sessions |
| Rendering, preview raster/native buffers, render leases/prefetch, source fingerprint/file release | Rendering/media/native lifetime capability |
| Region OCR recognition and candidate production | OCR execution capability; accepting a path-free Core candidate is a manual leaf mutation delivered here |
| PDF/document/page translation execution and translation panel state | Document translation/readback capability, not translator capture |
| Document-wide/multi-page operations and commits | Document content/edit capability spanning page ordering, atomic multi-page publication and history mapping |
| Media/plugin/native execution and device preferences | Their separately owned capabilities; not extra fields on the manual page snapshot |

## Gate triage (no assertions weakened)

1. Old UI-host overlap call source assertion → owner transaction/read source assertion, retaining exact revision/page/policy key and lazy provider + invalidation.
2. Old overlap projection source-file assertion → the whole owner read method, retaining the no render/fingerprint/file-resolution rule.
3. Initial shutdown cleanup change → **rejected/reverted**, replaced with explicit app shutdown preserve vs switch/orphan discard, real fresh-connection payload tests and first-close-intent order tests. Startup abandoned-draft policy unchanged, not a recovery guarantee.
4. Synchronous box-loader test hook → its original worker boundary preserved; heartbeat threshold unchanged.
5. Edit-navigation fixture raw-editor simulated manual write → typed PageContent manual write, still without touching workspace box caches; leave guards must still query the draft. Raw foreign/native writers are separately pinned as CAS conflicts.

The UI-thread execution fixture additionally caught SQLite in post-admission cleanup even when all individual cases passed. Fixed in the owner (`DiscardCoreAsync` worker), not in the VM or fixture; collection cleanup must be green as part of the recorded gate.

## Focused gate / ratchet

Final recorded gate `verify84-59-cp10-page-gate-9`: **485/485 passed, 0 failed, 0 skipped**, including PdfWorkspace, page content, document/box tree, continuation, cancellation, overlap projection, LibrarySession, LibraryDeviceRuntime, application shutdown, contract/remote capability, ProjectBoundaryTests and architecture. Both UI-thread collection cleanup gates are clean. Fixed-profile JetBrains2026.1.4 cleanup and rebuild: **0 warnings, 0 errors**.

`.tmp/architecture/cp10-proof.fsx` verifies the compiled actual dependency dump against the checkpoint-start baseline and current baseline: **310→310, 0 added, 0 removed**, no allowlist widening; PdfWorkspace retains24 implementation types for the explicit blocked paths. It also proves the native OCR UI/Core bodies and blocked document-wide members unchanged after newline normalization, and all four other Pdf partials unchanged. No Full is run by this agent; lead owns Full acceptance. Existing layout source assertions are deliberately retargeted from UI Host access to the new owner, preserving revision-keyed lazy overlap/no-source-file rules. The edit-navigation fixture now simulates manual writes through PageContent while leaving UI box caches untouched; it no longer accidentally simulates the separately guarded native/foreign writer. The initial shutdown assertion change was REVERTED: clean app shutdown preserves both adopted durable working drafts. Separate pins distinguish switch/orphan discard from shutdown seal+preserve and verify a real uncommitted payload through a fresh connection; owned-host startup abandoned-draft policy remains unchanged and is not a UI recovery guarantee.
