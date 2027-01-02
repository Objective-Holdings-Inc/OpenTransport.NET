# Changelog

All notable changes to this repository. Nothing is published yet; the entries follow the slices of the work plan.

## Unreleased

### Refresh hook throw while `REFRESHED` is untaken closes at once (`OpenTransport.Session`, WebSocket, WebTransport; #360)

- OT-SES-260 / N18 (P142): when `OnCredentialRefreshed` throws while the `REFRESHED` write has not been taken by the
  transport, the server closes `internal-error` at once without re-judging and without waiting for the OT-SES-945 30 s
  write bound. A throw after `REFRESHED` is taken still re-judges, then closes `internal-error`.
- Session harness coverage for both branches (untaken vs taken) plus WebTransport and WebSocket mirrors of the
  OpenTransport@fef6b1ab stalled-write hook-throw scenarios.

### Pre-auth HELLO write bound by the handshake deadline (`OpenTransport.Session`, WebSocket, WebTransport; #368)

- OT-SES-222 / P148 (OpenTransport#159, Round-2 B2 = A): the server's answering `HELLO` (including a refused
  `AUTHENTICATE` or version-mismatch path waiting on that write) is bounded by the 10 s handshake deadline, not by
  OT-SES-945's 30 s. A stalled pre-auth `HELLO` closes `handshake-timeout` and tears the transport down when withheld
  credit keeps the close from going (WebTransport close-capsule bound of OT-SES-240; WebSocket abort after the 2 s
  close-frame bound of OT-SES-942).
- OT-SES-221: a refusing `PROBLEM` 401 after a taken answering `HELLO` is bounded by a fixed 5 s (no option); when it
  passes the session closes `overloaded` (WebSocket aborts with no close frame, whatever pings the peer sends).
- OT-SES-945 stays post-authentication only (`AUTHENTICATED`, `REFRESH` / `REFRESHED`, `DRAIN`, post-readiness control
  `PROBLEM`). Client `HELLO` / `AUTHENTICATE` stay on OT-SES-228.
- Hand-written mirrors of all eight OpenTransport@fef6b1ab pre-auth write-bound conformance scenarios (four in
  `session.json`, four in `websocket.json`); WebSocket control-write stuck-frame policy is per-write (no ambient
  next-frame override); WebTransport close-capsule expiry still invokes CONNECT reset; client WebSocket
  `HELLO` / `AUTHENTICATE` suppress OT-SES-943 under OT-SES-228. Spec pins stay on `ca3fd6e6` until #356 / #357 /
  #359 land.

### Cross-server subject revocation (`OpenTransport.Session`; #251 slice 5)

- New `ISubjectRevoker` / `SubjectRevoker` closes attached hosts locally first, then publishes on the
  dedicated backplane `revocation` channel. `IOpenTransportRevocationTarget` is implemented by
  WebSocket, WebTransport, and REST hosts (including active-subject collect for outage recovery).
- Required `SubjectRevocationCheck` callback for gap recovery (`OnReconnected` or unreadable/
  oversized revocation envelopes): fail closed on check faults via `RecoveryFailed`, coalesce
  overlapping reconnects, never log subjects/issuers/tokens.
- `AddOpenTransportSubjectRevocation` DI helper + hosted start; Map WebSocket/REST and generated
  WebTransport attach automatically when registered. Host-level `RevokeBySubjectAsync` stays local.

### OpenEndpoints leaves the release train

- The owner decided OpenEndpoints gets no tie to OpenTransport. The train packs four repositories (spec, Quic, NET,
  OpenSerializers) and 18 packages. The OpenEndpoints packages, pin, checkout, `--endpoints` option and reserved
  prefix `OpenEndpoints.` are gone. This supersedes the "Release train" entry below, which still describes the five-
  repository / 23-package set that first shipped the workflow.

### Redis session backplane (`OpenTransport.Session.StackExchangeRedis`; #251 slice 4)

- New package implementing `IOpenTransportBackplane` on StackExchange.Redis pub/sub: literal channels,
  bounded receive queues, per-channel gap confirmation after subscription-connection failure (and
  interactive failure when `SharedSubscriptionConnection` is enabled), and DI registration helpers.
- Testcontainers-backed Valkey contract tests (`OpenTransport.Session.StackExchangeRedis.Tests`) and
  Native AOT smoke (`tests/AotSmoke.SessionRedis`); design notes in `docs/design/session-backplane-redis.md`.

### AG-UI 1.0 adapter (`OpenTransport.AGUI`; #252)

- New package that adapts the official AG-UI .NET SDK (`AGUI.Abstractions` / `AGUI.Client` `1.0.1`)
  to a session-only hub `server-stream` whose request and responses are OpenTransport `json` values.
- Server: `AGUISession.RunAsync` validates `RunAgentInput`, runs the agent handler, and encodes each
  `BaseEvent` as a `JsonNode`. Invalid input is `PROBLEM` 400 before the handler starts; unencodable
  events are `WireEncodeException` (forced 500).
- Client: `AGUISessionTransport` implements `IAGUITransport` over a generated client method. Unknown
  event types are skipped with a constant trace warning at most once per call; a truncated stream
  without `RUN_FINISHED` / `RUN_ERROR` completes without synthesizing a terminal event (the
  application must check). Unencodable input is `InvalidOperationException` with the `WireReason`
  code, matching generated clients.
- Native AOT smoke (`tests/AotSmoke.AGUI`) and documentation (`docs/agui.md`).
- `opentransport-gen` writes `json` request and response wire helpers (`WriteJsonValue` /
  `ReadJsonValue`) so a generated client can call a session-only AG-UI hub.

### Client handshake budget (`OpenTransport.Session`; `OpenTransport#145`, OT-SES-228; #312)

- New `SessionClientOptions.HandshakeTimeout`: default 10 s, greater than zero and at most 30 s
  (`SessionLimits.HandshakeTimeoutCeilingSeconds`), refused before a session is opened. Counted from
  session establishment on `TimeProvider` (including opening the WebTransport control stream; for a
  `SessionClient` constructed directly, from construction).
- The single budget covers every handshake wait (opening the WebTransport control stream, token provider,
  `HELLO`/`AUTHENTICATE` writes, reading `HELLO`/`AUTHENTICATED` or a refusing `PROBLEM`, and the server's
  close after that `PROBLEM`). It ends when a valid `AUTHENTICATED` is read whole, even if writing
  `AUTHENTICATE` has not reported complete.
- **Behaviour change:** `HandshakeAsync` throws `HandshakeFailedException` when the handshake fails
  (timeout, protocol violation, version mismatch, peer close, transport fault, or a refusing `PROBLEM`). It
  used to return normally with `CloseCode` set for those cases. A refusing `PROBLEM` carries the problem on
  the exception; other failures carry the close code (a transport fault ends the session as a lost connection
  and carries `going-away` with the fault as inner exception). A token provider failure still throws the
  provider's exception (including the provider's own `HandshakeFailedException` or cancellation) and closes
  `internal-error`. Close failures after a decided handshake failure (or a cancellation callback throwing while
  ending a failed handshake) are recorded as `ExceptionDispatchInfo?` on the new read-only
  `SessionClient.HandshakeCloseFault` property (first fault kept, read with `Volatile.Read`) and are never raised
  or cleared by `DisposeAsync` (raising them would replace the handshake error in an `await using`). Neither
  `HandshakeAsync` nor `DisposeAsync` waits for a cancellation callback of the application (internal loops use a
  separate cancellation source), so a failure thrown by a slow callback can appear on the property shortly after
  either returns. `DisposeAsync` still waits for the transport close of a failed handshake.
- After a refusing `PROBLEM`, a server that never closes is closed `handshake-timeout` when the shared
  budget passes (it was a separate 10 s wait that closed `protocol-violation`).

### A token provider returning null at connect (`OpenTransport.Session`; `OpenTransport#145`, OT-SES-226, OT-SES-228)

- **Breaking change:** `AccessTokenProvider` now returns `ValueTask<string?>` instead of `ValueTask<string>`. Because
  `ValueTask<T>` is invariant, method groups and non-`async` lambdas returning `ValueTask<string>` must change their
  return type to `ValueTask<string?>`. Only `null` means "no token" (owner decision 2026-12-29).
- **Behaviour change:** an `AccessTokenProvider` that returns `null` for `AUTHENTICATE` no longer fails the handshake
  with `InvalidOperationException`. The client sends a null token, as a client without a provider does, and the server
  decides: with `SessionOptions.AllowAnonymous` the session is anonymous, without it the server refuses it 401
  `unauthenticated`. The client never refreshes an anonymous session, and `RefreshAuthenticationAsync` throws
  `InvalidOperationException` on it.
- **Behaviour change:** a provider that throws for `AUTHENTICATE` still fails the handshake with its exception, and the
  client now closes the session `internal-error`. It left the session open. The exception does not wait for the close;
  the dispose of the client session does.
- **Behaviour change (owner decision N9, 2026-12-29, relayed):** an empty string for `AUTHENTICATE` is a provider
  failure (`InvalidOperationException`, closes `internal-error`, writes no `AUTHENTICATE`).
- Null or empty for a `REFRESH` is a failed refresh, as before (OT-SES-263; awaiting owner confirmation in P139).

### Opt-in per-operation hook before hub operations (`OpenTransport.Session`, `OpenTransport.Session.WebSocket`, `OpenTransport.Server.Generator`; #278)

- New `IOpenTransportHubOperationHook` (`BeforeOperationAsync(IServiceProvider, CallContext, OperationDescriptor, CancellationToken)`):
  invoked before each dispatched session hub operation (`unary`, `server-stream`, `client-stream`, `duplex`,
  `file-download`, `file-upload`) inside a session hub scope after authentication, authorization, and rate-limit
  checks, and inside any per-hub unary serialization gate (`SequentialUnaryCalls = true`). Streaming and
  file-transfer shapes do not take that gate. Record hubs and REST projections are excluded (use
  `IOpenTransportCallScopeInitializer` for REST).
- New `OperationCall.WriteHubOperationHookFailureAsync` and `WebSocketLog` EventId 17 (`HubOperationHookFailed`):
  fails closed with `500 internal-error` (without consulting `IOpenTransportExceptionMapper` and without sending
  exception text on the wire) when a hook throws anything other than caller cancellation.
- Rejects `null` entries in `hubOperationHooks` with `ArgumentException` and incurs zero per-operation DI lookup,
  allocation, or extra `TryRetain(0)` overhead when no hook is registered.

### Opt-in serialized unary execution per hub instance (`OpenTransport.Session`, `OpenTransport.Server.Generator`; #277)

- New `OpenTransportHubAttribute.SequentialUnaryCalls` (default `false`): when `true`, the generated session
  dispatcher gates unary calls per hub instance with a `SemaphoreSlim(1, 1)` right after draining the request
  frame (keeping queued requests charged to the session byte budget), runs decode, validation, handler, and
  response encoding under the gate, and releases the gate before writing `MESSAGE`/`END` or `PROBLEM` so a
  non-reading peer cannot stall later calls.
- New `OperationCall.InputCancellationToken`: cancels on peer stream reset, refresh re-judge, non-delivering close,
  credential lapse or revocation, and `heldInputDeadline` expiry, while remaining uncancelled across a delivering
  peer close or lost connection (OT-SES-266). The unary gate waits on `InputCancellationToken`, releasing reliably
  on completion, exceptions, and cancellation, and leaving streaming operations, push channels, and other hubs
  unblocked.
- Behavior change: generated session dispatchers now pass `OperationCall.InputCancellationToken` to
  `IRequestValidator<T>.ValidateAsync` (unary, server-stream, and stream items) and
  `IOpenTransportCallScopeInitializer.InitializeAsync`, so token-observing validators and call scope initializers
  stay live across a delivering peer close or lost connection until the hold ends (OT-SES-266) rather than
  cancelling immediately and dropping a complete held request.

### Per-call rate-limit judging order, timeout, and failure mode (`OpenTransport.Session`, `OpenTransport.Session.Rest`; #314)

- Implements OT-SES-317, OT-SES-313, OT-SES-613, OT-SES-253, OT-SES-803 steps 8-9, and point P140 (depends on
  `OpenTransport#144`):
  - On sessions, `OT-SES-313` (409 `client-already-open`) now claims the hub's client channel atomically before
    `OT-SES-317` (429 `too-many-calls`) and releases the claim immediately whenever the channel does not open (denial,
    timeout/fault with `FailureModeDeny`, 403 of post-refresh authorization, stream reset before signalling
    cancellation, or session end). Pushes while `OT-SES-317` holds the channel's `OPEN` are not queued (`OT-SES-613`).
  - Added `SessionOptions.RateLimitTimeout` (default 20 ms; 0 disables; `< 0` refused at `Validate`),
    `SessionOptions.FailureModeDeny` (default `false`, fail-open), and the matching `RestHostOptions.RateLimitTimeout`
    (validated at construction) and `RestHostOptions.FailureModeDeny`.
  - Added implied `503` response to OpenAPI projection (`OpenTransport.OpenApi`).
  - **Behavior change:** on a rate-limit timeout or hook exception, calls are now let through by default
    (`FailureModeDeny = false`, per P140); set `FailureModeDeny = true` for 500 `internal-error` (`detail` null).
    Server-initiated cancellations (reset, client abort, non-delivering session end, `heldInputDeadline`, credential
    expiry/revocation, or client channel / incomplete unary, server-stream, or file-download at session end) are never
    treated as check failures and never let a call through.
  - When a `REFRESH` replaces the principal while `OT-SES-317` is running and the call is let through, `OT-SES-312`
    re-runs immediately against the new principal before `OT-SES-314` without repeating `OT-SES-317`.
  - On REST, host drain (`OT-SES-005`) is re-checked after `OT-SES-317` lets a call through (503 `unavailable` before
    step 10).
  - Adds 1:1 executing C# tests for all 66 OpenTransport#144 rate-limit conformance scenarios (`session.json` 3,
    `operations.json` 28, `websocket.json` 18, `rest.json` 17) and classifies every ID in `ConformanceTests` InSlice
    (no silent skips; not a JSON step runner).
  - REST post-rate-limit drain recheck treats a disposed host like drain and writes 503 under the response token.
  - `RestHostOptions.WithCorsPolicyName` copies `RateLimitTimeout` and `FailureModeDeny`.

### REST conventions, timeouts, and per-operation limits (`OpenTransport.Session.Rest`, `OpenTransport.Server.Generator`, `OpenTransport.Session.AspNetCore`; #261)

- Added `RestOperationOptions` (`MessageLimit`, `ClientStreamLimit`, `RequestTimeout`, `ConfigureEndpoint`) and
  `RestHostOptions` `RequestTimeout`, `OperationOptions`, and `ConfigureEndpoint`, plus
  `MapOpenTransportRestOperations` and generated `{Service}Rest.OperationKeys` / `Op_*` constants. Generated
  `Map{Service}Rest` now returns `IEndpointConventionBuilder` (breaking change from `IEndpointRouteBuilder`).
- OT-SES-826: host-wide `RestHostOptions.RequestTimeout` applies only to unary operations; server streams, client
  streams, file downloads, and file uploads opt in per operation via `RestOperationOptions.RequestTimeout` (which
  replaces the host-wide default on unary). OT-SES-825: a REST call that passes its request timeout answers
  `503 unavailable`; a post-expiry `503` PROBLEM write gets `RestHost.TerminalWriteDeadline` (matching OT-SES-824),
  not another `RequestTimeout`.
- Both finite and infinite effective OpenTransport timeouts disable ASP.NET Core's `RequestTimeouts` middleware so
  `RestEndpointRuntime` enforces the cooperative `CancellationToken` timeout and returns OT-SES-401 `503 unavailable`
  problems instead of bare middleware `504` responses. A server stream that times out after the first MESSAGE writes
  exactly one PROBLEM frame (503); MESSAGE frames and file chunks do not start after expiry.
- `MapOpenTransportRestOperations` validates that every `OperationOptions` key matches a mapped operation, and that
  `ClientStreamLimit` is only set on client-stream operations, before mapping any route.
- The OpenTransport CORS startup check refuses ASP.NET Core `IAuthorizeData`, `AuthorizationPolicy`, and
  `IAuthorizationRequirementData` metadata on every marked OpenTransport endpoint (in addition to the existing
  `ICorsMetadata` refusal). When an effective OpenTransport timeout is configured, `ConfigureEndpoint` must not attach
  `RequestTimeoutAttribute` / `RequestTimeoutPolicy`.
- A response write still pending when `RequestTimeout` expires aborts the connection and is logged. A unary result
  completed after expiry is answered `503 unavailable`. A timeout during credential validation answers `503` (not
  `500`).

### Concurrent demote re-judge (`OpenTransport.Session`; #345)

- Security fix (OT-SES-253, OT-SES-259, OT-SES-266): after an accepted `REFRESH`, live-stream re-judge runs
  concurrently (each branch on the pool, one writer per stream, each under `rejudgeDeadline`). Already-decided
  role demotes mark `Stopping` and start `CallCts.Cancel` before `Task.Run` so pool pressure cannot leave
  handlers writing or reading held input; authorizer and MayRead decisions stay inside each branch. `Stopping`
  is marked at once and `CallCts.Cancel` is awaited under that same deadline (abandoned without a synchronous
  Cancel on the reset path), so a stalled `PROBLEM` or a throwing/blocking cancellation callback on one stream
  cannot delay the others or hang shutdown. A throwing callback resets the stream at once and ends the session
  `internal-error` instead of faulting the run. Mirrors OpenTransport.Dart#181.

### IPv6 zone-identifier refusal ordering and empty-zone coverage (`OpenTransport.Session`, `OpenTransport.Session.WebSocket`, `OpenTransport.Session.WebTransport`; #315)

- Implements OT-SES-032 (depends on `OpenTransport#143`): `SessionBaseAddress.Resolve`,
  `WebSocketSessionConnector.ConnectAsync`, and `WebTransportSessionConnector.ConnectAsync` now refuse IPv6 zone
  identifiers (percent-encoded, raw, or empty) before scheme checks and before OT-SES-031 for every scheme (`wss`,
  `https`, `ws`, `http`), naming the zone-identifier fault class and leaking neither the host nor user info.
- Wires `client.json::client-ipv6-zone-identifier` into the session conformance slice and walks every refused
  `open-session` address of that scenario.

### Control-stream write bound closing overloaded (`OpenTransport.Session`, WebSocket, WebTransport; #343)

- OT-SES-945: every control-stream frame write on server and client is bounded by a fixed 30 s on the session clock from
  when the transport write starts (no new option). An untaken write closes `overloaded`. On WebSocket, control frames
  are written ahead of queued operation data (N16) and a started frame still follows OT-SES-943.
- OT-SES-260 / N18: when `OnCredentialRefreshed` throws while `REFRESHED` is still not taken, the server closes
  `internal-error` at once without waiting for the re-judge, `terminalWriteDeadline`, or the 30 s bound.
- OT-SES-240 / N19: every WebTransport session close bounds sending the close capsule to 2 s, then resets the CONNECT
  stream (OpenTransport.Quic `d6ec2c8c01e16381472fce143e9a3d814097e1d5`); the local close report does not wait for the
  capsule or that reset.
- OT-SES-201 / N20: a `WT_SESSION_GONE` reset of the control stream waits five seconds for the session end, then closes
  `protocol-violation` if the session is still open.
