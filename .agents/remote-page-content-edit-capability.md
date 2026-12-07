# CP14 — remote PageContent and edit ownership

## Scope and protocol

The delivered PageContent group now has a real remote pass-through. It reuses the SAME LocalPageContentUseCases, Core PageEditSessionId/DraftRevisionId, editor commands, transactions, expected-draft provider, compiler and overlap projection. No second edit/CAS pipeline. No MCP put/send change: MCP put remains canonical item metadata only, even when PageContent is negotiated.

| Endpoint | Purpose/bound |
|---|---|
| `GET /peer/library/v1/page-owner?owner=<random-guid>&library=<id>` | Credential/Library-scoped NDJSON control stream; hello, heartbeat, terminal reason. Frames max1KiB. |
| `POST /peer/library/v1/page-content` | Existing bounded PeerInteraction envelope (2MiB). Operations: read/current/history, begin/adopt, logical/draw/leaf/bbox/move/split/merge/suppressed/continuation/delete/ocr, commit/discard/revert/end-owner. |

DocumentBoxPayload uses a fixed discriminator whitelist for text/equation/list/table/algorithm/code/media. No runtime type names, paths or native handles. Existing grant authorization, Library binding, bounded admission, linked credential/lease/request cancellation, safe error vocabulary and30s short-request deadline apply.

Read transports boxes, parsed+compiled Markdown, source map/diagnostics/continuations, overlaps and stamp. All session/draft/document/page identities stay the Core identities, not synthetic remote substitutes. Replies are checked against request and connection generation; foreign revision/session/Library data fail closed.

## Single lexical lease holder and table invariant

There is NO lease transfer. The stream handler alone owns one ILibraryRequestLease in a lexical using from admission through cleanup/finally. The owner table stores owner id, credential handle, Library id, generation, local port and ONE draft/session identity; it NEVER stores/disposes the Library lease. Ordinary RPC leases remain nested short requests, not alternative ownership of the stream lease.

The entry is removed/sealed in the handler's finally immediately before the lexical lease exits. Once Closing is canceled, queued and late RPCs cannot reopen it; removed/expired ids return ended-session, re-registration of a sealed id fails explicitly. Server generation and credential/Library checks prevent a stale/foreign entry from admitting work. Single-holder counters pin equal acquires/releases and zero double releases for normal and forced paths; lost registration/hello and lost begin-publication cases cannot orphan a claim.

Quotas: max2 live streams per credential,8 global; absolute owner lifetime120s, bounded further by grant expiry. A credential also has a finite64-owner issuance budget. Heartbeat2s; loss10s. A missed heartbeat invalidates cached UI hints, NOT ownership or durable rows. Virtual time proves a3s transient stall invalidates cache while the server session/lease remains alive; real10s loss seals adopted ownership and preserves the rows. The client uses byte-bounded control frames, not unbounded ReadLine on peer input. The10s threshold is CLIENT loss detection; the peer seals on observed stream abort/revocation. A fully black-holed TCP connection that does not report an abort is still bounded by the independent120s server absolute lifetime, not falsely promised immediate10s server detection.

## Policy table (explicit local/remote distinction)

| Event | Unadopted/pending begin | Adopted working draft | Ownership/lease |
|---|---|---|---|
| Explicit client Library switch / orderly remote Dispose | Existing discard transaction, once | Discard, same as local switch | Cancel/drain/end/remove/release once |
| Physical transport loss / disconnect | Discard once | Seal local ownership and PRESERVE durable working rows | Close within control-stream loss bound; no active owner remains |
| Credential revocation | Discard once | Seal/preserve | Same deterministic cleanup; terminal authentication error when deliverable |
| Owner absolute expiry | Discard once | Seal/preserve | Ended-session; expired id cannot resume/re-register |
| Peer Library invalidation / server shutdown | Cancel admitted tokens; pending begin unwinds and discards once | Drain admitted work, then explicit force-discard transaction | Never waits on peer heartbeat; remove and release only after cleanup |
| Existing local app shutdown for nonremote edits | Existing rule unchanged | Existing preserve-on-shutdown rule unchanged | Existing first-intent behavior unchanged |

Preservation is a narrow internal local detach: mark ownership ended and invalidate only, with NO durable rewrite/delete. Force-discard is separate and uses the original DiscardCore transaction. A detached edit is marked so a concurrent ordinary Library switch can still force its original discard path, rather than losing that race. An admitted mutation can commit before cancellation or write nothing; it cannot be half committed. Existing short-request cancellation/deadline bounds govern admitted work; tests observe cancellation/drain BEFORE discard, not discard instead of drain. A bounded terminal notice may take up to one heartbeat interval; shutdown never waits for a120s peer lifetime.

Reconnect currently takes the allowed explicit-failure branch, NOT remote resume: the preserved working edit_session_id prevents creating another draft; begin reports page_edit_stale_draft with an explicit preserved/changed-draft message and says no new draft was started. Foreign or expired owner ids cannot attach to it. Durable recovery/resume UX is not introduced by this checkpoint.

## Fail-closed sync gates and authority

IPageContent's synchronous IsCurrent, IsSessionActive, AdoptPageEdit and Invalidate do not issue blocking HTTP. They are connection-bound cached UI gates only. Async begin awaits baseline plus server adoption acknowledgment before publication. Every failed/rejected async operation clears snapshot/session hints; missed heartbeat, capability downgrade, disconnect and ended ownership also invalidate. Hints never authorize a mutation: every async mutation still reaches the local owner's authoritative per-page gate and expected-draft check INSIDE the existing transaction.

