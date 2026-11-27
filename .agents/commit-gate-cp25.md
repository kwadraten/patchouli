# CP25 — commit-gate inspection repair only

No feature/extraction work, production code, baseline, suppressions or added exclusions. Normal solution build ran BEFORE inspection. Both inspections use `dotnet fsi scripts/inspect-code.fsx -- --use-existing-build` (JetBrains2026.1.4; --no-build + PatchouliUseBuiltExtensionAssembly=true), not F# source analysis. Existing caches/bin/obj reused; no clean artifact directory was needed/created. The recurring filesystem-watcher Temp-folder diagnostic is benign and analysis completed.

## Before — reported to lead BEFORE source edits

Preserved [.tmp/cp25-inspect-before.sarif](../.tmp/cp25-inspect-before.sarif), [summary](../.tmp/cp25-inspect-before.summary.json), [normal build](../.tmp/cp25-build-before.log), [inspect log](../.tmp/cp25-inspect-before.log). Lead independently confirmed the same blocking filter/counts.

7682 total findings; **4 blocking**, all **AccessToDisposedClosure**. Zero level-error, CSharpWarnings, XAML errors/possible-null, AccessToModifiedClosure, AsyncVoidMethod/Lambda, EmptyGeneralCatchClause, PossibleMultipleEnumeration, ObjectDisposed or SYSLIB1054 blockers. Normal solution build0warnings/0errors.

## Four capture/assertion edits — only two test files

1. [MinerUPreferenceContractTests](../tests/Patchouli.Tests/MinerUPreferenceContractTests.cs), original line106: take immutable CancellationToken VALUE before the Func<Task>; lambda and equality assertion use that value, not the disposable CancellationTokenSource.
2. [TranslationEnginePreferenceContractTests](../tests/Patchouli.Tests/TranslationEnginePreferenceContractTests.cs), original line106: identical token-value capture. Cancellation propagation/pre-save capture/no-refresh assertions remain.
3. MinerU original line144: move Shell's old-token assertion OUT of the stored SaveHook into the live dispatch test immediately after entered.Task and operation.IsCompleted=false, BEFORE releasing held persistence.
4. MinerU original line145: move FirstRun's old-token assertion to the same held-save boundary. The callback no longer captures disposable MainWindow. This preserves the token→settings→UI ordering claim; it does not delete the assertions or replace them with pre-operation snapshots.

All Current/full-snapshot/two-fields-only/commit-before-refresh/newer-Current-during-await survival assertions remain intact. Real producer/credential service paths remain; resources still acquire/release inside live dispatch. No structural change was needed.

## After / focused verification

Normal solution rebuilt **0warnings/0errors**. Reinspection in SAME built-F# mode passed; preserved [.tmp/cp25-inspect-after.sarif](../.tmp/cp25-inspect-after.sarif), [summary](../.tmp/cp25-inspect-after.summary.json), [build log](../.tmp/cp25-build-after.log), [inspection log](../.tmp/cp25-inspect-after.log).

| Blocking family | Before | After |
|---|---:|---:|
| AccessToDisposedClosure |4|**0**|
| Any level-error / CSharpWarnings / XAML error-or-null rules |0|0|
| AccessToModifiedClosure / AsyncVoidMethod / AsyncVoidLambda |0|0|
| EmptyGeneralCatchClause / PossibleMultipleEnumeration / ObjectDisposed / SYSLIB1054 |0|0|
| **Total blocking** |**4**|**0**|

Total findings7682→7678; no new blocking rule and nothing unresolved. No clean artifact directory/disk allocation was required; existing build outputs and caches were reused. Focused `verify84-59-cp25-capture-fixes`: **187passed,0failed,0skipped**, whole preference/owner/filter-persistence/OCR menu/MinerU component-dialog/unified-settings/Llm device/UI-viewmodel suites. All jobs collected. No Full; lead owns acceptance.
