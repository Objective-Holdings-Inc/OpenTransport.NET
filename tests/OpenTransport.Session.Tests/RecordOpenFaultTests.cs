using System;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>OT-SES-410: a record hub whose <c>OpenAsync</c> fails is a 500, whatever exception type it fails with.</summary>
internal sealed class RecordOpenFaultTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A hub that throws a cancellation of its own (a timeout it applies itself) while the call token is not
    /// cancelled has failed; the stream ends with <c>PROBLEM</c> 500 <c>internal-error</c>. The call token cancelling is
    /// what the re-judge, a reset and the end of the session do, and those own the ending.
    /// </summary>
    [Test]
    public async Task OtSes410_AHubOpenThatCancelsItselfIsAnInternalError()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new BoardHub(SessionCodecKind.MessagePack) { OpenGate = gate };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(BoardHub.Key, new OpenParameter("id", SlotValue.NullValue.Instance))
            .ConfigureAwait(false);
        gate.SetCanceled();

        var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
        var body = harness.ReadProblem(first!);
        Expect.That(body.Status == 500 && body.Title == "internal-error", body.Title);
        var next = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(next is null, $"a frame followed the PROBLEM: {next?.Type}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }
}
