using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

// OT-SES-343: a client encodes the parameters of a call before it opens a stream. A value that cannot be encoded opens no
// stream, writes no OPEN and fails the call, and the session stays usable.
internal sealed partial class ClientRefreshFaultTests
{
    /// <summary>A string with a lone surrogate is a value that <c>protocol.md</c> section 4 refuses to write.</summary>
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client is disposed by await using."
    )]
    public async Task OtSes343_ParametersThatCannotBeEncodedOpenNoStreamAndWriteNoOpen()
    {
        var time = Clock();
        var pair = Pair();
        var transport = new HeldWriteSession(pair.Client, heldWrite: 0);
        await using var client = LostClient(transport, time, auto: false);
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

        var failure = await Catch(
                client
                    .OpenCallAsync(
                        new Open(
                            "v1/items/get/{id}",
                            [new OpenParameter("id", new SlotValue.StringValue("\uD800"))]
                        ),
                        CancellationToken.None
                    )
                    .AsTask()
            )
            .ConfigureAwait(false);

        Expect.That(failure is InvalidOperationException, $"the call ended with {D(failure)}");
        Expect.That(transport.StreamsOpened == 0, $"streams opened {transport.StreamsOpened}");
        Expect.That(client.CloseCode is null, $"closed {client.CloseCode?.ToReason()}");

        var stream = await client
            .OpenCallAsync(
                new Open(
                    "v1/items/get/{id}",
                    [new OpenParameter("id", new SlotValue.UuidValue(Guid.NewGuid()))]
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(stream is not null, "no stream");
        Expect.That(transport.StreamsOpened == 1, $"streams opened {transport.StreamsOpened}");
    }
}
