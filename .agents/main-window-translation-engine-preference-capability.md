# CP22 — handoff first; translation-engine preference seam second

## A. Handoff completed before production edits

`.agents/ui-boundary-remaining-handoff.md` partitions the post-CP21 remaining43 MainWindow edges into12 ordered candidate slices, with targets, ownership/contracts, blockers, invariants/tests and exact focused/Full/inspect built-F# commands. It includes both paid lessons: drive actual native producers rather than reflect native args into typed consumers; acquire/release headless resources inside a live dispatch. Keep its count/status current as slices land.

## B. Smallest settings/presentation slice

Target ONLY MainWindow→Patchouli.Llm.TranslationAppSettings: Main43→42, settings/presentation12→11, subject to compiled audit. No session/bootstrap or LibrarySettingCoordinator work.

Existing IDeviceAppSettingsOwner gains exactly:
- `string? PresentedTranslationEngineId { get; }` — reads the SAME explicitly presented legacy view; no normalization/default inference.
- `Task<SettingsSaveResult> SaveTranslationEngineAsync(string engineId, CancellationToken)` — one field patch, not a whole Llm draft save.

Existing AppSettingsPresentationOwner reads Current at call time and builds exactly the former `current with { Llm = current.Llm with { Translation = current.Llm.Translation with { EngineId = engineId } } }`. It invokes SAME UpdateAndSavePresentedAsync, SAME Llm category, SAME UpdateDevice→CaptureCurrent→SaveImmediately→RefreshPresentedFromCurrent order. Read-scope/metadata-overlay inputs are irrelevant for this category-only Llm patch: all non-Llm fields merge from Current and cannot be copied from a Library overlay. No second store, normalization, validation, write pipeline, worker or drain lifecycle.

## What remains in MainWindow

Blank/explicit-unavailable engine normalization, empty-id rejection, current-library/generation checks, metadata-only catalog listing and revalidation, stale/nonselectable rejection/error text, post-save generation check, menu checks and success/failure reporting. Existing callbacks and order are unchanged. No new UI owner or relocated policy.

The existing MainWindow presentation-owner factory's Action<LlmAppSettings> credential callback stays EXACTLY where it is. It legitimately pins LlmAppSettings after this slice; do not delete its baseline line merely because the menu no longer reads native Llm settings.

## Evidence

New contract tests construct the existing owner over a fake store without MainWindow/Library/database. They pin:
- Presented read intentionally diverges from authoritative Current; field-only save uses Current and preserves the ENTIRE rest of the device/Llm/translation snapshot, including newer model/language/UI edits.
- Held immediate save: Current capture is visible before await, but no presentation notification happens early; commit precedes refresh. A newer edit while save is held survives post-save presentation refresh.
- Exact original save failure/result, no false commit/rollback, dirty Current retained and refresh still occurs after failure.
- Empty/blank/explicit unavailable raw choices are not normalized by the owner; policy stays in MainWindow.
- Cancellation token passes through with the existing pre-save capture and without a new refresh/finally behaviour.

Whole existing AppSettingsPresentationOwnerTests and OcrPresetMenuTests accompany the new isolate; existing catalog/generation/stale/preserve-other-fields tests must stay unchanged.

## Blocked remainder

Settings/presentation11: **AppRuntimeOptions** (remember/path/default/log/sync-root policy), **MinerUAppSettings** (model/polling + ordered credential/settings workflow), **OcrEnginesAppSettings** (device paths/models + child/native save signatures), **LlmAppSettings** (the retained factory callback), **AppSettingsStore/IAppSettingsStore/AppSettingsCommittedEventArgs/PatchouliAppSettings** (legacy public/presented/store/dirty/category/notification surface), **SyncAppSettings/DeviceRootBindingAppSettings/LibrarySettingCoordinator** (cross-owner synchronization, physical bindings, materialization/atomicity). Device paths can be in device contracts; NOT in Library contracts.

Other31 unchanged: session/bootstrap/listeners12, device tooling/processing menus13 and import/watch6. Exact targets/reasons are in the handoff. Particularly, OCR menu refresh FIRST WRITES managed defaults then reads presets; never disguise it as a pure read.

## Audit and counts

Compiled audit BEFORE deletion: gate1 Added0, actual MainWindow42targets(lines71–112), ONLY TranslationAppSettings absent; LlmAppSettings105, HostServices77 and all blocked remainders retain. Lead reviewed/accepted, then deleted ONLY the single TranslationAppSettings line: **43→42** (settings12→11). No owner relocation/new exception.

Initial audit gate55passed/1expectedstale-baseline failure. Final wide `verify84-59-cp22-engine-gate-2`: **2163passed,0failed,1pre-existingPTYskip (2164total)**, including all settings/presentation/menu/UI/native translation/device/queue/MCP/remote/snapshot/architecture and **ProjectBoundary5/5**. Build **0warnings,0errors**; JetBrains2026.1.4 fixed cleanup/UI-thread gates pass. No existing assertions weakened; no session/bootstrap or LibrarySettingCoordinator change. No Full; lead owns Full/inspection/commit.
