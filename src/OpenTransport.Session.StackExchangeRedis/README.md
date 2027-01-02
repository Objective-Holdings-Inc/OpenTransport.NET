# OpenTransport.Session.StackExchangeRedis

StackExchange.Redis implementation of `IOpenTransportBackplane` for OpenTransport hub groups and
reconnection recovery signals (`OT-SES-601`, `OT-SES-613`, `OT-SES-614`).

## Usage

```csharp
services.AddOpenTransportStackExchangeRedis("localhost:6379");

// Or configure options:
services.AddOpenTransportStackExchangeRedis(options =>
{
    options.Configuration.EndPoints.Add("localhost:6379");
    options.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal("my-app:");
});
```

Use `ChannelPrefix` when multiple applications share one Redis server. When supplying a custom
`ConnectionFactory`, apply the prefix to the `ConfigurationOptions` passed to the multiplexer.

## Channel mapping and recovery

- Each hub maps to one literal Redis pub/sub channel (`hub:<typeNameLength>:<hubTypeFullName>:<hubKey>`),
  preserving `OT-SES-614` ordering across groups that share a recipient and isolating catalogs that share a route key.
- A multiplexer's hub channels belong to one `RedisBackplane` instance (error cleanup unsubscribes all
  handlers on the channel).
- Redis pub/sub is at-most-once: messages published during a disconnect are lost.
- Subscription-connection failure or restoration marks active channels on that endpoint as needing
  confirmation; interactive failures do the same only when RESP3 `SharedSubscriptionConnection` is
  enabled. Recovery confirms each channel with `ISubscriber.IsConnected(channel)` and
  `ISubscriber.SubscribedEndpoint(channel) != null`, retrying on a bounded delay until confirmed
  before raising `OnReconnected`.
- Receive queues are bounded (`4,096` messages / `16 MiB`) and drained off the reader callback; overflow
  or oversized messages (`> 4 MiB + 64 KiB`) clear the queue and trigger `OnReconnected`. Publish
  refuses messages above that size so receivers are never reset by an oversized publish.

## Security

Redis must be trusted. Any client able to publish to the configured Redis instance and channel
prefix can inject group messages into subscribed hubs. Protect the server with **TLS**, authentication,
network isolation, and distinct `ChannelPrefix` values per application. Group names and payloads cross
the network in clear text unless TLS is enabled.
