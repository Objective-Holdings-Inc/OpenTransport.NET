# Redis session backplane (`OpenTransport.Session.StackExchangeRedis`)

Implements `IOpenTransportBackplane` over StackExchange.Redis (`3.6.0`, MIT) for multi-host hub
groups and reconnection recovery signals (issue `#251`, owner decisions R1–R7 of 2026-12-29).

## Shape

- Package id: `OpenTransport.Session.StackExchangeRedis` (R1).
- Public types:
  - `RedisBackplane` (`IOpenTransportBackplane`, `IAsyncDisposable`)
  - `RedisOptions` (`Configuration`, `ConnectionFactory`, `ChannelPrefix`)
  - `RedisServiceCollectionExtensions.AddOpenTransportStackExchangeRedis` (connection string and
    `Action<RedisOptions>` overloads)
- Registration replaces any earlier `IOpenTransportBackplane` registration (for example the default
  `InMemoryBackplane` added by `Add{Service}`) so either registration order leaves Redis active.
- `ChannelPrefix` is stored in its own backing field on `RedisOptions` so reassigning
  `Configuration` does not discard it. Setting `ChannelPrefix` or `Configuration.ChannelPrefix`
  together with `ConnectionFactory`, or setting conflicting values on `ChannelPrefix` and
  `Configuration.ChannelPrefix`, throws `ArgumentException`.

## Channels and ordering

- One literal Redis pub/sub channel per hub (`hub:<typeNameLength>:<hubTypeFullName>:<hubKey>`, R5),
  preserving `OT-SES-614` ordering across groups that share a recipient and isolating catalogs that
  share a route key.
- `RedisChannel.Literal(...)` is always used so hub names are never interpreted as patterns.
- A multiplexer's hub channels belong to one `RedisBackplane` instance because cleanup after a
  failed `SubscribeAsync` calls `subscriber.UnsubscribeAsync(channel, handler: null)`.
- Receive queues are bounded (`4,096` messages / `16 MiB`) and drained on a `ThreadPool` worker off
  the `ChannelMessageQueue` reader callback. Overflow clears the queue and emits one
  `OnReconnected()`. Received messages larger than `SessionLimits.MessagePayload + 64 KiB` are
  rejected before decoding and treated as a gap.

## Gap handling and recovery confirmation

- Redis pub/sub is at-most-once: messages published while the subscription connection is down are
  lost permanently.
- `ConnectionFailed` / `ConnectionRestored` for `ConnectionType.Subscription` marks channels whose
  live `SubscribedEndpoint` or tracked `LastSubscribedEndpoint` matches that event endpoint (or
  either side is unknown), and also when those two disagree (`A -> B` mid-failover where
  `SUBSCRIBE` on `B` finished before `ConnectionFailed(A)`). Interactive events are counted only
  when `ConfigurationOptions.SharedSubscriptionConnection` is true (RESP3 shared socket). Other
  connection types and endpoints that do not carry a subscribed channel are ignored.
- Recovery confirms each channel individually using `ISubscriber.IsConnected(channel)` and
  `ISubscriber.SubscribedEndpoint(channel) is not null` on a thread-pool confirmation loop
  (never calling the multiplexer under `_gate` and never storing a synchronously completed task),
  retrying with bounded backoff (`100 ms` to `2 s`) via `TimeProvider` until every channel is
  confirmed or the backplane is disposed. A failed check never clears the pending gap.
- `PublishAsync` refuses payloads larger than `SessionLimits.MessagePayload + 64 KiB` so a single
  oversized publish cannot reset every grouped client.
- Channel entries stay registered while their initial subscribe (and any failed-subscribe cleanup)
  is in flight, so a cancelled-then-failed subscribe cannot unsubscribe a newer subscriber's queue.
- `HubContext<THub>.OnReconnected` resets the client channels of sessions currently in any group
  (`internal-error`) and dispatches `Reconnected` handlers off the delivery loop (R4).

## Security

Redis must be trusted. Any client able to publish to the configured Redis instance and channel
prefix can inject group messages into subscribed hubs and publish subject revocations on the
dedicated `revocation` channel. Protect the server with **TLS**, authentication, network isolation,
and distinct `ChannelPrefix` values per application. Group names, subjects, issuers, and payloads
cross the network in clear text unless TLS is enabled; they are never written to application logs.

## Cross-server subject revocation (#251 R6/R7)

- `SubjectRevoker` / `ISubjectRevoker` in `OpenTransport.Session` attaches every
  `IOpenTransportRevocationTarget` host (`WebSocketSessionHost`, `WebTransportSessionHost`,
  `RestHost`) and closes local sessions first, then publishes `(subject, issuer)` MessagePack
  envelopes on `BackplaneCodec.REVOCATION_CHANNEL` (`"revocation"`), distinct from `hub:...`.
