using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-334: a handler never has to end its call. When it returns normally and its direction has no terminal frame, the
/// server ends it: <c>END</c> when the row of the shape is complete, 500 <c>internal-error</c> when a unary or a client
/// stream wrote no response (#138).
/// </summary>
internal sealed class HandlerReturnTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    private static readonly byte[] Nil = [0xC0];

    private sealed class ReturnHandler(Func<OperationCall, CancellationToken, ValueTask> body)
        : IOperationHandler
    {
        public ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) => body(operation, cancellationToken);
    }

    private static Task<IDuplexStream> OpenWatchAsync(SessionHarness harness) =>
        harness.OpenOperationAsync(
            "v1/items/watch/{id}",
            new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
        );

    /// <summary>A server stream whose handler returns having written nothing is ended with <c>END</c>.</summary>
    [Test]
    public async Task OtSes334_AServerStreamHandlerThatReturnsIsEndedWithEnd()
    {
        var handler = new ReturnHandler((_, _) => ValueTask.CompletedTask);
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenWatchAsync(harness).ConfigureAwait(false);

        var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
        var after = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(after is null, $"a frame followed the END: {after?.Type}");
        Expect.That(harness.Server.CloseCode is null, "the session closed");
    }

    /// <summary>A unary whose handler returns without its response did not answer: 500 <c>internal-error</c>.</summary>
    [Test]
    public async Task OtSes334_AUnaryHandlerThatReturnsWithoutItsResponseIsAnsweredWithInternalError()
    {
        var handler = new ReturnHandler((_, _) => ValueTask.CompletedTask);
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);

        var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
        var problem = harness.ReadProblem(frame!);
        Expect.That(
            problem is { Status: 500, Title: "internal-error", Detail: null },
            $"{problem.Status} {problem.Title}"
        );
        Expect.That(harness.Server.CloseCode is null, "the session closed");
    }

    /// <summary>A unary whose handler wrote its one <c>MESSAGE</c> and returned is ended with <c>END</c> after it.</summary>
    [Test]
    public async Task OtSes334_AUnaryHandlerThatWroteItsResponseAndReturnsIsEndedWithEnd()
    {
        var handler = new ReturnHandler(
            async (call, token) => await call.WriteMessageAsync(Nil, token).ConfigureAwait(false)
        );
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);

        var message = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    /// <summary>A handler that ended its own call has nothing written after it.</summary>
    [Test]
    public async Task OtSes334_ADirectionThatAlreadyHasItsTerminalFrameGetsNoSecondOne()
    {
        var handler = new ReturnHandler(
            async (call, token) =>
                await call.WriteProblemAsync(ProblemCodes.InvalidData, token).ConfigureAwait(false)
        );
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);

        var first = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Problem }, $"got {first?.Type}");
        var after = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(after is null, $"a frame followed the PROBLEM: {after?.Type}");
    }

    /// <summary>A client stream is ended with <c>END</c> after its one response and with a 500 without it; a duplex with <c>END</c>.</summary>
    [Test]
    [Arguments("v1/items/upload", true, FrameType.Message, FrameType.End)]
    [Arguments("v1/items/upload", false, FrameType.Problem, FrameType.Problem)]
    [Arguments("v1/items/chat/{id}", false, FrameType.End, FrameType.End)]
    public async Task OtSes334_TheRowOfTheShapeDecidesBetweenEndAndInternalError(
        string operation,
        bool writesResponse,
        FrameType first,
        FrameType last
    )
    {
        var handler = new ReturnHandler(
            async (call, token) =>
            {
                if (writesResponse)
                {
                    await call.WriteMessageAsync(Nil, token).ConfigureAwait(false);
                }
            }
        );
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                operation,
                operation.Contains("{id}", StringComparison.Ordinal)
                    ? [new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))]
                    : []
            )
            .ConfigureAwait(false);

        var one = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(one?.Type == first, $"first {one?.Type}");
        if (first != last)
        {
            var two = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(two?.Type == last, $"second {two?.Type}");
        }
    }

    /// <summary>
    /// The server stops the client's sending after its own ending when the client has not ended (OT-SES-332, OT-SES-334); a
    /// client that has ended is not stopped.
    /// </summary>
    [Test]
    [Arguments(false, StreamResetCode.Cancel)]
    [Arguments(true, null)]
    public async Task OtSes334_TheClientIsStoppedOnlyWhenItHasNotEnded(
        bool clientEnded,
        StreamResetCode? stopped
    )
    {
        var handler = new ReturnHandler(
            async (call, token) =>
            {
                if (clientEnded)
                {
                    // The handler reads the client's END, so the server knows the client direction has ended.
                    _ = await call.Stream.ReadAsync(token).ConfigureAwait(false);
                }
            }
        );
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await OpenWatchAsync(harness).ConfigureAwait(false);
        if (clientEnded)
        {
            await harness.WriteEndAsync(stream).ConfigureAwait(false);
        }

        var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");

        // The stop of the client's sending follows the END and the FIN: the call is over when the operation is.
        using var bound = new CancellationTokenSource(Wait);
        while (harness.Server.OpenOperations != 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), bound.Token).ConfigureAwait(false);
        }

        Expect.That(
            stream.PeerReset == stopped,
            $"stopped {stream.PeerReset?.ToReason() ?? "null"}"
        );
    }
}
