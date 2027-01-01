using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// The bounds on what a WebSocket side writes (OT-SES-943) and the streams a server ends before the client does
/// (OT-SES-332, OT-SES-923).
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class WriteBoundTests
{
    private const int EarlyStreams = SessionLimits.OperationStreams;

    /// <summary>
    /// #201: the transport takes no byte of AUTHENTICATED, so the write lock is held, and 98 streams that were admitted wait
    /// for it. The reset after their 10 s of OPEN waits behind that write, and the write has the 30 s of OT-SES-943: at 30 s
    /// the transport is aborted, the session closes overloaded, and the operation slots of the 98 streams are released. Until
    /// now nothing bounded the wait, and the 98 tasks stayed for the life of the credential.
    /// </summary>
    [Test]
    public async Task OtSes943_TheStreamsThatWaitedForAHeldAuthenticatedWriteAreReleasedWhenItsBoundPasses()
    {
        var gate = new TransportGate();
        var hold = new HoldHandler();
        await using var loop = await Loopback.StartAsync(hold, gate: gate).ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client
            .ConnectUpgradedAsync(loop.Port, "/desk-ws")
            .ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        try
        {
            using var bound = new CancellationTokenSource(TestBounds.Limit);
            await raw.SendBinaryAsync(Frames.SocketMessage(0, Frames.Hello("2.1")), bound.Token)
                .ConfigureAwait(false);
            _ = await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false);

            // The next frame the server writes, its AUTHENTICATED, is held in the transport.
            gate.Arm();
            await raw.SendBinaryAsync(
                    Frames.SocketMessage(0, Frames.Authenticate("member")),
                    bound.Token
                )
                .ConfigureAwait(false);
            await gate.Holding.Bound().ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(() => server.Server.IsReady, "the server is ready")
                .ConfigureAwait(false);

            for (ulong id = 1; id <= EarlyStreams; id++)
            {
                await raw.SendBinaryAsync(Frames.SocketMessage(id, Frames.Chat()), bound.Token)
                    .ConfigureAwait(false);
            }

            await BudgetTests
                .WaitUntil(() => server.Server.OpenOperations == EarlyStreams, "98 streams wait")
                .ConfigureAwait(false);

            // The 10 s of OPEN pass: the streams are reset and wait for the writer. The session is open.
            loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.OpenTimeoutSeconds));
            Expect.That(
                server.Server.CloseCode is null,
                $"the session closed {server.Server.CloseCode} at 10 s"
            );

            // The write has been held for 30 s: the transport is aborted and the session ends.
            loop.Time.Advance(
                TimeSpan.FromSeconds(
                    SessionLimits.StartedFrameSeconds - SessionLimits.OpenTimeoutSeconds
                )
            );
            await LoopbackTests
                .WaitForClose(server.Transport, SessionCloseCode.Overloaded, "server")
                .ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(() => server.Server.OpenOperations == 0, "the slots are released")
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// #223: a handler that ends its call at once, before the client's END, ends the server's direction. Nothing reads the
    /// client's direction any more, so the server stops it with a RESET <c>cancel</c> (OT-SES-332), which holds the id of the
    /// stream with the ids that wait for an answer (OT-SES-923) and leaves no stream routed: a client that never ended its
    /// own direction made the session keep one stream object per call for as long as the session lived.
    /// </summary>
    [Test]
    public async Task OtSes332_AHandlerThatEndsBeforeTheClientsEndStopsTheClientsSendingAndLeavesNoStreamRouted()
    {
        const int Calls = 200;
        await using var loop = await Loopback
            .StartAsync(new EndAtOnceHandler())
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        using var bound = new CancellationTokenSource(TestBounds.Limit);

        for (ulong id = 1; id <= Calls; id++)
        {
            await raw.SendBinaryAsync(Frames.SocketMessage(id, Frames.Chat()), bound.Token)
                .ConfigureAwait(false);

            // The server's END, then its RESET cancel, which this client never answers.
            var end = await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false);
            Expect.That(
                ReadMessage(end) is { Id: var endId, Frame.Type: FrameType.End } && endId == id,
                $"call {id}: the first frame was not its END"
            );
            var reset = await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false);
            Expect.That(
                ReadMessage(reset)
                    is {
                        Id: var resetId,
                        Frame: { Type: FrameType.Reset, ResetCode: (byte)StreamResetCode.Cancel }
                    }
                    && resetId == id,
                $"call {id}: the second frame was not its RESET cancel"
            );
        }

        Expect.That(duplex.RoutedStreams == 0, $"{duplex.RoutedStreams} streams are routed");
        Expect.That(
            duplex.AwaitingResetIds == Calls,
            $"{duplex.AwaitingResetIds} ids wait for an answer"
        );
        Expect.That(server.Server.CloseCode is null, $"closed {server.Server.CloseCode}");
    }

    /// <summary>
    /// R3.2 (OT-SES-332): a handler that writes <c>END</c> directly on <c>operation.Stream</c> (setting
    /// <c>live.HandlerEnded</c> rather than <c>call.ServerEnded</c>) and returns before the client's <c>END</c> still has
    /// the client's direction stopped with <c>RESET cancel</c> and leaves no stream routed.
    /// </summary>
    [Test]
    public async Task OtSes332_AHandlerThatWritesEndDirectlyOnTheStreamStopsTheClientsSending()
    {
        await using var loop = await Loopback
            .StartAsync(new DirectStreamEndHandler())
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        using var bound = new CancellationTokenSource(TestBounds.Limit);

        await raw.SendBinaryAsync(Frames.SocketMessage(1, Frames.Chat()), bound.Token)
            .ConfigureAwait(false);
        var end = ReadMessage(await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false));
        Expect.That(
            end is { Id: 1, Frame.Type: FrameType.End },
            $"expected END on 1, got {end.Frame.Type} on {end.Id}"
        );
        var reset = ReadMessage(await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false));
        Expect.That(
            reset
                is {
                    Id: 1,
                    Frame: { Type: FrameType.Reset, ResetCode: (byte)StreamResetCode.Cancel }
                },
            $"expected RESET cancel on 1, got {reset.Frame.Type} ({reset.Frame.ResetCode}) on {reset.Id}"
        );
        Expect.That(duplex.RoutedStreams == 0, $"{duplex.RoutedStreams} streams are routed");
    }

    /// <summary>
    /// R3.3 (OT-SES-332): a handler that writes its own <c>END</c> and then throws before returning while the client's
    /// direction is still open still has the client's direction stopped with <c>RESET cancel</c> and leaves no stream routed.
    /// </summary>
    [Test]
    public async Task OtSes332_AHandlerThatWritesEndAndThenThrowsStillStopsTheClientsSending()
    {
        await using var loop = await Loopback
            .StartAsync(new EndThenThrowHandler())
            .ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        using var bound = new CancellationTokenSource(TestBounds.Limit);

        await raw.SendBinaryAsync(Frames.SocketMessage(1, Frames.Chat()), bound.Token)
            .ConfigureAwait(false);
        var end = ReadMessage(await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false));
        Expect.That(
            end is { Id: 1, Frame.Type: FrameType.End },
            $"expected END on 1, got {end.Frame.Type} on {end.Id}"
        );
        var reset = ReadMessage(await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false));
        Expect.That(
            reset
                is {
                    Id: 1,
                    Frame: { Type: FrameType.Reset, ResetCode: (byte)StreamResetCode.Cancel }
                },
            $"expected RESET cancel on 1, got {reset.Frame.Type} ({reset.Frame.ResetCode}) on {reset.Id}"
        );
        Expect.That(duplex.RoutedStreams == 0, $"{duplex.RoutedStreams} streams are routed");
    }

    /// <summary>
    /// R3.4 (OT-SES-332): <c>StopClientSendingAsync</c> acquires the stream write lock before stopping the client's
    /// sending, so an unawaited terminal <c>END</c> write queued behind an in-flight <c>MESSAGE</c> completes before
    /// <c>RESET cancel</c>.
    /// </summary>
    [Test]
    public async Task OtSes332_StopClientSendingWaitsForAnUnawaitedTerminalWriteOnTheWriteLock()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FireAndForgetEndHandler(entered.Task);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        var pending = loop.AcceptServerAsync();
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        await using var server = await pending.Bound().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)server.Transport;
        using var bound = new CancellationTokenSource(TestBounds.Limit);

        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Server.BlockNextOperationWrite = block;
        server.Server.OperationWriteEntered = entered;
        try
        {
            await raw.SendBinaryAsync(Frames.SocketMessage(1, Frames.Chat()), bound.Token)
                .ConfigureAwait(false);
            await handler.Returned.Bound().ConfigureAwait(false);

            // Release the blocked MESSAGE write: MESSAGE, then END, then RESET cancel (never RESET before END).
            block.TrySetResult();
            var first = ReadMessage(
                await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
            );
            Expect.That(
                first is { Id: 1, Frame.Type: FrameType.Message },
                $"expected MESSAGE first, got {first.Frame.Type} ({first.Frame.ResetCode}) on {first.Id}"
            );
            var second = ReadMessage(
                await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
            );
            Expect.That(
                second is { Id: 1, Frame.Type: FrameType.End },
                $"expected END second, got {second.Frame.Type} ({second.Frame.ResetCode}) on {second.Id}"
            );
            var third = ReadMessage(
                await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
            );
            Expect.That(
                third
                    is {
                        Id: 1,
                        Frame: { Type: FrameType.Reset, ResetCode: (byte)StreamResetCode.Cancel }
                    },
                $"expected RESET cancel third, got {third.Frame.Type} ({third.Frame.ResetCode}) on {third.Id}"
            );
            await BudgetTests
                .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
                .ConfigureAwait(false);
        }
        finally
        {
            block.TrySetResult();
        }
    }

    /// <summary>
    /// Finding 3 (OT-SES-253, OT-SES-330, OT-SES-332): when a handler writes <c>END</c> directly on
    /// <c>operation.Stream</c> (setting <c>HandlerEnded</c>, not <c>ServerEnded</c>) concurrently with a demoting
    /// <c>REFRESH</c> on WebSocket, re-judge must not write a second terminal frame (<c>PROBLEM 403</c>) and must still
    /// stop the client's sending with <c>RESET cancel</c>.
    /// </summary>
    [Test]
    public async Task OtSes332_HandlerDirectEndRacingWithDemotingRefreshSendsNoSecondTerminalAndStopsClientSending()
    {
        var handler = new DirectEndWaitForCancelHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var rejudgeFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeFinished = () => rejudgeFinished.TrySetResult();

        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await handler.EndWritten.Bound().ConfigureAwait(false);

        // Demoting refresh cancels the handler after it wrote END directly on operation.Stream.
        loop.Time.Advance(TimeSpan.FromSeconds(10));
        loop.Tokens.Next = "member-demoted";
        await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await rejudgeFinished.Task.Bound().ConfigureAwait(false);

        var first = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
        var after = await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(
            after.IsEmpty,
            $"expected no second terminal frame after END, got {after.Length} bytes"
        );
        await BudgetTests
            .WaitUntil(
                () => stream.PeerReset == StreamResetCode.Cancel,
                "server stopped client sending with RESET cancel"
            )
            .ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Round-6 Blocker B1 (OT-SES-332, #223): when a demoting <c>REFRESH</c> ends a long-running board call whose
    /// client never sent <c>END</c> with <c>PROBLEM 403</c>, <c>RejudgeOneAsync</c> must stop WebSocket client sending
    /// with <c>RESET cancel</c> so the stream leaves routing.
    /// </summary>
    [Test]
    public async Task OtSes332_RejudgeProblem403StopsWebSocketClientSending()
    {
        var hold = new BoardHoldHandler();
        await using var loop = await Loopback.StartAsync(hold).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var rejudgeFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeFinished = () => rejudgeFinished.TrySetResult();

        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await hold.Started.Bound().ConfigureAwait(false);

        loop.Time.Advance(TimeSpan.FromSeconds(10));
        loop.Tokens.Next = "member-demoted";
        await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await rejudgeFinished.Task.Bound().ConfigureAwait(false);

        var first = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(first.Type == FrameType.Problem, $"expected PROBLEM 403, got {first.Type}");
        var problem = Frames.ReadProblem(first);
        Expect.That(problem.Status == 403, $"expected 403 Forbidden, got {problem.Status}");
        await BudgetTests
            .WaitUntil(
                () => stream.PeerReset == StreamResetCode.Cancel,
                "re-judge PROBLEM 403 stopped WebSocket client sending with RESET cancel"
            )
            .ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Round-6 Should #1 (OT-SES-332): when <c>WriteEndAsync</c> holds <c>_terminalWriting == true</c> across
    /// <c>TryClaimIdleTerminal()</c> (so <c>WriteEndOnceAsync</c> returns <see langword="false"/> before
    /// <c>ServerEnded</c> is set), <c>StopEndedWebSocketClientAsync</c> must recognize <c>_terminalWriting</c> and
    /// invoke <c>StopClientSendingAsync</c> so <c>RESET cancel</c> goes out and the stream leaves routing.
    /// </summary>
    [Test]
    public async Task OtSes332_TerminalWritingAcrossIdleTerminalClaimStillStopsClientSending()
    {
        var gate = new TransportGate();
        var handler = new CaptureCallAndReturnHandler();
        await using var loop = await Loopback.StartAsync(handler, gate: gate).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        Task? endTask = null;
        var writeHeld = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.BeforeIdleTerminalClaim = () =>
        {
            // Start WriteEndAsync while RunOperationAsync is about to call TryClaimIdleTerminal(), holding END on the wire
            // so _terminalWriting == true and ServerEnded == false when TryClaimIdleTerminal() returns false.
            gate.Arm();
            endTask = handler.Captured!.WriteEndAsync(CancellationToken.None).AsTask();
            if (!gate.Holding.Wait(TestBounds.Limit))
            {
                throw new TimeoutException("WriteEndAsync did not reach the transport");
            }

            writeHeld.TrySetResult();
        };
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await writeHeld.Task.Bound().ConfigureAwait(false);

            gate.Release();
            await endTask!.Bound().ConfigureAwait(false);

            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
            await BudgetTests
                .WaitUntil(
                    () => stream.PeerReset == StreamResetCode.Cancel,
                    "StopEndedWebSocketClientAsync sent RESET cancel after _terminalWriting claim miss"
                )
                .ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Round-6 Security Nit N2 (OT-SES-330, OT-SES-332): when a raw <c>operation.Stream.WriteAsync(END)</c> is still
    /// in flight on the wire when the handler returns and <c>RunOperationAsync</c> attempts
    /// <c>TryClaimIdleTerminal()</c>, <c>WriteCoreAsync</c> holds <c>_terminalWriting == true</c> so
    /// <c>TryClaimIdleTerminal()</c> refuses a duplicate terminal, and even if <c>StopClientSendingAsync</c> times out
    /// on <c>live.WriteLock</c> it defers to <c>WriteCoreAsync</c>, delivering <c>END</c> followed by
    /// <c>RESET cancel</c> (not <c>RESET internal-error</c>) and clearing routing.
    /// </summary>
    [Test]
    public async Task OtSes332_RawStreamEndInFlightAtIdleTerminalClaimDeliversEndAndResetCancel()
    {
        var gate = new TransportGate();
        var terminalDeadline = TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        Task? stopTimerArmed = null;
        Loopback? loopRef = null;
        var handler = new HeldRawStreamEndThenReturnHandler(
            gate,
            onReturning: () => stopTimerArmed = loopRef!.Time.WhenTimerArmed(terminalDeadline)
        );
        await using var loop = await Loopback.StartAsync(handler, gate: gate).ConfigureAwait(false);
        loopRef = loop;
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        try
        {
            gate.Arm();
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.Returned.Bound().ConfigureAwait(false);
            Expect.That(stopTimerArmed is not null, "stop timer waiter was not registered");
            await stopTimerArmed!.Bound().ConfigureAwait(false);

            // Expire StopClientSendingAsync's 5 s lock wait while raw stream END is still in flight on the wire.
            loop.Time.Advance(terminalDeadline);
            await BudgetTests
                .WaitUntil(
                    () => connected.Server.Server.OpenOperations == 0,
                    "StopClientSendingAsync timed out and deferred to in-flight raw END write"
                )
                .ConfigureAwait(false);
            gate.Release();
            await handler.EndWriteTask!.Bound().ConfigureAwait(false);

            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
            await BudgetTests
                .WaitUntil(
                    () => stream.PeerReset is not null,
                    "client observes server stop-sending reset after raw END"
                )
                .ConfigureAwait(false);
            Expect.That(
                stream.PeerReset == StreamResetCode.Cancel,
                $"expected RESET cancel (not InternalError) after raw END, got {stream.PeerReset}"
            );
            await BudgetTests
                .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Round-7 Security Nit #2 (OT-SES-330, OT-SES-332): after a handler completes a raw <c>WriteAsync(END)</c>
    /// followed by <c>FinishAsync()</c> (which remains permitted), a second raw terminal write on
    /// <c>operation.Stream</c> is refused cleanly without triggering premature <c>AbandonAsync</c> /
    /// <c>RESET cancel</c> on WebSocket while the handler is still running, and without writing a second terminal
    /// frame on non-WebSocket transports.
    /// </summary>
    [Test]
    public async Task OtSes330_DuplicateRawTerminalWriteAfterEndIsRefusedWithoutPrematureResetOrSecondTerminal()
    {
        // Part 1: WebSocket transport — second raw END is refused cleanly with OperationCanceledException and
        // does not emit premature RESET cancel while the handler is still running.
        var wsHandler = new DuplicateRawEndHandler();
        await using var loop = await Loopback.StartAsync(wsHandler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await wsHandler.SecondAttempted.Bound().ConfigureAwait(false);

            Expect.That(
                wsHandler.SecondWriteException is OperationCanceledException,
                $"expected OperationCanceledException refusing second raw END on WebSocket, got {wsHandler.SecondWriteException?.GetType().Name ?? "no exception"}"
            );
            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
            Expect.That(
                stream.PeerReset is null,
                $"expected no premature RESET while handler is still running, got {stream.PeerReset}"
            );

            wsHandler.Release();
            await BudgetTests
                .WaitUntil(
                    () => stream.PeerReset == StreamResetCode.Cancel,
                    "client observes RESET cancel once handler returns"
                )
                .ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
                .ConfigureAwait(false);
        }
        finally
        {
            wsHandler.Release();
        }

        // Part 2: Non-WebSocket transport (MemoryDuplex / WebTransport) — second raw END is refused cleanly
        // without delivering a second terminal frame (OT-SES-330).
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new NamedTokens("member");
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport);
        var memHandler = new DuplicateRawEndHandler();
        await using var server = new SessionServer(
            pair.Server,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new DeskCatalog(),
            memHandler
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = "2.1",
                EnableAutoRefresh = false,
            },
            tokens.Provide
        );
        server.Start();
        try
        {
            await client.HandshakeAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            var memStream = await pair
                .Client.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await memStream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await memHandler.SecondAttempted.Bound().ConfigureAwait(false);

            Expect.That(
                memHandler.SecondWriteException is OperationCanceledException,
                $"expected OperationCanceledException refusing second raw END on MemoryDuplex, got {memHandler.SecondWriteException?.GetType().Name ?? "no exception"}"
            );
            memHandler.Release();
            await BudgetTests
                .WaitUntil(() => server.OpenOperations == 0, "operation task completed")
                .ConfigureAwait(false);

            var memFirst = Frames.Read(
                await memStream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(memFirst.Type == FrameType.End, $"expected END, got {memFirst.Type}");
            var memAfter = await memStream
                .ReadAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(
                memAfter.IsEmpty,
                $"expected no second terminal frame on MemoryDuplex, got {memAfter.Length} bytes"
            );
        }
        finally
        {
            memHandler.Release();
        }
    }

    /// <summary>
    /// Finding 4 (OT-SES-259, OT-SES-332): with <c>RejudgeDeadline &gt; TerminalWriteDeadline</c>, when a blocked write
    /// holds <c>live.WriteLock</c>, an unawaited <c>WriteEndAsync</c> queued behind it, and a demoting <c>REFRESH</c>
    /// claims the stream, <c>StopClientSendingAsync</c> timing out at <c>TerminalWriteDeadline</c> must not reset the
    /// stream <c>internal-error</c> before <c>RejudgeDeadline</c>; the re-judge still owns the ending.
    /// </summary>
    [Test]
    public async Task OtSes332_StopClientSendingDoesNotResetWhenRejudgeOwnsTheStream()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? stopTimerArmed = null;
        var rejudgeDeadline = TimeSpan.FromSeconds(20);
        var terminalDeadline = TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        Loopback? loopRef = null;
        var handler = new FireAndForgetEndHandler(
            entered.Task,
            onReturning: () => stopTimerArmed = loopRef!.Time.WhenTimerArmed(terminalDeadline)
        );
        await using var loop = await Loopback
            .StartAsync(handler, rejudgeDeadline: rejudgeDeadline)
            .ConfigureAwait(false);
        loopRef = loop;
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        var rejudgeWaiting = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var rejudgeFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeWaiting = () => rejudgeWaiting.TrySetResult();
        connected.Server.Server.OnRejudgeFinished = () => rejudgeFinished.TrySetResult();

        // Advance past RefreshMinIntervalSeconds before opening the stream so demoting REFRESH is allowed immediately.
        loop.Time.Advance(TimeSpan.FromSeconds(10));

        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.BlockNextOperationWrite = block;
        connected.Server.Server.OperationWriteEntered = entered;
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.Returned.Bound().ConfigureAwait(false);
            Expect.That(stopTimerArmed is not null, "stop timer waiter was not registered");
            await stopTimerArmed!.Bound().ConfigureAwait(false);

            // Start demoting REFRESH: RejudgeOneAsync calls StopAndCancel() and waits on live.WriteLock (20 s deadline).
            loop.Tokens.Next = "member-demoted";
            var refreshing = connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask();
            await rejudgeWaiting.Task.Bound().ConfigureAwait(false);

            // Advance 5 s (TerminalWriteDeadline expires while RejudgeDeadline still has 15 s left).
            loop.Time.Advance(terminalDeadline);
            Expect.That(
                !rejudgeFinished.Task.IsCompleted,
                "re-judge ended early before block was released"
            );

            // Release the blocked MESSAGE write: RejudgeOneAsync owns the ending and writes PROBLEM 403 (not RESET internal-error).
            block.TrySetResult();
            await refreshing.Bound().ConfigureAwait(false);
            await rejudgeFinished.Task.Bound().ConfigureAwait(false);

            var msg = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(msg.Type == FrameType.Message, $"expected MESSAGE, got {msg.Type}");
            var second = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(
                second.Type == FrameType.Problem,
                $"expected PROBLEM 403 from re-judge, got {second.Type} (PeerReset={stream.PeerReset})"
            );
            var problem = Frames.ReadProblem(second);
            Expect.That(
                problem.Status == 403,
                $"expected 403 Forbidden, got {problem.Status} {problem.Type}"
            );
        }
        finally
        {
            block.TrySetResult();
        }
    }

    /// <summary>
    /// Blocker 2a (OT-SES-330, OT-SES-332): when an unawaited <c>WriteEndAsync</c> is already in flight on the wire
    /// (<c>_terminalWriting == true</c>) and <c>StopClientSendingAsync</c> times out at <c>TerminalWriteDeadline</c>,
    /// it must defer to the in-flight terminal writer instead of resetting <c>internal-error</c>; once the terminal
    /// finishes, the client receives <c>END</c> followed by <c>RESET cancel</c>.
    /// </summary>
    [Test]
    public async Task OtSes330_StopClientSendingDefersToInFlightTerminalWriteAndStopsClientAfterItFinishes()
    {
        var gate = new TransportGate();
        Task? stopTimerArmed = null;
        var terminalDeadline = TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        Loopback? loopRef = null;
        var handler = new HeldEndThenReturnHandler(
            gate,
            onReturning: () => stopTimerArmed = loopRef!.Time.WhenTimerArmed(terminalDeadline)
        );
        await using var loop = await Loopback.StartAsync(handler, gate: gate).ConfigureAwait(false);
        loopRef = loop;
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        try
        {
            gate.Arm();
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.Returned.Bound().ConfigureAwait(false);
            Expect.That(stopTimerArmed is not null, "stop timer waiter was not registered");
            await stopTimerArmed!.Bound().ConfigureAwait(false);

            // Expire StopClientSendingAsync's 5 s lock wait while WriteEndAsync is in flight on the wire.
            loop.Time.Advance(terminalDeadline);
            await BudgetTests
                .WaitUntil(
                    () => connected.Server.Server.OpenOperations == 0,
                    "StopClientSendingAsync timed out and deferred to WriteEndAsync"
                )
                .ConfigureAwait(false);
            gate.Release();
            await handler.EndTask!.Bound().ConfigureAwait(false);

            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
            await BudgetTests
                .WaitUntil(
                    () => stream.PeerReset is not null,
                    "client observes server stop-sending reset"
                )
                .ConfigureAwait(false);
            Expect.That(
                stream.PeerReset == StreamResetCode.Cancel,
                $"expected RESET cancel after END, got {stream.PeerReset}"
            );
            await BudgetTests
                .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Blocker 2b (OT-SES-259, OT-SES-330): when <c>StopClientSendingAsync</c> times out while a non-terminal write
    /// holds <c>live.WriteLock</c> and claims <c>ResetInternalError</c>, it atomically marks the stream ended/claimed
    /// and cancels the call token so neither a queued <c>WriteEndAsync</c> nor a later demoting <c>REFRESH</c> can
    /// emit a second ending.
    /// </summary>
    [Test]
    public async Task OtSes330_StopClientSendingTimeoutClaimBlocksQueuedTerminalAndLaterRejudge()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TransportGate();
        Task? stopTimerArmed = null;
        var terminalDeadline = TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        Loopback? loopRef = null;
        var handler = new FireAndForgetEndHandler(
            entered.Task,
            onReturning: () => stopTimerArmed = loopRef!.Time.WhenTimerArmed(terminalDeadline)
        );
        await using var loop = await Loopback.StartAsync(handler, gate: gate).ConfigureAwait(false);
        loopRef = loop;
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.BlockNextOperationWrite = block;
        connected.Server.Server.OperationWriteEntered = entered;
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.Returned.Bound().ConfigureAwait(false);
            Expect.That(stopTimerArmed is not null, "stop timer waiter was not registered");
            await stopTimerArmed!.Bound().ConfigureAwait(false);

            // Hold the RESET internal-error frame on the wire so no peer RESET bounces back to trigger OnPeerReset,
            // and fire only StopClientSendingAsync's deadline timer (the later-armed 5 s timer) before WriteEndAsync's.
            gate.Arm();
            Expect.That(
                loop.Time.FireLastTimerDueIn(terminalDeadline),
                "StopClientSendingAsync deadline timer was not armed"
            );
            await gate.Holding.Bound().ConfigureAwait(false);

            // TryHandleStopClientTimeout must have atomically claimed ServerEnded/_terminalClaimed and cancelled CallCts.
            Expect.That(
                handler.CallCancelled.IsCompleted,
                "StopClientSendingAsync timeout claim did not cancel CallCts"
            );

            // Release the blocked MESSAGE write while RESET internal-error is still held: queued WriteEndAsync must be refused.
            block.TrySetResult();
            var endRefused = false;
            try
            {
                await handler.EndTask!.Bound().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                endRefused = true;
            }

            Expect.That(endRefused, "queued WriteEndAsync was not refused after timeout claim");

            gate.Release();
            await BudgetTests
                .WaitUntil(
                    () => stream.PeerReset == StreamResetCode.InternalError,
                    "client observes RESET internal-error"
                )
                .ConfigureAwait(false);

            var after = await stream
                .ReadAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(
                after.IsEmpty,
                $"expected no terminal frame after RESET internal-error, got {after.Length} bytes"
            );
        }
        finally
        {
            block.TrySetResult();
            gate.Release();
        }

        // Part 2 (Should #4): while the claimed stream's RESET internal-error is held (so stream 1 stays in _live)
        // without blocking stream 0 (REFRESHED), run a demoting REFRESH alongside a second demoted stream whose
        // OnRejudgeFinished acts as the completion barrier for RejudgeLiveAsync, proving stream 1 is skipped.
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new NamedTokens("member");
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket);
        var holdReset = new HoldingResetSession(pair.Server);
        var memEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var memBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? memStopTimerArmed = null;
        var memHandler = new ClaimedAndSecondBoardHandler(
            memEntered.Task,
            onFirstReturning: () => memStopTimerArmed = time.WhenTimerArmed(terminalDeadline)
        );
        await using var server = new SessionServer(
            holdReset,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new DeskCatalog(),
            memHandler
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = "2.1",
                EnableAutoRefresh = false,
            },
            tokens.Provide
        );
        var memBeforeRejudge = 0;
        var memRejudgeWaiting = 0;
        var memTerminalWrite = 0;
        var secondRejudgeFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        server.BeforeRejudgeEntry = () => Interlocked.Increment(ref memBeforeRejudge);
        server.OnRejudgeWaiting = () => Interlocked.Increment(ref memRejudgeWaiting);
        server.OnTerminalWriteWaiting = () => Interlocked.Increment(ref memTerminalWrite);
        server.OnRejudgeFinished = () => secondRejudgeFinished.TrySetResult();
        server.BlockNextOperationWrite = memBlock;
        server.OperationWriteEntered = memEntered;
        server.Start();
        try
        {
            await client.HandshakeAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            time.Advance(TimeSpan.FromSeconds(10));

            // Stream 1: non-terminal MESSAGE blocked on memBlock, queued WriteEndAsync, StopClientSendingAsync times out.
            var stream1 = await pair
                .Client.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream1
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await memHandler.FirstReturned.Bound().ConfigureAwait(false);
            Expect.That(memStopTimerArmed is not null, "stop timer waiter was not registered");
            await memStopTimerArmed!.Bound().ConfigureAwait(false);

            // Stream 2: open long-lived demoted board stream to act as the RejudgeLiveAsync completion barrier.
            var stream2 = await pair
                .Client.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream2
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await memHandler.SecondStarted.Bound().ConfigureAwait(false);

            // Fire StopClientSendingAsync's 5 s timer; stream 1's ResetAsync(InternalError) is held so stream 1 stays in _live.
            Expect.That(
                time.FireLastTimerDueIn(terminalDeadline),
                "StopClientSendingAsync deadline timer was not armed"
            );
            await holdReset.ResetHolding.Bound().ConfigureAwait(false);
            Expect.That(
                server.LiveCount == 2,
                $"expected both streams still in _live while RESET is held, got {server.LiveCount}"
            );

            // Run demoting REFRESH while stream 1 is still in _live: RejudgeLiveAsync must skip stream 1 and re-judge only stream 2.
            tokens.Next = "member-demoted";
            await client
                .RefreshAuthenticationAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await secondRejudgeFinished.Task.Bound().ConfigureAwait(false);

            Expect.That(
                Volatile.Read(ref memBeforeRejudge) == 1,
                $"expected BeforeRejudgeEntry once (stream 2 only), got {Volatile.Read(ref memBeforeRejudge)}"
            );
            Expect.That(
                Volatile.Read(ref memRejudgeWaiting) == 1,
                $"expected OnRejudgeWaiting once (stream 2 only), got {Volatile.Read(ref memRejudgeWaiting)}"
            );
            Expect.That(
                Volatile.Read(ref memTerminalWrite) == 1,
                $"expected OnTerminalWriteWaiting once (stream 2 only), got {Volatile.Read(ref memTerminalWrite)}"
            );

            holdReset.ReleaseReset();
            await BudgetTests
                .WaitUntil(
                    () => stream1.PeerReset == StreamResetCode.InternalError,
                    "stream 1 receives RESET internal-error"
                )
                .ConfigureAwait(false);
            memBlock.TrySetResult();
            var stream1After = await stream1
                .ReadAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(
                stream1After.IsEmpty,
                $"expected no terminal frame on stream 1, got {stream1After.Length} bytes"
            );
        }
        finally
        {
            memBlock.TrySetResult();
            holdReset.ReleaseReset();
        }
    }

    /// <summary>
    /// Round-5 Blocker 1a (OT-SES-330, OT-SES-332): a duplicate <c>WriteEndAsync</c> after the first
    /// <c>WriteEndAsync</c> already completed must be refused without abandoning the stream, so
    /// <c>StopClientSendingAsync</c> still sends <c>RESET cancel</c> and removes the stream from routing.
    /// </summary>
    [Test]
    public async Task OtSes332_DuplicateWriteEndAfterFirstCompletesStillStopsClientSending()
    {
        var handler = new DuplicateWriteEndHandler();
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;

        var stream = await connected
            .Client.Transport.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var first = Frames.Read(
            await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
        );
        Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
        await BudgetTests
            .WaitUntil(
                () => stream.PeerReset == StreamResetCode.Cancel,
                "duplicate WriteEndAsync must not prevent RESET cancel"
            )
            .ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Round-5 Blocker 1b (OT-SES-330, OT-SES-332): a queued <c>WriteEndAsync</c> cancelled on <c>WriteLock</c> after
    /// the first terminal already completed must still deliver <c>RESET cancel</c> (via the non-discarded abandon path)
    /// and remove the stream from routing.
    /// </summary>
    [Test]
    public async Task OtSes332_QueuedSecondWriteEndCancelledAfterFirstCompletesStillStopsClientSending()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new NamedTokens("member");
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket);
        var recording = new HoldingFinishSession(pair.Server);
        using var secondCts = new CancellationTokenSource();
        var handler = new DirectEndThenHeldFinishAndCancelledWriteEndHandler(recording, secondCts);
        await using var server = new SessionServer(
            recording,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new DeskCatalog(),
            handler
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = "2.1",
                EnableAutoRefresh = false,
            },
            tokens.Provide
        );
        server.Start();
        try
        {
            await client.HandshakeAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            var stream = await pair
                .Client.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.SecondCancelled.Bound().ConfigureAwait(false);
            recording.ReleaseFinish();
            await BudgetTests
                .WaitUntil(() => server.OpenOperations == 0, "operation task completed")
                .ConfigureAwait(false);

            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
            Expect.That(
                stream.PeerReset == StreamResetCode.Cancel,
                $"expected RESET cancel after cancelled queued WriteEndAsync, got {stream.PeerReset}"
            );
            Expect.That(
                recording.StopSendings.TryPeek(out var code) && code == StreamResetCode.Cancel,
                $"expected StopSendingAsync(Cancel), got [{string.Join(", ", recording.StopSendings)}]"
            );
        }
        finally
        {
            recording.ReleaseFinish();
        }
    }

    /// <summary>
    /// Round-5 Should #2 (OT-SES-332): if <c>HandlerEnded</c> flips to <see langword="true"/> between
    /// <c>RunOperationAsync</c>'s check and <c>TryClaimIdleTerminal()</c>, <c>WriteEndOnceAsync</c> returns
    /// <see langword="false"/> and <c>RunOperationAsync</c> falls back to <c>StopClientSendingAsync</c> so
    /// <c>RESET cancel</c> is sent and the stream leaves routing.
    /// </summary>
    [Test]
    public async Task OtSes332_HandlerEndedBetweenRunOperationCheckAndTryClaimIdleTerminalStillStopsClientSending()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BlockedDirectStreamEndHandler(entered.Task);
        await using var loop = await Loopback.StartAsync(handler).ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;

        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.BlockNextOperationWrite = block;
        connected.Server.Server.OperationWriteEntered = entered;
        connected.Server.Server.BeforeIdleTerminalClaim = () =>
        {
            // Release the direct stream END write so HandlerEnded becomes true right before TryClaimIdleTerminal().
            block.TrySetResult();
            if (!handler.EndWriteTask!.Wait(TestBounds.Limit))
            {
                throw new TimeoutException("direct stream END write did not finish");
            }
        };
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);

            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
            await BudgetTests
                .WaitUntil(
                    () => stream.PeerReset == StreamResetCode.Cancel,
                    "RunOperationAsync fallback sent RESET cancel after HandlerEnded TOCTOU"
                )
                .ConfigureAwait(false);
            await BudgetTests
                .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
                .ConfigureAwait(false);
        }
        finally
        {
            block.TrySetResult();
        }
    }

    /// <summary>
    /// Round-5 Should #3 (OT-SES-330, OT-SES-332): <c>operation.Stream.ResetAsync(TooLarge)</c> followed by a caught
    /// <c>WriteEndAsync</c> must not emit a spurious <c>StopSendingAsync(Cancel)</c> on a transport reporting
    /// <c>SessionTransportKind.WebSocket</c>.
    /// </summary>
    [Test]
    public async Task OtSes330_HandlerResetFollowedByCaughtWriteEndDoesNotEmitSpuriousStopSendingCancel()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new NamedTokens("member");
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket);
        var recording = new RecordingNoHoldSession(pair.Server);
        var handler = new ResetTooLargeThenCaughtWriteEndHandler();
        await using var server = new SessionServer(
            recording,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new DeskCatalog(),
            handler
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = "2.1",
                EnableAutoRefresh = false,
            },
            tokens.Provide
        );
        server.Start();

        await client.HandshakeAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        var stream = await pair
            .Client.OpenStreamAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Board(), CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await handler.Done.Bound().ConfigureAwait(false);
        await BudgetTests
            .WaitUntil(() => server.OpenOperations == 0, "operation task completed")
            .ConfigureAwait(false);

        Expect.That(
            recording.StopSendings.IsEmpty,
            $"expected no spurious StopSendingAsync(Cancel) after handler ResetAsync(TooLarge), got [{string.Join(", ", recording.StopSendings)}]"
        );
        Expect.That(
            stream.PeerReset == StreamResetCode.TooLarge,
            $"expected TooLarge preserved, got {stream.PeerReset}"
        );
    }

    /// <summary>
    /// Round-4 Blocker 1 (OT-SES-259, OT-SES-330): when <c>WriteProblemOnceAsync</c> has already claimed
    /// <c>_terminalClaimed</c> via <c>TryClaimIdleTerminal()</c> and is waiting on <c>live.WriteLock</c> behind an
    /// unawaited <c>WriteMessageAsync</c>, a concurrent <c>RejudgeOneAsync</c> hitting <c>RejudgeDeadline</c> must not
    /// hijack the stream with <c>RESET cancel</c>; the committed <c>PROBLEM 500</c> is delivered when the write clears.
    /// Uses an authorizer demote so <c>BeforeRejudgeEntry</c> runs before <c>Stopping</c> (role demote cancels earlier).
    /// </summary>
    [Test]
    public async Task OtSes330_RejudgeDeadlineDoesNotHijackClaimedTerminalWithResetCancel()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var rejudgeDeadline = TimeSpan.FromSeconds(2);
        var terminalDeadline = TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        var handler = new BlockedMessageThenThrowHandler(entered.Task, releaseHandler.Task);
        await using var loop = await Loopback
            .StartAsync(
                handler,
                rejudgeDeadline: rejudgeDeadline,
                authorizer: new RejudgeDenyAuthorizer()
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        var rejudgeWaiting = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var rejudgeFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeWaiting = () => rejudgeWaiting.TrySetResult();
        connected.Server.Server.OnRejudgeFinished = () => rejudgeFinished.TrySetResult();

        // Before AuthorizeAsync / StopAndCancel: let the handler throw so WriteProblemOnceAsync claims
        // _terminalClaimed and queues on live.WriteLock with its 5 s TerminalWriteDeadline.
        connected.Server.Server.BeforeRejudgeEntry = () =>
        {
            var terminalArmed = loop.Time.WhenTimerArmed(terminalDeadline);
            releaseHandler.TrySetResult();
            if (!terminalArmed.Wait(TestBounds.Limit))
            {
                throw new TimeoutException("WriteProblemOnceAsync did not arm its deadline");
            }
        };

        var block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connected.Server.Server.BlockNextOperationWrite = block;
        connected.Server.Server.OperationWriteEntered = entered;
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.WriteEntered.Bound().ConfigureAwait(false);

            loop.Time.Advance(TimeSpan.FromSeconds(10));
            loop.Tokens.Next = "member-demoted";
            var rejudgeArmed = loop.Time.WhenTimerArmed(rejudgeDeadline);
            var refreshing = connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask();
            await rejudgeWaiting.Task.Bound().ConfigureAwait(false);
            await rejudgeArmed.Bound().ConfigureAwait(false);

            // RejudgeDeadline (2 s) expires while WriteProblemOnceAsync still owns the claimed terminal (3 s left).
            loop.Time.Advance(rejudgeDeadline);
            await refreshing.Bound().ConfigureAwait(false);
            await rejudgeFinished.Task.Bound().ConfigureAwait(false);

            // Release the blocked MESSAGE write: WriteProblemOnceAsync must deliver PROBLEM 500 (not hijacked by RESET cancel).
            block.TrySetResult();
            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.Message, $"expected MESSAGE, got {first.Type}");
            var second = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(
                second.Type == FrameType.Problem,
                $"expected committed PROBLEM 500, got {second.Type} (PeerReset={stream.PeerReset})"
            );
            var problem = Frames.ReadProblem(second);
            Expect.That(
                problem.Status == 500,
                $"expected 500 InternalError, got {problem.Status} {problem.Type}"
            );
        }
        finally
        {
            releaseHandler.TrySetResult();
            block.TrySetResult();
        }
    }

    /// <summary>
    /// Round-4 Should 2a (OT-SES-259, OT-SES-332): when <c>StopClientSendingAsync</c> defers its client stop to an
    /// in-flight <c>WriteEndAsync</c> (<c>_stopClientAfterTerminal == true</c>) and a concurrent abandoned terminal
    /// write subsequently calls <c>ResetAbandonedAsync()</c> (<c>InternalError</c>), finishing the in-flight
    /// <c>WriteEndAsync</c> must not clobber <c>InternalError</c> with a deferred <c>StopSendingAsync(Cancel)</c>.
    /// </summary>
    [Test]
    public async Task OtSes332_DeferredCancelDoesNotClobberResetAbandonedInternalError()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new NamedTokens("member");
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket);
        var recording = new HoldingWriteSession(pair.Server);
        var terminalDeadline = TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        using var secondWriteCts = new CancellationTokenSource();
        Task? stopTimerArmed = null;
        var handler = new HeldEndWithSecondQueuedEndHandler(
            recording,
            secondWriteCts.Token,
            onReturning: () => stopTimerArmed = time.WhenTimerArmed(terminalDeadline)
        );
        await using var server = new SessionServer(
            recording,
            new SessionOptions { TimeProvider = time },
            new FixtureValidator(),
            new DeskCatalog(),
            handler
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                TimeProvider = time,
                CatalogVersion = "2.1",
                EnableAutoRefresh = false,
            },
            tokens.Provide
        );
        server.Start();
        try
        {
            await client.HandshakeAsync(CancellationToken.None).Bound().ConfigureAwait(false);
            var stream = await pair
                .Client.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.Returned.Bound().ConfigureAwait(false);
            Expect.That(stopTimerArmed is not null, "stop timer waiter was not registered");
            await stopTimerArmed!.Bound().ConfigureAwait(false);

            // Fire only StopClientSendingAsync's 5 s timer so it defers Cancel (_stopClientAfterTerminal = true)
            // while EndTask1 is still in flight on the wire (_terminalWriting == true).
            Expect.That(
                time.FireLastTimerDueIn(terminalDeadline),
                "StopClientSendingAsync deadline timer was not armed"
            );
            await BudgetTests
                .WaitUntil(
                    () => server.OpenOperations == 0,
                    "StopClientSendingAsync timed out and deferred to EndTask1"
                )
                .ConfigureAwait(false);

            // Cancel the queued second terminal write so WriteTerminalCoreAsync calls ResetAbandonedAsync (InternalError).
            await secondWriteCts.CancelAsync().ConfigureAwait(false);
            var secondFailed = false;
            try
            {
                await handler.SecondTerminalTask!.Bound().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                secondFailed = true;
            }

            Expect.That(
                secondFailed,
                "second terminal write did not cancel into ResetAbandonedAsync"
            );
            Expect.That(
                stream.PeerReset == StreamResetCode.InternalError,
                $"expected InternalError from ResetAbandonedAsync, got {stream.PeerReset}"
            );

            // Release the held END write: CompleteTerminalWriteAndTakeDeferredClientStop must see _abandoned and emit no Cancel.
            recording.ReleaseWrite();
            await handler.TerminalTask!.Bound().ConfigureAwait(false);
            Expect.That(
                recording.StopSendings.IsEmpty,
                $"expected no deferred StopSendingAsync after ResetAbandonedAsync, got [{string.Join(", ", recording.StopSendings)}]"
            );
            Expect.That(
                stream.PeerReset == StreamResetCode.InternalError,
                $"expected InternalError preserved, got {stream.PeerReset}"
            );
        }
        finally
        {
            recording.ReleaseWrite();
        }
    }

    /// <summary>
    /// Round-4 Should 2b (OT-SES-259, OT-SES-332): when an in-flight <c>WriteProblemAsync(PayloadTooLarge)</c>
    /// (<c>StreamResetCode.TooLarge</c>) is abandoned by <c>ResetAbandonedAsync()</c>, finishing the write must not
    /// emit <c>StopSendingAsync(TooLarge)</c> over <c>InternalError</c>; and when not abandoned, a timed-out
    /// <c>StopClientSendingAsync</c> preserves <c>PROBLEM 413</c> + <c>TooLarge</c> rather than clobbering it with
    /// <c>Cancel</c>.
    /// </summary>
    [Test]
    public async Task OtSes332_Problem413TooLargeDoesNotClobberResetAbandonedInternalErrorAndPreservesTooLarge()
    {
        // Part 1: ResetAbandonedAsync during held PROBLEM 413 must not be clobbered by StopSendingAsync(TooLarge).
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokens = new NamedTokens("member");
        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket);
        var recording = new HoldingWriteSession(pair.Server);
        var rejudgeDeadline = TimeSpan.FromSeconds(2);
        var handler = new HeldMemoryProblem413Handler(recording);
        await using (
            var server = new SessionServer(
                recording,
                new SessionOptions { TimeProvider = time, RejudgeDeadline = rejudgeDeadline },
                new FixtureValidator(),
                new DeskCatalog(),
                handler
            )
        )
        await using (
            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    TimeProvider = time,
                    CatalogVersion = "2.1",
                    EnableAutoRefresh = false,
                },
                tokens.Provide
            )
        )
        {
            var rejudgeWaiting = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var rejudgeFinished = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            server.OnRejudgeWaiting = () => rejudgeWaiting.TrySetResult();
            server.OnRejudgeFinished = () => rejudgeFinished.TrySetResult();
            server.Start();
            try
            {
                await client.HandshakeAsync(CancellationToken.None).Bound().ConfigureAwait(false);
                time.Advance(TimeSpan.FromSeconds(10));
                var stream = await pair
                    .Client.OpenStreamAsync(CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                await stream
                    .WriteAsync(Frames.Board(), CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                await handler.Returned.Bound().ConfigureAwait(false);

                tokens.Next = "member-demoted";
                var rejudgeArmed = time.WhenTimerArmed(rejudgeDeadline);
                var refreshing = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
                await rejudgeWaiting.Task.Bound().ConfigureAwait(false);
                await rejudgeArmed.Bound().ConfigureAwait(false);
                time.Advance(rejudgeDeadline);
                await refreshing.Bound().ConfigureAwait(false);
                await rejudgeFinished.Task.Bound().ConfigureAwait(false);

                recording.ReleaseWrite();
                await handler.TerminalTask!.Bound().ConfigureAwait(false);
                Expect.That(
                    recording.StopSendings.IsEmpty,
                    $"expected no StopSendingAsync(TooLarge) after ResetAbandonedAsync, got [{string.Join(", ", recording.StopSendings)}]"
                );
                Expect.That(
                    stream.PeerReset == StreamResetCode.InternalError,
                    $"expected InternalError preserved, got {stream.PeerReset}"
                );
            }
            finally
            {
                recording.ReleaseWrite();
            }
        }

        // Part 2: Without abandonment, StopClientSendingAsync timing out during held PROBLEM 413 preserves TooLarge.
        var gate = new TransportGate();
        Task? stopTimerArmed = null;
        var terminalDeadline = TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineSeconds);
        Loopback? loopRef = null;
        var wsHandler = new HeldProblem413ThenReturnHandler(
            gate,
            onReturning: () => stopTimerArmed = loopRef!.Time.WhenTimerArmed(terminalDeadline)
        );
        await using var loop = await Loopback
            .StartAsync(wsHandler, gate: gate)
            .ConfigureAwait(false);
        loopRef = loop;
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        try
        {
            gate.Arm();
            var wsStream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await wsStream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await wsHandler.Returned.Bound().ConfigureAwait(false);
            Expect.That(stopTimerArmed is not null, "stop timer waiter was not registered");
            await stopTimerArmed!.Bound().ConfigureAwait(false);

            loop.Time.Advance(terminalDeadline);
            await BudgetTests
                .WaitUntil(
                    () => connected.Server.Server.OpenOperations == 0,
                    "StopClientSendingAsync timed out and deferred to WriteProblemAsync"
                )
                .ConfigureAwait(false);
            gate.Release();
            try
            {
                await wsHandler.ProblemTask!.Bound().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // bounded already expired when StopSendingAsync(TooLarge) detached its RESET.
            }

            var first = Frames.Read(
                await wsStream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.Problem, $"expected PROBLEM 413, got {first.Type}");
            var problem = Frames.ReadProblem(first);
            Expect.That(problem.Status == 413, $"expected 413, got {problem.Status}");
            await BudgetTests
                .WaitUntil(
                    () => wsStream.PeerReset is not null,
                    "client observes server stop-sending reset after PROBLEM 413"
                )
                .ConfigureAwait(false);
            Expect.That(
                wsStream.PeerReset == StreamResetCode.TooLarge,
                $"expected RESET too-large preserved, got {wsStream.PeerReset}"
            );
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Should 3 (OT-SES-259, OT-SES-330, OT-SES-332): when a handler writes <c>END</c> directly on
    /// <c>operation.Stream</c> and hangs past <c>RejudgeDeadline</c> on a demoting <c>REFRESH</c> with the client's
    /// direction open, re-judge must not reset <c>internal-error</c>, must stop client sending with <c>RESET cancel</c>,
    /// and must remove the stream from routing.
    /// </summary>
    [Test]
    public async Task OtSes332_HandlerDirectEndHangingPastRejudgeDeadlineDoesNotResetInternalErrorAndStopsClientSending()
    {
        var handler = new DirectEndHangPastCancelHandler();
        var rejudgeDeadline = TimeSpan.FromSeconds(5);
        await using var loop = await Loopback
            .StartAsync(handler, rejudgeDeadline: rejudgeDeadline)
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;
        var rejudgeWaiting = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var rejudgeFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeWaiting = () => rejudgeWaiting.TrySetResult();
        connected.Server.Server.OnRejudgeFinished = () => rejudgeFinished.TrySetResult();
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.EndWritten.Bound().ConfigureAwait(false);

            loop.Time.Advance(TimeSpan.FromSeconds(10));
            loop.Tokens.Next = "member-demoted";
            var deadlineArmed = loop.Time.WhenTimerArmed(rejudgeDeadline);
            var refreshing = connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask();
            await rejudgeWaiting.Task.Bound().ConfigureAwait(false);
            await deadlineArmed.Bound().ConfigureAwait(false);

            // Handler ignores cancellation and hangs past RejudgeDeadline after writing END directly.
            loop.Time.Advance(rejudgeDeadline);
            await refreshing.Bound().ConfigureAwait(false);
            await rejudgeFinished.Task.Bound().ConfigureAwait(false);

            var first = Frames.Read(
                await stream.ReadAsync(CancellationToken.None).Bound().ConfigureAwait(false)
            );
            Expect.That(first.Type == FrameType.End, $"expected END, got {first.Type}");
            await BudgetTests
                .WaitUntil(
                    () => stream.PeerReset is not null,
                    "client observes server reset after rejudge timeout"
                )
                .ConfigureAwait(false);
            Expect.That(
                stream.PeerReset == StreamResetCode.Cancel,
                $"expected RESET cancel (no RESET internal-error), got {stream.PeerReset}"
            );
            await BudgetTests
                .WaitUntil(() => duplex.RoutedStreams == 0, "the stream leaves the routing table")
                .ConfigureAwait(false);
        }
        finally
        {
            handler.Release();
        }
    }

    /// <summary>
    /// R4 S1 / R1 S2 (OT-SES-332): when the re-judge <c>bound</c> fires after a handler-owned terminal
    /// <c>END</c> (<c>HandlerEnded</c>), <c>StopWebSocketClientSendingAsync</c> must still write
    /// <c>RESET cancel</c> with the session token (not the cancelled <c>bound.Token</c>). A
    /// <see cref="TransportGate"/> holds that write so a reverted <c>bound.Token</c> path completes
    /// <c>OnRejudgeFinished</c> while the gate is still armed.
    /// </summary>
    [Test]
    public async Task OtSes332_StopSendingAfterRejudgeDeadlineWithCancelledBoundStillResetsCancel()
    {
        var rejudgeDeadline = TimeSpan.FromSeconds(5);
        var handler = new DirectEndHangPastCancelHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback
            .StartAsync(handler, gate: gate, rejudgeDeadline: rejudgeDeadline)
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var rejudgeWaiting = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var rejudgeFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeWaiting = () => rejudgeWaiting.TrySetResult();
        connected.Server.Server.OnRejudgeFinished = () => rejudgeFinished.TrySetResult();
        try
        {
            var stream = await connected
                .Client.Transport.OpenStreamAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await stream
                .WriteAsync(Frames.Board(), CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            await handler.EndWritten.Bound().ConfigureAwait(false);

            loop.Time.Advance(TimeSpan.FromSeconds(10));
            loop.Tokens.Next = "member-demoted";
            var deadlineArmed = loop.Time.WhenTimerArmed(rejudgeDeadline);
            var refreshing = connected
                .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
                .AsTask();
            await rejudgeWaiting.Task.Bound().ConfigureAwait(false);
            await deadlineArmed.Bound().ConfigureAwait(false);

            // Hold RESET cancel on the wire so a reverted bound.Token would finish rejudge early.
            gate.Arm();
            loop.Time.Advance(rejudgeDeadline);
            await gate.Holding.Bound().ConfigureAwait(false);
            Expect.That(
                !rejudgeFinished.Task.IsCompleted,
                "rejudge finished while RESET cancel was still held (bound.Token leaked into StopSending)"
            );
            gate.Release();
            await refreshing.Bound().ConfigureAwait(false);
            await rejudgeFinished.Task.Bound().ConfigureAwait(false);

            await BudgetTests
                .WaitUntil(
                    () => stream.PeerReset is not null,
                    "client observes RESET cancel after cancelled bound"
                )
                .ConfigureAwait(false);
            Expect.That(
                stream.PeerReset == StreamResetCode.Cancel,
                $"expected RESET cancel after cancelled bound, got {stream.PeerReset}"
            );
        }
        finally
        {
            gate.Release();
            handler.Release();
        }
    }

    /// <summary>
    /// ws-cancel-does-not-abandon-a-frame-on-the-wire: a server stream has written two messages. The first is on the wire and
    /// not taken, the second has not started, and the client cancels the call. The frame on the wire is not abandoned: once
    /// the transport takes bytes again the server writes it whole, discards the second message, and answers the RESET for
    /// that stream alone; the session goes on and serves the next call (OT-SES-943, OT-SES-920).
    /// </summary>
    [Test]
    public async Task OtSes943_ACancelFinishesTheFrameOnTheWireDiscardsTheNextAndEndsOnlyThatStream()
    {
        var two = new TwoMessageHandler();
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(two, gate: gate).ConfigureAwait(false);
        await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
        using var bound = new CancellationTokenSource(TestBounds.Limit);
        try
        {
            gate.Arm();
            await raw.SendBinaryAsync(Frames.SocketMessage(1, Frames.Board()), bound.Token)
                .ConfigureAwait(false);
            await gate.Holding.Bound().ConfigureAwait(false);
            await two.BothWritesIssued.Bound().ConfigureAwait(false);

            await raw.SendBinaryAsync(
                    Frames.SocketMessage(1, Frames.Reset(StreamResetCode.Cancel)),
                    bound.Token
                )
                .ConfigureAwait(false);

            // The server has read the RESET, and the frame is still on the wire: it is not cut for the cancel.
            await two.CallCancelled.Bound().ConfigureAwait(false);
            gate.Release();

            // The frame on the wire, whole, then the answer to the RESET; the second message was never written.
            var message = ReadMessage(
                await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
            );
            Expect.That(
                message is { Id: 1, Frame.Type: FrameType.Message }
                    && message.Frame.Payload.Length == 64,
                $"the first frame was {message.Frame.Type} on {message.Id}"
            );
            var reset = ReadMessage(
                await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
            );
            Expect.That(
                reset is { Id: 1, Frame.Type: FrameType.Reset } && reset.Frame.ResetCode is 0,
                $"the second frame was {reset.Frame.Type} on {reset.Id}"
            );

            // The session goes on: the next call is served, and nothing of the second message came before it.
            await raw.SendBinaryAsync(Frames.SocketMessage(2, Frames.Get()), bound.Token)
                .ConfigureAwait(false);
            await raw.SendBinaryAsync(Frames.SocketMessage(2, Frames.End()), bound.Token)
                .ConfigureAwait(false);
            var served = ReadMessage(
                await raw.ReceiveBinaryAsync(bound.Token).ConfigureAwait(false)
            );
            Expect.That(
                served is { Id: 2, Frame.Type: FrameType.Message },
                $"the next frame was {served.Frame.Type} on {served.Id}"
            );
            Expect.That(!two.SecondWasWritten, "the second message was written");
        }
        finally
        {
            gate.Release();
        }
    }

    private static (ulong Id, SessionFrame Frame) ReadMessage(byte[] message)
    {
        var reason = WebsocketMessage.TryRead(
            message,
            SessionLimits.MessagePayload,
            out var id,
            out var frame
        );
        Expect.That(reason == FrameReason.None && frame is not null, $"message {reason}");
        return (id, frame!);
    }

    /// <summary>Writes two messages of <c>v1/boards/open/{id}</c> without waiting between them: the second waits behind the first.</summary>
    private sealed class TwoMessageHandler : IOperationHandler
    {
        private readonly TaskCompletionSource _both = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _cancelled = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _secondWritten;

        internal Task BothWritesIssued => _both.Task;

        /// <summary>Completes when the token of the call is cancelled: the server has read the RESET of the client.</summary>
        internal Task CallCancelled => _cancelled.Task;

        internal bool SecondWasWritten => Volatile.Read(ref _secondWritten) != 0;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            if (operation.Operation.Key != "v1/boards/open/{id}")
            {
                await new ItemHandler()
                    .HandleAsync(operation, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await using var observed = cancellationToken.Register(() => _cancelled.TrySetResult());
            var payload = new byte[64];
            var first = operation.WriteMessageAsync(payload, cancellationToken).AsTask();
            var second = operation.WriteMessageAsync(payload, cancellationToken).AsTask();
            _both.TrySetResult();
            try
            {
                await first.ConfigureAwait(false);
                await second.ConfigureAwait(false);
                Volatile.Write(ref _secondWritten, 1);
            }
            catch (OperationCanceledException)
            {
                // The stream was cancelled: the second message is discarded.
            }
        }
    }

    /// <summary>Writes the <c>END</c> of the call at once and returns, before the client ends its own direction.</summary>
    private sealed class EndAtOnceHandler : IOperationHandler
    {
        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        ) => await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class DirectStreamEndHandler : IOperationHandler
    {
        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation
                .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                .ConfigureAwait(false);
            await operation.Stream.FinishAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class EndThenThrowHandler : IOperationHandler
    {
        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("after end");
        }
    }

    private sealed class DirectEndWaitForCancelHandler : IOperationHandler
    {
        private readonly TaskCompletionSource _endWritten = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task EndWritten => _endWritten.Task;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation
                .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                .ConfigureAwait(false);
            await operation.Stream.FinishAsync(cancellationToken).ConfigureAwait(false);
            _endWritten.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Return normally after the demoting refresh cancels the call.
            }
        }
    }

    private sealed class DirectEndHangPastCancelHandler : IOperationHandler
    {
        private readonly TaskCompletionSource _endWritten = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task EndWritten => _endWritten.Task;

        internal void Release() => _release.TrySetResult();

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation
                .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                .ConfigureAwait(false);
            await operation.Stream.FinishAsync(cancellationToken).ConfigureAwait(false);
            _endWritten.TrySetResult();
            await _release.Task.ConfigureAwait(false);
        }
    }

    private sealed class HeldEndThenReturnHandler(TransportGate gate, Action? onReturning = null)
        : IOperationHandler
    {
        private readonly TaskCompletionSource _returned = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Returned => _returned.Task;

        internal Task? EndTask { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            EndTask = operation.WriteEndAsync(CancellationToken.None).AsTask();
            await gate.Holding.Bound().ConfigureAwait(false);
            onReturning?.Invoke();
            _returned.TrySetResult();
        }
    }

    private sealed class FireAndForgetEndHandler(Task writeEntered, Action? onReturning = null)
        : IOperationHandler
    {
        private readonly TaskCompletionSource _returned = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _cancelled = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Returned => _returned.Task;

        internal Task CallCancelled => _cancelled.Task;

        internal Task? EndTask { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.Register(() => _cancelled.TrySetResult());
            _ = operation.WriteMessageAsync(new byte[16], CancellationToken.None).AsTask();
            await writeEntered.Bound().ConfigureAwait(false);
            EndTask = operation.WriteEndAsync(CancellationToken.None).AsTask();
            onReturning?.Invoke();
            _returned.TrySetResult();
        }
    }

    /// <summary>Allows the OPEN; denies every later call (refresh re-judge).</summary>
    private sealed class RejudgeDenyAuthorizer : IOpenTransportAuthorizer
    {
        private int _calls;

        public ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            _ = principal;
            _ = operation;
            _ = cancellationToken;
            return ValueTask.FromResult(Interlocked.Increment(ref _calls) == 1);
        }
    }

    private sealed class BlockedMessageThenThrowHandler(Task writeEntered, Task releaseHandler)
        : IOperationHandler
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task WriteEntered => _entered.Task;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = operation.WriteMessageAsync(new byte[16], CancellationToken.None).AsTask();
            await writeEntered.Bound().ConfigureAwait(false);
            _entered.TrySetResult();
            await releaseHandler.Bound().ConfigureAwait(false);
            throw new InvalidOperationException("handler fault after message");
        }
    }

    private sealed class HeldProblem413ThenReturnHandler(
        TransportGate gate,
        Action? onReturning = null
    ) : IOperationHandler
    {
        private readonly TaskCompletionSource _returned = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Returned => _returned.Task;

        internal Task? ProblemTask { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            ProblemTask = operation
                .WriteProblemAsync(ProblemCodes.PayloadTooLarge, CancellationToken.None)
                .AsTask();
            await gate.Holding.Bound().ConfigureAwait(false);
            onReturning?.Invoke();
            _returned.TrySetResult();
        }
    }

    private sealed class HeldEndWithSecondQueuedEndHandler(
        HoldingWriteSession session,
        CancellationToken secondToken,
        Action? onReturning = null
    ) : IOperationHandler
    {
        private readonly TaskCompletionSource _returned = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Returned => _returned.Task;

        internal Task? TerminalTask { get; private set; }

        internal Task? SecondTerminalTask { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            TerminalTask = operation.WriteEndAsync(CancellationToken.None).AsTask();
            await session.WriteHolding.Bound().ConfigureAwait(false);
            SecondTerminalTask = operation.WriteEndAsync(secondToken).AsTask();
            onReturning?.Invoke();
            _returned.TrySetResult();
        }
    }

    private sealed class HeldMemoryProblem413Handler(HoldingWriteSession session)
        : IOperationHandler
    {
        private readonly TaskCompletionSource _returned = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Returned => _returned.Task;

        internal Task? TerminalTask { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            TerminalTask = operation
                .WriteProblemAsync(ProblemCodes.PayloadTooLarge, CancellationToken.None)
                .AsTask();
            await session.WriteHolding.Bound().ConfigureAwait(false);
            _returned.TrySetResult();
        }
    }

    private sealed class DuplicateWriteEndHandler : IOperationHandler
    {
        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected refusal of duplicate terminal write.
            }
        }
    }

    private sealed class DirectEndThenHeldFinishAndCancelledWriteEndHandler(
        HoldingFinishSession session,
        CancellationTokenSource secondCts
    ) : IOperationHandler
    {
        private readonly TaskCompletionSource _secondCancelled = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task SecondCancelled => _secondCancelled.Task;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation
                .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                .ConfigureAwait(false);
            var finishing = operation.Stream.FinishAsync(CancellationToken.None).AsTask();
            await session.FinishHolding.Bound().ConfigureAwait(false);
            var second = operation.WriteEndAsync(secondCts.Token).AsTask();
            await secondCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await second.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _secondCancelled.TrySetResult();
            }

            await finishing.ConfigureAwait(false);
        }
    }

    private sealed class HoldingFinishSession(IDuplexSession inner) : IDuplexSession
    {
        private readonly TaskCompletionSource _finishHolding = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _releaseFinish = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task FinishHolding => _finishHolding.Task;

        internal ConcurrentQueue<StreamResetCode> StopSendings { get; } = new();

        internal void ReleaseFinish() => _releaseFinish.TrySetResult();

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return new HoldingFinishStream(stream, this);
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        private sealed class HoldingFinishStream(IDuplexStream stream, HoldingFinishSession owner)
            : IDuplexStream
        {
            public ValueTask WriteAsync(
                ReadOnlyMemory<byte> frame,
                CancellationToken cancellationToken
            ) => stream.WriteAsync(frame, cancellationToken);

            public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
                stream.ReadAsync(cancellationToken);

            public async ValueTask FinishAsync(CancellationToken cancellationToken)
            {
                owner._finishHolding.TrySetResult();
                await owner._releaseFinish.Task.ConfigureAwait(false);
                await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
            }

            public ValueTask ResetAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            ) => stream.ResetAsync(code, cancellationToken);

            public ValueTask StopSendingAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            )
            {
                owner.StopSendings.Enqueue(code);
                return stream.StopSendingAsync(code, cancellationToken);
            }

            public StreamResetCode? PeerReset => stream.PeerReset;
        }
    }

    private sealed class BoardHoldHandler : IOperationHandler
    {
        private readonly TaskCompletionSource _started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Started => _started.Task;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Re-judge cancelled the call.
            }
        }
    }

    private sealed class CaptureCallAndReturnHandler : IOperationHandler
    {
        internal OperationCall? Captured { get; private set; }

        public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
        {
            Captured = operation;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HeldRawStreamEndThenReturnHandler(TransportGate gate, Action onReturning)
        : IOperationHandler
    {
        private readonly TaskCompletionSource _returned = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Returned => _returned.Task;

        internal Task? EndWriteTask { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            EndWriteTask = operation
                .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
                .AsTask();
            await gate.Holding.Bound().ConfigureAwait(false);
            onReturning();
            _returned.TrySetResult();
        }
    }

    private sealed class BlockedDirectStreamEndHandler(Task writeEntered) : IOperationHandler
    {
        internal Task? EndWriteTask { get; private set; }

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            EndWriteTask = operation
                .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
                .AsTask();
            await writeEntered.Bound().ConfigureAwait(false);
        }
    }

    private sealed class DuplicateRawEndHandler : IOperationHandler
    {
        private readonly TaskCompletionSource _secondAttempted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task SecondAttempted => _secondAttempted.Task;

        internal Exception? SecondWriteException { get; private set; }

        internal void Release() => _release.TrySetResult();

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation
                .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                .ConfigureAwait(false);
            await operation.Stream.FinishAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await operation
                    .Stream.WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                SecondWriteException = ex;
            }
            catch (InvalidOperationException ex)
            {
                SecondWriteException = ex;
            }

            _secondAttempted.TrySetResult();
            await _release.Task.ConfigureAwait(false);
        }
    }

    private sealed class ResetTooLargeThenCaughtWriteEndHandler : IOperationHandler
    {
        private readonly TaskCompletionSource _done = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Done => _done.Task;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            await operation
                .Stream.ResetAsync(StreamResetCode.TooLarge, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await operation.WriteEndAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected refusal after ResetAsync claimed the stream.
            }

            _done.TrySetResult();
        }
    }

    private sealed class ClaimedAndSecondBoardHandler(Task writeEntered, Action onFirstReturning)
        : IOperationHandler
    {
        private readonly TaskCompletionSource _firstReturned = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _secondStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _calls;

        internal Task FirstReturned => _firstReturned.Task;

        internal Task SecondStarted => _secondStarted.Task;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _ = operation.WriteMessageAsync(new byte[16], CancellationToken.None).AsTask();
                await writeEntered.Bound().ConfigureAwait(false);
                _ = operation.WriteEndAsync(CancellationToken.None).AsTask();
                onFirstReturning();
                _firstReturned.TrySetResult();
                return;
            }

            _secondStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Re-judge cancelled stream 2.
            }
        }
    }

    private sealed class HoldingResetSession(IDuplexSession inner) : IDuplexSession
    {
        private readonly TaskCompletionSource _resetHolding = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _releaseReset = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _streamCount;

        internal Task ResetHolding => _resetHolding.Task;

        internal void ReleaseReset() => _releaseReset.TrySetResult();

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                var holdThis = Interlocked.Increment(ref _streamCount) == 1;
                yield return holdThis ? new HoldingResetStream(stream, this) : stream;
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        private sealed class HoldingResetStream(IDuplexStream stream, HoldingResetSession owner)
            : IDuplexStream
        {
            public ValueTask WriteAsync(
                ReadOnlyMemory<byte> frame,
                CancellationToken cancellationToken
            ) => stream.WriteAsync(frame, cancellationToken);

            public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
                stream.ReadAsync(cancellationToken);

            public ValueTask FinishAsync(CancellationToken cancellationToken) =>
                stream.FinishAsync(cancellationToken);

            public async ValueTask ResetAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            )
            {
                owner._resetHolding.TrySetResult();
                await owner._releaseReset.Task.ConfigureAwait(false);
                await stream.ResetAsync(code, cancellationToken).ConfigureAwait(false);
            }

            public ValueTask StopSendingAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            ) => stream.StopSendingAsync(code, cancellationToken);

            public StreamResetCode? PeerReset => stream.PeerReset;
        }
    }

    private sealed class RecordingNoHoldSession(IDuplexSession inner) : IDuplexSession
    {
        internal ConcurrentQueue<StreamResetCode> StopSendings { get; } = new();

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return new RecordingStream(stream, this);
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        private sealed class RecordingStream(IDuplexStream stream, RecordingNoHoldSession owner)
            : IDuplexStream
        {
            public ValueTask WriteAsync(
                ReadOnlyMemory<byte> frame,
                CancellationToken cancellationToken
            ) => stream.WriteAsync(frame, cancellationToken);

            public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
                stream.ReadAsync(cancellationToken);

            public ValueTask FinishAsync(CancellationToken cancellationToken) =>
                stream.FinishAsync(cancellationToken);

            public ValueTask ResetAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            ) => stream.ResetAsync(code, cancellationToken);

            public ValueTask StopSendingAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            )
            {
                owner.StopSendings.Enqueue(code);
                return stream.StopSendingAsync(code, cancellationToken);
            }

            public StreamResetCode? PeerReset => stream.PeerReset;
        }
    }

    private sealed class HoldingWriteSession(IDuplexSession inner) : IDuplexSession
    {
        private readonly TaskCompletionSource _writeHolding = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _releaseWrite = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task WriteHolding => _writeHolding.Task;

        internal ConcurrentQueue<StreamResetCode> StopSendings { get; } = new();

        internal void ReleaseWrite() => _releaseWrite.TrySetResult();

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                yield return new HoldingWriteStream(stream, this);
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        private sealed class HoldingWriteStream(IDuplexStream stream, HoldingWriteSession owner)
            : IDuplexStream
        {
            public async ValueTask WriteAsync(
                ReadOnlyMemory<byte> frame,
                CancellationToken cancellationToken
            )
            {
                await stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
                owner._writeHolding.TrySetResult();
                await owner._releaseWrite.Task.ConfigureAwait(false);
            }

            public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
                stream.ReadAsync(cancellationToken);

            public ValueTask FinishAsync(CancellationToken cancellationToken) =>
                stream.FinishAsync(CancellationToken.None);

            public ValueTask ResetAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            ) => stream.ResetAsync(code, cancellationToken);

            public ValueTask StopSendingAsync(
                StreamResetCode code,
                CancellationToken cancellationToken
            )
            {
                owner.StopSendings.Enqueue(code);
                return stream.StopSendingAsync(code, cancellationToken);
            }

            public StreamResetCode? PeerReset => stream.PeerReset;
        }
    }
}