- Host-level `RevokeBySubjectAsync` methods stay local-only.
- `AddOpenTransportSubjectRevocation(isRevokedAsync)` (in `OpenTransport.Session.AspNetCore`)
  refuses a null recovery callback, registers `SubjectRevoker` + `ISubjectRevoker`, and starts the
  subscription via `IHostedService`. Mapped WebSocket/REST hosts (and generated WebTransport
  starts) attach automatically when `SubjectRevoker` is present in DI and detach on host dispose.
- On `OnReconnected` or an unreadable/oversized revocation envelope, recovery collects distinct
  active `(Subject, Issuer)` pairs across attached hosts, asks `isRevokedAsync`, and revokes
  locally when true. A throwing check raises `RecoveryFailed`, fails closed for that subject, and
  continues. Overlapping reconnect signals coalesce into a follow-up pass so no gap is lost.

## Contract tests, CI, and AOT smoke

- `tests/OpenTransport.Session.StackExchangeRedis.Tests`:
  - `RedisRegistrationTests`: `ChannelPrefix` retention, conflict/factory refusal (including
    `Configuration.ChannelPrefix` with `ConnectionFactory`), DI replacement order,
    missing-endpoint and null-factory errors, faulted in-flight connect in `DisposeAsync`,
    disposed backplane refusal, bounded queue overflow, oversize receive and publish rejection,
    repeated subscription `ConnectionFailed` signalling via a fake multiplexer, interactive-only
    failure ignored without shared subscriptions, and cancelled-then-failed subscribe retention
    until cleanup completes.
  - `ValkeyTestContainerHost`: starts a single Valkey container (`valkey/valkey@sha256:77155c89fcd7fd7a2c129f308630ca0807dc152b913897c7b03e5cfc29197dc0`,
    `--save "" --appendonly no --databases 512`, random host port) via Testcontainers (`4.17.0`,
    MIT) in `[Before(HookType.Assembly)]`, disposes it in `[After(HookType.Assembly)]`, reserves a
    dedicated database index per test, and **fails** (never skips) when Docker is absent.
  - `RedisBackplaneContractTests`: connects to the Testcontainers Valkey server with each test's
    reserved `DefaultDatabase` (for keyspace isolation) and unique `ChannelPrefix` (because
    classic Redis/Valkey pub/sub channels are server-wide across databases). Covers reserved
    database key isolation, ordering, channel/prefix isolation, cross-server group push on both
    codecs with no group/subject on the wire, real pub/sub disconnect/reconnect via
    `CLIENT KILL TYPE pubsub`, and RESP3 `SharedSubscriptionConnection = true` disconnect/reconnect
    via `CLIENT KILL ID`.
- `.github/workflows/ci.yml`: keeps the single unconditioned `Test` step required by
  `WorkflowTests`, with `Start Valkey (Linux)` / `Stop Valkey (Linux)` scoped strictly around
  `AotSmoke.SessionRedis` (`OPENTRANSPORT_TEST_REDIS=127.0.0.1:6379` is passed only to that
  command, not exported to the job). These tests are proven by local runs on Linux, macOS and
  Windows, each with its own local container runtime. The GitHub workflow runs this one project
  only where a Linux container can start: hosted macOS runners have no Docker and hosted Windows
  runners run Windows containers only, so on those legs `OT_HOSTED_WITHOUT_LINUX_CONTAINERS`
  leaves the project out. Every other project runs on all three.
- `tests/AotSmoke.SessionRedis`: `PublishAot=true` smoke project rooting DI registration, options,
  `RedisBackplane`, `HubContext<T>`, `GroupManager<T>`, `SubjectRevoker`, and an optional live
  round-trip when `OPENTRANSPORT_TEST_REDIS` is set.
- `SubjectRevoker` contract coverage: `OpenTransport.Session.Tests/SubjectRevokerTests` (in-memory)
  and `OpenTransport.Session.StackExchangeRedis.Tests/RedisSubjectRevokerContractTests` (Valkey,
  including `CLIENT KILL` recovery).

## Remaining live-test gaps

Local and CI gates restore, build, publish, and run this package (including Testcontainers Valkey
contract tests and `tests/AotSmoke.SessionRedis`). The remaining gaps are live coverage that still
needs a multi-node or fault-injection harness:

1. Failover between two Redis endpoints while subscriptions are live.
2. A confirmation check that fails while the connection stays up (retry path under load).
3. A failed `SubscribeAsync` followed by a successful retry against a live server.
