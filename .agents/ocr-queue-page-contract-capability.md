# CP20 — OCR-only queue lane contract

## Actual page scope

OcrQueueViewModel is a FOUR-lane page: OCR, Downloads, Translation and Metadata. This checkpoint migrates ONLY OCR. It does not smuggle the other lanes or engine/model configuration into an OCR queue contract. Mixed-lane bulk command ordering and page throttle/visibility/generation/cancellation rules stay in place.

The actual OCR commands on this page are simulated/test enqueue (ids only), start/stop, global/task/local/cloud/provider pause/resume, cancel, retry, list failed/blocked for bulk retry, and clear finished. Normal file/preset/engine-driven document enqueue remains in its current device-owning caller, not newly exposed by this contract.

## Contract / exact reuse

ILibraryOcrQueueUseCases has Core-only task/row/progress/outcome/stage/status DTOs and changed events; ReadAsync and ListTasksAsync; EnqueueTestPagesAsync; Start/Stop; Pause/Resume; Cancel/Retry; ClearFinished.

Local wrapper holds the SAME already-constructed scheduler, calls existing IOcrQueueRowService, and copies the existing native projection/status/progress/finish values. No second scheduler, new SQL, queue state machine or derived status calculation. Task row formatting uses the existing presenter through compatibility overloads, not a second renderer. Original main constructor forwards to typed-source + fake-able owner construction.

The native row presenter and Library shell keep their existing native presentation compatibility; no restricted references are relocated to a new owner. Blocked device feeds/adapter remain nested under the OLD audited queue page owner.

## Read-side effects — traced, not assumed

- HostServices.GetOcrQueueAsync returns Task.FromResult of ((QueuedOcrRunCoordinator)Ocr).Queue. Ocr is already constructed and Queue is a get-only stored field: no lazy start/host initialization/resume/materialization.
- GetOcrQueueRowsAsync constructs the existing row service; no work mutation.
- Scheduler ListTasks/GetQueueStatus lock state and call existing PURE OcrQueueProjection; progress/finish are dictionary reads.
- RowService captures one scheduler snapshot, opens CreateReadConnection and executes SELECT-only title/run progress/outcome reads.
- Contract read spies forbid every method except those reads; task-registry snapshots and durable Library/item/tree/OCR state snapshots stay identical; worker invocation count does not increase. The scheduler's task registry is in-memory, not a newly invented persistent task table.

## Admission/drain

Void controls use the SAME LocalUseCaseExecution counted admission as Result controls, with a generic success marker only. No uncounted command path. A held native void control and a held Result control each block StopAdmission/drain; all later controls and reads are refused; completion preserves native errors and releases exactly the counted lease before disposal. Cancellation/exceptions still propagate through the existing worker/finally.

## Blocked device lanes / capabilities still needed

| Still current/device-owned | Why / capability still needed |
|---|---|
| Download list/details/cancel/retry/clear | Native download service/handles and file/local destination access; needs its OWN download read/control + device file interaction contract |
| Translation list/pause/resume/start/stop/retry/cancel | Separate translation-run read/control contract; not implied by OCR queue control |
| Metadata list/retry/cancel | Separate metadata-run read/control contract; not implied by OCR queue control |
| Non-OCR title lookups and OCR page-label lookup context | Existing bounded item/page reads retained; no N+1/new extractor; future page-composition read ownership must preserve batch/TTL semantics |
| Engine/model/preset configuration + ordinary file OCR enqueue | Device registry/model/path access and existing preset/version workflow; no model path/configuration is transported |

Global/bulk controls still invoke these lanes in their ORIGINAL order locally. Remote OCR denial happens before entering any blocked device lane, Catalog, descriptor or transport fallback.

## Remote / real protocol surface

Authenticated descriptor/client OCR queue capability is FALSE; unavailable port rejects all reads/commands. Actual page commands and direct port calls prove zero SendAsync attempts and zero device-lane acquisitions on denial.

No OCR-queue PAGE MCP or peer entry exists. None is invented here. Existing OCR execution/run protocols elsewhere are NOT this page queue contract. Evidence is actual page commands, port denial and authenticated capability=false, not a manufactured opcode test.

## Tests / audit / counts

