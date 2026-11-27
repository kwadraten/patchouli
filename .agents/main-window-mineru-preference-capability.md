# CP23 — one pure-device MinerU settings slice, stop at green

CP22 lead Full approved6244ordinary+223UI+272compiled-extension,0fail. This checkpoint targets ONLY MainWindow→MinerUAppSettings (42→41 candidate). No LlmAppSettings/HostServices/bootstrap/sync/materialization changes. RenderCacheAppSettings is ALREADY absent from the current compiled baseline; there is no deletion to manufacture.

## Contract

Existing IDeviceAppSettingsOwner gains:
- `DeviceMinerUModelPreferences PresentedMinerUModelPreferences` (ModelVersion, PollingTimeoutSeconds only).
- `MinerUConfiguration CreateMinerUConfiguration(string token)` delegates to SAME native presented.MinerU.ToConfiguration helper; caller-owned token is not saved or exposed in preference DTOs.
- `SaveMinerUModelPreferencesAsync(pair, cancellationToken)` patches ONLY the selected pair into Current and calls SAME category MinerU UpdateAndSavePresentedAsync/CaptureCurrent/SaveImmediately/Refresh pipeline.

All other native MinerU fields remain owned by existing device settings. The authoritative SettingCatalog explicitly classifies `mineru` as DeviceLocal/DeviceOverride (SettingsSyncModels.cs:64), not LibrarySnapshot. This is not a Library contract or a remote capability. No new owner, writer, normalization, model validation or drain lifecycle.

## Deliberate stale-presented correction

Previously MainWindow built the whole MinerU record from PRESENTED settings; a newer Current endpoint/IsOcr/table/formula edit arriving after UI capture could be restored to stale values. Lead explicitly approved correcting this to a Current-based TWO-field patch. Other settings/endpoint/flags now survive. The protocol note records the correction, not a claim of byte-for-byte preservation of the old clobber bug.

Test captures presented model pair, updates Current BaseUrl/IsOcr/EnableTable/EnableFormula plus another Llm setting, then saves the captured pair. Compare the ENTIRE Current/saved snapshot against original Current with ONLY model/timeout changed. Hold persistence, make another Current endpoint edit, release, assert commit-before-refresh and the newer edit survives presented refresh. CaptureCurrent remains visible before await; no early notification.

## Workflow stays in MainWindow

`vlm`/`pipeline` validation and exact text; token whitespace handling; existing credential persistence; presented reload after token save; token-persist → settings-save → credential UI/report order; model-only success/failure reporting. No credential location/operation is migrated. Settings failure still leaves an already persisted token in its existing store and does not publish credential UI success. **Shell/FirstRun, dialogs and their native MinerU settings accesses still use the OLD path until their own slices; this checkpoint does NOT migrate the whole MinerU surface.**

New real-host/headless tests hold settings persistence and inspect the real credential service: trimmed token already saved, Shell/FirstRun credentials unchanged until release, then success publishes; failure reports original settings error and preserves old credential UI. Owner tests pin exact failure/dirty state, no false commit, cancellation capture/no new finally-refresh and SAME native configuration projection without saving the supplied token. Resources acquire/dispose inside live dispatch.

## Blocked remainders

- **HandoffRuntimePreferences/AppRuntimeOptions:** Main uses remember/default/database/log/sync roots to drive startup/materialization; do not force this into a preference-only scalar in CP23.
- **OcrEnginesAppSettings:** device configuration, but public native save signatures/child callers, adapter validation and selection/menu notifications still need their coherent slice.
- **SyncAppSettings/DeviceRootBindingAppSettings/LibrarySettingCoordinator:** cross-owner synchronized data, physical device bindings, materialization and atomic ordering remain blocked. Not pure device preference writes.
- **AppSettingsStore/IAppSettingsStore/AppSettingsCommittedEventArgs/PatchouliAppSettings:** dirty/revision/category/commit/public legacy view surface remains; no substitute store.
- **LlmAppSettings:** existing Main factory Action<LlmAppSettings> callback untouched and legitimately retained. **HostServices** untouched.
- Other device/import/watch/bootstrap targets retain their existing reasons in the handoff. OCR menu refresh writes managed defaults before preset reads; NEVER a pure-read contract.

## Audit / gates

Compiled audit BEFORE deletion: gate1 Added0, actual MainWindow41 targets(lines71–111), ONLY MinerUAppSettings absent; HostServices77/LlmAppSettings104 and all blocked remainders retained. Lead reviewed/accepted, then deleted ONLY that single baseline line: **42→41** (settings11→10). No owner relocation/new exception. RenderCacheAppSettings already absent, not counted.

Gate1:43passed/1expectedstale-baseline failure. Final wide `verify84-59-cp23-mineru-gate-2`: **2329passed,0failed,1pre-existingPTYskip (2330total)**, including settings/MinerU/credentials/real component dialogs/UI/native translation/device/queue/MCP/remote/snapshot/architecture and **ProjectBoundary5/5**. Build **0warnings,0errors**; fixed JetBrains2026.1.4 cleanup/UI-thread gates pass. Existing assertions retained. STOPPED at this first green boundary; no additional candidate migration. No Full; lead owns acceptance Full/inspection/commit.
