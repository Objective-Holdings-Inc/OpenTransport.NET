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
WebSocket route and authorization".

A refusal is the HTTP status `SessionConnect` named (400, 403, 404, 503) and no upgrade.
`TakingSessions = false` is 503.

## Multiplex

One WebSocket carries every session stream (spec/session.md section 11). A message is a
shortest QUIC varint stream id and exactly one frame (`WebsocketMessage`, OT-SES-900). Stream
0 is control. The client opens operation streams with sequential ids 1, 2, … via `OPEN`. A
gap, a new id whose first frame is not `OPEN`, extra bytes after the frame, a non-shortest
varint, or a text message closes `protocol-violation`. There is no FIN; a direction ends with
a terminal frame. `RESET` (type 20) is WebSocket-only (OT-SES-920). Ids are not reused
(OT-SES-910).

The receive loop always reads the socket. Each stream has a bounded inbound queue of 16
frames. `TryWrite` (not `Wait`) so one unread stream does not stall control. Past the
per-stream cap or a full queue, that stream resets `overloaded`. The session budget is the
same `SessionByteBudget` the WebTransport binding uses (16 MiB, OT-SES-950). Past it the
session closes `overloaded`.

The client assigns a stream id at the first write, under the write lock, so concurrent
`OpenCallAsync` calls get ids in `OPEN` order (OT-SES-901).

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

Anonymous sessions, typed hub generators, and publishing a package to a feed. A local folder
from `Scripts/PackAll.cs` is not a publish (`docs/adoption.md`).
