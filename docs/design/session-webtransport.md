# Session WebTransport binding

`src/OpenTransport.Session.WebTransport` hosts `SessionServer` on sessions accepted from a
`WebTransportListener`, and connects a `SessionClient` with `WebTransportSession.ConnectAsync`.
The core `OpenTransport.Session` project has no dependency on QUIC or WebTransport. The binding
is a separate project.

## Pre-publication wiring

Nothing in either repository is published. `Scripts/PackAll.cs` writes a local folder of packages
for an adopter that cannot keep a sibling checkout (`docs/adoption.md`). That script does not
push. Publishing to a feed is a later decision of the owner.

Until a consumer restores a package from a feed, the binding compiles against a sibling checkout
of OpenTransport.Quic through a `ProjectReference`. `build/QuicReference.props` is imported only
by the binding project, `tests/OpenTransport.Session.WebTransport.Tests`, and
`tests/AotSmoke.SessionWebTransport`.

The checkout is `OPENTRANSPORT_QUIC` (an environment variable or `-p:OPENTRANSPORT_QUIC`). When
that is empty, the props searches for a folder named `OpenTransport.Quic` in the project
directory and then in eight parents. A checkout is the folder that contains
`OpenTransport.Quic.slnx` and `src/OpenTransport.WebTransport/OpenTransport.WebTransport.csproj`.
An explicit path that is not a checkout does not fall through to the search. A missing checkout
fails the build and names `OPENTRANSPORT_QUIC` and every path tried. The same props records the
located path as assembly metadata `OpenTransportQuicRoot` so a test can see the path that
MSBuild resolved, including a path passed only with `-p`.

What replaces the sibling reference for an adopter: a `PackageReference` to the packed
`OpenTransport.WebTransport` package (`docs/adoption.md`). The locator and the pin stay for this
repo's own build.

## Pin

`build/quic-pin.txt` is the one record of the minimum OpenTransport.Quic commit the binding is
built and tested against. The current pin is `d6ec2c8c01e16381472fce143e9a3d814097e1d5`. The
binding tests run `git merge-base --is-ancestor` of that commit against `HEAD` of the located
checkout. A checkout behind the pin fails the test. A missing checkout fails the build, and the
test does not skip.

## Session cap

