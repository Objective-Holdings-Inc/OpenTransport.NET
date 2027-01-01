# Session WebSocket binding

`src/OpenTransport.Session.WebSocket` hosts `SessionServer` on a WebSocket accepted from an
ASP.NET Core endpoint, and connects a `SessionClient` over a WebSocket created from the
upgraded stream (so a silence close can be a frame with no status). The core
`OpenTransport.Session` project has no dependency on ASP.NET Core. This project may take a
`FrameworkReference` to `Microsoft.AspNetCore.App`. That is the only session project that may.

## Endpoint

`MapOpenTransportWebSocket` maps `/{mount}-ws`. The adopter's pipeline must already call
`UseWebSockets`. `MapOpenTransportDocument` and `MapOpenTransportDocumentFile` serve a
build-time catalog or OpenAPI JSON file at a path: the bytes are loaded once, hashed with
SHA-256, and sent with a strong ETag and `Cache-Control: no-cache`. A matching
`If-None-Match` is 304. The CONNECT checks of OT-SES-001, 005, 010, 012 and 013 run through
`SessionConnect` before the upgrade: path (ordinal), no query, no fragment, no
`Authorization` header, an offered protocol token, and Origin when the client sent one.
Credentials travel only in the `AUTHENTICATE` frame (OT-SES-013). They are never read from
the URL, the query, or a header.

The route therefore must not sit behind an authentication or authorization requirement: the upgrade
carries no credential, and a fallback policy or an authenticating middleware refuses it 401 before
`AUTHENTICATE` can run. The mapping returns the host, not a convention builder; map it on an
`AllowAnonymous` route group. Wiring, Origin and reverse-proxy notes: `docs/adoption.md`, "The
WebSocket route and authorization". That route group is HTTP only: an anonymous session (OT-SES-226)
still needs `SessionOptions.AllowAnonymous`, and on the connector an `AccessTokenProvider` that is null or
returns `null` for `AUTHENTICATE` (`docs/adoption.md`, "Anonymous sessions").

A refusal is the HTTP status `SessionConnect` named (400, 403, 404, 503) and no upgrade.
`TakingSessions = false` is 503.

## Session cap

`MapOpenTransportWebSocket` takes `maxSessions`, the session cap of OT-SES-005: how many upgraded
sessions the host keeps alive at once. It has no default, and a value below 1 throws before the route is
mapped. After the CONNECT checks pass and before the upgrade, the host takes a place with one
compare-and-swap on a counter, so two upgrades cannot both see the last free place. An upgrade over the
cap is answered 503 with no body; no WebSocket, `SessionServer` or accept-channel entry is built for it.

A place lasts until the session's transport has ended (OT-SES-005), or until the upgrade request ends when no session
exists. The server ends the connection itself (RFC 6455 section 7.1.1) by aborting the request. It does so at once when
the peer answers the server's close. Aborting drops bytes that have not left the server, so where the peer has not
answered a close frame of the server, its own close answered by the server included, the abort waits until the peer ends
the connection, at most 2 s after the frame. An application that disposes the session ends the request once the dispose has
finished, which lets the frame out; while the dispose runs, the connection is open and the 2 s still applies. A dispose
that aborts with no close frame written (for example a frame stuck on the wire) ends the connection, and frees the place,
at once. The place is free once the connection has ended, and is freed exactly once on every path. The request
lasts as long as the session object. A session the application took from `AcceptAsync` and has not disposed holds no
place once its connection has ended, but its request and its objects stay until the application disposes it, so the cap
bounds the live connections and not the undisposed sessions. A session whose transport closes before the application took it (a client that never sends
`HELLO` and is closed `handshake-timeout`, a dropped connection) stops waiting for room in the accept channel, is
disposed by the host and is never yielded.

