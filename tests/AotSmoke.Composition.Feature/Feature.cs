using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;

namespace Acme.Composition.Feature;

[OpenTransportEndpoint(
    typeof(DemoService),
    "Ping",
    "ping",
    Method = OpenTransportMethod.Get,
    Transports = OpenTransportTransports.All
)]
public sealed class PingEndpoint
{
    private int _calls;

    public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new Ack { Message = "ping " + ++_calls });
}

[OpenTransportHub(typeof(DemoService), "orders", "orders")]
public sealed partial class OrdersHub
{
    private int _calls;

    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
    public async ValueTask<Ack> PingAsync(CancellationToken cancellationToken)
    {
        var pushed = await ChangedAsync(new Ack { Message = "changed" }, cancellationToken)
            .ConfigureAwait(false);
        return new Ack { Message = "hub " + ++_calls + " " + pushed };
    }

    [OpenTransportPush("Changed", "changed")]
    public partial ValueTask<ClientPushResult> ChangedAsync(
        Ack payload,
        CancellationToken cancellationToken
    );
}
