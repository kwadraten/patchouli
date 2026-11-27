# CP19 — Snapshot page publish/status contract and honest blocked device paths

## Boundary checked before migration

The complete SnapshotViewModel and SyncCenterPage XAML were inspected. The page NEVER renders publish ManifestPath, CurrentPointerPath or shard paths: it only checks success, displays the existing fixed message, then refreshes status. Therefore the path-free publish result drops only UNUSED fields. Device export/package-manifest/copy destination inputs remain exactly where they were; keep-copy's successful output path remains device-side too.

A snapshot is Library data written to a device-chosen root. The configured binding and runtime/staging/sync/output paths remain in the existing device binding store/coordinator. No path-bearing Library DTO, opaque package/plan handle, new packager, new SQL or duplicated validation is introduced.

## Smallest delivered Library surface

ILibrarySnapshotUseCases has ONLY:

- GetStatusAsync(CancellationToken) → SnapshotPageStatus: same rendered operation state, Library id, opaque binding id/availability, remote snapshot id, local publish/apply/seen/lineage ids/state/error/time, warnings.
- PublishAsync(CancellationToken) → SnapshotPublished(snapshot id, logical generation, warning).

Local wrapper calls the SAME SnapshotSyncCoordinator methods once and preserves failures/conflicts/details. It owns admission/drain only. Status mapping removes only the unused manifest/path graph; enum-name equality and exact fields are pinned. Publish validation, logical-root validation, lock/activity, publisher, lineage save and failure order remain entirely in the existing coordinator.

## Owner / ratchet honesty

The page is constructed from a typed ILibraryUseCases source + a device/presentation owner, not MainWindow. Its owner supplies modal/activity/device summary/context/log/conflict callbacks. A fake in-memory coordinator/store and fake owner construct and exercise it without MainWindow, HostServices or database.

A standalone UI owner wrapper was explicitly REJECTED: the architecture ratchet scans ALL UI owners, so relocating restricted references to a new wrapper would grow the allowed surface rather than remove coupling. The device adapter/interface stays nested under the EXISTING audited SnapshotViewModel owner. Its unchanged package/plan path still legitimately references HostServices; that edge is retained and reported BLOCKED, not counted as freed.

## Remaining blocked interactions — intentionally unchanged

| Interaction | Why still device-local | Capability/ownership still needed |
|---|---|---|
| Export package | Caller chooses output directory; result contains package/manifest/shard paths | Device package export owner + local file destination interaction |
| Open package | Caller chooses manifest; coordinator validates/stages files and returns path-owning plan | Device package read/staging and import-plan lifecycle owner |
| Check current sync root | No input path, BUT result owns the same staging/branch plan paths | Same incoming-plan/staging owner; cannot expose the current result as a Library DTO |
| Resolve conflicts | Immutable reviewed plan includes branch/staging paths and fingerprints | Owned plan/conflict action capability, not a copied validation pipeline |
| Apply inspected plan | Uses that device-owned plan and runtime binding | Plan freshness/confirmation + Library mutation admission with device staging ownership |
| Discard incoming | Deletes only the owned staging/branch content | Device plan cleanup ownership |
| Keep separate copy | Explicit destination path and successful output path | Local copy destination + plan cleanup owner |

All these still use their original SnapshotSyncCoordinator operations and original messages/order. They are NOT declared migrated simply because the view model has a fake-able owner.

## Remote / real surface

Snapshot is FALSE in authenticated peer descriptor and client capabilities; default/unavailable port fails capability_unavailable. Actual Refresh/Publish page commands and direct port calls have zero HTTP SendAsync attempts (no Catalog/descriptor/revision fallback and no device store/log call on capability denial).

**No snapshot MCP or peer entry exists.** No protocol/opcode/tool was invented for this UI checkpoint. Protocol evidence is truthful authenticated capability=false and no snapshot route, not a manufactured RPC test. Future snapshot transport needs its own negotiation/path-ownership checkpoint.

## Tests / behaviour evidence