For HTTP/1.1 upgrades, Kestrel counts one upgraded connection per request, until the
request ends. Set `KestrelServerOptions.Limits.MaxConcurrentUpgradedConnections` (default: no limit)
to at least `maxSessions`. If Kestrel's limit is lower, an HTTP/1.1 upgrade the host has a place for
throws inside `IHttpUpgradeFeature.UpgradeAsync` after the place was taken: the client gets 500, not
the 503 of OT-SES-005, and the place is freed when that request ends
(`SessionCapTests.OtSes005_AKestrelUpgradeLimitBelowTheCapFailsTheUpgradeAndFreesThePlace`).
HTTP/2 RFC 8441 Extended CONNECT streams (`IHttpExtendedConnectFeature`) are not counted against
`MaxConcurrentUpgradedConnections`, so the host's `maxSessions` cap remains the binding limit for both
HTTP/1.1 and HTTP/2.

## Multiplex

One WebSocket carries every session stream (spec/session.md section 11). A message is a
shortest QUIC varint stream id and exactly one frame (`WebsocketMessage`, OT-SES-900). Stream
0 is control. The client opens operation streams with sequential ids 1, 2, … via `OPEN`. A
gap, a new id whose first frame is not `OPEN`, extra bytes after the frame, a non-shortest
varint, or a text message closes `protocol-violation`. A client `MESSAGE` over the operation's
limit and an `OPEN` over 16 KiB are the exception: the frame boundaries are intact, so the server
hands the header to the stream and refuses it there (`PROBLEM` 413 and `RESET` `too-large`, or
`RESET` `too-large`), as OT-SES-340 says, and the session goes on. Any other frame over its limit
still closes. There is no FIN; a direction ends with
a terminal frame. `RESET` (type 20) is WebSocket-only (OT-SES-920). Ids are not reused
(OT-SES-910).

The receive loop always reads the socket. Each stream has an inbound queue with no count of its
own, one node per frame: a frame is queued without waiting, so one unread stream does not stall control, and
what the queue holds is bounded by the per-stream byte cap and by the session budget, in which every frame
held, received or to send, counts its payload plus 64 bytes (OT-SES-930). Past the per-stream cap,
that stream resets `overloaded`. The frames a call has not read are released with their charge when the peer
abandons the stream with a `RESET` after the call began to read, when the call resets or stops the stream, when
the server's call ends (whatever ended it), and when the session ends; after the peer's terminal frame, and before any
read, a `RESET` leaves them readable and charged until one of those. A frame the peer sends for a call that is over is
discarded, except one after its terminal frame, which closes the session `protocol-violation` (OT-SES-910). A client call reads to the peer's terminal frame, or resets its stream, and the frames it leaves are charged
until it does. The session budget is the
same `SessionByteBudget` the WebTransport binding uses (`SessionOptions.SessionBufferBytes`, 16 MiB by default, OT-SES-930, OT-SES-950). Past it the
session closes `overloaded`.

The client assigns a stream id at the first write, under the write lock, so concurrent
`OpenCallAsync` calls get ids in `OPEN` order (OT-SES-901).

