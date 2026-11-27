# CP12 — local MCP item metadata write

## Boundary and strict precondition

`ILibraryUseCases.ItemWrite` / `ILibraryItemWriteUseCases.WriteAsync` accepts **one existing item**:

`LibraryItemWriteRequest(ItemId, DateTimeOffset ExpectedUpdatedAt, string Yaml, bool PreserveTags=false, bool PreserveCollections=false)`.

The result contains the existing committed/content-bytes/warnings/summary receipt, not a second domain model or write algorithm. The local owner provides the ordinary worker/admission/drain boundary. It invokes `IMcpWriteApi.PutItemMetadataAsync`, which enters the SAME existing canonical YAML/lifecycle/decode/`IItemService.ReplaceItemAsync` pipeline. The one forwarding point is `decoded.Value.Request with { ExpectedUpdatedAt = expectedUpdatedAt }`. CP12 does not edit `ItemService` or its existing update SQL comparator/validation/lifecycle/revision transaction. The file already contains earlier capture/creation/name-formatting changes in the shared worktree; its update/CAS transaction has no new diff.

MCP's migrated canonical `items/{id}.yml` put requires caller-supplied `expected_updated_at`. It is parsed once using invariant exact `O` DateTimeOffset parsing (no write-time timestamp capture). Missing/malformed is **MISSING_PRECONDITION14**, distinct from existing **REVISION_CONFLICT5**, **INVALID_CONTENT6** and **NOT_FOUND3**. The existing SQL `updated_at = @ExpectedUpdatedAt` predicate and Conflict text are reused, not reimplemented. Lifecycle checks, YAML validation, collection/tag policy and error text remain the existing ones. Failed/stale calls roll back; no commit or receipt revision is manufactured by the adapter.

**Same-content is NOT optimized:** the existing writer still performs replacement and advances one Library revision. Stable item/library/citation identity is preserved; child replacement follows the existing item writer policy.

## Additive fetch supersession and breaking change

Fetch adds exactly one read-only version field to the existing profile: `extensions.patchouli.updated_at`. It is NOT in CSL and NOT the bibliographic `version`. It uses UTC `O`: seven fractional digits plus `+00:00`. The exact emitted string is accepted by put; tests pin identical instant, offset kind and round-trip formatting, plus the explicit serialization regex.

This is an explicit supersession of the previous item-fetch byte expectation. The existing seven-variant legacy/delivered fetch parity test is retained and renamed to state the supersession. It still asserts the entire YAML and envelope are byte-identical between legacy and delivered projections, additionally asserts the new extension field's exact timestamp and its absence from CSL, then removes only that field from both projections and pins every remaining byte. All other projection order/fields and put envelopes remain unchanged.

**Older agents without the new argument now get MISSING_PRECONDITION14 and write nothing.** The Unreleased entry was added to Changelog before changing code; no application version was bumped. MCP has no extension-style `min_host_version` gate. The current runtime tool schema/description and protocol/usage reference describe the requirement explicitly. CLI maps `--expected-updated-at` to the identical MCP argument; omission reaches the same server error, not a client-side fallback.

## Tests and parity fixture

`Item_write_session_boundary_preserves_existing_pipeline_envelope_and_atomic_state` has seven named cases: success, same-content rewrite, stale, unknown, trash, merged, invalid field. It clones the exact starting database, uses identical clocks, validators and **real LibraryRevisionService on BOTH sides**. The fixture differs only at the writer entry point: existing timestamp-aware writer versus the delivered typed port. JSON receipt/envelope and TOON equality are pinned. Failure snapshots include items, creators, dates, identifiers, memberships, tag definitions and Library metadata. The stale case deliberately removes a tag definition while retaining known membership, so the old writer recreates it before CAS and must roll that mutation back on conflict. Success and same-content each increment exactly one revision, retaining item/library/citation IDs.

`Production_fetch_token_to_CLI_put_round_trips_exactly_and_stale_missing_or_malformed_never_write` uses the real Host protocol handler/use cases/database: fetch YAML → read exact extension token → CLI argument mapping → successful put; a concurrent existing-item update then makes the previous token fail with the existing Conflict and unchanged winner state. Missing CLI token and malformed timestamp both return14 without changes.

The first runnable gate exposed a TEST fixture omission: fresh ItemService instances omitted optional ILibraryRevisionService. Both fixtures were corrected to supply the real collaborator; the +1 assertion was retained. No production revision policy or assertion was weakened. One compile-only JsonObject assertion was changed to ContainsKey().Should().BeFalse().

## Remote and remaining scopes

Local `ItemWrite=true`; actual peer descriptor and remote client mask it false. The direct unavailable port has no transport/local fallback. Remote canonical-item rejection happens before catalog/descriptor/transport; it includes an error envelope so protocol serialization does not issue a revision-only Catalog RPC. A counting HTTP handler increments **before SendAsync**. The test checks unchanged attempts separately after command, full protocol handler/error serialization, and direct port calls. All three are zero. No YAML/token processing or local item writer is used as a remote fallback.

Post-Full advertisement correction: the original four-state find/add matrix wraps local use cases in a Remote-kind facade, so its forwarded ItemWrite=true is NOT proof of remote delivery. Both protocol advertisement and command delivery now require `Kind == Local && Capabilities.ItemWrite`. The exact original four-state matrix remains unchanged. Added regressions cover local supported, old/absent capability default, actual remote false and remote with a misleading true bit; each exercises all four find/add states and exact advertised sets, then checks direct protocol and command capability refusals with zero attempted requests where put is unavailable. Recorded `verify84-59-cp12-put-advertising-gate-1`: **791 passed,0 failed,1 pre-existing PTY skip (792 total)**, including the unchanged original four-state matrix4/4, existing find/fetch/add matrix8/8, new regression states4/4 (16 exact-set combinations), MCP/remote, ProjectBoundary and architecture. Cleanup/rebuild0warnings0errors; no Full.

Only canonical item YAML put moves. Existing legacy Bib aliases, library catalog, page/source XML, map, translation, CSL and plugin put paths are not migrated. A forbidden item-write test port plus old/new envelope equality pins every other requested put scope's existing path (including their existing rejection behaviour).

| Remaining local-only put scope | Required capability |
|---|---|
| Page/source XML and boxes | Versioned page content write capability (MCP projection/lifetime beyond CP10 manual UI editing) |
| Document map | Document map/structure write |
| Translation pages | Translation content/version write |
| CSL styles | Style validation/install/update write |
| Plugin resources | Plugin/VFS write policy (currently read-only where applicable) |
| Library catalog YAML | Catalog replacement/category membership write contract |
| Legacy item Bib aliases | Legacy bibliography/export compatibility write |

## Verification

Final recorded `verify84-59-cp12-item-write-gate-4`: **1086 passed,0 failed,2 pre-existing PTY skips (1088 total)**, including **ProjectBoundaryTests5/5**, MCP/CLI, item lifecycle/merge/editor, atomic capture, Library changes/device lifetime, item reads, PdfWorkspace/PageContent, contracts/remote and architecture. Both UI-thread cleanup gates pass. Fixed-profile JetBrains2026.1.4 cleanup and final rebuild: **0 warnings,0 errors**. Gate3 had the same counts; gate4 strengthens identity assertions against the original pre-write identity. No Full; post-CP12 inspection is left to the integrating lead. No default-mode inspection or detached-build comparison is started for this checkpoint. Prior inspection acceptance uses normal build + `inspect-code.fsx -- --use-existing-build` / compiled F# metadata.