Compiled audit was shown to lead BEFORE deletion: gate4 comparison.Added EMPTY, actual `.tmp/architecture/ui-business-dependencies.actual.txt:132–135` contains exactly FOUR page dependencies. Lead approved deleting exactly TEN compiled-ABSENT targets: IOcrQueueRowService, IOcrQueueScheduler, OcrQueueChangedEventArgs, OcrQueueOutcome, OcrQueueProgress, OcrQueueRow, OcrQueueStatus, OcrQueueTask, OcrQueueTaskFilter, OcrTaskProgressReport. Page **14→4**, no additions/exceptions. RETAIN HostServices, DownloadTaskHandle, DownloadTaskService, DownloadTaskStatus for the explicitly blocked device lane. Existing row-presenter and LibraryShell native edges remain unchanged: no owner relocation.

Native isolate gate5: **8/8passed** (four state projections, command effects/errors, deferred identity0, void/result drain pair). Fake contract-only page + read-decorator identity/event regression gate7: **2/2passed** in1s. Permanent10s await bounds and hang diagnostics remain. The decorator wraps ONLY the reader: subscribed control port stays the original instance, and an original-sender succeeded event must still produce its completion report.

DownloadTaskQueueTests' private context fixture is retargeted to the REAL typed + device context; it still starts/finishes a real native download and asserts it is projected even when OCR is unavailable. LOCAL mixed-lane reads/bulk controls continue even if local OCR is absent; only REMOTE denial skips device lanes. No download assertion was removed.

Remote UI isolate CONFIRMED the fixture-lifetime hang: peer/session were declared before headless session, so reverse disposal shut down the dispatcher before async host/session cleanup. Resources now acquire/dispose inside a live headless dispatch, with permanent named10s bounds on setup, every command, HTTP and disposal. The SAME capability/zero-attempt/device-lane denial assertions now pass **1/1 in2s**. NO product code changed to accommodate this fixture. Fake page + identity tests pass2/2; native8/8; existing refresh/reactivity/download/architecture/PB batch **58/58 in14s** with no original throttle/visibility/generation/cancellation assertions removed or shortened. Final combined focused `verify84-59-cp20-ocr-queue-gate-9`: **1178passed,0failed,1pre-existingPTYskip (1179total)**, including **ProjectBoundary5/5**, compiled dependency ratchet with zero additions, Core-only contracts, scheduler/queue/refresh/reactivity/download tests and prior MCP/remote/snapshot/session regressions. Build **0warnings,0errors**; JetBrains2026.1.4 cleanup/UI-thread gates pass. No Full.

### Full-gate follow-up — reflection event fixtures

Lead Full exposed two missed UiViewModelTests fixtures that directly reflected into the now-TYPED private OnQueueChanged handler while passing NATIVE OcrQueueChangedEventArgs. Reflection bypasses the compiler's parameter type check, so this was invisible to a normal build and raised ArgumentException at dispatch. Production already translates once in LocalLibraryOcrQueueUseCases's native event subscription; no production cast or native-args consumer is retained.

The two fixtures now subscribe the actual typed port and emit at the actual native scheduler producer (OnChanged→native Changed→host translator→typed Changed→page). All immediate status bar/Library item/in-place identity assertions remain. A new native-producer→strongly-typed-consumer regression pins exactly ONE native/typed delivery, all task fields, port-as-sender identity, typed handler signature, and unsubscription after drain. No consumers are reverted to native types, no manual DTO shortcut. Follow-up isolate `verify84-59-cp20-event-gate-1`: **4/4passed** (both terminal UI fixtures + failed/succeeded producer→consumer event cases). Follow-up wide `verify84-59-cp20-event-gate-2`: **267passed,0failed,0skipped**, including full UiViewModelTests, queue/native/contract/remote/download isolates, architecture and ProjectBoundary5/5. Build **0warnings,0errors**, fixed cleanup/UI-thread gates pass. No product event translation change was required; both missed reflection fixtures now exercise it. No Full.

Unverified here: interactive use with real local/cloud OCR engines/models and real download/file-picker UX. Those device configuration/file paths are explicitly not migrated. Existing scheduler/row-service/UI fixture coverage and isolated fake-worker operations are exercised; remote queue delivery is intentionally NOT implemented, not an untested advertised feature. No Full; lead owns acceptance Full/inspection/commit.