A test pins cached-active/current before a native OCR write, then sends a stale remote manual command: server rejects page_edit_stale_draft with no writes; client hints become false. Refresh is allowed through async authority, not by trusting cached active state.

## Invariants to real-loopback evidence

| Invariant | Evidence |
|---|---|
| Same read projection | Fresh independent local projection and remote snapshot serialized with same options are byte-identical, including boxes/payloads, Markdown/AST/maps/diagnostics, overlaps and stamp. |
| Every manual mutation | Logical page, draw, leaf, bbox, move, split, merge, suppression, continuation, delete, OCR-candidate adoption pass through real peer. Remote draft boxes/Markdown equal the server's local Core projection. |
| Existing validation retained | Mixing direct leaf roots with a logical root is explicitly rejected; separate valid logical-parent/child insertion succeeds, and discard restores the exact original baseline. |
| Commit/history/discard/revert | Commit promotes the SAME draft revision with stable box ids, exactly+1 Library revision; history equals local; discard/revert restore exact baseline semantics. |
| Stale/ended authority | Native-first remote manual fails stale-draft; manual-first local OCR loses with the existing OCR CAS validation error. Ended sessions reject late commands. |
| REAL SQL serialization both directions | Hold process-wide DB writer lease; enqueue native OCR then remote manual, or reverse; observe remote editor task reaching the held gate; prove neither task completes while held. On release exactly ONE wins, loser fails its in-transaction guard, and exact winner payload survives. |
| Drop/revocation/switch | Physical stream cut, real credential revoke and orderly disposal all drain the owner; adopted rows follow policy; acquire/release counts equal with0duplicates. |
| Orphan exactly once | SQL deletion audit records exactly1 deleted draft after unadopted switch/drop/revoke, exactly1 for lost-begin publication,0 when hello dies before any draft exists. |
| Pending begin forced cleanup | Baseline compiler is held after Core draft creation; shutdown AND Library invalidation cancel it; original local begin-finally discards once; no working session, no leaked/double lease. |
| Admitted mutation forced drain | Hold DB writer gate, admit remote mutation, start shutdown, observe its token canceled before cleanup; shutdown is not complete while discard still needs the gate. Release controlled gate, assert original revision, exactly1 discard audit row, no working session and exactly1 lease release. |
| Bounds/hysteresis/replay | Quotas2/8, virtual2s/10s transient/loss,120s expiry, foreign/expired owner RPCs, sealed-id registration rejection, and silent stream that cannot hold shutdown open. |
| Missing capability | An authenticated older descriptor omitting PageContent yields false; read/begin/current/history/commit/discard and sync gates fail locally with0attempts. MCP exact advertised set/descriptions do not broaden. |

Explicit wire errors reuse page_edit_stale_draft/page_edit_session_ended plus authentication/disconnected/timeout session codes. An uncertain commit acknowledgment is never automatically replayed. Candidate adoption is data-only; no OCR engine/native execution is delivered.

## Original six partial-Full failures: dispositions

1. RemotePdfImport successful upload: complete negotiated record now explicitly has PageContent=true, DocumentExport=false and the other flags intact.
2. RemoteTranslationCapture web receipt: complete translation-enabled record now PageContent=true; explicit negotiated manual-lifecycle assertion replaces stale unavailable claim.
3. DocumentExportCapability: native export remains false; actual peer PageContent=true is asserted. An authenticated old-descriptor omission fixture retains false/zero-transport tests for PageContent, rather than deleting honesty assertions.
4. RemoteCatalog local→remote→local: complete record and native-export mask now retain PageContent=true; listener/drain/honesty assertions unchanged.
5. RemoteCatalog real identity/pages/filter semantics: same complete record update, not a count bump; read/revision invariants unchanged.
6. New all-mutations test: valid RPC was rejected by unchanged root-hierarchy validation. Keep that invalid-tree failure asserted; add a valid logical-only parent/child fixture and exact discard-baseline assertion. No validator weakened.

The complete normal negotiated record is explicitly `(CitationInterop:true, BibliographyImport:true, WebCapture:true, Catalog:true, Changes:true, FileImport:true, TranslationInvocation:false, ItemBrowse:true, ItemRead:true, DocumentExport:false, PageContent:true, DocumentPageRead:true, ItemWrite:true)`. The translation-enabled fixture changes only TranslationInvocation to true. Export remains false; old-descriptor omission still asserts PageContent false and no transport.

Gate2 verifies all six dispositions together:125 passed,0failed,0skips. Gate3 verifies final writer-order/forced-drain/admission/ownership work:77passed,0failed,0skips. Counts overlap; do not add them.

## Still local-only / remaining limits

Remote PageContent is a one-PAGE manual edit unit, not document-wide native work. OCR execution needs OCR/run capability; rendering/images/crops need image/render read; export/materialization needs DocumentExport; map writes need structure-write; translation content needs translation/version delivery; styles/plugins/aggregate Library YAML/legacy Bib need their own resource contracts. MCP page put/send are NOT migrated or advertised by PageContent negotiation. Remote preserved-draft resume/recovery UX remains an explicit stale-preserved failure, as allowed above.

Final `verify84-59-cp14-page-gate-4`: **912 passed,0failed,1 pre-existing PTY skip (913 total)**. Includes page lifecycle/local Core tests, all new ownership/forced-drain/queued-writer tests, MCP/remote-wide suites, capability/advertisement matrices, **ProjectBoundaryTests5/5**, Core-only contracts and architecture. Fixed-profile JetBrains2026.1.4 cleanup/rebuild: **0 warnings,0 errors**; UI-thread cleanup gates clean. No Full, no new slice, no MCP put/send change. Final Full/post-checkpoint inspection belongs to the integrating lead.
