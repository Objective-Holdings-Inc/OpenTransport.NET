# Adopting the session layer

This is the short list of decisions for a server and a C# client on OpenTransport session
protocol 1. The wiring is `samples/Notes`: one unary, one record hub, and a client channel, on
`WebTransportSessionHost.ListenAsync` and `SessionClient` through `WebTransportSessionConnector`.
The WebSocket fallback is the same session API on `MapOpenTransportWebSocket` and
`WebSocketSessionConnector` (`docs/design/session-websocket.md`).
Stubs and clients are generated from `samples/Notes/catalog.json`. Rule text stays in the spec.
This page names the rule and the consequence.

The sample compiles against the projects in this repo. An adopter replaces those
`ProjectReference` items with `PackageReference` items for the same package ids. The feed is
below. Nothing here is published.

## Decisions

### Token lifetime and the refresh schedule

The client schedules its own refresh at `max(L/2, min(0.8 L, L - refreshBeforeExpiration))` from
the moment it read `expiresIn` ([OT-SES-258](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
The margin defaults to five minutes (`SessionLimits.RefreshBeforeExpirationMinutes`). Auto-refresh
defaults on.

A 300 s token with that default margin schedules at 150 s. Half of 300 s is 150 s. The margin
subtracts to zero, and `min(240 s, 0)` is 0, so the half-life floor wins. The sample uses a 300 s
token, prints that delay, and sends one `REFRESH` itself. It does not wait 150 s.
`tests/OpenTransport.Session.WebTransport.Tests/NotesSampleTests.cs` advances a `TimeProvider` by
the same delay and asserts the timer.

The server caps a credential at one hour from accept ([OT-SES-224](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
A token without `exp` gets that cap. A validator's clock tolerance must not stretch `exp`. The
grace after expiry defaults to 5 s and is at most 30 s ([OT-SES-225](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
Two accepted refreshes must be at least 5 s apart, and more than ten `REFRESH` frames in 60 s
closes the session ([OT-SES-252](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md) check 1,
[OT-SES-256](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
Do not issue tokens shorter than 30 s: the schedule then meets the 5 s rate limit (OT-SES-224).

Check 3 of OT-SES-252 refuses a different subject and issuer, then closes the session.
Check 5 is the policy hook. The sample's `SameSubjectRefreshPolicy` requires the same subject and
a newer `iat` when both tokens have one. The library already rejects a different subject before
the hook.

### Keep-alive

[OT-SES-021](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md).
`idleTimeout` defaults to 30 s, floor 30 s, ceiling 1 h. `keepAliveInterval` defaults to 10 s,
minimum 1 s, maximum 10 s. A value outside those bounds throws before the listener binds or the
client connects. The QUIC stack sends the PING. The session clock is not the transport clock: a
test can advance `TimeProvider` without moving QUIC's idle timer.

WebSocket keep-alive is OT-SES-940. `webSocketPingInterval` defaults to 15 s, minimum 1 s,
maximum 15 s. A value outside those bounds throws before the route is mapped. The ping is an
RFC 6455 control frame. 30 s of silence, ping and pong included, closes with no status code
and is reported as `going-away`.

### Byte budget and per-type limits

The per-session buffer is 16 MiB by default ([OT-SES-930](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md),
`SessionLimits.SessionBufferedBytes`). `SessionOptions.SessionBufferBytes` lowers it and never raises it: a value
below one or above 16 MiB is refused before the server serves. Past it the session
closes `overloaded`. The other ceilings are the section 12 table: a `MESSAGE` or `PUSH` is at most
4 MiB, control frames 16 KiB, a `PROBLEM` 64 KiB, a token 8 KiB, and 98 operation streams at once
([OT-SES-951](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
The message limit of a `file-download` or `file-upload` is 4 MiB by default. `SessionOptions.FileMessageLimitBytes` lowers
it to no less than 98,304 bytes and never raises it; a value outside that range is refused before the server serves
([OT-SES-328](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).

Every frame the server holds, received or to send, counts its payload plus 64 bytes against the budget (OT-SES-930), on both
transports: a push queued for a client channel, each message a record hub holds, a frame queued for a stream that has not read
it, and a frame that is being read or written. So a lower `SessionBufferBytes` holds fewer small frames than payload bytes
alone would say. A WebSocket stream's queue has no count of its own: a call that reads nothing of what a peer sends is bounded
by the stream's byte cap and this budget.

The server charges every `MESSAGE` a client sends, and the payload of every `OPEN` and of a record patch, to the same budget at
its payload plus 64 bytes for each value the walk of
[OT-SES-354](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md) counts (a map entry counts two, a
JSON member name counts one), taken from the bytes when the frame is read and before the value is decoded or judged
([OT-SES-353](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). A message whose charge passes
the budget closes the session `overloaded`, with no `PROBLEM`, whether or not its value would be refused. The charge lasts until
the call's next read completes (so a request that waits for an `END` that never comes stays charged), until the call writes its
`PROBLEM`, and until the call ends when the call keeps the message. The generated dispatcher keeps the collection of a client
stream this way, and a message the codec refuses is answered at once with 400 `invalid-data`, the reason code as its detail
([OT-SES-341](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). A handler of your own that
keeps messages calls `OperationCall.TryRetain(bytes)` with its own count of each one (the charge of the message it just read is
adopted up to that count, and what the count has beyond it is charged on top, so a count that differs from the walk still holds); it returns `false` when the budget is passed (the session is closing `overloaded` and the handler
should return), and the charge is released when the call ends, or earlier with `OperationCall.ReleaseRetained(bytes)` once the message is
handed on (the generated dispatcher does so for the request of a unary or server-stream call and for each message of a duplex call, right after it decoded it).

### WebSocket resets

On the WebSocket a side that resets an operation stream whose peer direction is still open waits for the peer's answer, and
the session holds the id until the answer, or the peer's terminal frame, comes
([OT-SES-923](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). The count is at most 1,024,
for a server and for a client, fixed and no option: the `RESET` that would make the 1,025th is not sent and the session is
closed `overloaded`. A server whose clients refuse to answer, or a client whose server never does, ends its session
this way; a conforming peer answers as it reads, so the count stays near the number of resets within one round trip.

### Terminal write deadline

`terminalWriteDeadline` defaults to 5 s and is at most 30 s; any other value is refused before the server serves
([OT-SES-944](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). It bounds every terminal
frame the server writes on an operation stream, `END` or `PROBLEM`, that a handler writes or the session writes itself
(a refusal, the 500 after a failed handler, the ending of a handler that returned, the `PROBLEM` 503 `client-too-slow` of a
full client channel, the `END` after a deleted record), counted from the moment the write is decided and including the wait
for the writer of the stream. When the transport has not taken the frame by then, the server resets the stream
`internal-error` and writes nothing more on it, so a peer that never reads a stream cannot hold its operation slot. A
handler whose terminal write is cut off sees the write fail with an `OperationCanceledException`.

### Held input after a close

`heldInputDeadline` defaults to 5 s and is at most 30 s; any other value is refused before the server serves
([OT-SES-266](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). It is how long the
server holds what had arrived on a session that ended delivering (the peer closed with a code other than
`protocol-violation`, or the connection was lost), and how long calls whose `OPEN` it had read still start. When it
passes, or the credential expires or is revoked, what no handler has taken is dropped and its request stream fails.

### A handler that returns

A handler never has to end its call ([OT-SES-334](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
When it returns normally and its direction of the stream has no terminal frame, the server ends it: `END` for a
server stream or a duplex, and for a unary or a client stream that wrote its one `MESSAGE`; a `PROBLEM` 500
`internal-error` with a null `detail` for a unary or a client stream that wrote none. It then stops the client's sending
when the client has not ended. A handler that wrote its own `END` or `PROBLEM`, or finished the stream, gets nothing more.

### Re-judge

`rejudgeDeadline` defaults to 5 s. A configured value must be greater than zero and at most 30 s
([OT-SES-259](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
The sample sets the default. Only streams that live on are re-judged: a running unary keeps the
principal that started it ([OT-SES-253](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
Their terminal writes run concurrently under each stream's deadline so one stalled `PROBLEM` cannot delay the others.

`OnCredentialRefreshed` must not throw ([OT-SES-260](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
A throw leaves the new credential in place. When `REFRESHED` has already been taken, the re-judge still runs and the
session then closes `internal-error` with the code name only. When `REFRESHED` is still not taken, the session closes
`internal-error` at once without waiting for the re-judge.

### Refresh validation deadline

`refreshValidationDeadline` defaults to 10 s, the handshake budget. A configured value must be
greater than zero and at most 30 s, and any other value is refused before the server serves
([OT-SES-261](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
One deadline starts with the credential validation of a `REFRESH` and covers that validation and
`IRefreshPolicy.Accept` together. If it passes, or either throws, the session closes
`internal-error` with the code name only: no control `PROBLEM`, no exception text, no token, the
principal and expiry stay as they were and a late result is dropped. A refusal inside the deadline
is the step's `PROBLEM` (401 or 403) and the session stays open. The library ends the wait even when
`ICredentialValidator.ValidateAsync` ignores its cancellation token or the policy blocks, but it
cannot stop that work: the application's `ValidateAsync` must observe the token, and
`IRefreshPolicy.Accept` must not block. An abandoned validator or hook still holds a thread-pool
thread until it returns, so enough of them can starve the pool and delay the close itself.

### DI scope initializers

A generated server can fill scoped services from the authenticated caller before application code resolves them.
Register an implementation of either interface as a scoped or singleton service:

- `IOpenTransportCallScopeInitializer` runs once per REST or session single-endpoint call, after authentication,
  authorization and rate limiting and before validators and the handler. It gets the call's `CallContext`. On REST,
  its `CancellationToken` cancels when the HTTP request aborts; on a session call, it receives
  `OperationCall.InputCancellationToken`, which stays live across a delivering peer close or lost connection until
  the hold ends (OT-SES-266).
- `IOpenTransportSessionScopeInitializer` runs for services with session-scoped hubs. `InitializeAsync` runs after
  `AUTHENTICATE`, before hubs and hub validators are resolved. It gets a `SessionScopeContext`: the principal (null on
  an anonymous session), its claims, the transport, the codec and the remote address. A failure closes the session
  `internal-error`.
- `IOpenTransportHubOperationHook` runs before each dispatched session hub operation (`unary`, `server-stream`,
  `client-stream`, `duplex`, `file-download`, `file-upload`) inside a session hub DI scope, after authentication,
  authorization and rate limiting — and inside any per-hub unary serialization gate
  (`SequentialUnaryCalls = true`). `BeforeOperationAsync` receives the session `IServiceProvider`, `CallContext`,
  `OperationDescriptor`, and `OperationCall.InputCancellationToken` (which stays live across a delivering peer close
  or lost connection until the hold ends per OT-SES-266, while the handler still receives the call's cancellation
  token). Record hub `Open` and patch operations (driven directly by `SessionServer` via `IRecordHub`) and hub
  operations served over REST do not invoke this hook; use `IOpenTransportCallScopeInitializer` for REST and hubless
  single endpoints. Streaming and file-transfer operations do not acquire the unary gate, so on a hub that mixes
  those shapes with `SequentialUnaryCalls = true`, the hook must be safe against concurrent non-unary calls.
  Throwing (other than caller cancellation) fails closed with `500 internal-error` without consulting
  `IOpenTransportExceptionMapper`, logs `HubOperationHookFailed` (EventId 17) on `WebSocketSessionHost`, and never
  sends exception text on the wire. When no hook is registered, generated dispatchers incur no per-operation lookup
  or allocation overhead.

The session scope is created after `AUTHENTICATE` by a
`Func<SessionScopeContext, CancellationToken, ValueTask<SessionHandlerScope>>`. `SessionServer`, `WebSocketSessionHost`
and `WebTransportSessionHost` take one. The generated `{Service}Bindings.CreateScopeAsync` takes
`(IServiceProvider, SessionScopeContext, CancellationToken)`, so wrap it as
`(context, ct) => {Service}Bindings.CreateScopeAsync(services, context, ct)`. The generated `Map{Service}WebSocket` and
`Start{Service}WebTransport` use it. A factory of your own that does not call it runs no DI initializer. The generated
synchronous `CreateScope(IServiceProvider)` of a service with session-scoped hubs throws `InvalidOperationException`
while a session scope initializer is registered.

`OnCredentialRefreshed` (options and session-scope) runs after the `REFRESHED` write starts and may run before that
write is taken. The live-stream re-judge runs after the options hook and before the scope hook, without waiting for
`REFRESHED` to be taken ([OT-SES-253](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md),
[OT-SES-260](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). When either hook
throws while `REFRESHED` is still untaken, the session closes `internal-error` at once without waiting for the write or
the 30 s control-stream bound (OT-SES-945). The authorizer and
`IRecordHub.MayRead` get the refreshed principal directly, so they must not depend on state the method updates. New
hub calls, client channel opens and record patches wait from the moment the refreshed principal is stored: through the
`REFRESHED` write, the concurrent re-judging of the live streams (one `rejudgeDeadline` per stream) and
the method itself. `refreshValidationDeadline` bounds the method only. If it fails or passes its deadline, the session
closes `internal-error` and what was waiting does not run.

Logging: a call scope initializer that fails is answered `500 internal-error` and logged as
`CallScopeInitializerFailed` by the REST host (EventId 10) and the WebSocket host (EventId 6). `WebSocketSessionHost`
also logs session scope failures at `Error` (EventIds 7 to 14). An invalid record hub list is EventId 14, with a fixed
message. It carries the exception when reading or enumerating the list threw, and none when a hub was null or an
operation key was empty or used twice. `WebTransportSessionHost` has no `ILogger` and logs neither. No exception text
goes on the wire.

### Serialized unary execution per hub instance

Session operation streams dispatch concurrently by default. When a session-scoped hub holds a non-thread-safe
scoped resource (such as a database unit-of-work session), set `SequentialUnaryCalls = true` on
`[OpenTransportHub]`:

- Unary session operations targeting the same hub instance execute strictly one at a time inside the generated
  dispatcher (request decoding, validation, handler execution, and response encoding all run under the gate).
- Queued requests remain charged against the 16 MiB session byte budget until they enter the gate.
- The gate is released before `MESSAGE`/`END` or `PROBLEM` frames are written to the transport, so a slow or
  non-reading peer cannot stall subsequent unary calls on the hub.
- Waiting callers wait on `OperationCall.InputCancellationToken`: they exit promptly on a peer stream reset, a
  refresh re-judge, a non-delivering close, a credential lapse or revocation, or `heldInputDeadline` expiry without
  stalling subsequent calls, while complete unary requests still run across a delivering peer close or lost
  connection per OT-SES-266 (with cancellation already signalled to the handler).
- The gate is released reliably on normal completion, exceptions, and cancellation.
- Streaming operations (`server-stream`, `client-stream`, `duplex`), file transfers (`file-download`,
  `file-upload`), push channels, other hubs on the same session, and other sessions are never blocked. On REST,
  each HTTP request resolves its own hub instance per request scope.

### OPEN deadlines

[OT-SES-510](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md).
No deadline is on the wire. The server resets `timeout` when `OPEN` has not arrived 10 s after the
stream opened. On the WebSocket a message that has not arrived whole 30 s after its first byte ends the connection, with a
close frame that carries no code (going-away, OT-SES-940), and a frame the transport has not taken 30 s after its write
started aborts it (the session is closed `overloaded`, OT-SES-943). On WebTransport a frame it started reading that has not
finished 30 s after its first byte resets the stream `timeout`.

### Client channel

A client channel is the hub's `client` operation ([OT-SES-610](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)
to [OT-SES-613](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
The queue holds 1,024 calls or 4 MiB of `PUSH` payload, whichever comes first.
`OpenClientChannelAsync` returns after the client writes `END` and finishes its direction (OT-SES-330); a
refused `OPEN` raises the server's `PROBLEM` as `RemoteProblemException`. The server accepts the channel
only after it reads that frame; until then a push returns `ClientPushResult.Closed`. To push once the
channel is open, wait on the generated `WhenClientReady_<Hub>Async(server, cancellationToken)`, which
calls `SessionServer.WhenClientChannelReadyAsync(hubKey, cancellationToken)`. True means the server has
read the channel's `END`, so a push from then on is queued (OT-SES-610, OT-SES-613). False means the
session or the hub ended first. True is a snapshot: the channel can end before the caller resumes, so
a later push can still return `Closed`. The `--serve` host and the loopback test wait on it, then push.

### Session-only hub operations

A `unary`, `server-stream` or `client-stream` operation of a hub may be served on the session only
([OT-CAT-061](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/catalog.md)).
Declare it in the catalog with `"transports": ["websocket", "webtransport"]`, with no `rest`, inside a hub:

```json
{
  "name": "Latest",
  "pattern": "latest",
  "shape": "unary",
  "transports": ["websocket", "webtransport"],
  "parameters": [],
  "response": "Reading",
  "problems": []
}
```

The same shapes outside a hub still list `rest` (`invalid-transports`; the message says "outside a hub"), and
the list stays `[websocket, webtransport]`, never `[websocket]` alone. A `duplex` and a `push` are unchanged.
An operation that does not list `rest` has no `method` (`invalid-method` otherwise), and an operation that lists `rest`
has one.

The generator writes it like an operation that also lists `rest`: a descriptor in the generated catalog, an
abstract method on the hub stub, a branch of the dispatcher, and a call on the generated hub client. Its
session key is the composed path (`v1/readings/latest`), and the session judges its `OPEN` as for any other
operation (OT-SES-310 to 316): an anonymous session needs the operation to be marked anonymous, and a role gate
is the hub's. The session layer is the same code for every shape, so the application writes no extra wiring.

The operation has no REST route. A host that serves REST answers a request for its path with 405 `not-allowed`,
before the credentials are judged (OT-SES-800, OT-SES-803), and not with 404. The REST binding of this repository,
`OpenTransport.Session.Rest`, does so. The OpenAPI document (`opentransport-gen emit-openapi`) does not name the
operation, because it describes the REST surface; a `duplex` or a `push` keeps its `x-opentransport` entry.
Leaving it out of the document hides nothing: the key is in every client generated from the catalog.

### A `Uri` member

A contract member of type `System.Uri` is the catalog kind `uri` (OT-WIRE-420 to 422, spec point P82). On both wires it is
a string, with no ext code: a `str` on MessagePack and a JSON string. Declare it like any other member, as a member, a list
item, a map value, a closed-generic argument or the inner kind of a nullable:

```csharp
[DataContract]
public sealed record Link
{
    [DataMember] public required string Label { get; init; }
    [DataMember] public Uri? Mirror { get; init; }   // nullable<uri>
    [DataMember] public required Uri Target { get; init; }
}
```

There is no option, attribute or converter that changes how a `Uri` is read or written (design lock D10). A `Uri` is never
a map key (`invalid-map-key`, OTS0026), never a path parameter (`invalid-parameter-type`) and never carries a
`[ClientDefault]` (`client-default-ineligible`, OTS0036).

**What the reader accepts.** An absolute URI with an authority: `scheme://host[:port]` and then a path, a query and a
fragment when it has them. ASCII only (anything else is percent-encoded), at most 8,192 bytes; a scheme of 2 to 64 characters
that is not `data`, `file`, `mailto`, `net.pipe`, `news`, `uuid` or `vsmacros` in any case; a host that is a hostname of
letters, digits and hyphens or an IPv6 literal in brackets; a port of one digit or more with the value 0 to 65535; no user
name; no IPvFuture. The grammar is `number-text.md` section 9 of the spec, and `spec/slots.json` holds the same rule as
the pattern of the OpenAPI schema (`type: string`, `format: uri`, `maxLength: 8192`).

**What the reader refuses.** The empty string, a relative reference (`/a/b`, `//host/a`, `?q`), a URI without an authority
(`mailto:a@b`, `urn:isbn:1`, `http:/a/b`), a space or control character, a non-ASCII character, `%` without two hex digits,
a user name (`https://u@example.com/`), a bad port or IP literal, any JSON escape in the string, and a text over 8,192 bytes.
The reasons are `wrong-type` (a token that is not a string), `invalid-utf8`, `too-long` (judged before the grammar) and
`non-canonical-text` (the grammar). A refusal never turns into null, a default or a repaired text. A refused request
member is a `400 invalid-data` with the reason as its detail.

**The text is the value.** The reader builds the `Uri` from the text it read, and `Uri.OriginalString` is that text, byte for
byte: nothing is lowercased, decoded, resolved or given a path (`https://example.com` stays `https://example.com`, where
`Uri.ToString()` says `https://example.com/`). The writer writes `OriginalString`, never `ToString()`, `AbsoluteUri` or
`GetComponents`, and refuses a `Uri` whose original text is outside the grammar (a relative `Uri`, a space, a non-ASCII
character, no authority) with the same reasons (`unpaired-surrogate`, `too-long`, `non-canonical-text`), so
`write(read(bytes)) == bytes`.

**Equality.** `System.Uri.Equals` is not the equality of the value: it ignores the case of the scheme and the host, the
user information and the fragment, so `HTTP://EXAMPLE.com/` and `http://example.com/` are equal to it and are two values on the
wire. Compare `OriginalString` with `StringComparison.Ordinal`. The records the client generator writes do so for a `uri`
member, a list item, a map value and a nullable (equality and hash code). Two cases keep the platform equality: a member whose
type is a type parameter of a generic template closed with a `uri` (`Page<Uri>`), as with `bytes`, and a record you write
yourself, which uses the equality you give it, so write `OriginalString` into it. A `HashSet<Uri>` or a
`Dictionary<Uri, T>` uses the platform equality and merges two values: key such a collection by `OriginalString`. Log
and show `OriginalString`, never `ToString()`: `ToString()` decodes percent-encoded characters for display, a right-to-left
override (`%E2%80%AE`) included.

**The check is of syntax only; the consumer allow-lists.** A `uri` that passes the grammar is not a safe URL. The grammar
accepts every scheme (`javascript://example.com/%0aalert(1)`, `ssh://…`, `wss://…`), hosts that other parsers read as
addresses (`127.1`, `0x7f.1`, `0`, `4294967296`, `[::ffff:127.0.0.1]`), a path that starts with a second slash, a path that
other parsers shorten (`/x/%2e%2e/admin`), and a percent-encoded control character (`%00`, `%0d%0a`). It decodes nothing.
An application that follows, fetches or redirects to a `uri` parses it with its own parser, then allow-lists the scheme
and the host of that parse (and judges the path of that parse, never the text), and never matches the text by prefix. A
user name before the host is refused by the grammar, because it is the usual disguise of a link to another host
(`https://good.example@evil.example/`).

**When `Uri` cannot hold a text.** Every text of the grammar builds a `Uri` that keeps it (the pass test of the spec,
`tools/UriHoldCheck`). The evidence is .NET SDK 11.0.100 with its registered parsers: an application that registers a
`UriParser` of its own for a scheme, or a later .NET, can change what `System.Uri` holds. When the reader finds a text
that the grammar accepts and `Uri` does not hold as written, it throws `InvalidOperationException`: that is a defect to
report against the specification (OT-WIRE-422), never a refusal with another reason and never the platform's exception. On a
server the generated dispatcher answers that one operation with `500 internal-error` and no detail, and the session stays; a
client sees the exception. With the default `UriParser` registry no text of the grammar reaches it.

A `uri` is a member, a list item, a map value or a nullable inside an object type. As the whole request or response of an
operation (`"response": "uri"`) the generator does not write it yet and reports `unsupported-construct`, as for `json` and
`duration`; wrap it in an object type.

A value that is not an absolute URI with an authority (`mailto:a@b`, `urn:isbn:1`, a relative reference) is a `string`.

### Record hub writes

`IRecordHub.ApplyAsync` answers each client message with one `RecordApplyResult`
([OT-SES-702](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md) to
[OT-SES-704](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)):

- `Snapshot`: the whole record after the change.
- `InBand`: a refusal the response union declares (`boardRejected`). The stream stays open and the next
  patch applies.
- `Fault`: a `PROBLEM` ends the stream, and the server stops reading. Use 409 for a conflict with the
  record's state and 422 `validation` with a member path per error. List the status in the operation's
  `problems`, or the client receives `500 internal-error`
  ([OT-SES-410](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
  The session and the other streams stay
  up; the client opens the record again and the first message resynchronises it.
- `Gone`: the deletion case, then `END`. Return it too when the record no longer exists at apply time.

Changes are last-writer-wins. Map a domain conflict onto these results; do not invent a second wire.
Another writer's change reaches each session through `SessionServer.PublishRecord`. Its deletion reaches
them through `SessionServer.PublishRecordGone`, which sends the deletion case and `END`. Nothing published
after that is sent or charged, and a patch in flight on that stream is cancelled. A client stops watching
with a `cancel` reset ([OT-SES-705](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)),
and later changes are not sent. On every transport the reset also cancels an apply in flight at once
(OT-SES-501): the token passed to `ApplyAsync` is cancelled, so honour it.
A record opened by id also gets what was published while `OpenAsync` ran: the record first, then the change, or
the deletion case and `END`.

### Problems on the generated client

A call the server answers with a `PROBLEM` ([OT-SES-400](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md))
raises `OpenTransport.Session.RemoteProblemException`. Its `Problem` holds the status, type, title,
detail and errors the server sent, and a caller reacts to the status (401 refresh, 403 role) or shows
the `errors` of a 422:

```csharp
try
{
    await foreach (var message in hub.StreamAsync(requests, cancellationToken))
    {
        // ...
    }
}
catch (RemoteProblemException ex) when (ex.Problem.Status == 403)
{
    // the principal holds no role of the hub
}
```

It is not a `ProblemException`. That type is what a stub throws to answer its own caller with a listed
problem, and a `catch (ProblemException)` never sees a problem of another server. A stub that calls
another server through a generated client and lets a `RemoteProblemException` escape is answered 500
`internal-error`, with none of the other server's text; to answer with a problem, catch it and throw a
`ProblemException` of your own.

Every member of `Problem` (title, type, detail, each error's message and path) is text the server
chose, and the client does not check it beyond the status. Treat it as untrusted: encode it before it
goes to a log or to a screen, and never copy it into the problem of another call. OT-SES-402 binds
servers, not the client that reads them. The message of the exception holds the status only.

The exception is raised by:

- a unary call, a client stream, and a server stream or a duplex call, whether the problem comes
  before the first item or after some;
- every `Read<Push>Async` of a client channel (a later `503 client-too-slow` too, not only the first
  read);
- `OpenAsync` of a record hub (403, 404 `record-not-found`), and `WaitSnapshotAsync` of an open record
  whose stream ends with a `PROBLEM`; the record fault faults the wait, not `ApplyAsync` or `Snapshot`.

A `PROBLEM` the client refuses is not a problem: a status outside the set of OT-SES-401 raises
`InvalidOperationException` with the reason `Range`, and a payload that does not read raises it with
the reason of the reader. Every frame or value the client refuses (a `PROBLEM` as above, a frame that
does not read, a frame out of order, a `MESSAGE` whose value does not read) also resets the stream with
`frame-error` (`too-large` for a frame over its limit), as
[OT-SES-342](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md) asks.
`WaitSnapshotAsync` of an open record raises each ending of its stream: a refused frame as above, a peer
reset with its reason, a FIN with no terminal frame as `missing-end` (OT-SES-331), and `End` when the
record ceased to exist (OT-SES-704). A write of the request that fails because the server already ended the call
(it answered a `PROBLEM` and stopped reading) raises that `PROBLEM`; a cancellation the caller asked
for stays a cancellation.

### DTOs that already exist (a Contracts project)

`opentransport-gen generate` writes the contract types of the catalog and the stubs that use them. An application that keeps
its DTOs in a Contracts project of its own writes the stubs only: pass the namespace of the existing types.

```text
dotnet tool run opentransport-gen generate --catalog catalog.json --output obj/stubs --namespace Acme.Links --types-namespace Acme.Links.Contracts
```

The config file key is `typesNamespace`. Each type of a 1.0 catalog must be a top-level type of that namespace, and each type of a
1.1 catalog a top-level type of its catalog `namespace`, named as in the catalog, public (or visible through `InternalsVisibleTo`) and written the way the serialization generator reads a contract type
(sealed `record`, `[DataContract]`, `[DataMember]` init properties). The tool writes no type; the stubs name each one
`global::Acme.Links.Contracts.<Name>` (1.0) or `global::<catalog namespace>.<Name>` (1.1).

```xml
<!-- the project that holds the stubs: Host.csproj -->
<ItemGroup>
  <ProjectReference Include="..\Contracts\Contracts.csproj" />
  <PackageReference Include="OpenTransport.Serialization" Version="..." />
  <PackageReference Include="OpenTransport.Serialization.Generator" Version="..." PrivateAssets="all" />
</ItemGroup>
```

Three things to know:

- **The codecs are written in the project that holds the stubs.** The serialization generator finds `[DataContract]` types in
  its own compilation only, so the Contracts project does not need it. One extra generated file (`ExistingTypeChecks.g.cs`)
  names the catalog types for it, and the host gets a codec for each. The Contracts project may run the generator for other
  purposes; the two sets of codecs do not collide.
- **The compiler checks the types against the catalog.** A type or enum member the catalog names and Contracts lacks, a member
  with another C# type, an enum with another underlying type or value, an enum that has `[Flags]` where the catalog has no
  `flags: true` (or the reverse), or a type that does not derive from its catalog parent fails the build of the host, with a
  position in `ExistingTypeChecks.g.cs`. A reference-type nullability that differs is only a warning.
- **Extra members and values, member order and client defaults are not checked,** nor is a member that the codec does not
  write (no `[DataMember]`). Let the catalog come from the Contracts project: set `OpenTransportCatalog` there and run
  `opentransport-gen extract-catalog`, or compare that catalog with `catalog.json` in CI.
  `docs/design/client-generator.md` ("Existing types") has the full list.

#### A `[Flags]` enum

A flags type is one integer on the wire, and the rule that judges it comes from `[Flags]` on the C# enum alone: with the
attribute, the codec refuses every bit outside the union of the declared members and accepts every other value, zero and the
unions of members included; without it, the codec accepts only the declared values. The catalog writer writes `flags: true`
for a `[Flags]` enum, with the underlying kind and each declared value (a zero member and a member that covers several bits
included). In this mode:

- **Checked:** the enum has `[Flags]` exactly when the catalog says `flags: true`. A difference in either direction fails the
  build of the host with `CS0020` at the `CheckFlags_<Enum>` line of `ExistingTypeChecks.g.cs`. Before this check the host
  compiled and ran with the other rule: an enum without the attribute refused a valid combination of members, and an enum with
  the attribute that the catalog does not call flags accepted combinations that no other language accepts.
- **Not checked:** an extra member in the C# enum. It widens the mask (flags) or the set of values (plain enum) beyond the
  catalog: the generated checks name the members of the catalog and do not count the members of the enum. A negative extra
  member of a flags enum, which makes the mask every bit, is refused only by a build that writes a catalog
  (`OpenTransportCatalog`), which is the project that holds the Contracts types.
- **Recommendation:** write the flags enum with `[DataContract]`, `[Flags]` and `[EnumMember]` on every member, keep the catalog
  `types` written from the Contracts assembly (`OpenTransportCatalog`, `extract-catalog`) rather than by hand, and compare it
  with `catalog.json` in CI until Objective-Holdings-Inc/OpenTransport.NET#114 builds that comparison in: the comparison
  sees an extra member and a missing attribute alike.

`tests/AotSmoke.ExistingTypes` is the working example: a Contracts project with a flags enum (a zero member, a composite member
and a bit that no member declares), a catalog with a unary hub, a duplex hub, a server stream and a union, and a native binary
that runs them over the in-memory session on both codecs. It round-trips every set of declared bits through a hub call and
shows the server refusing a bit outside the mask (`invalid-data`).

### Not available yet

- A Dart binding. The Dart repository is separate. This sample is C#.
- WebSocket fallback is `OpenTransport.Session.WebSocket`: `MapOpenTransportWebSocket` on
  `/{mount}-ws` and `WebSocketSessionConnector`. Credentials stay in `AUTHENTICATE`. See
  `docs/design/session-websocket.md`.
- Typed hub generators. The adopter writes `IOperationCatalog`, `IOperationHandler`, and `IRecordHub`.
- Session flow-control capsules (OpenTransport.Quic Q2-Q20). Drafts 15 and 17 are opt-in. The
  capsules are skipped by length. This endpoint does not hold sends back to limits a peer announced.

### The WebSocket route and authorization

A session authenticates inside the session, never on the HTTP upgrade
([OT-SES-013](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)):

> Credentials travel only in `AUTHENTICATE` (section 4.3). A server MUST refuse (400) a CONNECT or upgrade that carries an
> `Authorization` header or a query string, and MUST NOT read a cookie, a client certificate or any other part of the
> request as a credential of the session. A client MUST NOT send them.

The browser WebSocket API cannot set an `Authorization` header, and the credential must not be in the
URL (a URL is logged by proxies and servers, and a cookie of an upgrade goes to any page that opens
one). So the request that reaches `/{mount}-ws` has no credential, and the route must be reachable
without an authenticated user. An authentication or authorization step in front of the route does
not protect it; it refuses the upgrade (401, 403 or a redirect) before `SessionConnect` and
`AUTHENTICATE` run. The session layer enforces the authentication: `AUTHENTICATE` with a refused
token is a 401 `PROBLEM` and a close `unauthenticated`, and no operation runs before
`AUTHENTICATED` ([OT-SES-221](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md),
[OT-SES-223](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
A session that never sends `AUTHENTICATE` is closed `handshake-timeout` after 10 s
([OT-SES-222](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).

`MapOpenTransportWebSocket` returns the `WebSocketSessionHost`, not the endpoint convention builder,
and it adds no `AllowAnonymous` metadata. A `.AllowAnonymous()` on its result does not compile. When
`OpenTransportCorsStartupCheck` is registered (via `AddOpenTransportCors()`, including through
`AddOpenTransportRest` or a generated `Add{Service}`), a `RequireAuthorization()` on a group or app
that holds the route (including an authorizing outer group around an anonymous inner group) is
refused at host startup, because WebSocket routes carry the OpenTransport endpoint marker. A WebSocket
host that sets `SessionOptions.OriginPolicy` and does not call `AddOpenTransportCors` never registers
that startup check, so the refusal does not run. A host with only a fallback policy
(`SetFallbackPolicy`) still answers the upgrade 401 unless the route is mapped on an anonymous route
group: a default policy alone does not refuse the upgrade (it applies only to endpoints that carry
authorization metadata, and this route has none), and a fallback policy is not authorization metadata
on the endpoint.

```csharp
using Microsoft.AspNetCore.Authorization;
using OpenTransport.Session.WebSocket;

builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(
    new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build()
);

var app = builder.Build();
app.UseWebSockets();

// The group carries AllowAnonymous; every endpoint mapped on it inherits it.
var sessions = app.MapGroup(string.Empty)
    .AllowAnonymous()
    .MapOpenTransportWebSocket(
        "notes",
        options,
        validator,
        catalog,
        maxSessions: 1000,
        handler
    );
```

`maxSessions` is the session cap
([OT-SES-005](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)): an
upgrade over it is answered 503 and builds no session. It has no default; size it for the host. A session
holds its place until its transport has ended; dispose every session `AcceptAsync` yields all the same. For
HTTP/1.1 upgrades, set Kestrel's `Limits.MaxConcurrentUpgradedConnections` to at least the same value:
with a lower Kestrel limit, an HTTP/1.1 upgrade over Kestrel's limit gets 500 instead of 503 (HTTP/2
RFC 8441 Extended CONNECT streams are not counted against `MaxConcurrentUpgradedConnections`; the host's
`maxSessions` cap still holds for both; see `docs/design/session-websocket.md`, "Session cap").

`MapGroup(string.Empty)` adds no path prefix, so the route stays `/notes-ws`. The snippet is the
wiring of `AuthorizationPolicyTests` in `tests/OpenTransport.Session.WebSocket.Tests`: without the
group, the fallback policy answers the upgrade 401; with it, the upgrade is accepted and
`AUTHENTICATE` sets the principal. The test relies on the authentication and authorization
middleware that `WebApplication` adds itself when the services are registered; a host that calls
`UseAuthentication()` and `UseAuthorization()` explicitly must do so before it maps the route, and
gets the same 401 without the anonymous group. The route is anonymous to HTTP only: the session still
refuses an `AUTHENTICATE` without a token unless `SessionOptions.AllowAnonymous` is set (default
false).

A host must not:

- put an authentication or authorization middleware, a `[Authorize]`-style requirement, a
  `RequireAuthorization()` on a group that holds the route, or an authenticating reverse proxy
  (forward-auth, an OAuth proxy) in front of `/{mount}-ws`;
- read a cookie, a client certificate or a header as the credential of the session, or copy one into
  `AUTHENTICATE`;
- put a token in the query (`wss://host/notes-ws?access_token=...`). Any query is 400, and the
  query naming `access_token` is the REST `token-in-url` of the spec; the WebSocket route refuses
  every query with 400 before it looks at the name;
- add an `Authorization` header to the upgrade, for example from a proxy: 400.

#### Origin

A browser always sends `Origin` on the upgrade or the CONNECT. The server compares it with its allowed
origins and refuses any other with 403 and no body
([OT-SES-012](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md),
[OT-SES-832](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)):

> A server MUST check the `Origin` of a CONNECT or upgrade that carries one against its allow list (its own origin and
> the origins its deployment allows) and MUST refuse (403) any other. A request without `Origin` comes from a client that
> is not a browser and is not refused for it.

There is one allowed-origin list for all three transports. It is ASP.NET Core's CORS policy, and
REST, WebSocket and WebTransport all ask it. Register it with the generated `Add{Service}` (which
calls `AddOpenTransportCors` through `AddOpenTransportRest`). A WebTransport-only application adds the
`OpenTransport.Session.AspNetCore` package and calls `AddOpenTransportCors` itself, because the generated `Add{Service}`
emits that call only when the package is referenced.

**Static list.** Use ASP.NET Core's own configuration:

```csharp
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins("https://app.example")));
```

**Database list.** Build the list from a service, refreshed in the background:

```csharp
builder.Services.AddOpenTransportCors(async (services, policy, ct) =>
{
    var db = services.GetRequiredService<AppDb>();
    policy.WithOrigins(await db.Apps.Select(a => a.Url).ToArrayAsync(ct));
});
```

- The function runs in its own service scope, which is disposed when it returns.
- A URL is reduced to its origin: `https://App.Example:443/login` becomes `https://app.example`. A row that is
  not an http or https URL is logged and skipped.
- The list is cached for the process and reloaded every 60 seconds (`refreshInterval` changes this). A reload
  that fails or takes longer than 5 seconds keeps the last good list, with no time limit. Each failure is logged and
  counted. With no good list yet, every browser origin is refused.
- A new or removed origin takes effect after the next reload, so up to 60 seconds later.
- The database list is also the application's default CORS policy, so `UseCors()` on its other endpoints uses the
  same list.
- Configuring the database list and a static default policy is a startup error. Put fixed origins inside the
  function instead.

**Own origin.** The server's own origin (the scheme and `Host` of the request) is allowed on REST and WebSocket
without listing it. On WebTransport it is allowed only when the listener certificate names that host (exact DNS/IP SAN
or RFC 6125 single-label left-most wildcard DNS SAN), so use `ListenAsync` with a `ServerCertificate` whose
subjectAltName covers it; a `ServerCertificateSelector`, or `Start` with a `WebTransportListener`, allows no own origin.
Over plain http, `localhost` (any case, any port) is trusted; any other `Host` header counts only when ASP.NET Core's
`AllowedHosts` (app configuration) explicitly names it (not `*`). Behind a reverse proxy, set up forwarded headers so
the scheme and host are the public ones.

**Named policies (per service).** Multiple OpenTransport services in one host can use independent origin lists via
`AddOpenTransportCors(policyName, configurePolicy, refreshInterval)` (or static `AddCors` named policies). Bind each
service once with `Add{Service}(corsPolicyName: "...")`, `RestHostOptions.CorsPolicyName`, or the optional
`corsPolicyName` parameter on `MapOpenTransportWebSocket` / `Map{Service}WebSocket` / `Start{Service}WebTransport`. An
unknown non-null `corsPolicyName` fails fast at startup when no custom `ICorsPolicyProvider` is registered; when a
custom provider is registered, it resolves the named policy.

**Matching.** A static entry is compared exactly with the `Origin` header. A request origin must already be in the
canonical form browsers send: lower case, no default port, no path, and an international name in the `xn--` form. Any
other http or https origin is refused with 403. A database entry is reduced to that form when it is loaded, a literal
`*` row (even as the sole row) is logged and skipped, and a wildcard row (`https://*.example.com`) keeps its wildcard.
For programmatic allow-all, use static `AddCors(...)` with `AllowAnyOrigin()` or `policy.SetIsOriginAllowed(...)`.
Wildcard subdomains, `AllowAnyOrigin()` and custom predicates are ASP.NET Core's CORS options and apply as they do
there. With `AllowAnyOrigin()`, only canonical `http://` and `https://` origins are admitted (non-http origins such as
`null` are refused), REST echoes the caller's validated origin and never sends `*`, and a session accepts any website's
page too.

**REST and WebSocket.** OpenTransport marks its endpoints so that ASP.NET Core's CORS middleware steps aside and
OpenTransport answers every preflight and refusal itself: a refused preflight is 403 with no `Access-Control-*`
header, an unknown path is 404, and a method the route does not offer is 405. Keep `UseCors()` in the pipeline if the
rest of the application needs it.

`UseCors(Action<CorsPolicyBuilder>)` with an inline policy cannot be detected at startup. That policy is captured inside the
middleware, bypasses the provider, and would also answer OpenTransport preflights, so use `UseCors()` or a named policy.
A `RequireCors`, `EnableCors` or `DisableCors` on an OpenTransport endpoint is refused at startup. A preflight for a path
that no endpoint matches is answered by the application's CORS policy, not by OpenTransport; map
`MapOpenTransportRestFallback` to have OpenTransport answer unknown paths.

An application `ICorsPolicyProvider` may be registered by instance, factory or type, but before `AddOpenTransportCors`.
One registered after it replaces the OpenTransport provider, and the application refuses to start.

**WebTransport.** The host reads the origin policy from `SessionOptions.OriginPolicy` when it is set, otherwise from
the registration. With a database list, the cached list answers. Without one, the application's CORS provider answers
for a synthetic request to the server's own origin, in a scope of its own, so a custom provider sees scoped services.
An origin check that waits on a list load does not hold a connect worker: at most 128 origin checks wait, and a further
CONNECT is refused with 503 without the policy being called. A policy or provider call that runs over 6 seconds refuses
the origin with 403 (giving a small grace above the 5-second database list load timeout); its place and DI scope are
held until the call really ends. Requests with no `Origin`, matching own-origin, and entries in explicit
`allowedOrigins` bypass `OriginWaitGate` before the policy is called, so they still succeed with 200 when all 128
places are held.

A request without `Origin` is not refused for it, so the origin check does not authenticate anything: that request
authenticates with `AUTHENTICATE` like every other. The origin check is what stops another site's page from using a
user's network position; it is not a credential check.

#### Behind a reverse proxy

The proxy must pass the upgrade through unchanged for the checks above to mean what they say:

- For HTTP/1.1 upgrades, forward `Upgrade`, `Connection`, `Sec-WebSocket-Protocol` and `Origin` as the
  client sent them. For HTTP/2 RFC 8441 Extended CONNECT, enable `SETTINGS_ENABLE_CONNECT_PROTOCOL` and
  forward `:method = CONNECT`, `:protocol = websocket`, `Sec-WebSocket-Version`, `Sec-WebSocket-Protocol`
  and `Origin` unchanged.
  The check reads the `Origin` header, not `Host` or `X-Forwarded-*`, so a proxy that rewrites the
  host or terminates TLS changes nothing. A proxy that drops `Origin` makes a browser request look
  like a client that is not a browser, and the check is skipped.
- Keep the path exactly `/{mount}-ws` (the match is ordinal; any other path is 404) and add no query
  string.
- Set the proxy's WebSocket idle (read) timeout above 30 s: the server pings at least every 15 s
  (`webSocketPingInterval`, OT-SES-940) and closes a silent connection after 30 s, so a shorter proxy
  timeout drops live sessions.
- Add no `Authorization` header and apply no proxy-level authentication to this path.
- Authorization of the rest of the host is unchanged: only this one route is exempt.

### Base address

Listeners bind port 0 and report the bound URI. C# clients take that URI. There is no default host
or port. The injection names, coordinated with the proxy project:

| Source | Name | Shape |
| --- | --- | --- |
| Host report | bound URI after listen | `https://<host>:<port>/<mount>` |
| Config | `OpenTransport:BaseAddress` | URI string |
| Environment | `OT_BASE_ADDRESS` | URI string; overrides config when set |
| Session | connect URI passed into `WebTransportSessionConnector.ConnectAsync` / `WebSocketSessionConnector.ConnectAsync` | `Uri`; the only address the library uses |

`OT_BASE_ADDRESS` overrides `OpenTransport:BaseAddress`. A `Uri` passed in overrides both. A missing
value fails closed. Discovery names (`<session>.local`) belong to the proxy project; this repository consumes
the injected URI only.

Plain `ws` is for a loopback host only (OT-SES-031): an IPv4 address of `127.0.0.0/8` written as four decimal octets
without a leading zero, the IPv6 address `::1` or the IPv4-mapped form of such an address, or exactly the name
`localhost`, in any case. A remote
host needs `wss` (or `https` for WebTransport): the token travels in `AUTHENTICATE`, and a session
authenticates inside TLS. `WebSocketSessionConnector.ConnectAsync` applies the same rule as `Resolve`,
so a `Uri` handed straight to the connector is refused with `InvalidOperationException` before any
socket is opened; the message names the host class (a remote host), never the host or a credential.
Every other name fails closed, a trailing-dot `localhost.` included, and so do the deprecated
IPv4-compatible forms such as `[::127.0.0.1]`. The name `localhost` is never asked of a resolver: the
WebSocket client connects to it only at `127.0.0.1` or `::1`.

`SessionBaseAddress.Resolve(uri, configuredAddress, environment)` in `OpenTransport.Session` applies
that order for an application host and for a client factory. It takes the `Uri` the caller was given
and the `OpenTransport:BaseAddress` value the host read from its configuration. It reads
`OT_BASE_ADDRESS` on every call (no cache); the optional third argument replaces the environment
reader. It returns the injected address as a `Uri`, with no host, port or path added (a `Uri` collapses
`.` and `..` path segments); text is trimmed of surrounding white space first. A blank
`OT_BASE_ADDRESS` counts as not set and falls through to the configuration value; a non-blank one
that is invalid fails and does not fall through. When none is set it throws `InvalidOperationException`
naming all three sources. Each of these is refused, and the message names the source that supplied
it: a value that is not an absolute `https`, `wss` or `ws` URI, an IPv6 zone identifier (percent-encoded, raw or empty,
judged before OT-SES-031 for every scheme: OT-SES-032, RFC 3986 section 3.2.2 and RFC 9844), a `ws` URI whose host is
not a loopback address (the token travels in `AUTHENTICATE`, so plain `ws` never leaves the machine), port 0, a
wildcard host (`0.0.0.0`, `::`, `::ffff:0.0.0.0`), a host with no IDN form, and a query, a fragment or user info
(OT-SES-005). That is the union of
what the two connectors accept: `WebTransportSessionConnector` takes `https` only and
`WebSocketSessionConnector` takes `ws` and `wss`. The core library has no configuration dependency:
read the config key with your own host's configuration and pass the string.

```csharp
using OpenTransport.Session;
using OpenTransport.Session.WebTransport;
using OpenTransport.WebTransport;

// configuration is your host's IConfiguration; tokens is your AccessTokenProvider.
var address = SessionBaseAddress.Resolve(null, configuration["OpenTransport:BaseAddress"]);
await using var client = await WebTransportSessionConnector.ConnectAsync(
    address,
    new WebTransportClientOptions(),
    new SessionClientOptions(),
    tokens,
    [ProtocolTokens.MessagePack]
);
```

Generated hub clients carry no address. They take the `SessionClient` that a connector opened on the
injected `Uri`; the generated code names no host, port or scheme.

The Notes sample's client takes a `Uri`. `NotesLoop` connects with the URI the host reported after
binding `IPEndPoint(Loopback, 0)`, and `--serve` prints that same URI. A listener bound to a wildcard
address names no host, so the sample refuses to build a URI from it and asks for an injected address.
`--serve` lets in the origin `https://app.example`; a browser page of another exact origin is let in with
`--allow-origin <origin>` (`samples/Notes/README.md`).

OpenAPI `servers` come from `OpenTransportOpenApiServers` and are omitted when it is not set.

Two worktrees on one machine each bind port 0, so their ports differ. `Scripts/PackAll.cs` writes
`.artifacts/packages` under that checkout. The in-process proof is
`IsolationTests.TwoLoopbackHostsAndClientsRunWithoutConflict`. A two-checkout form, when you have
two worktrees of this repo:

```bash
git worktree add ../OpenTransport.NET.b HEAD
dotnet Scripts/PackAll.cs
```

Run that pack in each worktree. Default output is `.artifacts/packages` in that checkout. The
in-process test always runs; CI may skip the two-checkout form on a single-checkout runner.

### Credential validator

The library never parses a token ([OT-SES-224](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
`ICredentialValidator.ValidateAsync` returns `CredentialValidation.Accept(principal, expiry)` or
`Refused`. The expiry is the token's own, or null when the one-hour cap should apply. The validator
checks the signature, issuer, and audience. It must not stretch `exp`, must not log the token, and
must not echo it (OT-SES-221).

`PlaceholderCredentialValidator` accepts one test spelling (`ot-test1|...|signed`). It does not
check a signature. Replace it.

The library runs `ValidateAsync` on the thread pool, off the control loop, and bounds it by what is
left of the handshake budget, counted from the start of the session (`SessionOptions.HandshakeTimeout`,
10 s by default; the validation of a `REFRESH` by `refreshValidationDeadline`, below). If the budget
passes, or `ValidateAsync` throws (before or after it returns a task), the session closes
`internal-error` with the code name only and a late result is dropped. The library ends the wait
even when the validator ignores its cancellation token or blocks its calling thread, but it cannot
stop that work: a blocking validator still occupies one thread-pool thread until it returns, so
`ValidateAsync` should observe the token and must not block.

### REST calls end with their credential

Map REST with a `RestHost`. It carries the service's `RestHostOptions` and tracks every request that carried a token
([OT-SES-824](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). Keep the instance: it
is how you revoke.

```csharp
await using var rest = RestHost.Start(
    new RestHostOptions(validator),
    maximumCredentialLifetime: TimeSpan.FromHours(1),
    expiryGrace: TimeSpan.FromSeconds(5),
    terminalWriteDeadline: TimeSpan.FromSeconds(5),
    credentialValidationDeadline: TimeSpan.FromSeconds(10)
);
app.MapNotesRest(rest);

// Record the revocation in the validator's store first, so that new requests are refused.
await rest.RevokeBySubjectAsync(subject, issuer);
```

Per-operation limits and conventions live on `RestHostOptions` / `RestOperationOptions`. A host's
`OperationOptions` keys are validated against each batch that host is mapped with
(`MapOpenTransportRestOperations` / generated `Map{Service}Rest`), so a hand-built batch needs its own
`RestHost` (or options keyed only by that batch's operations) and a path that does not collide with
generated routes:

```csharp
await using var rest = RestHost.Start(
    new RestHostOptions(validator)
    {
        RequestTimeout = TimeSpan.FromSeconds(30),
        OperationOptions = new Dictionary<string, RestOperationOptions>(StringComparer.Ordinal)
        {
            [NotesRest.Op_GetNote] = new()
            {
                MessageLimit = 64 * 1024,
                RequestTimeout = Timeout.InfiniteTimeSpan,
                ConfigureEndpoint = builder => builder.WithMetadata(new RateLimitTag()),
            },
        },
        ConfigureEndpoint = (operation, builder) =>
        {
            // Host-wide conventions for every mapped REST operation route.
        },
    }
);
// Generated MapNotesRest already calls MapOpenTransportRestOperations (so mistyped
// OperationOptions keys fail at mapping time) and returns IEndpointConventionBuilder:
app.MapNotesRest(rest).WithMetadata(new ServiceTag());

// Hand-built REST routes use a separate RestHost and a non-colliding path:
await using var handBuilt = RestHost.Start(new RestHostOptions(validator));
app.MapOpenTransportRestOperations(
    [
        new RestOperation(
            "GET",
            "v1/hand-built/ping",
            new OperationDescriptor("v1/hand-built/ping", CallShape.Unary, [], null),
            (invocation, _) =>
            {
                invocation.CompleteUnary("{}"u8.ToArray());
                return ValueTask.CompletedTask;
            }
        ),
    ],
    handBuilt
);
```

`NotesRest.Op_*` constants and `NotesRest.OperationKeys` name every REST operation key (including hub operations as
`Op_{Hub}_{Op}`). Do not attach ASP.NET Core `RequireAuthorization` / `IAuthorizeData`, `AuthorizationPolicy`,
`IAuthorizationRequirementData`, or `RequireCors` / `ICorsMetadata` to OpenTransport endpoints: the CORS startup check
refuses those after all conventions run (including `MapGroup`). When an effective OpenTransport `RequestTimeout` is
configured for a route, do not attach `RequestTimeoutAttribute` / `RequestTimeoutPolicy` via `ConfigureEndpoint`
either—`DisableRequestTimeout` keeps OT-SES-401 in `RestEndpointRuntime`.

Host-wide `RestHostOptions.RequestTimeout` applies only to unary operations
([OT-SES-826](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). Server streams,
client streams, file downloads, and file uploads time out only when
`RestOperationOptions.RequestTimeout` is set for that operation (including
`Timeout.InfiniteTimeSpan`, which disables the timeout and still owns ASP.NET Core RequestTimeouts). A per-operation
value replaces the host-wide default on unary routes. A REST call that passes its request timeout answers
`503 unavailable` ([OT-SES-825](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)); a
`503 unavailable` PROBLEM written after that expiry gets `RestHost.TerminalWriteDeadline` to be taken (same second
window as OT-SES-824), not another `RequestTimeout`.

`MaximumCredentialLifetime` is 30 s to 24 h (default 1 h), `ExpiryGrace` 0 to 30 s (default 5 s) and
`TerminalWriteDeadline` above 0 to 30 s (default 5 s). `CredentialValidationDeadline`, above 0 to 30 s (default 10 s),
bounds `ICredentialValidator.ValidateAsync` for one request
([OT-SES-835](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)): past it, or when the
validator throws, the answer is 500 `internal-error`, the validator's token is cancelled and a later result is
discarded. The 500 is aborted when it is not taken within `TerminalWriteDeadline`. A revocation names a subject, so it
applies to a request once the validator has returned that subject: the answer is then 401 and the handler does not run.
A request whose validator gives no result gets the 500. A token already expired is refused, whatever tolerance the
validator has. When the expiry plus the grace passes, or the subject is revoked, the handler's `CancellationToken` is
cancelled and nothing it gives afterwards is used:

- with no status sent, the answer is 401 `unauthenticated`;
- a server stream that answered 200 ends with a `PROBLEM` 401 `unauthenticated`;
- a `MESSAGE` the transport has not taken, or anything not finished by `TerminalWriteDeadline`, aborts the response;
- a unary or client-stream response already being written may complete inside that deadline.

A handler that ignores the cancellation is abandoned at the deadline: the client is answered and the handler keeps
running. Its request lasts until it returns, so its scoped services stay usable; observe the token all the same.
`CountBySubject` and `RevokeBySubjectAsync` see this process only. A request without an `Authorization` header is
anonymous and is neither counted nor ended.

`DisposeAsync` ends the authenticated calls of the host the same way with 503 `unavailable`, and every request that
arrives afterwards gets that 503 once its credential has been judged. It completes when those calls are answered;
anonymous calls already running go on. Kestrel's shutdown waits for running requests, so dispose the host when the
application begins to stop.

The runtime completes every authenticated response itself, so middleware cannot append to one.

Kestrel does not say when a client has taken a response, so on Kestrel an ended call's response is aborted when the
deadline passes even after it was written. On HTTP/2 the reset can reach a client that already saw the stream end.
RFC 9113 section 5.1 lets it treat that as a connection error: `HttpClient` ignores it, a stricter client or a proxy
may close the connection with every request on it. On HTTP/1.1 the abort closes the connection, so authenticated server streams and the answer of an ended call send `Connection: close`. Other
servers, the test server among them, end a response only when its request returns, and are not aborted then.

### Anonymous sessions

A client with no token opens an anonymous session ([OT-SES-226](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)):
pass `null` as the `AccessTokenProvider` to `SessionClient`, `WebSocketSessionConnector.ConnectAsync`
or `WebTransportSessionConnector.ConnectAsync`, and `AUTHENTICATE` carries a null token. A provider that
returns `null` (`AccessTokenProvider` returns `ValueTask<string?>`) for `AUTHENTICATE` does the same: the server
decides whether to accept the session. Either way the client
schedules no refresh, and `RefreshAuthenticationAsync` throws `InvalidOperationException`. A client that
gets a token later opens a new session.

The server refuses a null token unless the host sets `SessionOptions.AllowAnonymous = true`. Without
it the client reads a `PROBLEM` 401 `unauthenticated` and the session closes `unauthenticated`, as
for a bad token. With it the session is ready with no principal (`SessionServer.Principal` is null),
and its lifetime is `MaximumCredentialLifetime`: `AUTHENTICATED.expiresIn` is exactly that value, and
the session's expiry is that long after the moment the server sends it. `MaximumCredentialLifetime` is at least 30 s and at most 24 hours (OT-SES-224), and any other value is refused before the server serves; a client of this library refuses an `expiresIn` above 24 hours. (The `expiresIn` of a token
is its remaining lifetime, OT-SES-221 and 224: for a token without an expiry it is the cap less the
time the server took between accepting the token and sending the frame, so it can be a little under
the cap.) The credential validator is never called for a null token, with or without the option. An
anonymous session opens only an operation the catalog marks
anonymous (`security.anonymous` on the operation, OT-CAT-120; the generated catalog builds its
descriptor with `anonymous: true`, `OperationDescriptor.IsAnonymous`): it runs with no principal
(`OperationCall.Principal` is null) and no role gate. Each `OPEN` of any other operation, and of the
client channel of a hub, which is never anonymous, is 401 `unauthenticated`, and the session stays
up. An authenticated session calls an anonymous operation like any other. A `REFRESH` on an
anonymous session closes it `protocol-violation`. It ends `auth-expired` at its expiry plus the
grace. Every limit of section 12 applies to an anonymous session and an anonymous operation as to
any other (OT-SES-226).

The cost of the option (OpenTransport.NET-archive#171): an anonymous session holds a place under the host's session cap
(`maxSessions`) for `MaximumCredentialLifetime` plus the grace, one hour by default, not for the
handshake budget. A peer with no credential that opens N sessions with `HELLO` and a null
`AUTHENTICATE` fills a cap of N for that hour. Set `AllowAnonymous` only for a host whose catalog marks
an operation anonymous: with none the option buys nothing. The spec asks a server to rate an anonymous
caller by something other than a principal (the session), and no limit keyed by principal may be skipped
because there is none (`session.md` section 14).

A provider that throws or returns an empty string for `AUTHENTICATE` fails the handshake: the client closes the session
`internal-error` and `HandshakeAsync` throws the exception (`InvalidOperationException` for empty) at once. Dispose the
client session afterwards: the dispose waits until the close has gone out, for at most 2 s on the WebSocket and 5 s on
WebTransport.

The client's handshake is bounded by `SessionClientOptions.HandshakeTimeout` (default 10 s, greater than zero and at
most 30 s, OT-SES-228), counted from session establishment on `SessionClientOptions.TimeProvider` (including opening
the WebTransport control stream; for a `SessionClient` constructed directly, from construction). The single budget covers
obtaining the token, writing `HELLO`/`AUTHENTICATE`, reading the server's `HELLO` and `AUTHENTICATED` or a refusing
`PROBLEM`, and waiting for the server's close after that `PROBLEM`. When the budget passes, the client closes
`handshake-timeout` without waiting for the close to be taken. Every handshake failure other than a provider failure
throws `HandshakeFailedException` (a refusing `PROBLEM` is on the exception; otherwise the close code is). Close
failures after a decided handshake failure (or a cancellation callback throwing while ending a failed handshake) are
recorded as `ExceptionDispatchInfo?` on the read-only `SessionClient.HandshakeCloseFault` property (first fault kept)
and are never raised or cleared by `DisposeAsync` (raising them would replace the handshake error in an
`await using`). Neither `HandshakeAsync` nor `DisposeAsync` waits for a cancellation callback of the application
(internal loops use a separate cancellation source), so a failure thrown by a slow callback can appear on the property
shortly after either returns. `DisposeAsync` still waits for the transport close of a failed handshake.

### Refresh callbacks

A subscriber of `AuthenticationRefreshed` or `AuthenticationRefreshFailed` that throws does not stop the client
(OpenTransport.NET-archive#88): the control loop keeps reading and the refresh it observed still completes. The exception is kept, and so is a failure of the token provider that comes while the client is stopping. Only
the first is kept until it is taken; a later one before then is not. The next `RefreshAuthenticationAsync` fails
with it at once and sends nothing; when no call takes it, `DisposeAsync` raises it. The automatic refresh does not
take it. It drops its own stop (a cancellation while the client is stopping), a refusal or a failed token provider (reported by
`AuthenticationRefreshFailed`) and the end of the session (reported by every later call); a failure of the transport ends
the session as a lost connection (OT-SES-264). `AuthenticationRefreshFailed` is raised after the refresh gate is let go,
so a handler may wait for another refresh.

A token provider that fails in an automatic refresh (no token, an exception, a timeout of the provider's own) is
not kept ([OT-SES-263](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)). The client
sends no `REFRESH` for that attempt and raises `AuthenticationRefreshFailed` once, with a problem built in the client:
503 `token-provider-failed`, `detail` null. Nothing of the provider's exception is in it, and it never goes on the wire.
It then tries again after 5 s, 10 s, 20 s and 40 s, and every 60 s from the fifth on; refusals of a `REFRESH` and
failures of the provider are counted together, and a refresh that succeeds starts the schedule again. A call of
`RefreshAuthenticationAsync` gets the provider's own exception and reports nothing. A provider that returns an empty
token is a provider that returned no token.

A client whose control stream is lost to a failure of its own transport, or whose `REFRESH` write fails, ends the session
as a lost connection ([OT-SES-264](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)):
the transport closes its side with no session close code, the session is reported closed `going-away`
(`SessionClient.CloseCode`), a refresh that waits for its answer fails with `SessionClosedException` and not with the
error of the write, and a call opened afterwards fails at once with the same report and opens no stream. An automatic
refresh raises `AuthenticationRefreshFailed` once for it, with a problem built in the client: 503 `connection-lost`,
`detail` null. `CloseAsync` and `DisposeAsync` do nothing after the first of them.

The two types of these problems, `https://opentransport.dev/problems/token-provider-failed` and
`https://opentransport.dev/problems/connection-lost`, are reserved
([OT-SES-412](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)): a server never sends
either, and the comparison is byte for byte on `type`, whatever the status, the title and the other members (a fragment,
a trailing path or another case is another type and is an ordinary problem). A client that reads a `PROBLEM` of a
reserved type refuses it as one with a status outside the table: `Problem.HasAllowedStatus` is false for it. An answer
to a `REFRESH` closes the session `protocol-violation`, a `RefreshAuthenticationAsync` that waits for it fails with
`SessionClosedException`, and an automatic refresh raises `AuthenticationRefreshFailed` once with a `null` problem (the
event's argument is `Problem?`: the closed session, `SessionClient.CloseCode`, is the report) and keeps no retry
schedule. On an operation stream the generated client resets the stream `frame-error` and fails the call. A handler that raises a
problem of a reserved type gets 500 `internal-error` on the wire, even when its operation lists 503.

A refresh that is pending when the session ends fails with `SessionClosedException`, whose `CloseCode` is the
session's close code (OpenTransport.NET-archive#176). A refresh of another subject can end that way instead of with the `PROBLEM` 403
`subject-changed`, when the close reaches the client first; the close code is `subject-changed` either way.

### Logging

Do not log bearer tokens, refresh tokens, or the placeholder spelling. Log the session close code
name when a session ends. A throwing `OnCredentialRefreshed` must not put the exception text on
the wire (OT-SES-260).

### Diagnostics: the session signal

A server session is observable with `System.Diagnostics` alone: the library has no logging dependency and writes no log
line. One `ActivitySource` and one `Meter` carry the same name, `OpenTransport.Session`
(`SessionTelemetry.Name`); subscribe with `AddSource("OpenTransport.Session")` and `AddMeter("OpenTransport.Session")`
(OpenTelemetry) or an `ActivityListener` and a `MeterListener`.

| Signal | Name | Kind | Unit |
| --- | --- | --- | --- |
| activity | `opentransport.session` | `Server`, a new trace (no parent) | |
| counter | `opentransport.session.established` | `Counter<long>`, one per session established | `{session}` |

The activity starts when the session is established (the host accepted the upgrade or the CONNECT and started the
session) and stops when its transport closes. It is not the current activity of the code that accepted the session. The
counter and the activity carry the same two tags:

| Tag key | Values |
| --- | --- |
| `transport` | `webtransport` or `websocket` |
| `http.version` | the HTTP version of the request that carried the session, as a plain string: `3` for WebTransport (HTTP/3); for WebSocket, as the host reports it: `1.1` or `2` (`1.0` for HTTP/1.0; any other protocol string is `other`, so the tag has a bounded set of values) |

The tags hold no address, path, token, subject or other identifier. Nothing in the signal needs reflection, so it is
Native AOT compatible.

## Reconnecting is the host's

No NET client reconnects by itself: a `SessionClient` whose session ended stays ended, and the application opens a new
session ([OT-SES-960](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md): "Nothing resumes"). The
backoff of that rule binds "a client that reconnects by itself", so no code of this library is bound by it; a host that
writes its own reconnect loop follows this table:

- the first attempt after a session that lasted 60 s or more is at once, and that session resets the count;
- after any other attempt the waits are 5 s, 10 s, 20 s, 40 s, then 60 s for every further one, counted from the end of
  the session or from the failure of the attempt;
- an attempt that never opens a session (a refused `CONNECT` or upgrade, a 503 or a 429, a failure of the transport) counts as
  one attempt;
- a session lasts from the moment the client read `AUTHENTICATED` until its end;
- a connection the application asks for resets the count.

A server that ends every session at once, answers every connect with 503 or sends a lifetime of one microsecond then costs
the host one attempt and one token request in 5 s at most. The automatic refresh of a session has its own floor and backoff
(OT-SES-265, OT-SES-258): no automatic `REFRESH` sooner than 10 s after `AUTHENTICATED` or after the previous `REFRESH` was sent
when it was answered with `REFRESHED`, and 5, 10, 20, 40 and 60 s after a refusal or a failure.

## Migration from a SignalR-style hub

The spec's appendix A is the parity table. It adds no rule. A practical cut:

1. One session per mount replaces the hub connection. Nothing resumes ([OT-SES-960](https://github.com/Objective-Holdings-Inc/OpenTransport/blob/main/spec/session.md)).
2. The access-token provider is the callback on `WebTransportSessionConnector.ConnectAsync`.
   `EnableAutoRefresh` defaults true. There is no second refresh route and no token in a header or
   a query.
3. The same-user check and `OnAuthenticationRefresh` become check 3 and the `IRefreshPolicy` hook
   (OT-SES-252). A different subject closes the session.
4. `OnAuthenticationRefreshed` becomes `OnCredentialRefreshed`. It must not throw (OT-SES-260).
5. A hub method that returns one value is a unary. A stream of record snapshots is a record hub
   (OT-SES-700). A server push to the caller is the client channel, not a method the client invoked.
6. Groups stay on the server. No frame names a group or a user (OT-SES-601).

## Getting the libraries

The packages exist on nuget.org only after the first release of the train in
[release.md](release.md); until then nothing is published and a consumer builds them locally as
below. After a release a consumer pins one exact version, the same for every `OpenTransport.*`,
`OpenEndpoints.*` and `OpenSerializers.*` package.

`VERSION` in this repo and in OpenTransport.Quic is `0.1.0`. That number is not published.
`Scripts/PackAll.cs` overrides it for a local folder only:

```text
0.0.0-local.<12 hex chars of this repo's HEAD>
```

The same string is applied to every package in the set, so the dependency versions match. The
script refuses a dirty tree, refuses an OpenTransport.Quic checkout whose `HEAD` is not
`build/quic-pin.txt`, and refuses a dirty OpenTransport spec checkout. It writes
`.artifacts/packages` (gitignored) and does not push. Pass `--spec` or set `OPENTRANSPORT_SPEC`
when the spec checkout is not the sibling `OpenTransport` folder.

| Package | Role |
| --- | --- |
| `OpenTransport.Validation` | catalog, OpenAPI 3.2 and merged-document validator (spec repo) |
| `OpenTransport.Validation.Testing` | `SpecAssert` and the `OpenTransportValidateSpec` MSBuild target (spec repo) |
| `OpenTransport.Serialization` | strict MessagePack and JSON readers and writers |
| `OpenTransport.Serialization.Generator` | analyzer package: incremental codecs and the catalog writer |
| `OpenTransport.ClientGenerator` | `opentransport-gen` tool |
| `OpenTransport.Session` | session protocol 1, no QUIC |
| `OpenTransport.Session.WebTransport` | `WebTransportSessionHost` and `WebTransportSessionConnector` |
| `OpenTransport.WebTransport` | WebTransport over HTTP/3 (OpenTransport.Quic) |
| `OpenTransport.Quic` | QUIC binding |
| `OpenTransport.Quic.Native` | `opentransport-msquic.dll` for `win-x64` and `win-arm64`; a release also carries `libmsquic.dylib` for `osx-arm64` |

`OpenTransport.Serialization.Generator.Core` is not a package. It is compiled into the generator.

Linux ships no native asset. The loader tries `libmsquic.so.2` and then `libmsquic.so`
(`MsQuicApi.TryLoadMsQuic` in OpenTransport.Quic). Windows and macOS load the file
`OpenTransport.Quic.Native` packs. This machine staged the pinned Windows libraries with
`dotnet Scripts/FetchNative.cs` and did not stage `osx-arm64`. This repo has run on Linux x64 and on
macOS arm64, where the test suites used msquic 2.6.5 built from source, not the packed
`osx-arm64` file. `win-x64` and `win-arm64` are untested here.

msquic before 2.6.5, or before 2.5.14 on the 2.5 line, has pre-authentication vulnerabilities
(CVE-2026-135352, CVE-2026-139922). The package carries 2.6.5. On Linux keeping the system
`libmsquic` current is the host's job; the library does not check its version for this. A Windows
deployment that leaves out `opentransport-msquic.dll` falls back to the `msquic.dll` of the .NET
shared framework. Details: OpenTransport.Quic `README.md`, "Security minimum for msquic".

### Always-Retry in the QUIC layer

From the pinned OpenTransport.Quic commit on, the QUIC layer answers the first Initial packet of
every connection with a Retry packet. The AppContext switch `OpenTransport.Quic.AlwaysRetry` is
**on by default**. A client connects one round trip later, and an off-path peer that spoofs its
source address never gets a place in the listener's backlog.

- **What it does not stop.** A peer on the path of a victim can replay a Retry token it saw (msquic
  tokens have no replay protection). A peer that owns its addresses is held like any other, by
  `MaxHandshakesPerAddress` and the handshake timeout: 32 such hosts at the default of 16 can still
  fill the 512 places of the backlog, and for IPv6 a host is a /64, so one subscriber with a /56 is
  256 hosts. Retry is not a rate limit: each Retry costs a stateless operation, msquic allows about
  1000 a second for each binding, and a spoofed flood at that rate drops the new connections of real
  clients. The replay and the 1000 a second come from msquic's main sources and are not checked
  against the pinned msquic 2.6.5.
- **It is process-wide.** The switch sets a parameter of the msquic module of the process, once,
  when the library first opens msquic. It applies to every listener of the library (QUIC and
  WebTransport) and to every other user of the same module: on Linux a Kestrel HTTP/3 listener in
  the same process loads the same `libmsquic.so.2` and sends a Retry too. On Windows this library
  loads `opentransport-msquic.dll` and `System.Net.Quic` loads `msquic.dll`, so the module is shared
  only when the packaged file is missing and this library fell back to the framework's copy
  (unverified there). One process cannot have a listener of this library with Retry and another
  without. Outgoing connections are not affected.
- **The opt-out** is the same switch set to `false` under `configProperties` of the host's
  `runtimeconfig.json`. It is meant for a deployment where the echo of a Retry can reach another
  instance than the first Initial packet (several instances behind a balancer), where clients
  ignore a Retry (such a client cannot connect), or where about a thousand connection attempts can
  arrive within a second (a reconnect storm): 250 clients at once connected and 1000 at once did
  not (the cause is inferred, not measured; OpenTransport.Quic#25). Opting out gives the protection
  up: with the switch off and the cap at 0, one host that answers the Retry and then stays silent
  can fill the 512 places and lock every other client out.
- **The per-address cap needs Retry.** `WebTransportListenerOptions.MaxHandshakesPerAddress`
  defaults to 16 (0 is no limit). A listener with a limit above 0 refuses to start (it throws an
  `InvalidOperationException`) when the switch is `false` or another user of the msquic module wrote
  the Retry limit again. A host that opts out therefore sets the cap to 0. Set it to 0 with Retry
  on only where many unrelated clients share one source address by design: behind a proxy or
  balancer that rewrites it, behind NAT64 or another stateless translator, or behind a carrier-grade
  NAT with few public addresses that serves mostly its subscribers. At 0 one host that owns its
  address can still fill the 512 places, and `MaxConnections` and the other levers are what is left.
  Left at 16, one malicious client behind a shared address can get every other client behind it
  refused.
- **Browsers.** How Chrome, Safari and Firefox behave with the Retry on this surface was not
  captured.
- **Details:** OpenTransport.Quic `docs/design/webtransport-lift.md`, section 4.4 ("Always Retry"
  and "The cap and address validation").

### The WebTransport listener behind a reverse proxy

The listener sees every client at the proxy's address, so the per-address limits of OpenTransport.Quic count all clients
together. At the default (`WebTransportListenerOptions.MaxHandshakesPerAddress = 16`) the 17th concurrent handshake is
refused with a TLS alert and the proxy reports a failed upstream. For a hub that receives nothing but the proxy's traffic
(bound to an internal address or firewalled), set `MaxHandshakesPerAddress` above the number of handshakes the proxy has
in progress at once (for example 128), or to 0, and leave `MaxConnectionsPerAddress` at its default of 0. The limit applies
to every address the listener sees, not to the proxy alone: serve direct clients on another listener with the defaults.
The clients behind the proxy share the handshake places, so one misbehaving client can hold them until `HandshakeTimeout`
(10 s by default); per-client limits belong in the proxy. `MaxConnections`, `HandshakeTimeout` and the 512 places of the
QUIC accept backlog still bound the listener whatever these values are. A proxy that spreads one client's packets over
several instances or source ports needs the Retry opt-out (the AppContext switch `OpenTransport.Quic.AlwaysRetry` set to
`false`) and the limit at 0, and then the network must keep everything but the proxy away from the listener. Details and
numbers: OpenTransport.Quic `docs/design/webtransport-lift.md` section 4.4, "Behind a reverse proxy".

### Which feed

| | What the adopter does | Consequence |
| --- | --- | --- |
| 1. Sibling checkout | Leave the `ProjectReference` from `build/QuicReference.props`. Set `OPENTRANSPORT_QUIC` when the checkout is not a parent of the project. | Works for this repo's own build. A solution whose worktrees and CI agents do not share that parent cannot use the search. |
| 2. Local folder | Run `dotnet Scripts/PackAll.cs` on the pinned commits. Point `nuget.config` at `.artifacts/packages` and at nuget.org, with `<clear />` first and a `packageSourceMapping` of `OpenTransport.*` to the folder only. | No registry token. The folder is the bytes of those commits. Rebuild it when the pin or this repo's `HEAD` changes. |
| 3. Private feed | The owner publishes. Not done by this change. | One feed for every build agent. Needs the owner's registry and an explicit publish decision. |

Use option 2 for the first adoption. Option 1 fails as soon as the solution root is not a parent
of the Quic checkout. Option 3 needs a publish this repository is not allowed to perform. The
local folder is the same set a private feed would serve, and the consumer's `nuget.config` lists
only that folder and nuget.org.

### Private feed, when the owner decides

This page does not publish. The owner has to provide all of the following:

- An explicit decision to publish. Packing a local folder is not that decision.
- The feed URL. For GitHub Packages of this org that is `https://nuget.pkg.github.com/Objective-Holdings-Inc/index.json`.
- A write token for the push, stored as a secret the owner controls. It does not go in this repo.
- A read token or a credential the adopter's restore can use.
- The version number. Use the committed `VERSION` (or a newer number the owner commits). Do not push `0.0.0-local.*`.

Once that exists, the owner packs the same projects `Scripts/PackAll.cs` packs, with
`-p:Version=` set to that number, then:

```bash
dotnet nuget push "*.nupkg" --source https://nuget.pkg.github.com/Objective-Holdings-Inc/index.json --api-key "$TOKEN"
```

Consumers add that source. They still add nuget.org for packages this set does not contain.

### What a packed dependency looks like

`dotnet pack` of `OpenTransport.Session.WebTransport` turns the sibling `ProjectReference` into a
package dependency. The recorded run is the `pack-evidence` block below, from
`.artifacts/pack-evidence.txt` after `dotnet Scripts/PackAll.cs` on a clean tree. The consumer
project lives in `.artifacts/consumer` (gitignored). Its `nuget.config` clears every other source,
then adds the folder the run packed into (`--output` when given) and nuget.org, with a
`packageSourceMapping` that restores every `OpenTransport.*` package from that folder only. It installs the
packed `opentransport-gen` as a local tool and generates the hub types from
`samples/Notes/catalog.json`. It compiles `samples/Notes` and those types against the packages
and runs the plain loop: handshake, unary, record create and edit, and one explicit refresh. It
does not push. The in-repo test covers the push. `Scripts/packall-selftest.sh` runs the script
with `--output` outside the repository and with the default folder, and checks that the consumer
passed both times.

Recorded from `dotnet Scripts/PackAll.cs` at `d1168bd` (OpenTransport.Quic
`043bb2ca7b15f53a8d14e527a5d7eaf7c57992f8`), the commit of #109 that moved the pin. That commit was
squashed into the one that carries this page and differs from it only in this page, so the packages
are the same. A later docs commit does not change them. Re-running the script on a newer `HEAD`
writes a new `0.0.0-local.<sha>`. The consumer sets no `OpenTransport.Quic.AlwaysRetry` switch, so
its WebTransport connection in that run used the default, Retry on.

```text
version=0.0.0-local.d1168bd57ade
OpenTransport.Session.WebTransport -> OpenTransport.WebTransport 0.0.0-local.d1168bd57ade
OpenTransport.Session.WebTransport -> OpenTransport.Session 0.0.0-local.d1168bd57ade
OpenTransport.Quic -> OpenTransport.Quic.Native 0.0.0-local.d1168bd57ade
native win-x64=True win-arm64=True osx=False linux=False
smoke_exit=0
notes: unary 5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50, opened draft, edited revised
notes: a 300 s token schedules auto-refresh in 150 s (OT-SES-258). This process does not wait; it sends one REFRESH now.
notes: refreshed, 300 s left, subject notes-user
```
