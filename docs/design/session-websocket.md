# Session WebSocket binding

`src/OpenTransport.Session.WebSocket` hosts `SessionServer` on a WebSocket accepted from an
ASP.NET Core endpoint, and connects a `SessionClient` over a WebSocket created from the
upgraded stream (so a silence close can be a frame with no status). The core
`OpenTransport.Session` project has no dependency on ASP.NET Core. This project may take a
`FrameworkReference` to `Microsoft.AspNetCore.App`. That is the only session project that may.

## Endpoint

`MapOpenTransportWebSocket` maps `/{mount}-ws`. The adopter's pipeline must already call
`UseWebSockets`. The CONNECT checks of OT-SES-001, 005, 010, 012 and 013 run through
`SessionConnect` before the upgrade: path (ordinal), no query, no fragment, no
`Authorization` header, an offered protocol token, and Origin when the client sent one.
Credentials travel only in the `AUTHENTICATE` frame (OT-SES-013). They are never read from
the URL, the query, or a header.

The route therefore must not sit behind an authentication or authorization requirement: the upgrade
carries no credential, and a fallback policy or an authenticating middleware refuses it 401 before
`AUTHENTICATE` can run. The mapping returns the host, not a convention builder; map it on an
`AllowAnonymous` route group. Wiring, Origin and reverse-proxy notes: `docs/adoption.md`, "The
WebSocket route and authorization". That route group is HTTP only: an anonymous session (OT-SES-226)
still needs `SessionOptions.AllowAnonymous` and a null `AccessTokenProvider` on the connector
(`docs/adoption.md`, "Anonymous sessions").

A refusal is the HTTP status `SessionConnect` named (400, 403, 404, 503) and no upgrade.
`TakingSessions = false` is 503.

## Session cap

`MapOpenTransportWebSocket` takes `maxSessions`, the session cap of OT-SES-005: how many upgraded
sessions the host keeps alive at once. It has no default, and a value below 1 throws before the route is
mapped. After the CONNECT checks pass and before the upgrade, the host takes a place with one
compare-and-swap on a counter, so two upgrades cannot both see the last free place. An upgrade over the
cap is answered 503 with no body; no WebSocket, `SessionServer` or accept-channel entry is built for it.

A place lasts as long as the upgrade request, and only the request's `finally` frees it, so it is freed
exactly once on every path. The request lasts as long as the session: it ends when the session is
disposed, or when the upgrade fails before a session exists. A session the application took from
`AcceptAsync` holds its place, closed or not, until the application disposes it. A session whose
transport closes before the application took it (a client that never sends `HELLO` and is closed
`handshake-timeout`, a dropped connection) stops waiting for room in the accept channel, is disposed by
the host and is never yielded. So the sessions alive, closed or not, never outnumber the cap.

Kestrel counts the same thing: one upgraded connection per request, until the request ends. Set
`KestrelServerOptions.Limits.MaxConcurrentUpgradedConnections` (default: no limit) to at least
`maxSessions`. If Kestrel's limit is lower, an upgrade the host has a place for throws inside the HTTP
upgrade (`IHttpUpgradeFeature.UpgradeAsync`) after the place was taken: the client gets 500, not the 503
of OT-SES-005, and the place is freed when that request ends
(`SessionCapTests.OtSes005_AKestrelUpgradeLimitBelowTheCapFailsTheUpgradeAndFreesThePlace`).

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

A frame on the transport is never cut for another stream. The answer to a peer `RESET` and an
`overloaded` reset of a stream past its cap wait for the write lock behind the frame of any other
stream, up to 2 seconds (the bound of a close frame we send); past that the transport is aborted and
the session closes `overloaded` (OpenTransport.NET-archive#142). The reset call is cancelled before its answer is written, so
a handler stops while the answer waits. A transport write that does not finish (cancelled by a close
path or by a bound) may have put part of a frame on the wire: the wire aborts the transport at once,
and no byte, not even a close frame, follows a cut frame; the peer sees the connection end (OpenTransport.NET-archive#151).

## Keep-alive

OT-SES-940. `SessionOptions.WebSocketPingInterval` defaults to 15 seconds, minimum 1 second,
maximum 15 seconds. A value outside that range throws before the route is mapped. The ping
is an RFC 6455 control frame, not a session frame. The host writes a ping with no payload (the
two bytes `89 00`) at that interval on the session's keep-alive clock. It takes the write lock,
checks that the session has no close code and writes under that one hold, so no ping follows
our own close frame and the ping is ordered with the close paths. A ping the transport does not
take within 2 seconds (the bound of a close frame we send) means the peer stopped reading while
it keeps the silence timer fed: the session closes `overloaded` and the transport is aborted, as
for a stuck frame write. The client sends no ping; it
answers the server's ping with a pong, which the BCL socket does itself. The socket's own
heartbeat is off on both sides (`KeepAliveInterval` infinite): with `KeepAliveTimeout`
infinite it sends an unsolicited pong and never a ping, and with a finite timeout it sends a
ping with an 8-byte payload, which OT-SES-940 does not allow. A missing pong is not an abort:
nothing times out on it, and only the 30 second silence close below ends the connection.
A side that has received nothing for 30 seconds (a complete application message, a ping, or a
pong; not a continuation fragment) writes a close frame with an empty payload: no status
code and no reason. That close is not a session close. Each side reports `going-away`
(OT-SES-242, OT-SES-941). BCL `1005` and an abort `1006` map the same way. `1001` is not in
the table of section 4.7 and is `protocol-violation`. A `1000` whose reason is not `done` is
`protocol-violation`, including a two-byte `1000` with an empty reason. A session close uses
WebSocket codes 1000 and 4001–4009 with the code name as the reason.

A started WebSocket message that does not finish within 30 seconds closes `protocol-violation`
(OT-SES-510). The reassembly scratch is charged to the 16 MiB session budget (OT-SES-950).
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
