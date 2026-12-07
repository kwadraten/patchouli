# Translation Server capture (issue #59 M2)

The original M2 adapter is now composed in local Library sessions and exposed through typed remote
Translation invocation (checkpoint 9a). It still requires an external Translation Server: no built-in
Translator runtime, server startup/download or proof against a real installation is supplied.

## Entry and ownership

- `ITranslationCaptureService` in Core/Capture exposes `CaptureWebAsync`, `SearchAsync`, `SelectWebAsync`
  and `SelectSearchAsync`. Integrate it into the Capture use-case group, with that group's owned worker,
  stop-admission/drain and cancellation boundary. Remote sessions forward to the Library's Host;
  neither the UI nor local pass-through calls a local Translation Server for a remote Library.
- The Library's Host constructs/disposes `TranslationServerClient` from its own `TranslationServerOptions`
  and `IClock`, then constructs `TranslationCaptureService(client, webCaptureService)`. Client lifetime is
  one Library session; selection receipts are in memory and do not survive session replacement.
- Standalone TranslationServerOptions defaults to `http://127.0.0.1:1969`; session configuration is
  deliberately absent unless the owning Host's device-local `TranslationServer` settings section is
  supplied. A non-loopback URL requires `AllowNonLoopback=true` and HTTPS; userinfo, query and fragment
  are rejected. No setting or credential is administered remotely or included in Library snapshots.
- Configuration validity alone drives TranslationInvocation. Missing/invalid configuration is false
  with an explicit configuration error; reachability is not probed for advertisement. Configuration
  is captured at session open; reopen after editing it. No settings UI is added in checkpoint 9a.
- Remote receipts authenticate the existing independent opaque selection id with HMAC-SHA256 under
  the credential digest. Constant-time verification binds lookup to one credential without exposing
  the upstream session or address. The existing bounded 64-entry map retains the originating local
  target, expires in 60 seconds and prunes on access. Revocation rejects live receipts immediately.
- Valid select consumes the receipt atomically before HTTP. A failed/cancelled/uncertain network
  attempt never re-arms it; retry is selection-expired. Invalid choices/deleted targets fail before
  HTTP, without root fallback or consuming another receipt. Web AND search selection responses must
  finish inside the original TTL. Session shutdown drains Translation before capture, then disposes
  the single client.

## Wire protocol

- Initial `/web` and `/search`: POST UTF-8 `text/plain`, raw URL or identifier/query.
- Both 200 responses must be JSON **arrays**, including one result. Empty arrays are `TRANSLATION_NO_RESULTS`.
- `/web` 300 is `{url,session,items:{key:title}}`. A `selection_required` result contains an opaque local
  receipt, choices and expiry; no choice is auto-selected. `SelectWebAsync` sends exactly
  `{url,session,items:{selectedKey:originalTitle}}` back to `/web` as JSON. Unknown/duplicate keys are
  rejected locally. Receipts are one-shot; retries after consumption must start a new request.
- Web expiry is conservatively 60 seconds **from request start**, not response arrival, so network
  time cannot extend the upstream window. At expiry, before or during a receipt request, the result
  fails without import. A second 300 after receipt is not allowed to restart the clock.
- `/search` 300 is a distinct identifier-keyed object:
  `{identifier:{itemType,title,description?}}`. `SelectSearchAsync` sends the explicitly chosen
  identifier as a new plain-text `/search`; it never sends a web-session receipt. No next-page Link
  traversal is implemented in this slice.
- Any status other than 200/300 is an explicit failure with its numeric HTTP status. This includes
  400/415/500/501 and redirects. Remote error bodies are never echoed. Redirect following is disabled.
- Limits: 8192 characters per input/choice key, 200 returned items/choices, 64 pending receipts,
  8 MiB response body (both Content-Length and streamed reads), 60-second HTTP timeout. Caller
  cancellation propagates. Responses require `application/json`. Expired receipts release capacity.

## One mapping/write pipeline