`WebTransportSessionHost.ListenAsync` and `Start` take `maxSessions`, the session cap of OT-SES-005,
as the WebSocket host does (OpenTransport.NET-archive#163, PR OpenTransport.NET-archive#162): a required argument of at least 1, with no default.
After the CONNECT checks and before `AcceptAsync` builds a session, the host takes a place with a
compare-and-swap; a CONNECT over the cap, like one that finds the accept queue full, is answered
503 and builds no session. The place is released once: when the session's transport closed, when
it is disposed, or when the accept or the start fails. The accept path needs no other shape than
the WebSocket's: the WebTransport CONNECT is answered by the listener before any session exists,
so the 503 comes from `RejectAsync` where the WebSocket writes the status on the HTTP response.

## Session behavior on this transport

The session clock (`SessionOptions.TimeProvider` and `SessionClientOptions.TimeProvider`) is not
the transport clock. WebTransport deadlines and the certificate-hash validity check use the
transport options, which stay on `TimeProvider.System` in the loopback tests.

Liveness is the QUIC layer's (OT-SES-021). `WebTransportSessionHost.ListenAsync` validates
`SessionOptions` and copies `IdleTimeout` (default 30 seconds, floor 30 seconds, ceiling one
hour) and `KeepAliveInterval` (default 10 seconds, minimum 1 second, maximum 10 seconds) onto
the listener before the socket is bound. `WebTransportSessionConnector.ConnectAsync` does the
same for the client before it connects. A value outside those bounds throws
`ArgumentOutOfRangeException` and nothing is bound. Zero is not a session value: the QUIC
library treats zero as its own default and `InfiniteTimeSpan` as never, and this binding does
not pass either through. The QUIC stack sends the PING. There is no session ping frame, and
that traffic is not a `REFRESH` and not activity for any session deadline. A connection that
ends with no session close code is reported as `going-away` (OT-SES-242). The binding does
not invent a close code for it. WebSocket keep-alive (OT-SES-940) is
`docs/design/session-websocket.md`.

The control stream is the first bidirectional stream the client opens. On the server the first
read waits for that stream, so a handshake deadline armed before the read still covers a client
that never opens it. Further client bidirectional streams are operation streams. A unidirectional
stream or a server-opened stream is refused (OT-SES-020). Datagrams are refused the same way.
The credential travels only in the `AUTHENTICATE` frame.

`IDuplexSession.ObservePeerClose` records a close the peer already performed. The binding calls
it, then completes the control read, so `CloseCode` is set before that read returns empty
(issue 36, OT-SES-240, OT-SES-242). A control-stream FIN alone is not a close (OT-SES-201). The
binding maps a WebTransport close whose code is 0 through 9 and whose reason is that code's name
back to the same code. Code 0 with an empty reason, and an abrupt end, are `going-away`. Any
other code or reason is `protocol-violation`.

A token the client did not offer is refused by the QUIC library as an HTTP/3 error before
`ConnectAsync` returns, so the binding cannot send `CLOSE` `protocol-violation` for that case.
An answer that names no protocol still reaches the binding, which closes `protocol-violation`.

If the peer aborts the initial HTTP/3 `CONNECT` stream with `H3_SETTINGS_ERROR` (`265` / `0x109`)
before the WebTransport session is established, `WebTransportSessionConnector.ConnectAsync` closes
the failed connection and retries up to 2 times (at most 3 connections total, with 25 ms and 75 ms
backoff on `WebTransportClientOptions.TimeProvider`). Because each retry opens a fresh QUIC
connection, `RemoteCertificateValidationCallback` may be invoked up to 3 times and the `CONNECT`
request is resent with the caller's custom headers. Other errors, caller cancellations, and any
failure after `CONNECT` succeeds are not retried.

## Flow control

One session budget counts bytes buffered for receive and still queued to send. The cap is
`SessionOptions.SessionBufferBytes`, 16 MiB by default (section 12, OT-SES-930, OT-SES-950). A read holds its next chunk before pulling it from QUIC, and
a write holds the frame before handing it to QUIC. Past the cap the session closes
`overloaded` and those bytes stay in QUIC. A claimed length above that frame's section 12
limit is refused before the payload is read (OT-SES-101). QUIC stream and connection credit
still apply underneath (OT-SES-351): a peer that stops reading must not stall the control
loop, and a re-judge waits on `SessionOptions.RejudgeDeadline` and then resets the stream.
A reset aborts both directions with the reset code (OT-SES-500). It does not finish the send
gracefully. Disposal after that abort waits at most `SessionOptions.StreamResetDisposeTimeout`
(default 5 s). The specification does not set that dispose bound.
A started frame on the control stream closes the session `protocol-violation` (OT-SES-201,
OT-SES-202) and does not reset that stream alone. An operation stream still resets `timeout`
(OT-SES-510).
There is no unbounded write queue in front of QUIC.

The accept channel of incoming operation streams holds 100 streams (`OperationStreams` + 2) and
its writer waits when it is full (OpenTransport.NET-archive#109). That wait is not the stall OT-SES-930 forbids: that rule
is the WebSocket's, where one receive loop reads every stream and the control stream, so the
WebSocket closes `overloaded` on a full queue. Here the waiting loop only accepts streams. The
control stream is read on its own, and a stream the loop has not accepted waits under QUIC stream
credit (`MAX_STREAMS`, OT-SES-351), the backpressure the transport provides. The in-memory
transport waits the same way, in the opener's `OpenStreamAsync`.

## A peer reset stops the call

A client `cancel` stops the handler at once (OT-SES-501), even when the handler neither reads nor
writes the stream. The stream watches both sides of the QUIC stream once the session subscribes to
it: `RESET_STREAM` aborts the reading side at once, also with data still unread, and
`STOP_SENDING` aborts the writing side, the one signal of a client that already sent its FIN. A
read or a write that fails on the abort raises it too, before it returns, so the call is cancelled
before the handler sees the failure and the failure is not taken for a handler fault (OT-SES-410).
The first of these paths raises the reset once. A FIN is not a reset: it completes the reading
side only after the data is read and without an error. A local abort, a dispose and a session that
ended are not a reset either. A code the table does not hold, including an abort whose HTTP/3
code has no WebTransport code, is `internal-error` (OT-SES-500).

The reset subscriber runs on a thread-pool continuation of the side's watch (run synchronously
on the thread that completed the side), or inline on the caller's thread when a read or a write
fails on the abort (OpenTransport.NET-archive#178). On the WebSocket binding it runs on the receive loop. Either way it
must not throw and must not block.

`WT_MAX_DATA` and `WT_MAX_STREAMS` capsules (open points Q2 through Q20) are not implemented in
the QUIC library. Drafts 15 and 17 stay opt-in there for that reason. This binding does not
pretend those capsules exist.

## Native library

On Linux the loader asks for `libmsquic.so.2` and then `libmsquic.so`. The project reference
copies nothing on Linux; a loopback connect that completes is the check that the library was
found. On Windows and macOS the native project copies `opentransport-msquic.dll` or
`libmsquic.dylib` beside project-reference consumers, and that copy rides the existing reference chain.

## Record hubs and client channels

`ListenAsync` and `Start` take the record hubs for that mount. The session drives a record `Open`
when one is registered, and a client channel on the hub's `client` operation. The binding adds no second queue:
a record outbox keeps one pending snapshot, and a client channel keeps at most 1,024 calls or
4 MiB of `PUSH` payload. Anonymous sessions (OT-SES-226) are `SessionOptions.AllowAnonymous` and, on the
connector, an `AccessTokenProvider` that is null or returns `null` for `AUTHENTICATE`. WebSocket fallback is
`docs/design/session-websocket.md`.

## Out of this slice

Publishing a package to a feed. A local folder from
`Scripts/PackAll.cs` is not a publish (`docs/adoption.md`). WebSocket fallback is
`src/OpenTransport.Session.WebSocket`.