A peer `RESET` reaches the session's reset subscriber on the receive loop, before the answer is
written (OpenTransport.NET-archive#178): the subscriber must not throw and must not block, or it stalls every stream.

A frame on the transport is never cut for another stream or for a close. The answer to a peer `RESET` and an
`overloaded` reset of a stream past its cap wait for the write lock behind queued writers, up to 30 seconds total wait
on the session clock (not per queued frame); past that wait the transport is aborted and the session closes
`overloaded` (OpenTransport.NET-archive#142), unless the session is closing already, in which case its close frame goes out
and the `RESET` is owed to nobody (OT-SES-241). A `RESET` that a call asked for goes out after the frame on the wire
whatever the call's token does (OT-SES-920): once the stream is claimed for it, the token ends the call's wait (the call's
cancel, the terminal write deadline of OT-SES-944) and not the `RESET`. Every frame on the wire has the bound of OT-SES-943: if the transport has not taken
the whole frame 30 seconds (the session clock) after its write started, the transport is aborted with no close frame and
the session is reported `overloaded`; a stream cancel changes nothing of it. A transport write that does not finish may
have put part of a frame on the wire: the wire aborts the transport at once, and no byte, not even a close frame, follows
a cut frame; the peer sees the connection end (OpenTransport.NET-archive#151).

A close (OT-SES-942), the one a side decides or the one that answers a received close, sends its close frame after the
frame it is writing and after no other: a frame that has not started is abandoned (OT-SES-241), the frame on the wire is
finished, and if the close frame has not gone 2 seconds on the session clock after the side received or decided the close,
the connection ends without one. The code the side has stands. Disposing the session object, which is no protocol close,
ends the connection at once when a frame is on the wire.

A handler that returns after it wrote its own terminal frame, with the client's direction still open, stops that direction with
a `RESET` `cancel` (OT-SES-332): nothing reads it any more. The `RESET` holds the id with the ids that wait for an answer
(OT-SES-923), the stream is no longer routed, and a client that never ends its direction costs the session one number
and no stream object.

## Keep-alive

OT-SES-940. `SessionOptions.WebSocketPingInterval` defaults to 15 seconds, minimum 1 second,
maximum 15 seconds. A value outside that range throws before the route is mapped. The ping
is an RFC 6455 control frame, not a session frame. The host writes a ping with no payload (the
two bytes `89 00`) at that interval on the session's keep-alive clock. It takes the write lock,
checks that the session has no close code and writes under that one hold, so no ping follows
our own close frame and the ping is ordered with the close paths. A ping the transport does not
take within 30 seconds of the start of its write (the bound of every frame, OT-SES-943) means the peer stopped reading while
it keeps the silence timer fed: the session closes `overloaded` and the transport is aborted, as
for a stuck frame write. The client sends no ping; it
answers the server's ping with a pong, which the BCL socket does itself. The socket's own
heartbeat is off on both sides (`KeepAliveInterval` infinite): with `KeepAliveTimeout`
infinite it sends an unsolicited pong and never a ping, and with a finite timeout it sends a
ping with an 8-byte payload, which OT-SES-940 does not allow. A missing pong is not an abort:
nothing times out on it, and only the 30 second silence close below ends the connection.
A side that has received nothing for 30 seconds (a complete application message, a ping, or a
pong; not a continuation fragment) writes a close frame with an empty payload: no status
code and no reason, after the frame it is writing (OT-SES-942). If the timer passes while a frame is on the wire, the
connection ends when the frame has been taken, or at the 30 seconds of that frame (OT-SES-943), whichever comes first. That close is not a session close. Each side reports `going-away`
(OT-SES-242, OT-SES-941). BCL `1005` and an abort `1006` map the same way. `1001` is not in
the table of section 4.7 and is `protocol-violation`. A `1000` whose reason is not `done` is
`protocol-violation`, including a two-byte `1000` with an empty reason. A session close uses
WebSocket codes 1000 and 4001–4009 with the code name as the reason.

A started WebSocket message that does not finish within 30 seconds, whatever pings and pongs came meanwhile, ends the
connection by OT-SES-940: a close frame with no code, and the session reported `going-away`. The reassembly scratch is charged to the 16 MiB session budget (OT-SES-950).
Fragments do not reset the 30 second silence timer.

The session clock (`SessionOptions.TimeProvider`) drives handshake, expiry, refresh, and the
started-frame deadline. The silence timer uses a separate clock so a test can advance it
without moving expiry. Production uses the system clock for silence.

## Client

`WebSocketSessionConnector.ConnectAsync` takes an absolute `ws` or `wss` URL of `/{mount}-ws`.
A query, fragment, or user info is refused. The offered tokens go in `Sec-WebSocket-Protocol`.
The credential is not put on the URL or in a header.

## Native AOT

The core session project stays AOT-trim clean. This project references ASP.NET Core. Publish
the AOT smoke (`tests/AotSmoke.SessionWebSocket`) and report what the publish says; do not
claim a full trim of ASP.NET Core.

## Out of this slice

Typed hub generators, and publishing a package to a feed. A local folder
from `Scripts/PackAll.cs` is not a publish (`docs/adoption.md`).