`TranslationCaptureService` sends detached raw items to `WebCaptureService.SaveBatchAsync` with
`WebCaptureItemFormat.ZoteroApiItem`. `ZoteroItemMapper.MapApi` validates the distinct API shape and
adapts identity only before calling the existing `ZoteroItemMapper.Map`. There is no second type,
base-field, role, identifier, date, tag, collection or duplicate mapping table.

- API `key` is the source/session key, never a Patchouli ItemId. Nonnegative integer `version` and
  `key` are retained only in capture provenance (`apiIdentity`). Connector `id`/`itemID` are rejected
  on this API path. Creator `name` is literal; `firstName`/`lastName` are split names. Mixed modes and
  Connector `fieldMode` fail. Tags are `{tag,type?}` objects; automatic type 0/1 is not persisted,
  following the shared mapper's documented rule.
- Parent/child note, attachment and annotation payloads reject the **whole batch** before writes.
  For a parent + note array the failure reports the note's item index and explicit unsupported-note
  message. This slice chooses the issue's permitted atomic-rejection alternative, not Partial import.
- Successful results mean **bibliographic metadata only**, never full text, attachments, OCR or indexing.
- Duplicate lookup failure is explicit `DUPLICATE_CHECK_FAILED`, with no writes, rather than an empty
  successful candidate list. Identifier probes are split into bounded 1000-identifier requests.
- Capture admission never exceeds the session bound when all slots are in flight; that case is
  `CAPTURE_SESSION_CAPACITY`, distinct from a duplicate `SESSION_EXISTS`. A committed session is
  never evicted to admit another capture: only TTL expiry frees its slot. Its TTL starts at commit,
  not at request start, so a lost 201/409 response stays idempotent for the full window.

## Evidence and remaining acceptance

Automated fixtures are independently authored, pinned to the protocol behavior of:

- [translation-server @00032f679fb3a91b682fd54c9926d920caaf6aef](https://github.com/zotero/translation-server/tree/00032f679fb3a91b682fd54c9926d920caaf6aef),
  `webEndpoint.js`, `webSession.js`, `searchEndpoint.js`, `textSearch.js`.
- [utilities @4051881d59c6c12d34417d4c226f37218051be90](https://github.com/zotero/utilities/tree/4051881d59c6c12d34417d4c226f37218051be90),
  API JSON identity/creator/tag shapes.

`TranslationServerTests` uses an actual ephemeral-loopback Kestrel fake and the production HttpClient,
plus a migrated SQLite Library for import assertions. It covers DOI/ISBN/PMID/arXiv-query fixtures,
web import, selection round trips and expiration, distinct 300 shapes, error statuses, no-result/bad
responses, redirect refusal, streamed/declared oversized bodies, cancellation/timeout, input/capacity
limits, default/remote configuration and no writes on failures. The arXiv fixture persists its arxiv.org
URL; this slice does not add an independent arXiv identifier extraction rule.

`ZoteroApiItemMapperTests` verifies shared mapping equivalence, API identity provenance, all regular
schema types and explicit child/mixed-format rejection. `WebCaptureAdmissionTests` covers bounded
in-flight admission, failed duplicate lookup with retry and >1000-identifier chunking.

RemoteTranslationCaptureTests additionally exercises actual peer and external-server loopback HTTP:
web/search/select imports, original local target, HMAC tampering with another LIVE well-formed id,
cross-credential isolation, one-shot failure, expiry/capacity pruning, deleted target plus an unrelated
root receipt, mid-select revocation, missing/invalid configuration and live advertisement, common
per-credential concurrency, wire scans including the receipt itself, and local zero-peer-transport
plus shutdown drain. Remote requests/responses retain the common 2 MiB limit.

Not covered: a real Translation Server process/Docker or translator network installation, real browser
Connector, deployed HTTPS certificates/authentication, settings UI/notifications, search pagination or
automatic attachments. These must not be inferred from fake-server coverage.