- Real configured coordinator publish via the local contract: existing snapshot/current pointer + saved lineage/generation; native and projected status fields agree.
- Real existing coordinator failure: exact validation code/message unchanged, no published current pointer; no duplicated validation in the wrapper.
- Existing device export→validate→inspect→review conflicts→explicit apply round trip: same packager/importer, package has no current.json, sync current is NOT republished. A genuine recipient device binding avoids an unrelated producer current pointer. Re-imported same-id content conflicts are resolved via the SAME coordinator `keep_local` / `keep_local_without_incoming` actions as existing SnapshotTests; each conflict remains in the plan with status Resolved (not removed), then explicit apply succeeds. Export/import/plan review remain blocked from Library contracts.
- Fake-store view model: no MainWindow/HostServices/DB; all rendered status fields/text and enum values match. Publish modal→coordinator→modal completion→log→status ordering is pinned for success AND failure.
- Blocked device export/package paths pass unchanged to existing coordinator; existing validation errors remain; current-root inspection stays device-side. Library method signatures take only CancellationToken; serialized projections contain no sentinel device path.
- Remote actual page commands, unavailable port and authenticated descriptor capability=false; zero attempted transport even for errors, no local fallback.

## Audited baseline / gate status

Compiled audit BEFORE editing the baseline (gate4): `.tmp/architecture/ui-business-dependencies.actual.txt:290–301` contained EXACTLY12 SnapshotViewModel dependencies, and comparison.Added was EMPTY. Lead reviewed this per-line evidence before deletion. Page **19→12 (−7)**; the same busy-state consumer also freed ONE MainWindow enum edge (total −8, no additions).

| Old baseline line / removed target | Compiled evidence / why genuinely freed |
|---|---|
|300 PatchouliAppSettings|ABSENT; device name/id supplied as scalar owner callback, no setting graph returned to page|
|301 SyncAppSettings|ABSENT; same device scalar callback, not a relocated restricted settings type|
|308 SnapshotCurrentPointer|ABSENT; page reads only remote snapshot id from path-free status, never manifest path|
|314 SnapshotPublishResult|ABSENT; same publish result projected to id/generation/warning; unused paths/shards dropped|
|315 SnapshotSyncLocalState|ABSENT; exactly rendered state/ids/error/time represented by Core-only local status DTO|
|316 SnapshotSyncOperationState|ABSENT; Core-only typed enum, names/values pinned against native enum|
|317 SnapshotSyncStatus|ABSENT; path-free page status DTO, no native status/path graph exposed|
|Main111 SnapshotSyncOperationState|ABSENT; its six busy-state pattern cases now consume that SAME typed page enum|

ALL12 remaining entries are PRESENT in compiled graph and RETAINED: HostServices; BranchDocumentInstanceSummary; BranchImportPlan; BranchItemSummary; ISnapshotSyncCoordinator; SnapshotApplyResult; SnapshotContentResolutionPlan; SnapshotExportRequest; SnapshotExportResult; SnapshotIncomingPlan; SnapshotIncomingRequest; SnapshotIncomingSource. HostServices remains needed by the explicitly blocked nested device adapter. No new restricted owner/exception was added; relocation was rejected.

Gate4:230passed,2failed/232. One expected stale-baseline failure confirmed this removal; the other exposed a fixture error: it tried to apply an exported package while an unrelated producer current pointer was bound. The coordinator correctly rejected it. The success fixture now uses a genuine recipient device binding (no unrelated current pointer), with inspect/apply observing the SAME freshness state. A separate real current-inspect→advance-current→apply test pins exact `snapshot_plan_superseded` rejection and verifies no LastApplied/current rollback. NO product freshness/validation rule changed. Gate5 also correctly rejected the seeded recipient's unresolved same-id/primary conflicts; the fixture now uses the existing coordinator review actions and asserts those conflicts are Resolved and still present before apply. No conflict list was cleared or validation shortcut added.

Final wide focused `verify84-59-cp19-snapshot-gate-7`: **1078passed,0failed,1pre-existingPTYskip (1079total)**, including **ProjectBoundary5/5**, compiled dependency ratchet, Core-only contract boundary, snapshots/package/conflict/freshness tests and MCP/remote/Library session regressions. Build **0warnings,0errors**; JetBrains2026.1.4 cleanup/UI-thread gates pass. Actual source baseline remains page19→12 and Main−1 with zero additions.

Unverified here: interactive native file-picker/dialog UX against a real user sync root (unit fake/modal + isolated real filesystem coordinator are exercised); remote snapshot publish/package transport is NOT implemented, not an untested delivered feature. Blocked path/plan interactions intentionally retain their original implementation and restricted edges. No Full; lead owns acceptance Full/inspection/commit.