- Quic pin moves to OpenTransport.Quic `d6ec2c8c01e16381472fce143e9a3d814097e1d5` (#77, #78, #79).

### Streamed file upload and download and anonymous hubs (`OpenTransport.Session`, `OpenTransport.Session.Rest`, generators, `OpenTransport.OpenApi`; #279, #336, #351)

- Catalog shapes `file-download` and `file-upload` (format `1.1`, OT-CAT-065 to 069): `TransferFile`, untagged `FileHead`
  and raw `DATA` (`0x15`) frames, `FileContract` / `FileTransferJudge`, REST raw-byte download headers and raw/multipart
  upload (OT-SES-814 to 816), all 33 file-transfer refusal detail codes (`ProblemCodes.FileDetail`), and client / server
  generator emission for authored and catalog-driven handlers.
- `SessionOptions.FileMessageLimitBytes` (OT-SES-328, OT-SES-950; #351): the operation message limit of a `file-download`
  and a `file-upload`, 4 MiB by default. A server may lower it to no less than 98,304 bytes and never raise it; a value
  outside that range is refused before the server serves. The server reads and writes its file chunks against it.
- Anonymous hubs and services in format `1.1` (OT-CAT-120, OT-CAT-121; #336): `security: { "roles": null }` on a hub or
  service is anonymous; omitted roles in format `1.1` are refused as `roles-missing`.
- Spec pin moves to OpenTransport `ca3fd6e6637422f7589c13dc7f3eedafb475dc01` (P144, C36).

### Refresh re-judge and hooks no longer wait for `REFRESHED` write (`OpenTransport.Session`; #332)

- Security fix (OT-SES-253, OT-SES-260): after storing an accepted `REFRESH`, `SessionServer` starts the `REFRESHED`
  write on the control stream and proceeds immediately to `OnCredentialRefreshed`, the live-stream re-judge
  (concurrent terminal writes, each within `rejudgeDeadline`; see #345), and the scope refresh hook, then awaits the
  `REFRESHED` write before releasing held calls/patches. A client that withholds flow-control credit on the control
  stream on WebTransport can no longer keep demoted streams or client channels open until expiry plus grace.
- When `OnCredentialRefreshed` throws while `REFRESHED` is still not taken, close is immediate (`internal-error`); see
  the OT-SES-945 entry above (N18). A throw after `REFRESHED` is taken still re-judges, then closes `internal-error`.
- Updated `SessionOptions.OnCredentialRefreshed` remarks, `docs/adoption.md`, and `samples/Notes` comments to reflect
  that the hook runs after the `REFRESHED` write starts and may run before it completes.

### Hub inheritance of `[OpenTransportOperation]` and `[OpenTransportPush]` (`OpenTransport.Server.Generator`; #276)

- Concrete `[OpenTransportHub]` classes now inherit public `[OpenTransportOperation]` and non-partial
  `[OpenTransportPush]` methods from abstract or concrete non-hub base classes, including multi-level and
  cross-assembly hierarchies.
- Respects C# `virtual`/`override`/`new` semantics: an `override` inherits the base method's attribute, a `new` method
  hides the base method, and generated dispatchers invoke through the declaring base type so unattributed overloads or
  `internal new` members on a derived hub cannot hijack dispatch.
- Refuses inheriting operations through another `[OpenTransportHub]` base class (`OTSV0002`, preventing base hub
  `Roles` from being dropped), conflicting attributes on an override chain (`OTSV0002`), non-public attributed base
  methods (`OTSV0002`), and partial `[OpenTransportPush]` base methods (`OTSV0008`).
- New warning `OTSV0010`: an `[OpenTransportOperation]` or `[OpenTransportPush]` on a non-hub base class that no hub
  in the compilation derives from.

### Security review of the document budget and the banned-terms scan (`OpenTransport.OpenApi`, `Scripts/BannedTerms.cs`)

- Fixed: `emit-openapi` charges the closed-type ids, the generic arguments and their references, the schema keys, the
  composed paths, the session keys and the operation ids to the 64 MiB text budget before it builds them. It checks the
  parts of a substituted member before its text exists. A catalog of closings with no members, or of long paths, is
  refused with `document-size-limit` after a few of them. The budget also charges each schema node the compact JSON it
  writes, without indentation (a leaf such as `int32` is 138 bytes), so a document of many properties can now be refused
  by the 64 MiB budget before the 1,048,576-property total. The writer's count of the written document is unchanged.
  Inherited roles, operation fields, problem responses, parameters, tags and the second copy of an inline schema are
  charged the same way, and a composed path is checked against the budget as a temporary and charged once per path key.
- Fixed: the banned-terms scan reads a file that starts with a UTF-16 or UTF-32 byte order mark whatever its extension.
  It also matches a non-ASCII term in Latin-1 and Windows-1252 files, and in UTF-16 without a byte order mark. A file
  in one of those encodings that holds a banned term is now a hit, reported once, on the line of the decoding that hits
  (a UTF-16 file with CRLF line breaks was reported on two lines).

### `emit-openapi` bounds the size of the document (`OpenTransport.OpenApi`, `OpenTransport.ClientGenerator`; #173)

- `emit-openapi` refuses, as OTG0014, a document of more than 1,048,576 properties or with more than 64 MiB of text in its
  properties or as written (`document-size-limit`), and a document that closes more than 16,384 types
  (`generic-instantiation-limit`). A catalog that `emit-openapi` accepted before can now be refused by these emitter limits.
  `OpenApiEmitter.Emit` called directly on an unchecked catalog now refuses two operations that compose the same route
  (`duplicate-path`, OT-CAT-070); before, the second overwrote or merged into the first.
- Fixed: `--servers` is written as given. Its value was run through path resolution, which failed on Windows.

### Browser origins use ASP.NET Core CORS policies (`OpenTransport.Session.AspNetCore`, new; `OpenTransport.Session`, `OpenTransport.Session.Rest`, `OpenTransport.Session.WebSocket`, `OpenTransport.Session.WebTransport`, `OpenTransport.Server.Generator`; #272, #320)

- **Breaking:** `AllowedOriginPolicy` is removed. Origin matching is ASP.NET Core's CORS matching, so a static list is `AddCors` and a database list is `AddOpenTransportCors(configurePolicy)` / `AddOpenTransportCors(configurePolicy, refreshInterval)` (or per-service named policies via `AddOpenTransportCors(policyName, configurePolicy)` / `AddOpenTransportCors(policyName, configurePolicy, refreshInterval)`).
- **Breaking:** the `allowedOrigins` argument is removed from `RestHostOptions`, `MapOpenTransportWebSocket`, and the generated `Map{Service}WebSocket` and `Start{Service}WebTransport` helpers. `WebTransportSessionHost` keeps its `allowedOrigins` list for callers that do not use ASP.NET Core.
- **Breaking:** `RestHostOptions.OriginPolicy` is removed; `RestHostOptions.CorsPolicyName` binds a REST host to a named CORS policy, and `SessionOptions.OriginPolicy` takes the new `IOpenTransportOriginPolicy`, set with `WithOriginPolicy`.
- **Breaking:** `SessionConnect.Accept` is replaced by `SessionConnect.AcceptAsync`, which takes an `IOpenTransportOriginPolicy` and `takingSessions` with no default. `SessionConnectRequest` gains `OwnOrigin`.
- New package `OpenTransport.Session.AspNetCore`, referenced by the REST and WebSocket packages.
- Per-service named CORS policies: bind each service once with `Add{Service}(corsPolicyName: "...")` (including REST-only services), `RestHostOptions.CorsPolicyName`, or the optional `corsPolicyName` parameter on `MapOpenTransportWebSocket` / `Map{Service}WebSocket` / `Start{Service}WebTransport`. Unknown non-null policy names fail fast at startup when no custom `ICorsPolicyProvider` is registered.
- The server's own origin is allowed on REST, WebSocket and WebTransport. WebTransport takes it from the request's `:authority` only when the listener certificate names that host (an exact subjectAltName DNS name or IP address, or an RFC 6125 single-label left-most wildcard DNS SAN). `WebTransportSessionHost.ListenAsync` with `ServerCertificate` reads the names; with `ServerCertificateSelector`, or through `Start(WebTransportListener, ...)`, no WebTransport own origin is counted. Over plain http, `localhost` (any case, any port) is trusted until ASP.NET Core's `AllowedHosts` explicitly names real hosts (wildcard `*` does not count); once `AllowedHosts` names real hosts, only those hosts are trusted.
- A request origin must be in the canonical form browsers send: lower case, no default port, no path, IDN in the `xn--` form. Any other http or https origin is refused with 403, and so is a request with several `Origin` headers on REST and WebSocket. Under `AllowAnyOrigin()`, only canonical `http://` and `https://` origins are admitted (`null` and non-http origins are refused) and REST echoes the caller's validated origin, never `*`. Database entries are reduced to that form when loaded, a literal `*` row (even as the sole row) is logged and skipped, and a wildcard row (`https://*.example.com`) keeps its wildcard. A static entry is compared exactly. An origin with white space, control characters, port 0, a trailing dot, user information, a numeric-looking host that is not a dotted IPv4 address, or an IPv6 address not in the form browsers send is refused.
- The database list is cached per policy and reloaded every 60 seconds. A failed or slow (over 5 seconds) reload keeps the last good list, with no time limit, and is logged and counted. Configuring a database list and a static CORS policy of the same name (or a named policy matching `CorsOptions.DefaultPolicyName` alongside the default configure function) is a startup error.
- The application's CORS policy provider, when it is slower than 5 seconds on REST/WebSocket (or 6 seconds on WebTransport, giving a grace above the 5-second database list load timeout), refuses the origin with 403 and is logged. On WebTransport the origin's place among the 128 and its DI scope stay alive until the provider call really ends.
- REST and WebSocket endpoints mark themselves so the CORS middleware steps aside. A refused preflight is 403 with no `Access-Control-*` header; a method the route does not offer is 405. A preflight for a path that no endpoint matches is not OpenTransport's: the application's CORS policy answers it. To answer unknown paths under OpenTransport (404 with the OpenTransport fallback), map `MapOpenTransportRestFallback`.
- WebTransport: a CONNECT whose origin check waits on a load does not hold a connect worker. At most 128 such CONNECTs wait; a further one is refused with 503. Requests with no `Origin`, matching own-origin, and explicit `allowedOrigins` bypass the wait gate and still succeed with 200 when all 128 places are held. A session slot is taken only after the origin is allowed.
- On WebTransport, an exception thrown by an origin policy fails closed with 403, records the fault through `SessionTelemetry` (`opentransport.session.accept_fault` activity and `opentransport.session.accept_faults` counter under `SessionTelemetry.Name`, tagged with `fault.stage=origin_policy`), and keeps accepting.
- An empty `Origin:` header on a WebSocket upgrade is refused with 403 instead of being treated as a missing `Origin`.
- `AddOpenTransportCors` registers logging, because the origin list and its refusal logs use `ILoggerFactory`.
- The generated `Add{Service}` calls `AddOpenTransportCors` (or `BindOpenTransportCorsPolicy` when `corsPolicyName` is non-null) when the `OpenTransport.Session.AspNetCore` package is referenced, which the REST and WebSocket packages do. A WebTransport-only app adds that package and calls `AddOpenTransportCors` itself.
- Limits, stated plainly: `UseCors(Action<CorsPolicyBuilder>)` with an inline policy cannot be detected at startup. That policy is captured inside the middleware, bypasses the provider, and would also answer OpenTransport preflights; use `UseCors()` or a named policy. A `RequireCors`, `EnableCors` or `DisableCors` on an OpenTransport endpoint is refused at startup, when the endpoints are built. An application `ICorsPolicyProvider` is kept under a keyed registration and resolved in each request's scope, and it may be registered by instance, factory or type. Register it before `AddOpenTransportCors`: one registered after it replaces the OpenTransport provider and is refused at startup. A WebTransport request with several `Origin` headers is refused by the listener, not by this check.

### Licence metadata of `OpenTransport.ClientGenerator`

- The package declares `LICENSE.md` as its licence, like every other package, in place of `MIT AND Unicode-3.0`. The
  Unicode License V3 notice stays in `THIRD-PARTY-NOTICES.md`, packed with the package.

### REST calls end when their credential expires or is revoked (`OpenTransport.Session.Rest`, `OpenTransport.Server.Generator`; #275)

- Security: an authenticated REST call, a server stream included, could outlive its token and could not be revoked.
  It now ends as OT-SES-824 says.
- **Breaking:** REST is mapped with the new `RestHost`, not with `RestHostOptions`. `MapOpenTransportRest`,
  `MapOpenTransportNotAllowed(path, host)`, `RestEndpointRuntime.HandleAsync` and the generated `Map{Service}Rest` take
  it. There is no overload that maps without it. Write `RestHost.Start(options)` once per service and pass it to every
  mapping.
- New `RestHost.Start(options, maximumCredentialLifetime, expiryGrace, terminalWriteDeadline,
  credentialValidationDeadline)`, the four times optional, their properties, `CountBySubject`, `RevokeBySubjectAsync`
  and `DisposeAsync`. The first three have the defaults and ranges of `SessionOptions`; the last those of its
  `RefreshValidationDeadline`.
- **Breaking:** a REST credential validation now has a time limit (OT-SES-835; default 10 s, at most 30 s). Past it the
  request is answered 500 `internal-error` and the validator's token is cancelled. That 500, for a throwing validator
  too, is aborted when not taken within `TerminalWriteDeadline`, and on HTTP/1.1 sends `Connection: close`. A subject
  revoked while its token is validated is answered 401 once the validator has returned it. A token already expired when
  the validator returns gets the 401 under the same deadline.
- Security: an exception of a validator, or of a callback on its token, is logged by type only.
- Disposing a `RestHost` ends its authenticated calls with 503 `unavailable` (a server stream with that `PROBLEM`) and
  answers every later request the same way once its credential has been judged.
- **Breaking:** a REST token is now capped at one hour from accept unless `MaximumCredentialLifetime` says otherwise,
  and one whose expiry is not in the future is refused with 401, although the validator accepted it.
- **Breaking:** an authenticated response is completed by the runtime (`HttpResponse.CompleteAsync`), so middleware
  cannot append to it afterwards.
- **Breaking:** every refusal of a request that carried an `Authorization` header, a 400, 403, 404 or 405 included,
  carries `Cache-Control: no-store`.
- **Breaking:** on Kestrel over HTTP/1.1 an authenticated server stream, and the answer of an ended call, send
  `Connection: close`.
- On Kestrel, an ended call's response is aborted when `TerminalWriteDeadline` passes, whether or not the client took
  it: the server cannot tell. On HTTP/2 the reset can reach a client that already saw the stream end. RFC 9113 section
  5.1 lets it treat that as a connection error: `HttpClient` ignores it, a stricter client or a proxy may close the
  connection with every request on it.
- A handler that ignores cancellation is answered for at the deadline and keeps running; its request, and with it its
  scoped services, lasts until it returns.
- The spec pin does not move: OT-SES-824 is newer than the pinned commit, and the commits between bring catalog
  format 1.1 and file transfer, which this repository does not implement yet (#283, #279).

### Catalog format 1.1: type namespaces and one DTO library (`OpenTransport.ClientGenerator`, `OpenTransport.OpenApi`, the generators; #283)

- Breaking: the catalog writer emits format `1.1` only: every type entry has the `namespace` of its C# type, references are
  qualified, and types are ordered by namespace and name. A contract type in the global namespace, or in a namespace with a
  segment outside `^[A-Z][A-Za-z0-9]*$`, is refused (OT-CAT-097).
- `opentransport-gen` and `OpenTransport.OpenApi` read `1.0` and `1.1`. OpenAPI component names of a `1.1` catalog are
  qualified.
- For a `1.1` catalog the contract types are declared in their catalog namespaces, in folders that follow them; compile
  `**/*.g.cs`.
- Types of different namespaces may share a simple name; their codec classes are then `<Namespace>_<Name>Codec`.
- Format `1.1` accepts the reserved words of Dart as member, constant and operation names (OT-CAT-093, OT-CAT-098).
- `OutputFolder` refuses (`OTG0009`) overwriting files without the generator marker, writing into namespace folders containing another run's manifest, Windows device names, path segments over 255 UTF-8 bytes, and case-insensitive duplicate output names; `Apply` deletes before writing so case-only renames succeed on Windows and macOS.
- `OTG0013` refuses qualified catalog types and namespace prefixes that collide with emitted `System.*` / `OpenTransport.*` library types (and types colliding with their namespace prefixes), types colliding with the configured output namespace or its prefixes, and types or namespace prefixes colliding with emitted generated class names.
- `OTG0007` now counts `ClosedUseRoots.g.cs` text and, in format `1.1`, both the relative path length and a fixed 256-character charge per distinct output folder (capping one run at 262,144 directories; format `1.0` catalogs create no namespace folders).
- Closed generic uses named by validated service operations (formats `1.0` and `1.1`) are now rooted in `ClosedUseRoots.g.cs` (`check` reports `output-stale` for affected format `1.0` catalogs until regenerated; `--services ignored` never roots service expressions).

### Cross-assembly endpoint and hub composition (`OpenTransport.Server.Generator`, `OpenTransport.Session`; #263)

- New `[assembly: OpenTransportImport(typeof(Service), typeof(AssemblyMarker))]`: a host composes the endpoints and hubs
  of a service from the assemblies it names. Nothing is composed from any other referenced assembly.
- A project that declares endpoints or hubs of a referenced service without importing it is a contributor: it is checked
  and gets its push bodies, but no catalog entry, dispatcher, bindings or REST mapping.
- New `IOpenTransportPushHub`, implemented by the generator on partial push hubs, so a host binds hubs of other
  assemblies. Generated partials implement it explicitly in place of the `internal BindOpenTransportSession` method, and
  take their signature from the authored method, so a push without `CancellationToken` compiles.
- New errors `OTSV0004` to `OTSV0008` for imports, type names that generated code cannot use, and push hubs that cannot
  be bound. Diagnostics without a source location name the symbol and its assembly.
- New warning `OTSV0009`: a host references an assembly with endpoints or hubs that nothing composes.
- A service with no operation and no hub generates no dispatch file.

### Method-aware REST route matching (`OpenTransport.Session.Rest`; #281)

- Implements OT-SES-800, OT-SES-803 and OT-SES-832 as changed by `OpenTransport#130`, which this entry depends on.
  The spec and conformance pin is `OpenTransport` commit `1139eb26`.
- **Breaking:** call `services.AddOpenTransportRest()` before mapping. It registers the routing policy that selects the
  operation, among the routes each router offers. The mapping methods throw without it; the generated `Add{Service}`
  calls it.
- New `MapOpenTransportNotAllowed(path, options)` overload: a refusal on that path carries CORS headers only for the
  origins of its own service. The generated REST mapping uses it.
- A refusal that no service owns (a 404, or a path mapped without options) carries CORS headers only when every
  service mapped on the same route builder for the request's host allows the origin.
- `MapOpenTransportRestFallback` also answers a path whose last segment holds a dot, so static files are served only
  by middleware that runs before routing.
- `MapOpenTransportRestFallback` may be mapped more than once (two services with `fallback: true`): of those routing
  ranks the same, the first mapped answers, with its own conventions. It was an ambiguous match (500).
- Non-REST paths mapped twice, or beside a path that differs only in letter case, no longer fail with an ambiguous
  match (500).
- A group prefix holds only literal and `{name}` segments. Every other form (a constraint, a default, an optional, a
  catch-all or a mixed segment such as `v{version}`) is refused when the endpoints are built, also above a
  `MapOpenTransportNotAllowed` path.
- `MapOpenTransportNotAllowed` throws `ArgumentException` for a path segment that is not a literal, `{name}` or a
  trailing `{**name}`. Such a path matched nothing and was answered 404.
- Where mapped REST paths overlap (a literal `POST publish` beside `GET {name}`), a request now reaches the route that
  serves its raw path and method. It was judged by the literal route alone and answered 405 `not-allowed`.
- A 405 `Allow` header names every method served for the path, sorted (`GET, POST`). It is omitted when a non-REST path
  owns the request path.
- A CORS preflight whose `Access-Control-Request-Method` is not served for the path (or is empty or repeated) is now 405
  `not-allowed`, whatever its origin and with no `Access-Control-Allow-*` header; from an allowed origin it was 204.
- Paths mapped with `MapOpenTransportNotAllowed` match their literals case-sensitively against the raw target, like
  operation routes: another casing is 404 `unknown-operation`, or goes to a route that serves it.
- Overlaps are found across `MapGroup` builders, and a group prefix is part of the matched path. An operation mapped
  under a non-empty prefix was answered 404.
- Only the routes the request's router offers, for its host (`RequireHost`), take a request or appear in `Allow`.
- `MapOpenTransportNotAllowed` with the path shape of a REST route of the same builder throws
  `InvalidOperationException`; across builders the two are an ambiguous match when routing scores them equally, and
  are otherwise answered 405 `not-allowed`.
- The generated REST mapping reserves `<hub>/client` and every path below it, with or without a `push`, so no
  placeholder route serves them. `MapOpenTransportNotAllowed` takes a trailing `{**name}` for this.
- Every actual REST response carries `Vary: Origin`. A 404, 405 or query refusal now carries the CORS headers for an
  allowed origin. A preflight refusal and a response to another origin carry no `Access-Control-*` header.

### Deliver, then close (`OpenTransport.Session` and both bindings, the generators; #296)

- When the peer closes with a code other than `protocol-violation`, or the connection is lost, a side delivers what it had
  already read for each call that had not ended, then reports the end (OT-SES-266). A request stream without its `END`
  fails after the last item that arrived.
- The server holds that input, and starts the calls whose `OPEN` it had read, for at most the new
  `SessionOptions.HeldInputDeadline` (default 5 s, at most 30 s).
- Behavior change: a write of a handler fails once the server has learned that the session ended.
- Behavior change: the generated client raises `SessionClosedException` for a call that the end of the session cut. A call
  the server reset raises `InvalidOperationException` with the reset code's name, and the client writes no reset of its own.
- Behavior change: `OperationCall.TryRetain` returns `false` once nothing more of the call's input is given to it, and the
  generated dispatchers ask it before every item and every handler call.
- Behavior change: on WebTransport, a `WT_SESSION_GONE` reset with no session close ends the call `internal-error` after
  5 s on the session clock. Client reads are bounded by it too.
- Behavior change: `MemoryDuplexPair` ends its streams when the session ends and delivers as the transports do. A write
  after the end throws `OperationCanceledException`.
- Behavior change: `WebSocketSessionHost` frees a session's place under `maxSessions` when its transport has ended, not
  when the application disposes the session (OT-SES-005).
  The server ends the connection itself: at once when the peer answers its close; otherwise when the peer ends the
  connection, and 2 s after the server's close frame at the latest, so a peer that closes first and keeps TCP open holds
  its place for up to 2 s.

### A refused token ends the handshake `unauthenticated` (`OpenTransport.Session`; #303)

- Behavior change: `SessionClient.HandshakeAsync` no longer closes `protocol-violation` on the `PROBLEM` 401
  `unauthenticated` that refuses `AUTHENTICATE` (OT-SES-221). It sends no close of its own and waits for the server's;
  `CloseCode` is then the code the server closed with, `unauthenticated` from a server that keeps that rule.
- The wait is bounded by the 10 s handshake budget (OT-SES-222) on `SessionClientOptions.TimeProvider`. The client
  closes `protocol-violation` when it passes, when another frame follows the `PROBLEM`, or when the control stream ends
  with no session close.
- Behavior change: any other `PROBLEM` in place of `AUTHENTICATED` closes `protocol-violation`, unless the server's close
  has already arrived, whose code then stands.
- A handshake that returns with the session closed, or that is cancelled while waiting for the close after the refusal,
  ends the client session: a later call or refresh fails with `SessionClosedException`, asks for no token and writes
  nothing.

### IPv6 and international host names in the clients (`OpenTransport.Session`, `OpenTransport.WebTransport`; #298)

- An IPv6 literal is bracketed in the `Host` header (`Host: [::1]:8080`). It was sent without brackets, which a server
  refuses with status 400.
- A name is connected, and named in TLS, in its IDN form, the form the `Host` header carries. The wildcard check reads
  that form too, so a spelling such as `\uFF10.0.0.0` is refused. The IPv4-mapped form `::ffff:0.0.0.0` (RFC 4291 section
  2.5.5.2) is refused as `0.0.0.0` is.
- Behavior change: `SessionBaseAddress.Resolve`, `WebSocketSessionConnector.ConnectAsync` and
  `WebTransportSessionConnector.ConnectAsync` (`OpenTransport.Session`, `OpenTransport.Session.WebTransport`) refuse, with
  `InvalidOperationException`, a host with no IDN form, a wildcard address and an IPv6 zone identifier (RFC 3986 section
  3.2.2, RFC 9844).
- Behavior change in `OpenTransport.WebTransport` (from `OpenTransport.Quic`): `WebTransportSession.ConnectAsync` connects
  to the IDN form of a name and sends it in `:authority`. It refuses, with `ArgumentException`, a host with no IDN form,
  an IPv6 zone identifier, and the unspecified address as `0.0.0.0`, `::` or `::ffff:0.0.0.0` (RFC 1122 section 3.2.1.3,
  RFC 4291 section 2.5.2).
- The `OpenTransport.Quic` pin moves to `99c6c04` for this (`build/quic-pin.txt`, `build/release-pins.txt`).

### OpenTransport.Quic pin moves to `90d2a90` (msquic 2.6.5, security)

- `build/quic-pin.txt`, the `OpenTransport.Quic` line of `build/release-pins.txt`, and the pin named in
  `docs/design/session-webtransport.md` move together from `0247355024aacac324dda3c0069151ccfc3a2513` to
  `90d2a902f4dbaf7e0656ea78ec87eef6151924f1`.
- **Security (OpenTransport.Quic `#64`):** the packaged msquic moves from 2.6.4 to 2.6.5, which fixes
  CVE-2026-135352 and CVE-2026-139922 (use-after-free before authentication) and CVE-2026-145708 (out-of-bounds
  write). Linux uses the system `libmsquic`, which the host keeps current (`docs/adoption.md`).
- **Behaviour change (Windows):** the packaged file is `opentransport-msquic.dll`, no longer `msquic.dll`;
  `Scripts/PackAll.cs` stages and checks that name. `System.Net.Quic` in the same process loads its own
  `msquic.dll`, so it no longer shares the module (and the Always-Retry setting) of this library.

### The release pack carries the macOS msquic library (`OpenTransport.Quic.Native`)

- The release job `pack` runs on a `macos-26` arm64 runner, builds `libmsquic.dylib` with OpenTransport.Quic's
  `Scripts/BuildMsQuic.cs`, packs with `-p:RequireMacOsAsset=true` and compares the dylib in the package with the SHA-256
  that passed the pin check (`docs/release.md`).
- `pack`, dry runs included, refuses a library whose toolchain has no hash pinned in `eng/msquic.json` of OpenTransport.Quic.
  Until the runner's toolchain is pinned, a release and a dry run are refused.
- The manifest names the toolchain that passed the pin check.
- The job `smoke` runs the consumer smoke on Linux, on the packages `pack` uploaded, and `publish` needs it.
- The manual workflow `msquic pin` builds the library twice on the runner and prints the toolchain and hash to pin.
- The `OpenTransport.Quic` pin moves to `0a4dd5a` (`build/quic-pin.txt`, `build/release-pins.txt`): that commit builds
  the macOS library from the pinned source. `pack` fails on an older pin, one without `Scripts/BuildMsQuic.cs`.

### Unify handler `ProblemException` filtering (`OpenTransport.Session`, `OpenTransport.Session.Rest`; #260)

- `ProblemCodes.FilterHandlerProblem` filters every handler problem the same way on Session (unary, server-stream,
  client-stream, duplex, record-hub `RecordApplyKind.Fault`) and REST (unary, server-stream before and after the first
  item, client-stream). A type reserved by OT-SES-412 always collapses to `500 internal-error`, and so does a status
  outside OT-SES-401 or not listed in the operation's `problems`, whatever its type. An application problem with a
  declared status passes through (OT-SES-410).
- Behavior change: a REST handler can no longer raise an unlisted protocol-table problem (such as `RecordNotFound`);
  it is answered `500 internal-error`.
- Behavior change: a handler that raises `ProblemCodes.PayloadTooLarge` now stops the client's sending with `cancel`;
  `too-large` is left to the dispatcher's own over-limit refusal.
- New `RestInvocation.CompleteProtocolProblem` answers generated decode and validation faults without the
  declared-status filter. `ProblemCodes.IsProtocolTableProblem` gates it (not `FilterHandlerProblem`): only an exact
  row of the section 6.2 table passes. New `RecordApplyResult.InvalidPatch` does the same for a record patch that
  fails wire decoding.
- A problem that cannot be encoded, or whose payload is over 64 KiB, is sent as `500 internal-error`, with that HTTP
  status on REST. `OperationCall.WriteProblemAsync` also sends a status outside OT-SES-401 as `500 internal-error`.
  Hand-written `IOperationHandler` implementations must still filter application problems through
  `ProblemCodes.FilterHandlerProblem` for the declared statuses.
- On REST, an `OperationCanceledException` from a server stream or the credential validator while the request is not
  aborted is answered `500 internal-error`.
- The Notes sample answers a patch for a note that no longer exists with `Gone`.

### Opt-in `IOpenTransportExceptionMapper` for REST and Session (`OpenTransport.Session`, `OpenTransport.Session.Rest`; #274)

- Add `IOpenTransportExceptionMapper` with fail-closed `Problem` filtering and DI fallback across
  `RestHostOptions`, `SessionOptions`, `SessionServer` (including record-hub `OpenAsync` and
  `ApplyAsync`), `WebSocketSessionHost`, and generated `Start*WebTransport` hosts.
- A `ProblemException` never reaches the mapper on any path, and a cancellation while a session is
  ending or the peer reset a write is neither mapped nor reported.
- Behavior change: a `ProblemException` from a manual `IOperationHandler` is answered with its
  problem (filtered to the declared statuses), not `500 internal-error`.
- Behavior change: a `ProblemException` from `IRecordHub.OpenAsync` is answered with its declared
  problem, not `500 internal-error`.
- Behavior change: a `ProblemException` from `IRecordHub.ApplyAsync` ends the stream with its
  declared problem, not `500 internal-error`.
- Behavior change: a `ProblemException` from a request validator on a generated dispatcher's
  client-stream or duplex path is answered with its declared problem, not `500 internal-error`.
- An exception thrown after a REST or Session call already has its ending is still observed by the
  mapper or the log and writes no second ending; a `ProblemException` and an uncaught `OperationCall`
  write failure are observed by the log only, never the mapper. A failed stop of the client's sending
  (`StopSendingAsync`) after the terminal `END` or `PROBLEM` frame and finish have gone out is neither mapped nor
  reported.
- A failed `PROBLEM` frame write of a REST server stream is logged and the response aborted.
- A failed credential validation on REST logs only the exception type, so a bearer token carried by
  the exception is never logged.
- Failed handler `MESSAGE`, `END`, or `PROBLEM` writes through `OperationCall` that the handler does not catch
  (including one that misses the terminal write deadline) and failed `END` or `PROBLEM` writes with which the session
  ends a handled call or a record open are never mapped and are logged on WebSocket as `ResponseWriteFailed`
  (EventId 5). Queued record and client channel writes, `OPEN` refusals made before a handler or record hub runs, and
  authorization re-judge `403` writes are not reported through that path.
- A mapper that gives up on the cancelled token of a call still leaves the original exception in the log.
- Resolve DI mappers inside the fail-closed guard (on WebSocket a throwing DI factory no longer
  refuses the upgrade), abort REST server streams instead of mapping transport write failures after
  response start, and re-check `IsEnding()` / `ServerEnded` after awaiting async exception mapping.
- Add `WireEncodeException` so server response-encoding failures across REST and Session, record
  hubs included, are reported to `IOpenTransportExceptionMapper` (always answering 500
  `internal-error` with `detail: null`), preserve REST client-stream validator exceptions for
  mapping/logging, and add AOT-safe `[LoggerMessage]` fallback error logging in
  `OpenTransport.Session.Rest` for pre-handler 500s, missing mappers, throwing mappers, and invalid
  completions.
- Built-in `ILogger` reporting applies to the ASP.NET Core hosts (REST and `WebSocketSessionHost`).
  `WebTransportSessionHost` and direct `SessionServer` hosts observe exceptions through
  `IOpenTransportExceptionMapper`.
- Report missing, throwing and unusable (undeclared or reserved result) mappers on Session over
  WebSocket with `[LoggerMessage]` events, and log unusable mapper results and failed response
  stream writes on REST. Log, on REST and WebSocket, a problem that could not be encoded or was over
  64 KiB and was answered 500.
- Route Session client-stream and duplex validator exceptions through the mapper, keep a REST
  client-stream validator exception when the handler catches it and throws another, never offer the failure of an
  `OperationCall` `MESSAGE`, `END`, or `PROBLEM` write that the handler does not catch to the mapper, and answer a
  credential validator's own timeout with a logged 500 problem.

### DI scope initializers for per-call and post-auth session scopes (#273)

- Add `SessionScopeContext`, `IOpenTransportCallScopeInitializer` (invoked on REST and Session single-endpoint calls
  after auth, authz, and rate limiting, before validators and handlers), and `IOpenTransportSessionScopeInitializer`
  (invoked post-`AUTHENTICATE` and on `REFRESH` via `SessionHandlerScope.OnCredentialRefreshed`, bounded by
  `RefreshValidationDeadline` after `RejudgeLiveAsync`). On services with session-scoped hubs, the generated
  synchronous `CreateScope(IServiceProvider)` throws when a session scope initializer is registered.
- Add post-`AUTHENTICATE` async scope factory overloads across `SessionServer`, `WebSocketSessionHost`,
  `WebTransportSessionHost`, and generated `{Service}Bindings.CreateScopeAsync` (hubless services keep zero empty
  session scope allocation and run call-scope initializers per call; non-DI factories do not run DI initializers).
  A hung async scope factory does not hold up session disposal.
- The generated `Map{Service}WebSocket` and `Start{Service}WebTransport` now call `CreateScopeAsync` after
  `AUTHENTICATE` instead of creating the session scope at accept.
- With a scope refresh hook, new hub calls, record patches and client channels wait from the moment the refreshed
  principal is stored, through the `REFRESHED` write, the re-judging of the live streams and the hook. A failure after
  the store closes the session before anything that waited is released.
- Session scope failures (factory, record hub list, attach, refresh hook, late disposal) are logged at `Error` by
  `WebSocketSessionHost` (WebSocket EventIds 7 to 14), after the session is closed where the failure closes it.
  `WebTransportSessionHost` has no `ILogger` and logs none.
- A call scope initializer that throws, its constructor included, is answered `500 internal-error` without consulting
  `IOpenTransportExceptionMapper`, a `ProblemException` included. The REST and WebSocket hosts log it as
  `CallScopeInitializerFailed` (REST EventId 10, WebSocket EventId 6). Generated dispatchers report it through the new
  `OperationCall.WriteCallScopeInitializerFailureAsync`.
- WebSocket HTTP/1.1 upgrades now pass `HttpContext.Abort` to `WebSocketWire` (matching HTTP/2 Extended CONNECT), so an
  OT-SES-942 close-send timeout abort terminates the upgraded connection instead of leaving the peer waiting until
  disposal (fixes `BudgetTests.OtSes930_950_NeverReadingPeerStillClosesOverloaded`, alongside its manual-clock wait).

### Bounded pre-session retry on `H3_SETTINGS_ERROR` (`OpenTransport.Session.WebTransport`; #262)

- `WebTransportSessionConnector.ConnectAsync` retries up to 2 times (at most 3 connections total, with 25 ms and 75 ms
  backoff on `WebTransportClientOptions.TimeProvider`) when the peer aborts the initial HTTP/3 `CONNECT` stream with
  `H3_SETTINGS_ERROR` (`265` / `0x109`, `QuicError.StreamAborted`) before the WebTransport session is established.
- Each retry closes the failed connection before reconnecting, may invoke `RemoteCertificateValidationCallback` (up to
  3 times total), and resends the `CONNECT` request with the caller's custom headers. Non-`H3_SETTINGS_ERROR` errors,
  cancellations, and failures after session establishment are never retried.

### Native AOT smoke for Session.Rest (#245)

- `tests/AotSmoke.SessionRest` publishes with `PublishAot` and roots `MapOpenTransportRest`,
  `MapOpenTransportNotAllowed`, `MapOpenTransportRestFallback`, `ConfigureOpenTransportKestrelLimits`,
  `RestHostOptions`, and a minimal `RestOperation` handler. The binary exits 0 when those entry points
  are linked. CI runs the publish-and-run step beside the other AotSmoke jobs. PackAll already lists
  `OpenTransport.Session.Rest`; the Notes consumer smoke stays WebTransport-only because that sample
  has no REST surface.

### REST projection runtime (`OpenTransport.Session.Rest`; #243)

- Five session `ProblemCodes` for REST judging: `unsupported-media-type`, `query-not-allowed`, `token-in-url`,
  `validation`, `unavailable`.
- New `OpenTransport.Session.Rest` package (AOT-compatible; ASP.NET Core plus `OpenTransport.Session` only) runs the
  OT-SES-803 nine-step pipeline: raw-target matching, query refusal, CORS, Bearer credentials, media types, path
  parameters, roles, drain, and unary/streaming bodies with `ProtocolCodec.WriteProblem` at the 64 KiB cap.
- `OpenTransport.Server.Generator` emits `Map{Service}Rest` when the service compilation references
  `OpenTransport.Session.Rest`. Session-only operations, duplex, push, and `{hub}/client` map to 405 `not-allowed`.

### OpenAPI 3.2 build targets and static document serving (#241)

- `OpenTransport.DocumentOutput.targets` is shared with `OpenTransport.Server.Generator` (in-source import and the packed
  `build/` file).
- `GetOpenTransportCatalog` and `GetOpenTransportOpenApi` return the emitted files after a build so a multi-service merge
  can discover them.
- MSBuild confinement of catalog and OpenAPI output paths matches `DocumentPath.Inside`: trailing separators on the
  project root are trimmed, Windows comparison is ordinal-ignore-case, and both directory separators are accepted
  (`OTG0009`).
- User-chosen catalog and OpenAPI files are copied to the build output and publish directories (the default catalog
  under `IntermediateOutputPath` is not).
- `MapOpenTransportDocument` and `MapOpenTransportDocumentFile` on `OpenTransport.Session.WebSocket` load the JSON once,
  send a SHA-256 ETag and `Cache-Control: no-cache`, and answer 304 for a matching `If-None-Match`.

### Service and hub authoring attributes emit the catalog (`OpenTransport.Server.Generator`; #236)

- **Authoring:** `[OpenTransportService]`, `[OpenTransportHub]`, `[OpenTransportRecordHub]`, `[OpenTransportOperation]`,
  and `[OpenTransportPush]` on `OpenTransport.Session` declare services, hubs, operations and pushes in C#.
- **Generator:** `OpenTransport.Server.Generator` discovers those attributes with `[DataContract]` types in one walk and
  writes codecs plus `OpenTransportCatalog.Json` (`types`, `services`, minimal `closedUses`). Referencing both this
  package and `OpenTransport.Serialization.Generator` in one project is `OTSV0001`.
- **Catalog format:** Core catalog rules cover services, operations, unified `security.roles`, and record hubs
  (`OTS0037`–`OTS0040`; OT-CAT-060 to 080, 120 to 122).

### OpenTransport.Quic pin moves to `0247355`

- `build/quic-pin.txt`, the `OpenTransport.Quic` line of `build/release-pins.txt`, and the pin named in
  `docs/design/session-webtransport.md` move together from `a07fd5cff8d6753b005b902d20a423c4c444b9ab` to
  `0247355024aacac324dda3c0069151ccfc3a2513`.
- **Fix (`WebTransportSessionConnector.CopyOptions`):** forward `ClientCertificates`, `ConnectionReceiveWindow`, and
  `StreamReceiveWindow` when copying `WebTransportClientOptions` (keeping the caller's `ClientCertificates` collection
  untouched so `WebTransportSession.ConnectAsync` validates every entry fail-closed before connecting). These three
  properties were previously dropped.
- **OpenTransport.Quic `#44`, `#45` (certificates):** adds `ServerCertificateSelector`, `ClientCertificates`,
  `ClientCertificateRequired`, and `ClientCertificateValidationCallback` on the WebTransport layer. Server-side
  client-certificate validation skips the SNI target-name check (removing the spurious `RemoteCertificateNameMismatch`
  on Linux and macOS while still verifying the chain and client-authentication purpose).
  `WebTransportListener.ListenAsync` rejects setting both or neither of `ServerCertificate` and
  `ServerCertificateSelector`, or setting `ClientCertificateValidationCallback` without `ClientCertificateRequired`
  (`ArgumentException`), and enforces `DisableCertificateDownloads = true` and
  `RevocationMode = X509RevocationMode.NoCheck` on client-certificate chains. Post-handshake TLS alerts
  (`AuthenticationException`) now terminate immediately as `WebTransportException(WebTransportError.ConnectionFailed)`
  instead of waiting for `SettingsTimeout`.
- **OpenTransport.Quic `#42`, `#47`, `#59` (close and disposal):** a cancelled `WebTransportSession.CloseAsync` still
  closes the owned connection (`#42`); a failed connect disposes its CONNECT stream, peer control and QPACK streams are
  disposed when their connection ends, and `WebTransportSession.CloseAsync` bounds `WriteCapsuleAsync` by
  `CloseTimeout` (`#47`); disposing a session or stream no longer waits indefinitely for the peer or strands queued
  writers (`#59`).
- **OpenTransport.Quic `#21`:** O(1) `MaxConnectionsPerAddress` lookup (avoiding per-`ClientHello` connection walks and
  IPv6 `IPAddress` allocations), plus receive-window-on-the-wire and C1 `obs-text` (`0x80`, `0x9B`, `0x9F`) tests and
  two-phase listener field documentation.
- **OpenTransport.Quic `#51`:** reverse-proxy `MaxHandshakesPerAddress` documentation and tests (no default change).
- **OpenTransport.Quic `#29`, `#32`, `#61`:** test-stability fixes (`CapTests` refusal reads observed, `#29`; QPACK and
  control-stream reset timing, `#32`) and macOS loopback-alias (`127.0.0.2+`) skip fixes (`#61`).

### WebSocket close and write bounds: the frame on the wire is finished, 30 s from the start of every write, a close after the frame (OT-SES-942, 943, 940; #201, #223)

- **Behaviour change (OT-SES-943):** every frame on the WebSocket has a bound of 30 s on the session clock **from the start of
  its write**, whether its stream was cancelled or not (it was counted from the cancel of the stream until now). If the
  transport has not taken the whole frame by then it is aborted with no close frame and the session is reported
  `overloaded`. A stream cancel never abandons a frame on the wire: the frame is written whole, and the `RESET` follows it.
  The silence timer of OT-SES-940 keeps counting during a write: a connection that is silent while a frame is on the wire ends
  when the frame has been taken (a close frame with no code), or at the 30 s of the frame.
- **Behaviour change (OT-SES-942):** a side that receives a WebSocket close, or decides to close, no longer cuts the frame it is
  writing. Its close frame goes after that frame and after no other (a frame that has not started is abandoned); if it has not
  gone 2 s after the close was received or decided, counted on the session clock (it was real time), the connection ends
  without a close frame, and the code the side has stands. Disposing a session object with a frame on the wire ends the
  connection at once.
- **Behaviour change (OT-SES-940):** a message that has not arrived whole 30 s after its first byte, whatever pings came meanwhile,
  ends the connection with a close frame that carries no code and the session going-away. It closed `protocol-violation`
  with a code, and, because cancelling the pending receive aborts the socket, no close frame reached the peer at all.
- **Fix (#201):** the reset of a stream that waited for a held AUTHENTICATED write is no longer unbounded: the held write has the
  30 s of OT-SES-943, then the session ends and the 98 operation slots are released.
- **Fix (OT-SES-920):** a `RESET` whose caller cancels while it waits for the write lock was never sent, although its stream was
  already marked reset, and its id waited for the peer's terminal frame; once the stream is claimed for a `RESET`, the caller's
  token ends its own wait only, and the `RESET` goes out after the frame on the wire.
- **Fix (#223, OT-SES-332, OT-SES-923):** a stream whose server direction ended before the client's END (a handler that writes its
  own `END`) was kept for the life of the session when the client never ended its direction. When the handler returns
  with the client's direction open, the server stops it with a `RESET` `cancel`, which brings the id under the cap of
  OT-SES-923 and leaves no stream routed. A client whose `END` has not reached the server yet when the handler of a short call
  returns may be sent this `RESET` (it is for an id that is over for that client, and dropped, OT-SES-922).
- **Behaviour change (OT-SES-943):** the ping the server writes has the same 30 s bound as every other frame (it had 2 s of
  real time); a wait for the writer of an answer to a peer `RESET` or of an `overloaded` reset has a 30 s total wait bound on
  the session clock (it had 2 s of real time) and, when the session is closing meanwhile, ends without aborting the transport so
  that the close frame goes out.
- The four scenarios of `websocket.json` that were left (`ws-close-answered-while-a-frame-write-is-held`,
  `ws-frame-the-peer-does-not-take-ends-the-session`, `ws-cancel-does-not-abandon-a-frame-on-the-wire`,
  `ws-partial-message-is-no-activity`) run; every scenario of the file is implemented.

### Every frame a transport holds is charged its payload plus 64 bytes; the WebSocket client reads what the server sends with its answer (OT-SES-930; #215, #224)

- **Behaviour change (OT-SES-930, point P99; #215):** on both transports every frame a side holds, received or to send, counts
  its payload plus 64 bytes against the per-session budget (the type byte and the length are inside the 64), from its first
  byte read or its enqueue until it is handed on, refused, dropped or fully written. Until now the transports counted the
  bytes of the frame alone (the session already counted the 64 for what it held), so a peer that sent many small frames cost
  a handful of bytes each and was bounded by nothing but the count of its queue.
  - WebSocket: a frame queued for a stream counts its payload plus 64 (released when the call reads it, or the stream is reset,
    stopped, dropped by the call's end or closed); a message being read counts the payload bytes read so far plus 64, from its first byte; a frame to send counts
    its payload plus 64 for the write, less what the session already holds for it.
  - WebTransport: a frame being read counts one byte before that byte is pulled from QUIC and the 64 from the moment it has
    come (a stream that waits for a frame holds one byte, not 64), then the payload bytes before they are pulled; a frame to
    send counts its payload plus 64 for the write, less what the session already holds for it.
- **Behaviour change (OT-SES-930):** a `RESET`, an `END` or a `PROBLEM` to send counts its payload plus 64 bytes too, so on a
  budget with less than about 65 bytes free a `RESET` the receive loop owes (the `overloaded` reset of a stream past its cap,
  the answer to a peer's `RESET`) closes the session `overloaded`, with its close frame, where it used to reset one stream. A
  `RESET` that waits for the frame on the wire is charged when it is asked for and released when it is written.
- **Behaviour change (OT-SES-930):** the inbound queue of a WebSocket stream no longer has a count of 16 frames. A peer that
  sent 17 small frames to a call that had read none of them had its stream reset `overloaded`; the spec bounds the objects a
  side holds by the 64 bytes each counts, so the queue is bounded by the stream's byte cap and the session budget alone.
  The queue is one node per frame, so what is held in memory is what the budget counts, and nothing is kept once it is read
  empty. The frames a call has not read when the peer abandons the stream with a `RESET` are dropped with the budget they were
  charged (they were released at the `RESET` while they stayed in memory, readable); after the peer's terminal frame a `RESET`
  only ends the id, and a stream no call has read from yet keeps its OPEN: their frames stay readable and charged until the
  call reads them, resets or stops the stream, or ends (a new internal hook, `IDroppableStream`, which the server calls
  when the driver of a stream ends, whatever ended it). A frame the peer still sends for a call that is over is read off the
  wire and discarded, held by no one. Scenario
  `ws-small-frames-are-charged-their-overhead` (a budget of 4,096 bytes and 64 messages of 20 bytes close the session
  `overloaded`) runs, with `ws-accept-queue-full-closes-overloaded` and `ws-control-queue-over-cap-closes-overloaded`
  (the REFRESH frames of the scenario against the duplex).
- **Fix (#224, RFC 6455 section 4.1):** the WebSocket client read the answer to its upgrade in blocks and dropped the bytes
  after the blank line, so a server that sent its first message in the segment of its answer lost it. The answer is read to
  its blank line and no further.
- **Generated client:** a request write that failed because the server ended the call, and whose answer is no `PROBLEM`, gives
  the call up with a `RESET` `cancel` (the emitted `RaiseServerAnswerAsync`; the three golden clients change by one call), so
  what the server sent after its answer is dropped with its charge and not kept for a call that is over.
- **Fix (WebTransport):** a reset of a stream that dropped the bytes of a frame being read from another thread, while the read
  was in flight, could release the budget of that read twice. What a stream holds is one account under a lock, and a release
  never takes more than it holds.

### WebSocket resets: at most 1,024 ids that wait for an answer, the client checks the upgrade answer (OT-SES-922, 923; #207, #203)

- **Behaviour change (OT-SES-923, point P129; #207):** a WebSocket side holds at most **1,024** operation-stream ids whose `RESET` it
  sent and no answer has come for, for a server and a client alike; the number is fixed and is no option. The `RESET` that
  would make the 1,025th is not sent: the session is closed `overloaded` instead. A `RESET` that answers a `RESET`, and one
  sent after the peer's terminal frame, wait for nothing and hold no id. The id is released when the answer, or the peer's
  terminal frame, is read. A terminal frame that ends the peer's direction counts as read from the moment it arrives, also
  when the stream's queue refuses it. The frames the call did not read are dropped, with the budget they were charged, when
  the `RESET` is decided. Until now a hostile client that opened streams a server refused or ended with a `PROBLEM`, and
  never answered the `RESET`, made the session keep one stream object, and the frames it had queued, per id for as long as
  the session lived. The session keeps the number alone: the stream is no longer routed, and the frames of the id are
  discarded until the answer or the peer's terminal frame (OT-SES-920).
- A `RESET` is claimed once per stream (two that race, the application's and the answer to one that crossed it, send one),
  a session that is closing sends none (OT-SES-241), and a `RESET` whose write was cancelled before it reached the wire
  still waits for the peer's terminal frame and holds its place in the count.
- OT-SES-922 (a `RESET` is answered at most once, an answer is never answered, a `RESET` for an id that is over is dropped,
  one for an id never opened closes the session) was implemented; nine of the ten scenarios of `websocket.json` that state it
  now run (`ResetRuleTests`, `ClientResetRuleTests`) and move to the implemented list. The tenth,
  `ws-client-reset-after-the-terminal-frame-holds-no-id`, has the client reset a stream whose two directions ended; the spec
  withdrew it (OpenTransport issue 119, spec 76b8cef), and its rule, with the client direction open, runs.
- **Fix (#203, RFC 6455 section 4.1):** the WebSocket client refuses the answer to its upgrade unless it carries
  `Sec-WebSocket-Accept` equal to the accept value of its key, `Upgrade: websocket` and `Connection: Upgrade` (names and tokens
  read without regard to case), once each of accept and protocol, with no folded line and no space before a colon, and a
  status line of exactly `101`. The refusal is an `InvalidOperationException` that names nothing the server wrote.
- The open points of the WebSocket slice stay with the next two pull requests: the buffers of OT-SES-930 (2c-2) and the close
  and write bounds of OT-SES-942 and 943 (2c-3).

### Every request message and OPEN is charged from its bytes before it is decoded, with the walk of OT-SES-354 (pin 76b8cef; OT-SES-353, 354, 341, 106; #225)

- `build/spec-pin.txt` and the `OpenTransport` line of `build/release-pins.txt` move together to
  `76b8ceff6fa2d553ea6e2959da1e5dd816ec898b`.
- **Behaviour change (OT-SES-353, 354, point P133):** the server charges every `MESSAGE` a client sends, whatever the shape of
  the call, and the payload of every `OPEN` and of a record patch, to the per-session budget at the payload plus 64 bytes for
  each value of the walk of OT-SES-354, **from the bytes, before the value is decoded or judged**, in place of the frame's own
  charge. A message whose charge passes the budget closes the session `overloaded` with no `PROBLEM`, a value deeper than 64
  levels and a value that would be refused included; one that fits and is refused is released before the `PROBLEM` 400 is
  queued. The charge of a message lasts until the next read of the call completes, until the call writes its `PROBLEM` or
  ends, and until the call ends when the call keeps it (the collection of a client stream). A unary request waiting for an
  `END` that never comes is charged for as long, because the dispatcher keeps the request until it hands it to the handler: 98
  calls of 4 MiB cannot be held for free.
- **The walk counts differently** from the scanner of PR 220: a map key counts (a map entry counts two) and a JSON member name
  counts, the walk stops at the end of the top-level value (bytes after it count nothing), at a byte no token starts and where
  the payload ends. `MessageWalk` of the session and the walk the generated dispatcher carries are the same walk (one is the text of the other
  with other helper names), and both run the 33 payloads of `conformance/session/message-values.json`.
- `OperationCall.TryRetain` keeps the charge of the message the call read last (it is not charged twice) and charges what the
  caller counts beyond it. **API addition (owner decision):** `OperationCall.ReleaseRetained(int bytes)` gives back what is
  charged for a message the caller has handed on, at most what is charged (the message read last, then what `TryRetain` kept):
  the generated dispatcher calls it right after it decoded a unary, server-stream or duplex request, so the charge of a request
  ends when its handler has it (OT-SES-353: "until the message is handed to the handler") and not when the call ends (for a
  server stream the life of the stream) or when the next read completes (an idle duplex call holds nothing for its last message).
- **Behaviour change (OT-SES-341):** the generated dispatcher answers a refused request of a unary, server-stream or duplex
  call with the reason code as `detail`, as it already did for a client stream; the other `invalid-data` refusals (a slot, a
  record patch) follow in #221.
- The WebSocket scenario `ws-client-reset-after-the-terminal-frame-holds-no-id` is withdrawn by the spec and leaves the list;
  the new `ws-client-reset-after-the-terminal-frame-of-an-open-record-holds-no-id` is classified (it runs in
  `ClientResetRuleTests`). `OtSes923_AResetKeepsNoFrameOfTheStreamAndHoldsOnlyItsNumber` (PR 222) waits for the budget at rest:
  it read it the moment the peer had read the RESET, before the write released the 3 bytes it charged.
- Tests: `MessageWalkVectorTests`, `RequestChargeTests` (the charge, its release, the adoption, the PROBLEM, the OPEN), and in
  `ClientProblemTests` the request scenarios of `operations.json` and `limits.json` (a client stream, a unary request, a duplex
  message, a value deeper than 64 levels, an OPEN, 4 MiB of values), a request held until an END that never comes,
  `RequestChargeEndsAtHandOff` and `IdleDuplexHoldsNothing` (the two that prove `ReleaseRetained`), and the vectors through the
  emitted walk, compiled as its own class from the emitted text.

### Record races, kept messages are charged, a failed refresh is always reported (OT-SES-700, 705, 353, 341, 264; #150, #219, #137)

- **API addition (approved by the owner):** `OperationCall.TryRetain(int bytes) -> bool` (OT-SES-353). A handler or a
  dispatcher that keeps the messages of a call charges each one to the per-session byte budget with it; it returns `false`
  when the budget is passed and the session is closing `overloaded`. The server holds the charge until the call ends and
  releases it then, whatever way the call ends; a call that has ended accepts no charge; a negative `bytes` throws
  `ArgumentOutOfRangeException`. A refused charge closes the session `overloaded` and the handler's return is not answered
  with a `PROBLEM` 500 on top of the close, a handler that fails after the refusal included.
- **Behaviour change (OT-SES-353, #150):** the generated dispatcher charges every message it collects for a client stream its
  payload plus 64 bytes for each value in it, before the codec reads it (a private scanner of the generated file counts the
  values from the bytes: a MessagePack value is a token and a map's keys are not values; a JSON value is an object, array,
  string, number or literal and an object's names are not values; a payload that is cut counts every token it holds, so a
  header that promises more than the payload holds cannot lower the charge). The scanner and the drain are emitted only into
  a dispatcher that has a client-stream operation. A message that passes the budget closes the session `overloaded` before the client's `END`; until now only
  the frame was charged and the collection was bounded by the `END` alone. The three golden dispatchers are regenerated.
- **Behaviour change (OT-SES-341, #150):** the generated dispatcher judges each `MESSAGE` of a client stream when its frame
  is read, and no longer when the call ends: a message its codec refuses, an empty one included, is answered at once with
  `PROBLEM` 400 `invalid-data` whose detail is the reason code (`under-read` for an empty payload), then `STOP_SENDING`
  `cancel`, and nothing of it is kept. The refusals of the other operations (a unary or server-stream request, a duplex
  message, the parameters of an `OPEN`, a client channel message, a record patch) still carry no detail: #221.
- **Fix (OT-SES-264, #219):** the report of a failed automatic refresh that met a lost connection (`connection-lost`) was lost
  when the client was disposed right after the connection was lost, because the dispose cancelled the wait that carried it;
  it is reported once whichever comes first.
- **Tests (OT-SES-700, 705, #137):** the three open races (a change or a deletion published during the open follows the record
  the hub read; a refused open carries nothing that was published during it) and the client that stops waiting for a record
  and keeps following run as scenarios; the four scenarios move to the implemented list. #137 (the held write of a handler
  that returned) was already fixed by earlier commits; its tests are in `SessionRejudgeGapTests`.

### Spec alignment: the parse-depth guard, the floor of the automatic refresh, the close with no reason (pin a059841; OT-CAT-022, OT-SES-265, OT-SES-242, #213, #214)

- `build/spec-pin.txt` and the `OpenTransport` line of `build/release-pins.txt` move together to
  `a0598417f5ddde6fed4c81ef02a09b42239feeab`. The refusal cases the tests expect are 453 (four more), in the catalog reader,
  the OpenAPI emitter command and the OpenAPI refusal tests; no vector of `vectors/` changed.
- **Behaviour change (OT-CAT-022, point P130):** a type expression that nests more than **130** syntactic levels is refused
  `type-nesting-too-deep` before it is built, in both parsers (the catalog reader's and the OpenAPI emitter's; the emitter's
  guard was 512 and refused it as an invalid expression). A syntactic level is a constructor or the kind or bare name at the
  end of a path: 130 is the most a valid expression has (64 lists, 65 nullables and the kind), so the guard of 129 of the
  previous pin refused a valid one. OT-CAT-053 (64 levels that count) is unchanged.
- **Behaviour change (OT-SES-265, point P131):** the automatic refresh of a client sends its first `REFRESH` no sooner than 10 s
  after it read `AUTHENTICATED`, and each later one no sooner than 10 s after it sent the previous `REFRESH` when that was
  answered with `REFRESHED`; a lifetime the peer sends does not move the floor, and after a refusal or a failure the backoff
  of OT-SES-258 and 263 applies and not the floor.
- **Behaviour change (OT-SES-242, 240, point P132):** a WebSocket close with the code 1000 and an empty reason is not a `done`
  close: the session is reported closed `going-away`, as the WebTransport application error code 0 with an empty reason
  already was (it was `protocol-violation`). A code of the table with a reason that is not its name, and a code outside the
  table, are still `protocol-violation`.
- OT-SES-960 (the backoff of a client that reconnects by itself): **no NET client reconnects by itself**, so no code of this
  library is bound by it; this is a conformance statement and not a deferral. The table is documented for hosts in
  `docs/adoption.md` ("Reconnecting is the host's").
- The classification of the new scenarios: the three refresh floor scenarios and the four close scenarios are in the implemented
  lists; the six `ws-*reset*` scenarios (OT-SES-923) belong to the WebSocket PR.

### Server: held frames count payload plus 64, a terminal write deadline, a handler that returns is ended (#210, #143, #138, OT-SES-930, 944, 334)

- **API addition:** `SessionOptions.TerminalWriteDeadline` (OT-SES-944), default 5 s, greater than zero and at most 30 s, refused
  by `Validate()` and by the `SessionServer` constructor before it serves; `SessionLimits.TerminalWriteDeadlineSeconds` and
  `TerminalWriteDeadlineCeilingSeconds`.
- **Behaviour change (OT-SES-944):** every terminal frame the server writes on an operation stream (a handler's `END` or
  `PROBLEM`, a refusal, the 500 after a failed handler or hub, the ending of a handler that returned, the `PROBLEM` 503
  `client-too-slow`, the `END` after a deleted record) has the deadline, counted from the decision and including the wait for
  the writer; past it the stream is reset `internal-error` and nothing more is written on it. The ending of a queue (a full
  client channel, a record that ends) is cut off at the deadline counted from the moment it is decided, whatever queued
  frames the peer has not read. The `PROBLEM` of a re-judge keeps the deadline of OT-SES-259.
- **Behaviour change (OT-SES-334, #138):** a handler that returns normally without ending its call is ended by the server,
  `END` when the row of its shape is complete and `PROBLEM` 500 `internal-error` for a unary or a client stream with no
  response, with `STOP_SENDING` `cancel` when the client has not ended. A handler that wrote its own terminal frame or finished
  the stream gets nothing more. Before this a returned handler left the stream with no ending.
- **Behaviour change (#210, #143):** a push queued for a client channel and every message a record hub holds (snapshot, the
  pending change, the notes queued behind it) count their payload plus 64 bytes against `SessionBufferBytes`; a lower budget
  holds fewer small frames. The charge told to a transport for a precharged write never exceeds the frame.
- Tests: `ClientChannelBudgetTests`, `TerminalWriteDeadlineTests`, `HandlerReturnTests`; the four `terminal-write-deadline-*`
  scenarios are in the implemented list; the later-slice scenario lists say which PR clears each.

### Notes sample: `--allow-origin` for a browser page of a known origin

- The sample's `--serve` mode takes `--allow-origin <origin>`, any number of times, and lets in a browser page of exactly
  that origin next to `https://app.example` (OT-SES-012). The library compares an `Origin` with its allow list exactly, so
  the sample adds exact strings and has no pattern: a page served on a port the test runner chose passes its own origin
  once it knows it. A value is the text a browser sends (lowercase `http` or `https`, a lowercase host, the port unless it
  is the default of the scheme) with no path, query, fragment, userinfo or trailing slash; anything else, a missing value
  and an unknown argument refuse to start (exit 2) without echoing the value. Without the flag only `https://app.example`
  is allowed, as before. No library API changes. Documented in `samples/Notes/README.md`.

### Spec alignment: the local problems are reserved (OT-SES-412, pin ea9126c)

- `build/spec-pin.txt` and the `OpenTransport` line of `build/release-pins.txt` move together to
  `ea9126c4f0268a5a7b38672782e75f6a808108c2` (spec PR 112, OT-SES-412, and one sentence of OT-CAT-120); the spec between the
  two pins changed no vector and no count; `session.catalog.json` lists 503 for `Get` and `range` joins `frameReason` in
  `scenarios.schema.json`.
- A client refuses a `PROBLEM` whose `type` is, byte for byte, `https://opentransport.dev/problems/token-provider-failed`
  or `https://opentransport.dev/problems/connection-lost`, whatever its status, title and other members, as it refuses a
  status outside OT-SES-401 (OT-SES-403, reason `range`): `Problem.HasAllowedStatus` is false for it (its documentation
  says so). An answer to a `REFRESH` closes the session `protocol-violation`, and a refresh that awaits it fails with
  `SessionClosedException`; an automatic refresh reports `AuthenticationRefreshFailed` once with no problem and keeps no
  schedule (**API change, approved by the owner on 2026-12-14 ("Reserve the types + nullable event"):** the event is
  `Action<Problem?>`, and the argument is null when the report is the closed session; subscribers that read the problem
  must handle null); the generated clients reset an operation stream
  `frame-error` and fail the call. Another case, a fragment or a trailing path is another type and passes.
- **Behaviour change of the server:** a handler's problem of a reserved type is answered with 500 `internal-error`
  (OT-SES-410) even when the operation lists 503, in `OperationCall.WriteProblemAsync` and in a record hub's fault.
- Tests: `LocalProblemTests` and `ClientRefreshFaultTests.LocalProblem`; the two new refresh scenarios are classified in
  the slice (`framing.json` and `operations.json` carry one scenario each of the same rule, covered by the same tests).

### WebSocket: a stream that is over is forgotten

- The multiplexer kept every stream it had ever routed to for the life of the session, so a session that carried many
  calls grew by one stream object (with its receive queue) per call, although OT-SES-910 says an id that is over is
  never used again and OT-SES-920 says the side that sent a `RESET` "forgets the id". A stream is now forgotten when
  both its directions have ended, when the answer to its `RESET` (or the peer's terminal frame) is read, when it sends a
  `RESET` after the peer's direction had ended (no answer is owed), and when a `RESET` of the peer has been answered. A
  `RESET` of ours releases the budget of what is queued for the call, and the two ends of a stream are set in one atomic
  step, so exactly one of the writer and the receive loop sees both. A stream whose two directions ended is over and
  sends no `RESET`. Ids are dense and never reused, so an id below the next one that is no longer routed is an id that
  is over, and the session keeps no record per ended call.
- What the peers may send is unchanged: a frame for an id that is over still closes the session `protocol-violation`
  (OT-SES-910), and a `RESET` that crosses the end of a stream that is over, as a cancel racing the `END` does, is
  ignored, with no answer owed.
- Tests: 1,000 calls on one session ended by `END`, by the client's `RESET` and by a `PROBLEM` with the server's `RESET`
  and by the server's `RESET` after the request ended leave no stream routed on either side, a `RESET` for a forgotten
  id does not close the session and a frame for one still does, from either side; they fail without the change.

### Spec alignment: the catalog rules, the validator and the derived names (pin 91583a7)

- `build/spec-pin.txt` and the `OpenTransport` line of `build/release-pins.txt` move together to
  `91583a7536cb9185349582a1585fe66a402f37f0`. The counts the tests expect change with it: 449 refusal cases (the
  catalog reader, in both services modes, and the OpenAPI emitter), 118 decimal-arithmetic vectors, 683 wire vectors, 34 generator
  diagnostics, 83 session vectors, 11 `invalid-map-key` cases (two of them with a type parameter as a key, checked by the
  catalog reader only). The time schema has no `format`, and the uuid `propertyNames` is the pattern alone.
- **Behaviour change of the catalog reader and the generators** (a catalog they accepted before is refused now):
  - `method` is optional: an operation that lists `rest` needs one, an operation that does not has none (`invalid-method`);
    a `push` has no `request` (`request-not-allowed`, OT-CAT-060); `nullable-operation-type`; `roles-order`;
    `problems-order`; hub roots count for `duplicate-path`; the generated parameter names `request`, `cancellationToken`,
    `call` and `session` are `reserved-parameter-name`; an operation named `session`, and `OpenClientChannel` in a hub with
    a push, are `generated-name-collision`. The catalogs of the samples, the golden files and the tests lost the `method` of
    their session-only operations and the `request` of their pushes.
  - A `pattern` is at most 8192 code points, an integer token at most 40 characters (a longer one is a schema finding), a
    parent chain at most 64 (`parent-chain-too-deep`, OT-CAT-021).
  - Closed generic uses are counted once for the whole catalog by their structure (`generic-instantiation-limit` is
    reported once), also with the services ignored, where the uses the services write still count and nothing else they say
    is judged. The finite-value check, the `clientDefault` walk and the redundancy check of `closedUses` follow the spec's
    rewritten rules, key a closed use by its structure and never by its text, and use no stack for the depth of a type; a
    `clientDefault` walk stops at a closed use that was refused or not closed. A type expression nests at most 129
    syntactic levels before it is built (`type-nesting-too-deep`), and the parent chains of a catalog are judged once each,
    so a catalog of any number of chained types costs their number. The other checks are linear in the size of the
    catalog too: the members a type hides and its positions are judged from the forest of parents once, the cases of a
    union, the mounts and the reserved routes of the services are looked up and not searched, the regular-generic check
    follows the strongly connected components of the graph of uses, and a use that names an undeclared type is no closed
    use. A chain of nullables is one `nested-nullable` finding at its outermost level.
  - Free text accepts U+200C and U+200D in the contexts the spec lists (`spec/free-text-joiners.json`, Unicode 17.0); the
    generated table carries the Unicode License V3 notice (`THIRD-PARTY-NOTICES.md`, packed with the generator).
- `SchemaNamer.Of` is tested against `derived-names.json` (OT-CAT-096), every `conformance/catalog/*.catalog.json` is
  accepted, and the joiner table is tested against the spec file. The refusal test prints every mismatch and not the first
  twenty.
- The conformance classification: the scenarios of this slice (the client refresh and lost-connection scenarios among
  them) are in the implemented lists; the later slices are named in the tests: the terminal write deadline and the
  record-hub open races, and the WebSocket queue, frame-charge, close and `ws-reset-*` scenarios (OT-SES-922).
- The generator package declares `MIT AND Unicode-3.0`. A message about a pattern shows at most 64 characters of it.

### WebTransport: a finished call returns its stream, so one session carries more than 98 calls

- A session stopped completing calls after 98 operation streams (OT-SES-951, one per session), however many calls had
  finished: the stream of a call that ended normally was never disposed, so the QUIC stream credit and the stream count of
  the session never came back. The binding now releases the stream of every call that is over: a client stream when both
  directions have ended (our finish, and the server's `END` or `PROBLEM`, a reset or the end of its direction), a server
  stream when its call ends. The release lets the peer's direction end up to its FIN, stops what the peer still sends with
  `cancel`, aborts a direction of ours that did not finish, and disposes the stream, all within
  `StreamResetDisposeTimeout`; the control stream is never released alone.
- A stream being released counts with the operation cap until it is gone, so the protocol layer refuses with `refused`
  before the transport refuses with its own limit. A write a handler leaves running to a peer that does not read no longer
  holds the stream and its slot past that bound: the stream is reset with `cancel`.
- Tests: 300 sequential unary, server-stream, duplex, `PROBLEM`-ended and cancelled calls, and 300 unary calls in waves of
  90, on one loopback session; none of them completed past call 98 before.

### Spec alignment: the client (OT-SES-030, 031, 263, 264, 343, 404)

- **Behaviour change of `AuthenticationRefreshFailed`:** a token provider that throws or returns no token (null or
  empty) in an automatic refresh is a failed attempt (OT-SES-263): no `REFRESH` is sent, the event is raised once with a
  client-built problem (503 `token-provider-failed`, `detail` null, nothing of the exception) after the refresh gate is let
  go, and the client tries again after 5, 10, 20 and 40 s, then every 60 s, counted together with the refusals of a
  `REFRESH`. It used to be kept for `DisposeAsync` or the next `RefreshAuthenticationAsync`; only a failure that comes while
  the client is stopping is still kept. An automatic refresh that meets a lost connection raises it once too (503
  `connection-lost`). The two problems are built in the client, never written, and their types are in the protocol's
  namespace without being in the table of section 6.2 (the spec says nothing about them).
- A client whose control stream is lost to a failure of its own transport, or whose `REFRESH` write fails, ends the session
  as a lost connection (OT-SES-264): the transport closes its side with no session close code (an internal capability of the
  WebSocket, WebTransport and in-memory duplexes) and the close is recorded as `going-away`, a refresh waiting for
  its answer fails with `SessionClosedException` (`going-away`) and not with the write error, and a call opened afterwards
  fails at once and opens no stream.
- `OpenCallAsync` encodes the `OPEN` frame before it opens a stream, and the generated unary and server-stream clients
  encode their request before they open the call: a value that cannot be encoded opens no stream and writes no `OPEN`
  (OT-SES-343). The failure names the reason code of the write refusal (`flags-mask`, `non-canonical-text`, ...) and not
  `invalid-data`.
- The message of a `RemoteProblemException` and of a refused refresh holds the status and, when `type` is the protocol
  prefix and a code of the table of section 6.2, that code: no `title`, `detail`, message, path or other `type`
  (OT-SES-404). The refresh refusal used to put `title` in its message, and the message of a refused WebSocket upgrade
  used to carry the server's status line. The client decides on the `type` of a refusal (`stale-credential`,
  `subject-changed`), not on its `title` (OT-SES-403).
- The cleartext rule judges the host as the RFC 3986 grammar reads it from the text of the address: `127.1`, `0x7f.0.0.1`,
  `0127.0.0.1` and `2130706433` are names and so remote, an IPv6 literal with a zone identifier is remote, and
  `localhost` is connected at `127.0.0.1` or `::1` without asking a resolver (OT-SES-031). The WebSocket client opens its own
  connection, so it asks no proxy and follows no redirect.

### Spec alignment: session limits and credentials (OT-SES-111, 223, 224, 227, 930)

The rules are those of spec 1c6e8f1 and later, ahead of the current pin: this change moves no pin, the catalog alignment that follows does.

- `SessionOptions.MaximumCredentialLifetime` is at least 30 s and at most 24 hours, and `expiresIn` is at most
  86,400,000,000 microseconds on every frame: a client of this library closes `protocol-violation` on an `AUTHENTICATED` or
  `REFRESHED` above it (OT-SES-111, OT-SES-224). The 24 hour ceiling leaves no lifetime a system timer cannot wait, so the
  expiry and refresh timers no longer split a wait (#185, #104).
- New option `SessionOptions.SessionBufferBytes` (OT-SES-930): the per-session byte budget, 16 MiB by default, never above
  it, at least one byte; both hosts and the in-memory server use it.
- A stream that waited for a held `AUTHENTICATED` write is reset `timeout` when the 10 s of its `OPEN` end, not `refused`
  (OT-SES-223, #188).
- A validator that answers 9,900 ms after the session was established is judged, not closed (OT-SES-227): tests for both
  answers.
- The client counts its refresh wait on the monotonic clock, as the server counts its expiry: a step of the wall clock
  (a time service, a restored machine) no longer delays the refresh past the credential, and no step can ask the timer
  for a wait it cannot take. Before, the due time was a wall-clock instant, and with the clamp of the wait gone a backward
  step of more than about 49.7 days would have thrown inside the timer callback.

### WebSocket: an oversized message is refused from its header, in both directions

- The receive loop no longer buffers a whole message that declares a `MESSAGE` over the 4 MiB message ceiling or an `OPEN`
  over 16 KiB: as soon as the header is read its stream is handed the header (a stream the header cannot belong to closes
  the session at once), and the rest of the message is read and dropped, charging none of it to the session budget, until it
  ends, the 30 s of a started frame pass, or it goes past the frame ceiling (the session closes `overloaded`, as a buffered
  message did) (OT-WIRE-602, OT-SES-340, #168).
- A `MESSAGE` over the client's limit that a server sends is refused on its stream with a reset `too-large` and the session
  goes on, as the server side already did for the client's (OT-SES-342, #169).
- #139 (`HostileTests.OtSes921_UnknownResetCodeIsInternalErrorAndAnswered`): 300 repeated runs inside a full assembly run did
  not reproduce the failure. The test sent its `RESET` on the socket beneath the client's own duplex, so the duplex did not
  know it had reset the stream, took the server's answer for a `RESET` of the peer and answered it with a `RESET` of its own;
  that late `RESET` overwrote the code the server's call had read (`cancel` for `internal-error`), which a call that woke late,
  under load, could see. The test now resets through the duplex (`ResetAsync` with the code 0x63), which takes the answer as
  its own. What a receiver does with a `RESET` for an id it has already answered is not in the spec: proposal in #139.

### Licence: Objective Holdings Source-Available License 1.0

- The repository and its packages are source-available under the Objective Holdings Source-Available License 1.0
  (`LICENSE.md`; `CLA.md` for contributions). Versions published before its effective date stay MIT.
- Every file the generators write carries a three-line licence header after the generator marker line (and after the
  `// services: not validated` line, when it is written), so `check` reports a folder written by an earlier generator as
  out of date until it is generated again.

### Session client: refresh calls honour their token, the REFRESH queue stays at one entry, the generated server-stream client resets on cancel

- `RefreshAuthenticationAsync` returns at once when its token is cancelled, also while the `REFRESH` write is blocked: the
  write goes on and the refresh gate stays held until it ends, so no second `REFRESH` is written meanwhile (#133).
- A call that comes while a `REFRESH` is written and unanswered waits for that answer instead of writing another one, so a
  server that never answers costs one queue entry and not one per cancelled call (OT-SES-262, #170).
- An entry takes an answer only once its write has begun: a `REFRESHED` or control `PROBLEM` read before that answers nothing
  and closes the session `protocol-violation` (OT-SES-262, #171).
- The refresh timer's re-armed wait is rounded up to a whole millisecond, as the server's expiry timer's is, so a timer that
  fires early does not spin (#189).
- The generated client of a server-stream or duplex operation resets the stream with `cancel` when its caller cancels the
  token (also while the request is written) or stops enumerating before the server's `END` (OT-SES-351, #182).
- A `REFRESH` whose write began and failed ends the session (going-away): the control stream's framing is unknown, so no
  later `REFRESH` could be told from the answer of this one (OT-SES-262).
- An in-memory stream that was reset by this side reads the end at once: frames queued before the reset are not delivered, as a QUIC stream whose read side was aborted delivers none (OT-SES-500). That was the cause of the flake
  of `ServerStreamCancelTests.APeerCancelOfAGeneratedServerStreamCancelsTheStubAndDisposesItsEnumerator` (#194).

### Session server: a built-in signal, one activity and one counter per session (System.Diagnostics only)

- One `ActivitySource` and one `Meter`, both named `OpenTransport.Session` (`SessionTelemetry.Name`, the only public
  name added besides its type). The activity `opentransport.session` (server kind, a new trace) runs from the establishment
  of a session to the close of its transport, and the counter `opentransport.session.established` (unit `{session}`) counts
  the sessions established. Both are tagged `transport` (`webtransport` or `websocket`) and `http.version` (`3` for
  WebTransport; `1.1` or `2` for WebSocket, as the host reports it; a protocol string that is none of HTTP/1.0, 1.1, 2 and 3 is `other`). No
  logging dependency, no log line.

### Session server: the expiry deadline is monotonic, streams wait for `AUTHENTICATED`

- The deadline of a credential is counted on the monotonic clock from the send of its lifetime (`expiresIn`, OT-SES-224),
  not compared with the wall clock: a backward step of the wall clock no longer extends a session past its credential, and
  a forward step no longer ends one early (#186). The cap of the maximum lifetime counts from the acceptance on the same
  clock, so a step during the validation does not stretch it.
- `SessionOptions.Validate` refuses a `MaximumCredentialLifetime` outside 30 s to 24 hours (OT-SES-224, spec 1c6e8f1), so
  `TimeSpan.MaxValue` is an option error and not a faulted handshake (#185, #104).
  `CredentialExpiry.Cap` ends at the last instant a `DateTimeOffset` holds instead of throwing.
- A stream that arrives after the server handed `AUTHENTICATED` to the control stream and before that write completed is
  admitted and not read until the write completes; a peer that holds the write ends the wait at the 10 s of the `OPEN`
  with the reset `timeout` (OT-SES-223, #188). The accept loop also refuses a stream once the session is closing (#187).
- The timers are stopped, and the session marked closing, under the lock when the run ends (a peer close, a failed
  write) and in `DisposeAsync`, so an expiry callback cannot arm a timer on a session that has ended (#187).

### Session server: one stream's failed ending no longer skips the others; the gate owns the one ending

- A reset that throws inside the re-judge of one stream (the transport failed) no longer ends the walk: each stream is judged
  on its own, and the session closes `internal-error` after the last one, since a stream whose ending the transport refused
  may still be open for a principal that lost it (OT-SES-253, #162).
- The `PROBLEM` 403 that follows a denied read check at the open of a created record is written inside the re-judge deadline
  (OT-SES-259, #163), and that check no longer runs a second time after a late join gave the hub the principal that holds the
  session (#165).
- The stream gate refuses every write and finish after a terminal frame or reset the handler wrote itself with one
  `OperationCanceledException` on every transport, and ignores a reset after it; a handler's own reset claims the ending so
  a re-judge writes nothing after it (OT-SES-330, #164).
- A terminal frame (`END`, `PROBLEM`) that the transport failed ends the stream with the reset `internal-error` of OT-SES-259;
  a failed write of a client channel is observed and ends its stream the same way (#166).
- #137: the `PROBLEM` that follows the open-time read check of a created record is inside the re-judge deadline (#163), the
  session's own resets claim the ending first (6c9b92b8), and the bound on a refusal written at open that a peer that never
  reads blocks needs a spec decision (proposal in the issue).

### Session server: a session ends at its credential's expiry plus grace

- `SessionServer.OnExpiry` read the clock when the expiry timer fired and, finding it before the deadline, neither
  closed the session nor armed the timer again, so a callback that ran early (a system timer takes whole milliseconds
  and counts on another clock than the wall clock) left the session open past OT-SES-225. It now arms the timer for the
  time that is left, and every expiry wait is rounded up to a whole millisecond, so a timer that is early again waits
  again and never spins (#184).
- The expiry timer is armed when the session becomes ready, not after the write of `AUTHENTICATED` returns: a peer
  that never lets that write finish had a session with no expiry timer (#184).

### Tests: two assertions name their one outcome, the uuid map-key order is pinned before the colon

- `Round2Tests.ATypeTheGeneratedCodeCannotNameIsADiagnostic`: the hidden enum and the private record are each `OTS0025`;
  the `||` fallbacks (`OTS0025` or no compile problem, `OTS0025` or any diagnostic) are gone (#13).
- `UuidKeyedMapTests`: a uuid key of a JSON object that is out of order, repeated or not canonical is judged before the
  colon that is missing after it (`unsorted-key`, `duplicate-key`, `non-canonical-text`, not `syntax`; OT-WIRE-007,
  OT-WIRE-512) (#1).

### OpenAPI emitter and the banned-package gate: required keys, closing bounds, more package forms

- `OpenApiEmitter.Emit` called directly refuses a catalog that lacks a required key (or holds it as `null` or not as a
  string) with an `OpenApiException`, not a `NullReferenceException` (#157).
- The emitter closes templates from a worklist, not by recursion, and stops after 512 closed types for one use site
  (OT-CAT-022, `generic-instantiation-limit`): a chain of 512 closings through 62 list levels no longer overflows a
  1 MB stack, the 513th is refused, and a template that closes the next with two arguments at every step is refused
  instead of running until the memory is gone. It holds an expression that names an open parameter to the 1,024 parts
  too, before it walks it: a chain of parents that doubles its argument at every level was walked in full at every
  level. The count of closed types is of those a use site closes for the first time, never more than the check counts
  (#159).
- The banned-package gate (`Scripts/BannedTerms.cs`) also reads: ids with a `%XX` escape; the forms that name an MSBuild
  SDK (the `Sdk` attribute of any element, an `Sdk` element, `msbuild-sdks` in `global.json`, `#:sdk`);
  `dotnet-tools.json`, `global.json`, `packages.config` and `*.nuspec`; `DotNetCliToolReference`; and a file with
  another extension that a project imports (the `Project` text is split on `;`, each item read relative to the importing
  file, `$(MSBuildThisFileDirectory)` allowed, a rooted path refused) and a `ProjectReference` to a file of another
  extension; a `$token$` in a nuspec dependency id; `%XX` and property references in `#:package` ids. What it cannot read is
  an error (exit 2), not a pass: an id that names a property, an item or a metadata reference (MSBuild takes a property
  from other files, the command line and the environment), an import of a file it cannot find (unless it names a
  project file by its extension), a file that is not XML or JSON, a file it cannot open. New cases of
  `Scripts/banned-packages-selftest.sh` fail on the old gate. A banned package that arrives only through the restored
  graph is not seen (#156).

### Session: the one ending of a stream, the principal of a late joiner, and the deadline of an open's read check

- A stream that lives on and joins the re-judge's set after a refresh was stored, with its role intact, now runs with
  the principal that holds the session: the handler (`OperationCall.Principal`) and the record hub (`OpenAsync`) got the
  principal read at the `OPEN` before (OT-SES-253, #147). A `unary` or `client-stream` call keeps the principal it was
  opened with.
- A terminal frame (`END` or `PROBLEM`) a handler or a client channel is writing owns the stream's one ending until the
  write has failed or finished: the session's own reset (a stray client frame on a channel, an oversized record change)
  no longer claims the stream under it and follows it (OT-SES-330, OT-SES-501, #148).
- A transport that fails the re-judge's terminal write ends that stream with the reset `internal-error` of OT-SES-259;
  the write failure no longer leaves `RejudgeOneAsync` (#137). The record reader's resets of a refused client frame
  claim the stream's ending the same way (#148).
- The read check an open makes for a created record, when a refresh stored during the open, is part of the re-judge of
  that stream and is bounded by `rejudgeDeadline`: the stream is reset `internal-error` when it passes, and a slow hub
  no longer holds the operation slot for as long as the check runs (OT-SES-259, #149).
- Tests: a write an application still makes after a `PROBLEM` or a reset of the stream reaches no transport (memory,
  WebSocket, WebTransport), so a duplex stub that keeps writing after the generated dispatcher refused an incoming frame
  sends nothing after the ending: no code change was needed (#151). The wait for two live streams in `SessionRaceTests`
  waits for the channel's ready signal instead of yielding in a loop (#137).

### Limits: an oversized frame on the WebSocket, an empty record, the client's refresh answers

- WebSocket, server side: a `MESSAGE` over the operation's limit is answered `PROBLEM` 413 and then `RESET` `too-large`
  on its stream, and an `OPEN` over 16 KiB is a `RESET` `too-large`; the session goes on (OT-SES-340, scenarios
  `message-over-operation-limit` and `open-frame-too-large`). It closed `protocol-violation` before (#153). The client
  side of the binding still closes the session for a frame over its limit.
- `PublishRecord` refuses an empty payload with an `ArgumentException`, and a hub that opens a record with an empty first
  message ends the stream with 500 `internal-error` (OT-SES-410), as an empty answer of an apply does (#145).
- Client: the answer of a `REFRESH` whose caller stopped waiting completes only that `REFRESH`; it no longer completes
  the wait of the next refresh (one pending entry per written `REFRESH`, answered in order) (OT-SES-262, #134). A
  `REFRESH` whose write failed marks its own entry unsent, so it takes no answer and no other entry's (#135). A caller's
  cancellation together with the end of the session is `SessionClosedException` (#135). The write of a `REFRESH`
  follows the session, not the caller's token; the doc of `RefreshAuthenticationAsync` says so (#133). The refresh tests
  wait for the event instead of yielding in a loop (#135).

### The pins move to the current `main` of the four other repositories (first beta train, second move)

- `build/release-pins.txt` names the `main` commits of OpenTransport (spec `e67af01`), OpenTransport.Quic (`a07fd5c`),
  OpenSerializers (`98bbef6`) and OpenEndpoints (`9c765ec`); the OpenTransport.NET line stays `self`.
  `build/spec-pin.txt` and `build/quic-pin.txt` move to the same two commits in the same change, and the pin named in
  `docs/design/session-webtransport.md` with them.
- The spec pin carries the validator depth fix: a document nested 65 to 256 levels no longer crashes the schema engine
  (OpenTransport#85). It changes no rule and no vector: the case count of `refusals.json` stays 368.
  The Quic pin carries the close-ordering fix: a client session closes its connection only after the peer closed the
  CONNECT stream, so the peer reports the close code and reason (OpenTransport.Quic#39). The OpenSerializers and
  OpenEndpoints pins carry their discovery, merge and refusal fixes and the banned-package gate that reads project files
  as XML.

### Small fixes: the refresh hook order is a choice, `SessionClient.Lifetime` is published whole

- The CHANGELOG, the Notes sample and its comments said OT-SES-260 requires the refresh hook to run after `REFRESHED`
  is written; the rule only says the session must not depend on the callback and covers a throw after `REFRESHED`. The
  order is this implementation's choice, consistent with OT-SES-253 and OT-SES-260 (#98).
- `SessionClient.Lifetime` is a nullable `TimeSpan`, wider than a word, written by the control reader and read from any
  thread: a reader could see a torn value. It is published as one word now (#98).
- The spec pin check of the tests refuses a spec folder that lies inside another repository (an unpacked release
  tarball): `git rev-parse HEAD` there is the commit of the other repository, so the check said the spec was older,
  newer or diverged, or counted files as modified, about a repository that is not the spec's. It says the folder is
  not a checkout of its own and names the options now (#101).
- Test: a negative-zero `decimal` (`decimal.Negate(0.00m)`) is written as the zero of its scale on both wires and read
  back (OT-WIRE-305) (#82, first item).
- The OpenAPI emitter's comments say that a hub with nothing written gets no tag by its own choice (session.md 10.7 says
  only that such an operation is not written), and that an operation outside a hub is always written because the
  catalog check refuses a session-only one there (#108).

### Generated client: a request that cannot be encoded gives the call up, a record wait never waits for ever

- A generated client call (unary, server stream, client stream, duplex) whose request fails to encode left the call it
  had opened open: no `END`, no reset, the server held an `OPEN` until the session ended. The client now gives the call
  up with a reset `cancel` (the reset table of section 7.1: the sender gives up the call) and raises
  `InvalidOperationException("invalid-data")` as before. The spec names no code for this case (OT-SES-342 is about what
  the server sent); a rule is #154 (#119).
- The generated record reader swallowed every cancellation and every failure of the transport, so
  `WaitSnapshotAsync` waited for ever when the transport ended and the reset of the closed wire failed with a
  cancellation. Only the stop by `DisposeAsync` is silent now; the end of the transport and a failed read reach
  `WaitSnapshotAsync`, which raises them. A reset the closed wire cancels no longer replaces the refusal the caller is
  told, and `DisposeAsync` stops the reader first and raises nothing on a closed wire (#80). Generated code: regenerate
  the clients.

### OpenAPI and the package gate: partly open generics, the check first, a catalog it refuses

- A generic that holds an open parameter next to a closed one or inside a list (`Pair<T,int32>`, `Page<list<T>>`) as a
  member of a template left a closed component with a `$ref` to `T`; the document pointed at a schema it did not have.
  It refers to the template's schema now, as `Page<T>` did (#81).
- `opentransport-gen emit-openapi` runs the check the generator runs first (on the bytes of the file, as `generate`
  does) and refuses a catalog with the generator's findings and exit code, writes no document: all 368 cases of the
  spec's `refusals.json` are refused at once, and the spec's accepted catalogs are still emitted (#89).
- The emitter, handed a catalog nobody checked, refuses with an `OpenApiException` where it threw something else: a
  member of the wrong kind (a fractional number, a nested type expression, a lone surrogate), a type declared twice,
  an enum member with no value, and what would never end: a closed generic that nests more than 64 levels by the count
  of OT-CAT-053 (a template whose member closes it again with a larger argument), an expression of more than 1,024
  parts (an argument used twice at every closing doubles the text), and a type expression nested without end. Each
  filled the memory or overran the stack. A catalog that branches (more than 512 closed types at one use site) is refused
  by the check that `emit-openapi` runs first, not by the emitter called directly (#159). An entry of a list that
  is not an object (a service, a hub, an operation, a type, a member, an enum member, a union case, a parameter) and a
  closed use that is not a string are refused, not skipped (#89, #58 item 2). Unknown keys and a missing required key
  are still not refused by the emitter itself; the check above refuses them.
- The banned-package gate reads a project file as XML, so a `>` inside an attribute, any letter case of the element and
  attribute names, a character reference and an XML comment are read as MSBuild reads them; it scans `*.proj`, and reads
  `PackageDownload` next to the other package items. A project file that is not XML fails the gate (exit 2) instead of
  passing it (with a package hit, the hit wins: exit 1). Six cases of the self-test fail on the old gate (#85).

### The re-judge reaches every stream: a late joiner is judged, the session's own endings claim the stream

- A stream that joined the re-judge's set after a refresh took its snapshot was never judged by the new principal: a
  server stream, a duplex, a client channel or a record hub open whose role the principal lost kept running (OT-SES-253).
  The open now joins the set under the lock that adds it and runs the role gate again on the principal that holds the
  session when a refresh was stored since the open was judged: the one `PROBLEM` 403, and no handler and no hub call. A
  unary or client-stream call keeps the principal it was opened with (#140).
- The reset a session writes itself on a stream already in the re-judge's set (a first record message or a held change
  above the message limit, a frame a client channel must not send) claims the stream's one ending first, with the
  session token, as the `PROBLEM`s do. A demote that arrives while the reset is in flight no longer writes a second
  ending (OT-SES-330, OT-SES-259) (#137, first part).
- The read check of a create runs while the open is still opening: an oversized change another writer publishes
  meanwhile, or a charge against the session budget, no longer resets the stream or closes the session before the open
  is authorized (OT-SES-700) (#142).

### Limits: a message over the operation limit is PROBLEM 413, a reset inside a frame is not a clean end, the OPEN timer counts from the accept

- The generated dispatcher refuses a `MESSAGE` whose length header is over the operation's limit (4 MiB) with
  `PROBLEM` 413 `payload-too-large` and then `STOP_SENDING` `too-large`, before it reads the payload, on a client
  stream, a duplex and a call with a request (OT-SES-101, OT-SES-340, OT-WIRE-602). Another frame over its limit is
  the reset `too-large`, and a frame the peer cut short by its own reset gets no answer. It reset the stream with
  `frame-error` and `ProblemCodes.PayloadTooLarge` was unused. `limits.json` is classified in `ConformanceTests`; the scenario
  `message-over-operation-limit` is run against the generated dispatcher with the WebTransport framing; its WebSocket
  variant (the WebSocket binding closes the session for such a message today) and the other seven are not run as
  scenarios yet (#88, first part).
- A peer reset in the middle of a frame on a WebTransport stream returns the bytes of the frame so far, so the codec
  refuses them (`under-read`, OT-SES-102), and only the next read is the empty end. The reset dropped them and reported a
  clean end (#35).
- The generated `Read(ReadOnlySequence<byte>)` refuses a multi-segment body above the 16 MiB ceiling (OT-WIRE-602) before it rents a
  buffer; it refused only a length above `int.MaxValue` (#6).
- `SessionByteBudget.Release` throws before it subtracts, as `LocalSessionBuffer` does, so a release of more than is held
  leaves the count alone (#43).
- The 10 s of an `OPEN` count from the accept: the accept loop takes the time, and the task that reads the `OPEN` arms
  the timer for what is left, so a starved thread pool no longer gives a stream a fresh 10 s when it gets to it
  (OT-SES-340) (#36).

### Record hub: a create that outlasts a refresh is read-checked when its id appears; a hub that cancels itself is a 500

- A record `Open` with a null id (a create) has no id while the hub's `OpenAsync` runs, so the re-judge of a refresh could
  check its role but not its read right (`MayRead` needs an id); the same holds for a stream that joined the re-judge's
  set after a refresh took its snapshot. When the hub returned the record, it was sent to a principal that may no longer
  read it. The session now counts the principals it stores; the open reads the principal and the count under the lock
  that sets the id, and when a refresh was stored since the open read the principal, it runs the role gate and
  `MayRead` on the one that holds the session before anything is sent. A refusal is the one `PROBLEM` 403, a read check
  that throws or cancels itself is a 500 (OT-SES-253, OT-SES-410, OT-SES-700) (#42).
- A hub whose `OpenAsync` throws a cancellation of its own (a timeout it applies itself) while the call token is not
  cancelled left the stream open with no terminal frame. It is a hub failure now: `PROBLEM` 500 `internal-error`
  (OT-SES-410). A cancellation the call token caused (the re-judge, a reset, the end of the session) still writes nothing,
  as that owner writes the ending.

### Record hub: a refusal has one of four statuses, and an empty answer is a hub fault

- `RecordApplyResult.Fault` refuses a `Problem` whose status is not 400, 403, 409 or 422 with an
  `ArgumentOutOfRangeException`: OT-SES-703 names those four for the refusal of one client message, and the factory
  accepted any status (#40).
- A hub that answers an apply with an empty snapshot or an empty in-band response broke its contract: no encoded value
  is empty. The note was queued with a charge of zero bytes, so it cost nothing against the queue. The stream ends with
  `PROBLEM` 500 `internal-error` now (OT-SES-410) (#39). The queue of strict notes is still bounded by bytes only, which
  is a spec decision (#143).
- Tests: a create the hub refuses is `PROBLEM` 403 and the session stops reading (OT-SES-700) (#41). An empty payload
  in `PublishRecord` or in the opened record is not checked yet (#145).

### The session client and the refresh: a token is never sent twice, an unsolicited answer is refused, `expiresIn` counts from the send

- OT-SES-258: when the token source returns the token of the last `REFRESH` again after the client asked for a new one,
  `RefreshAuthenticationAsync` fails with an `InvalidOperationException` and no `REFRESH` is written (#24). Before, the
  client sent it and the server answered 409.
- OT-SES-262: the client counts the `REFRESH` frames it has written and not yet seen answered. A `REFRESHED` or a control
  `PROBLEM` read with none awaiting (an anonymous session, a second answer, a frame before any `REFRESH`) closes the
  session `protocol-violation` and applies nothing: no lifetime, no `AuthenticationRefreshed`, no
  `AuthenticationRefreshFailed` (#105). The `REFRESH` write follows the session, not the caller's token: a caller that
  cancels stops waiting, but a frame that may be on the wire is not aborted, so its answer is still due and the count
  never goes below zero. The nine scenarios of `refresh.json` that were later-slice (these five and the four
  exact-expiry ones) run in this slice (#25).
- OT-SES-224: the server reads the clock again after the validator and the refresh policy and before it encodes
  `REFRESHED`, so `expiresIn` is the lifetime left at the send; a token with less than one microsecond left is refused
  with 401 and never written as an `expiresIn` of zero, which the client closes `protocol-violation` for (#23).
  `CredentialExpiry.IsLaterThan` now needs at least one microsecond.

### The pins move to the current `main` of the five repositories (first beta train)

- `build/release-pins.txt` names the `main` commits of OpenTransport (spec `803c5c5`), OpenTransport.Quic (`3a73049`),
  OpenSerializers (`75d5127`) and OpenEndpoints (`69ca597`); the OpenTransport.NET line stays `self`. `build/spec-pin.txt`
  and `build/quic-pin.txt` move to the same two commits in the same change. The Quic pin carries the listener fix that
  releases the handshake token source of an accepted connection (OpenTransport.Quic#29). The case count of
  `refusals.json` stays 368: the spec commits since `a60e383` touch no vector.

### A `[Flags]` enum in the existing-types mode: the attribute is checked against the catalog

- A host that generated its stubs with `--types-namespace` compiled against an enum whose `[Flags]` attribute differed from
  the catalog, and the codec silently took the rule of the attribute: without it a valid combination of flags was refused at
  run time (`invalid-data`), with it a combination that no member declares was accepted. The codec of an enum now has
  `internal const bool IsFlags` and `ExistingTypeChecks.g.cs` has a `CheckFlags_<Enum>` constant per enum that is a
  compile error (`CS0020`) when it differs from the catalog's `flags`. No option, no reflection.
- `tests/AotSmoke.ExistingTypes` gained a flags enum (a zero member, a composite member, a bit no member declares) and a
  unary hub: every set of declared bits round-trips through a hub call on both codecs, and a bit outside the mask is refused
  by the client's writer and by the server's reader (`invalid-data`), published with `PublishAot`. Both mismatches have a
  test, and so has the catalog the writer reads from the source. `docs/adoption.md` says what is and is not checked.

### Release train

- `.github/workflows/release.yml` replaces `release-beta.yml` and `release-production.yml`: one workflow for the five
  repositories (spec, Quic, NET, OpenSerializers, OpenEndpoints) at the commits of `build/release-pins.txt`, one
  version for every package, derived from `VERSION` and the tags. It packs and checks, then waits at the environment
  `nuget-publish`; after the approval it attests build provenance, pushes to nuget.org in dependency order (trusted
  publishing, with a stored key as the documented fallback) and creates the tag and release in this repository. A dry
  run pushes and attests nothing.
- `Scripts/ReleaseTrain.cs` holds every rule (plan, check, pack, verify, push) and is tested by
  `tests/OpenTransport.ReleaseTrain.Tests`. `build/release-packages.txt` lists the 23 packages in push order,
  `OpenEndpoints.Merge.Tool` among them (its id was `openendpoints-merge`, outside the reserved prefixes, until
  OpenEndpoints#43; the command is still `openendpoints-merge`).
  `Scripts/PackAll.cs` gained `--smoke-only <packages dir> <version>`, the consumer smoke alone.
  The consumer smoke runs with a dotnet home of its own (`DOTNET_CLI_HOME`, created for the run and deleted after it), so
  a stale entry in the machine-wide tool-resolver cache for the same tool id and version cannot break `dotnet tool run`.
  The user-level NuGet settings and caches live in that home too: the smoke ignores them and starts with a cold HTTP cache.
- The release workflows of OpenTransport.Quic, OpenSerializers and OpenEndpoints are deleted and those of the spec
  repository no longer publish (OpenTransport#67, OpenTransport.Quic#27, OpenSerializers#8, OpenEndpoints#44): the
  train is the only path to nuget.org. `build/release-pins.txt` moves the OpenSerializers and OpenEndpoints lines to
  the commits that carry this.
- `docs/release.md` is the procedure: the cut, the dry run, the approval, the owner's one-time setup, the rollback and
  what cannot be undone. Nothing is published yet.

### The duplex-hub fixture models `authorizeUrl` as a `uri` member (spec `a60e383`; Objective-Holdings-Inc/OpenTransport.NET#113)

- The spec fixture `conformance/catalog/duplex-hub.catalog.json` types the member `authorizeUrl` of `AccountAuthorize`
  as `uri`, so the generated member is `System.Uri` and the generated record compares and hashes it by its original text.
  The golden `Golden/duplex-hub/AccountAuthorize.g.cs.txt` is the file the tool writes for it, and the two assignments of
  `tests/AotSmoke.DuplexHub/DuplexHubScenario.cs` build a `Uri`, so the scenario runs through the `uri` serializer path,
  in the generator tests and published with `PublishAot`.
- The pin moves to spec `a60e383`. The case count of `refusals.json` stays 368: the spec change touches no vector.

### A `uri` kind: `System.Uri` (spec `5728bc4`; Objective-Holdings-Inc/OpenTransport.NET#107)

- A contract member of type `System.Uri` is the catalog kind `uri` (OT-WIRE-420 to 422, spec point P82, spec design lock C18);
  before, it was refused with `OTS0001`. On both wires it is the form of a `string`, with no ext code. A `Uri` is never a
  map key (`invalid-map-key`), never a path parameter and never carries a `[ClientDefault]`.
- The readers `MessagePackReader.ReadUri` and `JsonReader.ReadUri` apply the grammar of `number-text.md` section 9: an
  absolute URI with an authority, ASCII only, at most 8,192 bytes, a scheme of 2 to 64 characters that is not `data`,
  `file`, `mailto`, `net.pipe`, `news`, `uuid` or `vsmacros`, a hostname or an IPv6 literal, a port of 0 to 65535, no user
  name. The reasons are `wrong-type`, `invalid-utf8`, `too-long` (judged before the grammar) and `non-canonical-text`,
  in the order of OT-WIRE-421, with no option. The `Uri` is built from the text and `OriginalString` is that text: nothing
  is normalized. The writers `WriteUri` write `OriginalString` and refuse a `Uri` whose text is outside the grammar (a
  relative one, a space, non-ASCII) with the same reasons. A text the grammar accepts and `System.Uri` does not hold as
  written throws `InvalidOperationException`, a defect of the specification to report (OT-WIRE-422), not a refusal.
- The generated client records compare and hash a `uri` member, list item, map value or nullable by its original text, not
  with `Uri.Equals`. A contract record written by hand uses the equality its author gives it; `docs/adoption.md` says to
  compare `OriginalString`.
- The catalog writer, the catalog reader of `opentransport-gen`, the client generator (`global::System.Uri`) and the
  OpenAPI projection (`type: string`, `format: uri`, `maxLength: 8192` and the exact pattern of `slots.json`) know the
  kind. `docs/adoption.md` shows how to declare a `Uri` and says what the reader refuses, how equality works, and that
  the check is of syntax only: the consumer parses the text with its own parser and allow-lists the scheme and the host.
- The pin moves to spec `5728bc4` and the case count of `refusals.json` to 368. All 350 `uri` cases of `wire.json` (53
  goldens, 274 read refusals, 23 write refusals) run on both wires, the three `refusals.json` cases of the kind are
  refused with their findings, and the rich catalog members `uriValue` and `uriList` generate, round trip and compare.
  Of the 23 write refusals, the texts that `System.Uri` cannot be built from (for example a scheme of 1,025 characters)
  are judged by the writer's check of the text only. A property test holds the grammar to the pattern of `slots.json` on
  vector texts and 120,000 damaged and random texts, and holds every accepted text to be built by `System.Uri` as written.
  `tests/AotSmoke` reads, writes and generates a `Uri` published with `PublishAot`.
- The five `uri-*` scenarios of `conformance/scenarios/operations.json` are not driven end to end: no harness of this
  repository runs `operations.json` (Objective-Holdings-Inc/OpenTransport.NET#110); the reasons they expect are the ones
  the generated codec tests assert. A `uri` that is the argument of a closed generic keeps the platform equality in the
  generated record (Objective-Holdings-Inc/OpenTransport.NET#111).

### Stubs against existing types (Objective-Holdings-Inc/OpenTransport.NET#112)

- `opentransport-gen generate --types-namespace <namespace>` (config key `typesNamespace`) writes the hub stubs, dispatcher,
  catalog, binding and clients and no contract type, for an application whose DTOs live in a Contracts project. The stubs name
  each type `global::<namespace>.<Name>`; each catalog type must be a top-level type of that namespace. It cannot be combined
  with `--services ignored`.
- The tool also writes `ExistingTypeChecks.g.cs`: it names every type, member (with its exact C# type), parent, enum member
  (with its value) and enum underlying type of the catalog, so the compiler of the project that holds the stubs refuses a type
  that does not match (a reference-type nullability only as a warning), and its `WireRoots` method makes that project's
  serialization generator write the codecs of the existing types. The serialization generator is unchanged and has no option.
  Extra members and values, member order, members the codec does not write and client defaults are not checked
  (`docs/design/client-generator.md`, "Existing types").
- `tests/AotSmoke.ExistingTypes` (with `tests/AotSmoke.ExistingTypes.Contracts`) runs a duplex call of a flat record and a server
  stream of a union on hand-written types, on both codecs, published with `PublishAot`; the generator tests pin the golden
  output, that a referenced assembly alone gives no codec, and the compile errors of a type that lacks a member, a type, an enum
  member or a parent.

### OpenTransport.Quic pin (Objective-Holdings-Inc/OpenTransport.NET#109)

- `build/quic-pin.txt` moves to OpenTransport.Quic `043bb2ca7b15f53a8d14e527a5d7eaf7c57992f8`: every connection is
  answered with a Retry packet by default (`OpenTransport.Quic.AlwaysRetry`, process-wide), `MaxHandshakesPerAddress`
  defaults to 16 and the listener refuses to start with it above 0 unless msquic answers every connection with a
  Retry, and a refused handshake gives its place in the backlog back when its result is queued (OpenTransport.Quic#1).
  `Scripts/PackAll.cs` packs that commit now; before, a checkout with the fix was refused.
- `docs/adoption.md` says that Retry is on by default and process-wide, names the opt-out, and says what it costs.

### Session-only hub operations (spec `b0c1f42`; Objective-Holdings-Inc/OpenTransport.NET#106)

- A `unary`, `server-stream` or `client-stream` operation of a hub may list the session pair only (OT-CAT-061, OpenTransport design
  lock D1 amended). The catalog reader no longer refuses it with `invalid-transports`; the same shapes outside a hub
  still do, with the message of the shared validator ("outside a hub"). The generator, which keys everything on the
  session transports, already wrote the descriptor, the hub stub method, the dispatcher branch and the client call for
  it, and the session layer already served the shape: no generator or runtime shape was missing.
- The OpenAPI document does not name such an operation (`session.md` 10.7), and lists no tag for a hub with nothing
  else written; a `duplex` and a `push` keep their `x-opentransport` entry.
- The four `hubs.json` scenarios `hub-session-only-unary`, `-server-stream`, `-client-stream` and
  `-needs-a-principal` are classified in the slice and run, on the server side, on both session transports and both codecs against the new
  hub `local` of `session.catalog.json`; the generated client call is compiled by the generator tests, not driven. `rest.json::rest-session-only-hub-operation` is not run: the operation
  has no REST route (`OpenTransport.Session.Rest` answers its path 405 `not-allowed`, OT-SES-800).
- The pin moves to spec `b0c1f42`, and the case count of `refusals.json` to 365. The move also brings the scenarios of
  spec `e785e9e`: `session.json::anonymous-expiry-from-authenticated` (OT-SES-226, met since #103) is classified in the
  slice and has a step-by-step test; the five `refresh.json` scenarios of OT-SES-262 (`client-unsolicited-refreshed`,
  `client-unsolicited-control-problem`, `client-refreshed-on-anonymous-session`,
  `client-second-refreshed-after-the-answer`, `client-refreshed-after-a-refused-refresh`) are classified as later slice
  until #105 makes the client refuse an unsolicited `REFRESHED` or control `PROBLEM`.
- `docs/adoption.md` shows how an application declares a session-only hub operation.

### Spec catch-up (spec `ef8cf4e`; Objective-Holdings-Inc/OpenTransport.NET#94, #87, #90, #91)

- The scenario `hubs.json::client-channel-push-before-ready` (OT-SES-613) is classified in the slice and runs on all
  three transports: a call the hub sends before the server has read the client channel's `END` is not queued and is
  never sent; only the call sent after it arrives. The channel is opened and awaited with `WhenClientChannelReadyAsync`
  before the push that follows the `END`, in the new scenario and in `client-channel-push`.
- The path-pattern and mount regexes of the catalog reader end in `\z`, not `$`: a service, hub or operation pattern
  or a mount that ends in a line feed is refused (`invalid-pattern`, OT-CAT-070) by the reader and by the generator
  command line, as `spec/catalog.md` section 3 says and the `*.ends-in-a-line-feed` cases of `refusals.json` prove.
- `build/spec-pin.txt` records the spec commit the tests are written against. `SpecLocator.Find`, which every test that
  reads the spec calls, checks the checkout against it once per run and fails with the commit named: `older than`,
  `newer than`, `diverged from` (neither contains the other), or, at the pinned commit, the count of modified or
  untracked files. The refusal test's case count (361) is the count at that commit. Moving the pin moves the count in
  the same change. The test folders that hold a throwaway git repository are deleted with
  `Workspace.DeleteTempFolder`, which clears the read-only flag git sets on loose objects (a recursive delete cannot
  remove them on Windows) and only accepts a folder under the test temp root.
- The OpenAPI schema validation has a negative control: the emitted document without its `openapi` key is refused at
  `/openapi` by `required`.

### Test dependency

- The OpenAPI 3.2 document test validates with `Corvus.Text.Json.Validator` 5.8.14 (Apache-2.0, test-only,
  pinned exactly) instead of `JsonSchema.Net`, which carries the Open Source Maintenance Fee licence
  (OpenTransport-archive#87). The schema is compiled once per process, `format` is an annotation, and the dialect and
  meta documents come from `Vendor/`. The same two emitted documents are accepted; the old and the new library
  agree on 8,137 documents (the emitted ones, the official OpenAPI fixtures and 8,067 mutations). The gate
  script bans `JsonSchema.Net`, `JsonPointer.Net` and `Json.More.Net`; the self-check has a case for each.
  The Corvus analyzer `CTJ001` stays on: the `OpenApiEmitter.Emit` and `JsonNode.Parse` calls in the tests that
  took a string literal take a `u8` literal. So do the 34 `GetProperty`, `TryGetProperty`, `Guid.Parse` and
  `BigInteger.Parse` calls in `OpenTransport.ClientGenerator.Tests`, which reaches the spec repository's
  `OpenTransport.Validation.Testing` (and with it Corvus.Text.Json) through a project reference.

### Fixed

- `NotesSampleTests.UnaryRecordPushAndScheduledRefresh` no longer reads the sample's refresh hook state too early
  (Objective-Holdings-Inc/OpenTransport.NET#96). The server stores the new principal, writes `REFRESHED`, then runs
  `OnCredentialRefreshed` (this order is the implementation's choice, consistent with OT-SES-253 and OT-SES-260),
  so the client's `AuthenticationRefreshed` can be raised before the hook has run. The sample's `RefreshSeen` exposes the hook as a task (`First`) that the test and the plain run await, and the
  test holds the hook at a gate, so the order that failed once on Windows happens on every run. The XML docs of
  `SessionOptions.OnCredentialRefreshed`, `SessionServer.Principal` and `SessionClient.AuthenticationRefreshed`
  state the order.
- The package-consumer smoke of `Scripts/PackAll.cs` (Objective-Holdings-Inc/OpenTransport.NET#93) builds the
  Notes sample from the packed packages only. It generates the hub types from `samples/Notes/catalog.json` with the
  packed `opentransport-gen` (a local tool), references the packed `OpenTransport.Serialization.Generator`, and its
  `nuget.config` names the folder the run packed into, so `--output` works. `Scripts/packall-selftest.sh` runs the
  script with `--output` outside the repository and with the default folder. The sample no longer compiles against
  internals: `--serve` waits on the generated `NotesBindings.WhenClientReady_NotesAsync`, and the
  `InternalsVisibleTo` grant of `OpenTransport.Session` to the sample is gone.
- The client finishes its direction right after its `END` (OpenTransport.NET-archive#179, OpenTransport.NET-archive#57, OpenTransport.NET-archive#134 item 3) (OT-SES-330). The generated
  client's END helper and `SessionClient.OpenClientChannelAsync` wrote `END` and returned, so on WebTransport the
  request direction was never FIN'd. Both now call `FinishAsync` right after `END`, on every shape that sends one
  (unary, server stream, client stream, duplex, client channel, record handle). The in-memory transport's
  `FinishAsync` ended both directions of the stream; it now ends only the sending one, as the real transports do,
  so a client that finished its direction still reads the answer.
- `OpenClientChannelAsync` raises the server's `PROBLEM` when the server refused the `OPEN` (OpenTransport.NET-archive#135 item 2). The
  `END` after the `OPEN` was written unguarded, so on a transport whose writes fail once the server stopped
  reading, a refused channel (403 from the role gate) surfaced as a cancellation. A write that fails with a
  cancellation the caller did not ask for now reads the server's answer and raises `RemoteProblemException`.
- A handler that answers with a `PROBLEM` before the client's `END` stops the client's sending (OpenTransport.NET-archive#135 item 1)
  (OT-SES-332). `OperationCall.WriteProblemAsync` wrote the `PROBLEM` and FIN but no `STOP_SENDING`, so a client
  still writing its request kept writing into a call that was over. The call stream now notes when a read
  returned the client's `END` or its FIN; a handler `PROBLEM` written before that sends `STOP_SENDING` with
  `cancel` (a `RESET` with `cancel` on the WebSocket) right after its FIN, under the same write gate.
- The generated client resets the stream with `frame-error` when it refuses a frame or a value from the server
  (OpenTransport.NET-archive#134 items 1 and 4) (OT-SES-342): a frame that does not read, a frame out of order, a `MESSAGE` whose value
  does not read, and a `PROBLEM` it refuses (a status outside OT-SES-401, `Range`, or a payload that does not
  read); `too-large` for a frame over its limit. It raised the failure and left the stream open. The open
  record's reader no longer ends in silence: a FIN with no terminal frame (`missing-end`, OT-SES-331), a refused
  frame, a peer reset and an `END` (the record ceased to exist, OT-SES-704) each fault `WaitSnapshotAsync`,
  which waited for ever before. Item 2 (the duplex send after a problem) was fixed by OpenTransport.NET-archive#95; item 5 (the docs on
  `Read<Push>Async`) was already true on main.
- A peer `RESET` of one WebSocket stream no longer cuts the frame of another stream on the wire (OpenTransport.NET-archive#142)
  (OT-SES-253, OT-SES-920). The answer to a peer `RESET` and the `overloaded` reset of a stream past its cap
  cancelled whatever transport write was in flight first; the other stream's frame arrived truncated, or Kestrel
  aborted the connection. The bounded write now waits for the write lock behind that frame, up to the 2 s bound
  of a close frame we send, and only past it aborts the transport and closes `overloaded`. The reset call is
  cancelled before the answer is written, so its handler stops while the answer waits.
- No byte follows a cut WebSocket frame (OpenTransport.NET-archive#151). A transport write that did not finish (the close
  acknowledgement, `SendCloseAsync`, the empty close and a bound cancelled it) may have put part of a frame,
  or part of a TLS record, on the wire, and the close frame written after it was read by the peer as payload.
  The wire now aborts the transport when a write does not finish, and refuses every later write, so the peer
  sees the connection end instead of a malformed frame sequence. The session outcome is unchanged (the code
  claimed first stands, OT-SES-241). The close acknowledgement tests now assert that nothing follows the cut
  frame and the transport ends, where they asserted the close frame that followed it.
- A local `ResetAsync` or `StopSendingAsync` of the WebSocket control stream is refused (OpenTransport.NET-archive#112) (OT-SES-202). It put
  a `RESET` on stream 0, which the peer answers by closing `protocol-violation`; it now throws
  `InvalidOperationException` and writes nothing. A fault on the control stream closes the session.
- The client no longer closes `protocol-violation` for its own faults (OpenTransport.NET-archive#88). The control loop mapped any
  `OverflowException` or `ArgumentOutOfRangeException` to `protocol-violation`, so a refresh callback that threw
  one, or a legal lifetime past the longest wait of a timer, closed the session after a legal
  frame (the 24 hour ceiling of OT-SES-224 has since removed the longest wait of a timer from every lifetime). A subscriber of
  `AuthenticationRefreshed` or `AuthenticationRefreshFailed` that throws no longer stops anything: the control loop
  keeps reading (`REFRESHED`, `PROBLEM`, `DRAIN`), the refresh it observed still completes, and its exception is
  kept, as is a token-provider or transport failure of the automatic refresh (only the first until it is taken):
  the next `RefreshAuthenticationAsync` fails with it at once and sends nothing, and when no call takes it,
  `DisposeAsync` raises it after the control loop ended and everything is released. The automatic refresh never
  takes it and never faults: it keeps every failure of its token provider (a null token, an exception, a timeout of
  the provider's own) and of the transport, and drops only its own stop (a cancellation while the client is stopping), a
  refusal (already reported by `AuthenticationRefreshFailed`) and the end of the session (which every later call
  reports). A second `DisposeAsync` or `CloseAsync`, a `CloseAsync` after `DisposeAsync`, and the two at the same
  time do nothing more. A refresh that `DisposeAsync` ends before it awaited its answer leaves no unobserved task
  exception. A closed or disposed
  client arms no refresh timer and starts no refresh, and `DisposeAsync` waits for one already running. The test
  clock now refuses a wait the system timer refuses.
- The WebSocket receive loop returns a buffer it grew for a large message to the pool once the message is
  handled (OpenTransport.NET-archive#105). The rented array, up to the frame ceiling (and rounded up by the pool), is charged to the
  session budget only while its bytes are a message, and it was kept for the life of the session.
- WebSocket keep-alive and stuck-write tidy-ups (OpenTransport.NET-archive#156, OpenTransport.NET-archive#168, OpenTransport.NET-archive#147). The ping bound starts the `overloaded` close
  before it cancels the write, so a transport cancellation callback that throws cannot keep the close from
  running. The ping timer stops at its first tick after the session closed instead of taking the write lock on
  every tick until dispose. `WebSocketDuplex.ForServer` takes `TimeSpan?` and null is the one way to say no ping.
  The stuck-frame bound carries the frame it was armed for and does nothing when that frame already completed
  (a dispatched callback is not stopped by `ITimer.Dispose`), and `DisposeAsync` disarms a live bound. Tests: the
  raw ping must be exactly `89 00`, and the stuck-bound waits match that timer by its state, not by its 30 s due
  time alone, which the receive-side started-frame deadline shares.
- The WebTransport design doc says why a full accept channel waits there and closes `overloaded` only on the
  WebSocket (OpenTransport.NET-archive#109): OT-SES-930 is the WebSocket's rule, where one receive loop also reads the control stream;
  on WebTransport the waiting loop only accepts streams and QUIC stream credit holds the rest, and the
  in-memory transport waits in the opener.
- A record hub that opens another record than the one asked for is refused (OpenTransport.NET-archive#175): the open ends with 500
  `internal-error` (OT-SES-410), and what was held for the asked id while the hub ran is dropped instead of being
  sent on the stream of the other record.
- Record hub tidy-ups (OpenTransport.NET-archive#174). A patch read after the record already ended (a deletion, a fault or an oversize
  reset whose `END` is still queued for a slow reader) is no longer applied. The oversize reset claims the stream's
  one ending, so a re-judge 403 cannot race it. A deletion whose response union declares no deletion case passes
  an empty payload to `PublishRecordGone` or `RecordApplyResult.Gone` and the stream ends with `END` alone
  (OT-SES-704); before, it wrote an empty `MESSAGE`. Tests: the WebTransport stale-patch and validation scenarios
  observe the server's `STOP_SENDING` on the client stream, and the WebSocket and WebTransport deletion scenarios
  check that a later patch is not applied.
- A token provider that returns null is refused (OpenTransport.NET-archive#171): `SessionClient` throws `InvalidOperationException` at
  the handshake or the refresh instead of quietly opening an anonymous session and scheduling refreshes with no
  credential. `docs/adoption.md` states what `AllowAnonymous` costs (a place under the session cap for an hour)
  and said not to set it before the catalog can mark an anonymous operation (P58); the catalog marks one since
  OpenTransport.NET-archive#189 (below), and that advice now reads: set it only for a host whose catalog marks an operation anonymous.
- The WebTransport host caps its sessions (OpenTransport.NET-archive#163) (OT-SES-005), as the WebSocket host does since OpenTransport.NET-archive#92:
  `WebTransportSessionHost.ListenAsync` and `Start` take a required `maxSessions` (at least 1, no default). A
  CONNECT over the cap is answered 503 before a session is built; the place is released once, when the session's
  transport closed, when it is disposed, or when its accept or start fails. The accept queue's own 503 stays.
- Handler-throw leftovers (OpenTransport.NET-archive#119 items 1, 2 and 6). The record path's 500 after a hub `OpenAsync` fault is bounded
  by the session token instead of none, so a peer that stopped reading cannot hold the operation slot. A handler
  whose own terminal frame was started (its finish failed after it) gets no second terminal `PROBLEM`. Test
  messages print the status with the title.
- The OpenAPI emit runs again when `OpenTransportOpenApiServers` or `OpenTransportOpenApiOutput` change with no
  catalog change (OpenTransport.NET-archive#114). Its arguments file is written by its own target only when it differs and is an input of
  the emit, so a new value is newer than the stamp; an unchanged build stays incremental.
- The OpenAPI emitter writes no component for a generic over the open parameters of the template it emits (OpenTransport.NET-archive#115):
  `Derived<T> : Box<T>` and a member `Page<T>` of `Foo<T>` wrote `Box_T` and `Page_T` components whose member was
  a `$ref` to `#/components/schemas/T`, which does not exist. The template schema already refers to `Box` and
  `Page` themselves. A test walks the whole document and checks that every `$ref` resolves.
- The WebSocket stream fails loudly when it would release more queued bytes than it held, instead of clamping the
  count at zero, which hid the double release OpenTransport.NET-archive#111 fixed (OpenTransport.NET-archive#125 items 3 to 5). `Charged.Refused` says it covers a
  closed stream and a refused queue write; the budget release test is named after the step it holds and asserts
  that the receive loop goes on.
- A pending `RefreshAuthenticationAsync` fails with the session's close code when the session ends (OpenTransport.NET-archive#176). The
  server answers a refresh of another subject with `PROBLEM` 403 `subject-changed` and closes the session
  `subject-changed` (OT-SES-252 to OT-SES-254). On WebTransport the close can reach the client before that
  `PROBLEM` is read; the control loop then ended and the refresh waited for ever (2 of 4 full WebTransport runs).
  When the control loop ends, a refresh waiting for its answer, a refresh waiting for the refresh gate on
  `CloseAsync` or `DisposeAsync`, and a refresh started afterwards now fail with the new
  `SessionClosedException` (an `InvalidOperationException`) whose `CloseCode` is the session's close code. The
  loop also reads past a close it already saw, so a `PROBLEM` written before the close is still handled. The
  WebTransport test accepts the refusal or the close arriving first and asserts the `subject-changed` close code
  on both sides either way.
  `DisposeAsync` leaves the refresh gate and the control write gate undisposed: a refresh it ended still takes
  and releases them. A refresh that comes out of the token provider after the session ended fails with
  `SessionClosedException` without writing, and every path, `CloseAsync` included, names the same close code.
  One place ends the session for the client: `DisposeAsync`, `CloseAsync` and the end of the control loop all run
  the same step, exactly once, which stops the refresh timer, marks the session ended and fails the refresh waiting
  for its answer (observed at once). It no longer depends on the control loop's cleanup having run: the loops start
  without a cancellation token, so a dispose right after the handshake cannot cancel the loop before it runs. The
  lifecycle tests of the PR OpenTransport.NET-archive#181 review run each refresh, close and dispose race 50 times and fail on any
  unobserved task exception, hang or wrong exception. The automatic refresh classifies and keeps its failure before
  it lets the refresh gate go. A REFRESH whose write fails because the session ended fails with
  `SessionClosedException`, with the transport's exception as its inner exception, also while the client is
  stopping; only the cancellation the caller asked for stays a cancellation.
- WebTransport stops a handler on a client `cancel` at once (OpenTransport.NET-archive#173) (OT-SES-501). The session saw a peer
  `RESET_STREAM` only at its next read of the stream, so a handler that was not reading (a record hub's
  `ApplyAsync`, a unary, server-stream or duplex handler awaiting other work) ran to its end first. The
  WebTransport stream now raises the reset, with the peer's code, as soon as the peer aborts either side of the
  QUIC stream: `RESET_STREAM` (even with data still unread) or `STOP_SENDING` (the only signal of a client that
  already sent its FIN), as the WebSocket and the memory transport already did. A FIN is not a reset: a client
  that half-closes its direction does not cancel the call. A handler write or read that fails on the abort now
  cancels the call first, so a reset racing the handler's own return ends the call once instead of being taken
  for a handler fault and answered with a 500 `PROBLEM` and an `internal-error` reset (OT-SES-410). A reset
  after the handler returned changes nothing. A peer abort with a code the table does not hold, including one
  whose HTTP/3 code has no WebTransport code, is `internal-error` (OT-SES-500); before, an abort with no
  WebTransport code was not a reset, and a reading handler waited for the session to end.

- The WebSocket host caps its upgraded sessions before a session is built (OpenTransport.NET-archive#92) (OT-SES-005). Nothing
  capped them: the accept channel holds 16, but the session was built and started before the write to it.
  `MapOpenTransportWebSocket` now takes a required `maxSessions` (at least 1, no default). After the CONNECT
  checks and before the upgrade the host takes a place with a compare-and-swap; an upgrade over the cap is
  answered 503 with no body and builds no session. The place lasts as long as the upgrade request and only
  its `finally` frees it. A session that closes before the application took it from `AcceptAsync` stops
  waiting for room in the accept channel and is disposed by the host, so closed sessions nobody accepted
  cannot pile up past the cap; one the application took holds its place until disposed. The docs tell the
  host to set Kestrel's `MaxConcurrentUpgradedConnections` to at least the cap; below it, Kestrel fails the
  upgrade with 500 instead of 503.
- A ping the transport does not take ends the session `overloaded`, not `going-away` (OpenTransport.NET-archive#161). The ping's 2 s
  bound cancelled the write first; Kestrel aborts the connection when a write is cancelled, and the receive
  loop read that abort as a silent peer and claimed `going-away` before the ping path claimed `overloaded`
  (6 of 6 full runs of the WebSocket session tests lost that race). The bound now claims `overloaded` first,
  then cancels the write, and ends the session itself, as the stuck frame bound does, without waiting for the
  write to return: a transport that does not honour the cancel, or a dispose meanwhile, no longer leaves the code
  claimed with `WhenClosed` never completed and the host's closed callback never run.
- The generated duplex client cancels and awaits its send when the read throws (OpenTransport.NET-archive#95). The send of the request
  sequence ran beside the read loop and was awaited only after the server's `END`, so a throw from the read (a
  problem of the server, a reset stream) or an early dispose of the response enumerator left it running and the
  caller's request sequence enumerated for ever. The send now runs on a token linked to the call's; a `finally`
  cancels it and awaits it, and observes only the cancellation it caused; any other fault of the send surfaces in
  place of the exception of the read. The request sequence must honour its cancellation token, or the dispose of
  the call waits for it. The duplex hub fixture scenario proves the read-throws path on both codecs and runs in the
  Native AOT smoke.
- The WebSocket host sends a real ping (OpenTransport.NET-archive#152) (OT-SES-940). The socket was created with `KeepAliveTimeout`
  infinite, and then `System.Net.WebSockets` sends an unsolicited pong (opcode 0xA) every interval and never a
  ping (opcode 0x9); a finite timeout sends a ping with an 8-byte payload, which the spec does not allow. The
  socket's own heartbeat is now off and the host writes the empty ping itself, at `webSocketPingInterval`, on the
  keep-alive clock, under the write lock so that no ping follows our own close frame, and with the 2 s bound of
  a close frame: a ping the transport does not take in that time ends the session `overloaded` and aborts the
  transport, as a stuck frame write does. The client sends no unsolicited pong any more; it answers the
  server's ping. The keep-alive tests now observe the ping frame and the close frame on a raw RFC 6455 client
  and no longer sleep (OpenTransport.NET-archive#93): the idle test advances the clock to the silence floor, reads the ping, answers it,
  and checks the session is still open past the floor; the client silence test checks the server received a
  close frame with no status.
- The WebSocket close acknowledgement never waits on a stuck write (OpenTransport.NET-archive#140). A side that received the
  peer's close (for example the server's `overloaded` close of OT-SES-930) answered it only after
  taking the write lock, with no bound and no token. A frame of its own stuck in the transport because
  the peer no longer read held that lock, so the receive loop and `DisposeAsync` hung until the peer
  dropped the connection (40 s in the failing run of `OtSes930_950_NeverReadingPeerStillClosesOverloaded`).
  The answer now cancels the frame still being written, which nobody is owed once the close ended every
  stream (OT-SES-241), and waits for the lock and sends with the 2 s bound a close this side sends
  already has; when that runs out the connection is aborted and the code already observed stands. The
  spec names no bound for this; the gap and proposed wording are spec issue
  Objective-Holdings-Inc/OpenTransport-archive#73. A seam test holds a client frame write in the transport
  (no kernel buffer sizes) while the server closes `overloaded`.
- A stream cancel no longer aborts the WebSocket connection for a frame in flight; a bounded reset of another
  stream still can (OpenTransport.NET-archive#142) (OT-SES-253, OT-SES-501, OT-SES-920, OpenTransport.NET-archive#139). A frame write passed the call token to
  the transport write, so a cancel that landed while a frame of the stream was on the wire (a demote
  re-judge, a peer `RESET`, a handler giving up) aborted the Kestrel connection and both sides ended
  `going-away`. The call token now stops only the wait for the write lock: a frame already on the wire is
  finished, and the stream's `RESET` (a peer `RESET` answer, a stream-cap reset, the re-judge reset after
  its deadline) is written right after it under the same hold, without the caller waiting, so a demote
  resets the stream and the session goes on (OT-SES-259). A frame the peer has not taken 30 s after its
  call was cancelled means the peer stopped taking frames: the session closes `overloaded` locally and the
  transport is aborted, so the peer sees the connection end (`going-away`), not the close code. The 30 s
  is this implementation's choice, the started-frame ceiling of OT-SES-510 and section 12, counted on the
  session clock from the cancel, with no option; the spec question is OpenTransport-archive#74. No timer exists
  until a call is cancelled. Tests hold the frame in the Kestrel transport with a connection-middleware
  seam (`TransportGate`) and drive the bound with the manual clock. The WebTransport form of the problem
  is OpenTransport.NET-archive#143.
- `WebSocketSessionConnector` refuses plain `ws` to a remote host (OpenTransport.NET-archive#138). It accepted `ws` for any
  host and then opened a plain TCP connection, so the `AUTHENTICATE` token and every frame could
  travel in clear. `ws` is now accepted only for a loopback host (the rule `SessionBaseAddress.Resolve`
  already applied, now one internal helper both call); a remote host needs `wss`. The refusal is an
  `InvalidOperationException` thrown before any socket is opened; it names the host class and never
  the host or a credential. `wss`, `https`, and the query, fragment and user-info refusals are
  unchanged. No public API change.
- The generated hub client raises the problem the server sent (OpenTransport.NET-archive#130). A call answered with a `PROBLEM`
  used to fail with `InvalidOperationException("Problem")` on every shape, so the caller saw neither
  the status nor the type nor the errors. It now raises the new `RemoteProblemException` (a sealed
  `Exception`, not a `ProblemException`) whose `Problem` is the one the server wrote, for a unary call, a
  server stream (before the first item or after some), a client stream, a duplex call, every read of a
  client channel and the open of a record hub. A new type, not `ProblemException`, because that is
  what a stub throws to answer its own caller: a stub that called another server and let its problem
  escape would otherwise have written the other server's title, type, detail and errors, text
  OT-SES-402 forbids a server to send, to its own caller, and a forwarded 401 would have told that
  caller to refresh a token that is fine. A `RemoteProblemException` that escapes a stub is answered
  500 `internal-error` like any other fault. Every member of its `Problem` is untrusted server text
  (encode it before it is logged or shown); its message holds only the status. A `PROBLEM` with a
  status outside OT-SES-401, or one that does not read, is refused with `InvalidOperationException`
  and the wire reason (`Range`, or the reason of the reader). A write of the request that fails with a
  cancellation the caller did not ask for, because the server answered with a `PROBLEM` and stopped
  reading (OT-SES-321, OT-SES-332), now raises that `PROBLEM` for a unary call, a server stream and a
  client stream; it used to surface as the cancellation. An open record that ends with a `PROBLEM`
  raises it from `WaitSnapshotAsync` (the wait used to stay open); the fault is stored and signalled,
  so no task exception is left unobserved when nobody waits. The generated clients change, so
  regenerate. The first-hub scenario of OpenTransport.NET-archive#129 asserts the 403 and the 401 through the generated client.
  Left open in OpenTransport.NET-archive#134: the OT-SES-342 stream reset on a refused server frame, the send loop of a duplex
  call after a problem, no FIN after `END`, and a record loop that ends without a problem.
- The handshake credential validator runs off the control loop (OpenTransport.NET-archive#124). `ValidateAsync` is called through
  `Task.Run`, like the refresh validation (OT-SES-261), so a validator that blocks its calling thread
  before it returns a task is bounded by the 10 s handshake budget and closes the session
  `internal-error` (code name only, no `PROBLEM`, no principal, a late result dropped). A validator
  that throws before it returns a task now closes `internal-error` too; it used to fault the session
  task. A synchronous `OperationCanceledException` the deadline did not cause is now `internal-error`
  where it used to close `handshake-timeout` from an outer catch; that follows the spec clause tracked
  in OpenTransport-archive#62. A blocking validator still occupies one thread-pool thread until it returns
  (`docs/adoption.md`).
- A WebSocket stream releases its queued-byte budget exactly once (OT-SES-950, OpenTransport.NET-archive#111). A session close
  that landed between a frame's count and its hold, or between its hold and its write, released bytes
  that were never held or released the same frame twice; `SessionByteBudget.Release` subtracts before it
  throws `InvalidOperationException`, so `Held` went negative and the session cap weakened for the other
  streams. The stream now holds, queues and then counts a frame in one locked step that a close cannot
  split. One visible consequence: a frame that reaches an already abandoned stream while the session
  budget is full resets that stream, where it used to close the session `overloaded`.
- A handler that throws is answered with 500 `internal-error` (OT-SES-410, OpenTransport.NET-archive#113). The session
  writes the one `PROBLEM` unless a re-judge or a deadline already owns the stream, and the throw no
  longer faults an unobserved task. A cancellation exception the call did not cause (a handler's own
  timeout) is a failure and gets the same 500; a cancel by a re-judge, a peer reset or the session
  closing writes nothing extra. After the 500 is claimed the stream refuses every later write, reset
  and finish from the handler, so no frame follows the terminal `PROBLEM`.
- A full WebSocket accept channel no longer stalls the receive loop (OT-SES-930, OpenTransport.NET-archive#99). The loop does
  not wait for the application to accept a stream: an `OPEN` that finds the channel full closes the
  session `overloaded`, so a control frame is never stuck behind a waiting accept write.
- OpenAPI object schemas include ancestor members (a union's members are the first
  level of every case; a parent may be a closed generic). `Problem` and `ProblemError`
  are the protocol objects (`session.md` section 3.3). A frames media type carries the
  item schema only in `x-opentransport-frames.item`.
- Credential validation on the handshake uses the 10 s HELLO/AUTHENTICATE budget (OT-SES-222, OpenTransport.NET-archive#30).
  When that budget expires during validation, or the validator throws, the session closes
  `internal-error` and a result that arrives later is not applied. A refresh validator or refresh
  policy that throws does the same and does not replace the principal. The deadline of a refresh is
  `refreshValidationDeadline` (OT-SES-261, OpenTransport.NET-archive#84).
- A record re-judge runs `MayRead` on the one `rejudgeDeadline` (OT-SES-259, OpenTransport.NET-archive#59). The control loop
  does not wait past that deadline. The deadline resets the stream `internal-error` and writes no
  `PROBLEM`.
- One failed accept no longer completes the host (OpenTransport.NET-archive#49). The accept loop keeps reading. A full accept
  queue refuses the new CONNECT with 503 and keeps the listener reading (OT-SES-005, OpenTransport.NET-archive#50).
- A record hub that throws ends that stream with 500 `internal-error` and a null detail, and releases
  the writer and the byte budget (OT-SES-410, OpenTransport.NET-archive#58).
- A record `Open` that throws while a re-judge owns that stream does not write a second terminal.
  The demote writes one 403 after the handler returns. A deadline resets `internal-error` and writes
  no `PROBLEM`. A write that loses the race is observed, so the session does not fault without a
  close code (OT-SES-259, OT-SES-330, OT-SES-501).
- Role lists are copied when a principal or an operation is built (OpenTransport.NET-archive#35). A non-positive or
  overflowing `expiresIn`, and a control `PROBLEM` whose status is outside the closed list, close the
  client `protocol-violation` before the refresh schedule runs (OT-SES-111, OT-SES-258, OT-SES-401).

- `[ClientDefault]` with more than one constant source (property initializer and a constructor
  parameter of the same name, or two constructors) is `OTS0036` `client-default-not-constant` when
  the constants disagree. Equal constants, including across partial files, still write one key.
- A `uint32` `clientDefault` from 2147483648 through 4294967295 is a `U` suffix, so the generated
  C# compiles. Integer suffixes follow the slot for every integer kind.

- A quiet WebTransport session is no longer closed by the QUIC idle timeout (OT-SES-021, OpenTransport.NET-archive#44).
  `idleTimeout` defaults to 30 seconds (floor 30 seconds, ceiling one hour) and `keepAliveInterval`
  defaults to 10 seconds (minimum 1 second, maximum 10 seconds). Values outside those bounds are
  refused before the listener binds or the client connects. The QUIC stack sends the keep-alive.
  A transport end with no session close code is reported as `going-away` (OT-SES-242). The QUIC
  pin is `cade135075ccf96ffd1b3aa081f87c2ab5c701c7`.
- Session re-judge deadline (`rejudgeDeadline`) is refused unless it is greater than zero and at
  most 30 seconds, before a session is served (OT-SES-259). A huge due time no longer reaches
  `CreateTimer` (OpenTransport.NET-archive#39).
- A throw from `OnCredentialRefreshed` after `REFRESHED` leaves the credential in place, still
  re-judges live streams, then closes the session `internal-error` with the code name only
  (OT-SES-260).

### Added

- `SessionServer.WhenClientChannelReadyAsync(hubKey, cancellationToken)`: true once the server has read the client
  channel's `END` (OT-SES-610), from which `PushAsync` queues (OT-SES-613); at once for a channel already ready; a
  channel that ended, or whose hub ended, does not answer, and a later wait waits for the next channel (OT-SES-612).
  False when the session closes, drains or is disposed first (also while a ready channel is still registered),
  or the hub ends first. True is a snapshot: the channel can end before the caller resumes. `opentransport-gen` writes
  `WhenClientReady_<Hub>Async` into the bindings of every hub that has an on-session `push` operation (the hubs
  whose catalog gets a client channel). The internal `ChannelReady`
  test hook is gone.
- The anonymous operation marker `security.anonymous` (OpenTransport.NET-archive#189, spec OpenTransport-archive#80, OT-CAT-120, OT-CAT-121, OT-SES-316), at
  spec `abfab39`. The catalog reader accepts the one form of the marker (`{ "anonymous": true }` on an
  operation; every other value, an empty `security`, another key, and a marker on a hub or a service are
  `schema`) and refuses `anonymous-on-push`, `anonymous-on-record` and `anonymous-with-roles` at the pointers of
  `conformance/catalog/refusals.json` (345 cases now). The generated catalog builds the descriptor of a marked
  operation with `anonymous: true` (`OperationDescriptor.IsAnonymous`; the constructor refuses a client channel,
  a push, a record hub `Open` and an operation with roles). The session server lets an anonymous session open
  such an operation with no principal and no role gate (`OperationCall.Principal` is now nullable); every other
  `OPEN` and the client channel of a hub stay 401 `unauthenticated`, and an authenticated session calls it like
  any other. The OpenAPI emitter writes `security: []` for it; it does not run the catalog check, so it reads only
  `{ "anonymous": true }` and refuses any other `security` of an operation (`schema`), and a marked push, record hub
  operation or operation with effective roles (`anonymous-on-push`, `anonymous-on-record`, `anonymous-with-roles`),
  rather than publish a role-gated operation as public. The REST projection (OT-SES-830) is not in this
  repository.
- A C# `decimal` member is the `decimal128` slot (OpenTransport.NET-archive#180), as design lock D11 has it: money is decimal128 and no
  new kind is added. The generator core maps `System.Decimal` (and `decimal?`, lists and maps of it) to
  `decimal128` in the catalog and the codecs instead of refusing it with OTS0013, and converts at the edge: the
  new `WriteSystemDecimal` writes the decimal128 form exactly (the 96-bit coefficient and the scale up to 28 fit
  its 34 digits; 1.50 stays 1.50, OT-WIRE-303), and `ReadSystemDecimal` refuses a decimal128 that no `decimal`
  holds (an exponent above 0 or below -28, or a coefficient past 96 bits) with `range` (OT-WIRE-700, the `fixed96` conversion), never
  rounding or clamping. The wire form is the decimal128 form, byte for byte. OTS0013 stays for every other type
  without a slot. `System.Decimal` as a second C# type of `decimal128` rests on the spec amendment of
  `spec/slots.json`, OT-WIRE-700 and P81 (merged on OpenTransport main as e01caee), which adds the
  `fixed96` vectors this conversion passes. The AOT smoke reads and writes decimal members.
- The gate script (`Scripts/BannedTerms.cs`) fails on a banned package: no commercial or community-licensed test
  dependency in any Objective-Holdings repository; the list holds `FluentAssertions`. The package scan runs first
  and needs no secret: it reads the whole text of every tracked `*.csproj`, `*.props`, `*.targets`, `*.fsproj`,
  `*.vbproj` and `packages.lock.json`, and the `#:package` lines of tracked `*.cs`. An id equal to a banned id or
  starting with one (`FluentAssertions.Json`), case-insensitive, is a hit in the `Include` or `Update` of a
  `PackageReference`, `PackageVersion` or `GlobalPackageReference`, in either quote style, in any attribute order,
  with the element over several lines, and in a `;` list; it is also a hit as a lock-file key or after
  `#:package`. Each hit is printed as `file:line`. A missing `OT_BANNED_TERMS` does not skip the scan (a hit
  still exits 1), and a failed `git ls-files` is an error (exit 2). `--packages-only` runs the scan alone, and CI
  runs it in an unconditional step. `Scripts/banned-packages-selftest.sh` checks each form, a clean repository,
  the missing pattern and a failed `git ls-files`.
- The five record-hub scenarios and hub state per session (OpenTransport.NET-archive#83). `stale-patch-conflict`,
  `refused-patch-kept-open`, `patch-validation`, `deleted-by-another-writer` and `stop-watching` of
  `record-hub.json`, and `hub-state-per-session` of `hubs.json`, are in slice, with a test per scenario on the
  memory transport, the WebSocket loopback and the WebTransport loopback, plus two writers on two sessions where
  the second deletes the record during the first one's patch. `SessionServer.PublishRecordGone` is new: another
  writer's deletion reaches each live stream of the record as the deletion case and `END` (OT-SES-704); there was
  no way to send it before. A record opened by id holds what another writer publishes while the hub's
  `OpenAsync` runs: the stream sends the record first, then that change, or the deletion case and `END`
  (OT-SES-700, OT-SES-701, OT-SES-704); before, both were lost. Until the hub returns the record, what is held
  is not charged and nothing is reset or closed: an oversized change only resets the stream once the open is
  authorized, and a refused open answers its one 404 or 403 and reveals nothing (OT-SES-700). Once a stream's ending (the deletion case or a
  `PROBLEM`) is queued, a change published later is neither charged nor sent, and a change above the message
  limit no longer replaces the queued ending with a `too-large` reset (OT-SES-330). The other four record
  scenarios and `hub-state-per-session` already passed on main; their tests stay as guards. On WebTransport a
  client `cancel` during an apply in flight was seen only after the apply returned; OpenTransport.NET-archive#173 fixes that (above).

- Anonymous sessions (OpenTransport.NET-archive#82) (OT-SES-226). `SessionOptions.AllowAnonymous` (default false) is the server's
  explicit opt-in. With it, an `AUTHENTICATE` with a null token makes the session ready with no principal and
  the credential cap (`MaximumCredentialLifetime`, one hour by default) as its expiry and its
  `AUTHENTICATED.expiresIn`. The credential validator is not called for it, so nothing a validator returns can
  become the principal of a session without a token. Every `OPEN` is 401 `unauthenticated` (OT-SES-316),
  because catalog format 1.0 marked no operation anonymous then (spec point P58; since OpenTransport.NET-archive#189 only an operation
  the catalog marks is served, see below), and the session stays up. A
  `REFRESH` closes it `protocol-violation` (OT-SES-250), and it closes `auth-expired` at the cap plus the
  grace (OT-SES-225). Without the opt-in a null token is refused as a bad token, a `PROBLEM` 401 then the
  close `unauthenticated` (OT-SES-221), and the validator is not called either. On the client a null
  `AccessTokenProvider` (on `SessionClient`, `WebSocketSessionConnector.ConnectAsync` and
  `WebTransportSessionConnector.ConnectAsync`) sends the null token, schedules no refresh, and
  `RefreshAuthenticationAsync` throws `InvalidOperationException` without writing a frame. Breaking:
  `ICredentialValidator.ValidateAsync` takes a non-null `string token`. The scenario
  `session.json::anonymous-session` runs in slice on both transports (WebTransport and WebSocket, the
  in-memory harness), with a loopback test on each real transport.
- Documentation (OpenTransport.NET-archive#91): the WebSocket route is mapped allow-anonymous and the session layer authenticates.
  `docs/adoption.md` says that `/{mount}-ws` must be reachable with no credential (a global authorization
  middleware or a fallback policy refuses the upgrade 401 before `AUTHENTICATE` runs), shows the wiring
  (`MapGroup(string.Empty).AllowAnonymous()`, because `MapOpenTransportWebSocket` returns the host, not a
  convention builder), what a host must not do, the `Origin` allow list (403) and a reverse proxy. A new
  test in `tests/OpenTransport.Session.WebSocket.Tests` shows the 401 of a fallback policy without the
  group and the working handshake with it.
- The base address is injected, never defaulted (OpenTransport.NET-archive#74). `SessionBaseAddress.Resolve` in
  `OpenTransport.Session` resolves an explicit `Uri`, then `OT_BASE_ADDRESS`, then the
  `OpenTransport:BaseAddress` value the host read, and returns it as a `Uri`, trimmed of surrounding
  white space. With none set it throws `InvalidOperationException` naming all three sources; it
  never picks `localhost` or a port. It refuses a relative URI, a scheme other than `https`, `wss`
  or `ws`, `ws` for a host that is not loopback, port 0, a wildcard host, and a query, fragment or
  user info (OT-SES-005). The environment is read on every call; nothing is cached. The Notes sample
  uses it in place of its own resolver, `--serve` prints the URI built from the bound endpoint
  instead of a literal host, and a wildcard-bound listener is refused instead of being given a
  loopback host. The generated client code and the OpenAPI document are unchanged and carry no host
  or port; tests now pin that.
- `SessionOptions.RefreshValidationDeadline`, the `refreshValidationDeadline` of OT-SES-261 (OpenTransport.NET-archive#84).
  One deadline from the start of OT-SES-252 step 2 bounds the credential validation of one
  `REFRESH` and the `IRefreshPolicy.Accept` hook together, on every session transport. Unset it is
  10 s; a value that is not greater than zero and at most 30 s is refused before serving
  (`SessionLimits.RefreshValidationDeadlineSeconds` and `...CeilingSeconds`). When the deadline
  passes, or the validator or hook throws, the session closes `internal-error` with the code name
  only: no control `PROBLEM`, no exception text, no token, the principal and expiry are not
  replaced and a result that completes later is dropped. The library enforces it even when the
  validator ignores its cancellation token or the hook blocks its thread. A refusal judged inside
  the deadline is still that step's `PROBLEM` and the session stays open (OT-SES-255).
- The hub generators run on the spec fixture `conformance/catalog/duplex-hub.catalog.json`, the
  first hub of a real application (OpenTransport.NET-archive#121, spec OpenTransport-archive#40): one hub with the role `User`, one duplex
  operation of a six-case union, problems 401 and 403. The generator needed no change. The tests
  pin the output (goldens in `Golden/duplex-hub`, the stub, the client without a client channel, the
  catalog descriptor with its role and problems) and run the output end to end over the in-memory
  session. `tests/AotSmoke.DuplexHub` generates the same fixture during its build and runs the same
  scenario as a Native AOT binary.
- `OpenTransport.Session.WebSocket` (slice S7e): `SessionServer` and `SessionClient` over a
  WebSocket. The core session project stays free of ASP.NET Core. The host maps `/{mount}-ws`
  through `MapOpenTransportWebSocket`; the client is `WebSocketSessionConnector`. Streams are
  multiplexed per spec/session.md section 11 (`WebsocketMessage`, OT-SES-900).
  `webSocketPingInterval` defaults to 15 s (minimum 1 s, maximum 15 s, OT-SES-940) and is
  refused outside that range before serve. A close with no status is `going-away` (OT-SES-242,
  OT-SES-941). Design: `docs/design/session-websocket.md`.
- Two in-process loopback WebTransport hosts and clients on port 0, SAN-aware loopback certificates,
  and fail-closed `OpenTransport:BaseAddress` / `OT_BASE_ADDRESS` injection (OpenTransport.NET-archive#72, OpenTransport.NET-archive#77, OpenTransport.NET-archive#74). Each
  client connects only to the URI its host reported. Certificate helpers take caller DNS and IP
  SANs and mint in memory. PackAll's default output stays `<checkout>/.artifacts/packages`.
- Session `OPEN` slots every OT-CAT-062 kind the session can carry (integers, boolean, time,
  datetime) plus `ProblemException` and `ProblemCodes.InternalError`. A stub that throws
  `ProblemException` with a status listed on the operation is that `PROBLEM`; any other throw is
  500 `internal-error` with a null detail (OT-SES-401 to 410). Record hubs take the session codec
  on `OpenAsync` / `ApplyAsync`. PR OpenTransport.NET-archive#67's record-hub helper is on main; the dispatcher catch should
  call the same helper (dedupe).
- `opentransport-gen` writes typed session stubs and clients from catalog `services` (slice S7b,
  issue OpenTransport.NET-archive#18). Default generation validates OT-CAT-060 to 080 and 091 to 094 and emits a catalog,
  dispatcher, `Bind`, hub stubs, hub clients, record hubs and record handles. `"services": "ignored"`
  still generates only the types. The Notes sample is generated from `samples/Notes/catalog.json`.
  Goldens cover unary, server-stream, client-stream, duplex, push and record. `refusals.json` (327)
  is refused with exactly its findings. Unsupported constructs are `OTG0012` and identifier clashes
  are `OTG0013` (including path parameters `bytes`, `message`, `end`, `outgoing`, `outgoingItem`);
  both exit 1 and write nothing. A client channel is emitted only when the hub has a
  push (OT-SES-310). Frame faults reset `frame-error` (OT-SES-320 to 322). The record handle owns
  one reader and serializes `ApplyAsync` (OT-SES-701, OT-SES-705).
- `OpenTransport.OpenApi`: an OpenAPI 3.2 document from a catalog of format 1.0, written at
  build time (`OpenTransportOpenApiOutput`, `opentransport-gen emit-openapi`). Mapping:
  `docs/design/openapi.md`. Native AOT and trim clean; `System.Text.Json.Nodes` only.
- A notes sample (`samples/Notes`) and `docs/adoption.md`. `Scripts/PackAll.cs` packs the pinned
  libraries, including the OpenTransport.Quic packages, into a local folder. Nothing is published.
- Record hubs and client channels (slice S7d-2). A record stream's first message is the record and
  later messages are whole-record changes (OT-SES-700 to 706). A refresh re-judges a long-lived
  stream and leaves an in-flight unary on the principal that started it (OT-SES-253). A client
  channel is `<hub>/client`, capped at 1,024 calls or 4 MiB of `PUSH` payload, whichever is
  reached first (OT-SES-610 to 613). Closing the session cancels every open call (OT-SES-240,
  OT-SES-241). Anonymous sessions were a later slice (OpenTransport.NET-archive#82, OpenTransport.NET-archive#189). WebSocket fallback is
  `OpenTransport.Session.WebSocket`.
- `ClientDefaultAttribute` (`OpenTransport.Serialization`, no arguments) marks a request member whose initializer is a
  client constructor constant (OT-CAT-110). The S2b catalog writer emits `clientDefault` in the member's slot JSON form
  (boolean, integer, plain enum integer, string, or null of those) and refuses the marker with `OTS0036` (`client-default-missing`,
  `client-default-not-constant`, `client-default-ineligible`, `client-default-undeclared`, `client-default-kind`,
  `client-default-range`) or `OTS0032` when a string default breaks OT-CAT-011. Reachability (OT-CAT-111) is CatalogCheck's.
  The S7 C# client keeps a `required` init-only member with its initializer; the marker changes no wire form.

- `OpenTransport.Session.WebTransport` (slice S7c): `SessionServer` and `SessionClient` over a real
  WebTransport session. The core session project stays free of QUIC. Until a package is published, the
  binding is a `ProjectReference` to a sibling OpenTransport.Quic checkout (`OPENTRANSPORT_QUIC`, else
  the folder `OpenTransport.Quic` searched upward from the project). The minimum commit is
  `build/quic-pin.txt`. A peer close code reaches the session before the control read returns empty.
  Design: `docs/design/session-webtransport.md`.

- `OpenTransport.Session` (slice S7b, first cut): the session protocol of `spec/session.md` over an abstract duplex
  transport (control stream, client-opened streams, datagrams; no `OpenTransport.Quic`). Frame codec (type + shortest
  QUIC varint length + payload, OT-SES-100 to 106), HELLO/AUTHENTICATE/AUTHENTICATED, REFRESH in the order of
  OT-SES-252, expiry at the token's `exp` plus grace (OT-SES-224, 225), the client refresh schedule of OT-SES-258
  (`AccessTokenProvider`, `TimeProvider`), CONNECT judgment (OT-SES-001, 005, 010, 012, 013), and OPEN of operations
  (OT-SES-310 to 312). Record hubs and client channels are slice S7d-2. Anonymous sessions were a later slice (OpenTransport.NET-archive#82, OpenTransport.NET-archive#189).
  Tests replay `vectors/session.json` (81 cases) and the in-slice scenarios of `session.json` and `refresh.json`, and
  cover the SignalR parity checklist of appendix A.

- `opentransport-gen` (`src/OpenTransport.ClientGenerator`, slice S7 phase 1): reads an OpenTransport catalog (format 1.0)
  and writes immutable C# contract types (sealed records with `[DataContract]` and `[DataMember]`, `required` init-only
  members, `System.Guid` for every `uuid`, `IReadOnlyList` and `IReadOnlyDictionary` collections, item-wise `Equals` and
  `GetHashCode` for collection members) for the S2 serialization generator to write the codecs of. One command, one JSON config
  file, deterministic output (a second run changes nothing), a strict catalog reader (lossless integers, no unknown or repeated
  key) that reports the codes of `catalog.md` at the JSON pointers of `refusals.json`, and the generator's own `OTG` ids
  (`docs/diagnostics.md`). Design: `docs/design/client-generator.md`; open points `S7-Q1` to `S7-Q10`.
- Tests: golden output, `refusals.json` (225 of 294 cases refused with exactly their findings, 69 as `services-not-validated`), determinism and immutability guards, the CLI in process and as a process, the output compiled with the S2 generator
  (no `OTS` diagnostic, no warning), the DTOs of `objects.catalog.json` and `rich.catalog.json` generated during the build with
  all 192 cases of `objects.json` on both wires, and a generated DTO round trip in `tests/AotSmoke` published with `PublishAot`.

- The catalog writer (slice S2b, `docs/design/catalog-writer.md`): the serialization generator writes the catalog of the C#
  contract types it walks, closing the loop contracts, catalog, clients. Opt in with the MSBuild properties
  `OpenTransportCatalog`, `OpenTransportCatalogTitle` and `OpenTransportCatalogVersion`; the catalog is the constant
  `OpenTransport.Serialization.Generated.OpenTransportCatalog.Json` (no reflection, AOT clean), and `OpenTransportCatalogOutput`
  writes `<file>` after the compile through the new `opentransport-gen extract-catalog` command. Types sorted by their bytes,
  members with `position` and `order`, abstract bases, unions with their own members and tags, enums with `underlying` and flags,
  generic templates with `parameters`, the minimal `closedUses`, `[Description]` for descriptions. Anything the format refuses is an
  error `OTS0029` to `OTS0035` and nothing is emitted (`docs/diagnostics.md`). `WireGenerator.Generate` takes an optional
  `CatalogInfo`; `GenerationResult.Catalog` holds the text. Open points `S2b-Q1` to `S2b-Q8`.
- Tests: the mirror of the object fixture writes the spec's `objects.catalog.json` and the S7 types of `rich.catalog.json` write
  back its types and closed uses; `tools/CatalogCheck` of the spec checkout (built from a `git archive`) and the strict reader accept
  every catalog written; contracts to catalog to contract types to codecs runs all 192 `objects.json` cases as a build
  (`tests/OpenTransport.CatalogWriter.*`); every new `OTS` id has its exact messages; a golden catalog of every kind; the name lists
  and the text rule are tied to the reader of S7 for every code point; `tests/AotSmoke` reads the constant in the published binary.

### S2b review round 1

- A type nested in a generic type (`Outer<T>.Inner`), an abstract base, a union or an enum included, is refused (`OTS0033`) instead of
  written without the type parameters of its container; a map keyed by a type parameter is `invalid-map-key` and no longer an
  `OTS0027` internal error; every type expression is total (`InvalidExpr`), so no contract S2 accepts can make the generator fail.
- The extract target never runs in a design-time build, starts nothing when the assembly did not change (`Inputs` and a stamp), hands
  its arguments over in a response file (no shell sees a path), writes from one framework of a multi-targeting project, and refuses a
  title or version that MSBuild would cut (`;`, `#`, a line break, outer space) as `OTS0029`.
- `extract-catalog` reports a file that is not an assembly as `OTG0011`, replaces the file in one step, and refuses links.
- `ClosedUseRoots` and the Windows device names are refused as type names (the reader of S7 refuses them); two types with one
  simple name are `duplicate-type-name`; the raw-string delimiter follows the longest run of quotes.
- Tests: a corpus property (every contract gives a catalog that CatalogCheck accepts, or an `OTS` error and no catalog, never
  `OTS0027`), the reference check refuses the format's own case for every code the writer reports, and the targets run by MSBuild.

### S2b review round 2

- A multi-targeting project whose `TargetFrameworks` is written across lines or with spaces writes its catalog again (the list is
  normalised before the first framework is picked); a writer that is not a framework of the project is an `OTS0029` error, a
  framework that does not write says which one does, and the stamp and response file are in `FileWrites`, so Clean removes them.
- U+0085, U+2028 and U+2029 in the title or version are refused (Roslyn's editorconfig reader breaks lines there).
- Hostile metadata headers (an overflow in the metadata reader) are `OTG0011`, caught at the metadata boundary only.

### Vector harness at spec 5d4fdcb (work package RH1)

- The vector runner holds a `uint64` flags type that declares its top bit, a signed (`int8`) flags type and a two-bit member:
  the fixture members are read as integers of any width and the `uint64` underlying kind has its own codec.
- `flags.write-refuse.above-range-256` (point P53) is judged with `WireEnums.CheckFlags` on a wider integer, because a typed
  slot cannot hold 256; no generated codec runs for that one case.
- Contracts for `Access`, `Mask8`, `Mask64` and the roots `list<Permission>` and `nullable<Permission>`: all 295 cases of
  `objects.json` run through the generated codecs of both generated-codec test projects and agree with the interpreter.
- Pinned counts: `objects.json` 295 cases (flags 109), at spec `5d4fdcb`.

### Review round 1 (blockers B1 to B6)

- Catalog free text never leaves its comment and never reaches the terminal raw (one writer for descriptions, obsolete messages and
  the title; control and invisible format characters are refused).
- No input ends in a stack trace: integer ranges, NUL paths, an `internal-error` boundary.
- A generated DTO owns its collections (a copying `init`), maps compare symmetrically, a closed use takes no collection as a
  type argument, and `OpenTransport.Serialization.JsonNode` has value equality.
- The build target passes paths as arguments (Windows paths and awkward folder names work) and finds the tool from its project.
- `nullable<T>` of a bare type parameter is refused as `nullable-type-parameter`.
- A catalog with services is refused unless `"services": "ignored"`, and every output then says services were not validated.
- Output hardening: manifest-based cleanup, no links, drift-checking `check`, device names, nesting depth 64, an output size limit.

### Round 3 (spec `4a4a000`)

- The catalog reader implements the new rules of the format: free text (OT-CAT-011, exactly), nesting (053), no collection as a type
  argument (054), no `nullable` of a type parameter (055), `closedUses` (004, given to the serialization generator as roots), the
  new reserved names; `refusals.json` is read as 294 cases. The E2E rich catalog copy is gone: the spec's own catalog builds with
  documentation generated and warnings as errors.
- A CR, U+0085, U+2028 or U+2029 in free text is refused, not split.
- The manifest cannot make the tool delete outside the output folder; a named pipe in the folder is never opened; the emitter stops
  at the output size limit while it writes; an `ArgumentException` is an internal error.

### Changed

- `WebSocketClientSession.Socket` and `WebSocketServerSession.Socket` are no longer public (OpenTransport.NET-archive#90). The socket
  takes one send at a time; the session mux guards that with its write lock and charges each send to the session
  budget, so an adopter that sent on it beside the mux broke both.
- `OpenTransport.Serialization.JsonNode` implements `IEquatable<JsonNode>` (structural equality, new public API). The S2
  generator is unchanged.
