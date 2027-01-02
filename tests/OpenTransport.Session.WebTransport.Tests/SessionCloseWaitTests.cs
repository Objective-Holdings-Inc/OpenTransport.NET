using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// Session-close wait behavior when a WebTransport stream observes <see cref="WebTransportError.SessionClosed"/>
/// or <see cref="WebTransportError.SessionReset"/>. Reads and writes of both sides wait up to
/// <see cref="WebTransportFrameStream.SessionCloseWaitTimeout"/> on the injected clock so a genuine close
/// publishes its close code, while a forged <c>WT_SESSION_GONE</c> (<c>0x170D7B68</c>) with <c>CONNECT</c> left
/// open ends the call <c>internal-error</c> (OT-SES-266).
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class SessionCloseWaitTests
{
    private const long WtSessionGone = 0x170D7B68;
    private const long CloseWebTransportSessionCapsuleType = 0x2843;

    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    // Unidirectional control stream (0x00) + SETTINGS frame (0x04, len 9):
    //   SETTINGS_ENABLE_CONNECT_PROTOCOL (0x08) = 1
    //   SETTINGS_H3_DATAGRAM             (0x33) = 1
    //   SETTINGS_WT_MAX_SESSIONS   (0x14E9CD29) = 1 (Draft 13)
    private static readonly byte[] ClientControlSettingsFrame =
    [
        0x00,
        0x04,
        0x09,
        0x08,
        0x01,
        0x33,
        0x01,
        0x94,
        0xE9,
        0xCD,
        0x29,
        0x01,
    ];

    [Test]
    public async Task WaitForSessionEndAsync_GenuineClosePublishesCloseCodeBeforeBoundExpires()
    {
        var clock = new TrackingClock();
        var sessionClosed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        SessionCloseCode? published = null;

        var waiting = WebTransportFrameStream
            .WaitForSessionEndAsync(
                sessionClosed.Task,
                () => published = SessionCloseCode.SubjectChanged,
                clock,
                waitArmed: null,
                CancellationToken.None
            )
            .AsTask();

        var armedDelay = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        Expect.That(
            armedDelay == WebTransportFrameStream.SessionCloseWaitTimeout,
            $"expected wait bound {WebTransportFrameStream.SessionCloseWaitTimeout}, got {armedDelay}"
        );
        Expect.That(!waiting.IsCompleted, "wait completed before session closed");
        Expect.That(published is null, "close code was published before session closed");

        sessionClosed.TrySetResult();
        await waiting.Bound().ConfigureAwait(false);

        Expect.That(
            published == SessionCloseCode.SubjectChanged,
            $"expected SubjectChanged, got {published?.ToString() ?? "null"}"
        );
    }

    [Test]
    public async Task WaitForSessionEndAsync_AlreadyClosedPublishesImmediatelyWithoutTimer()
    {
        var clock = new TrackingClock();
        SessionCloseCode? published = null;

        await WebTransportFrameStream
            .WaitForSessionEndAsync(
                Task.CompletedTask,
                () => published = SessionCloseCode.GoingAway,
                clock,
                waitArmed: null,
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

        Expect.That(
            published == SessionCloseCode.GoingAway,
            $"expected GoingAway, got {published?.ToString() ?? "null"}"
        );
        Expect.That(
            clock.ArmedDelayCount == 0,
            $"expected no timer when already closed, got {clock.ArmedDelayCount}"
        );
    }

    [Test]
    public async Task WaitForSessionEndAsync_FaultedSessionClosePublishesGoingAway()
    {
        var clock = new TrackingClock();
        var sessionClosed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var published = false;

        var waiting = WebTransportFrameStream
            .WaitForSessionEndAsync(
                sessionClosed.Task,
                () => published = true,
                clock,
                waitArmed: null,
                CancellationToken.None
            )
            .AsTask();

        _ = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        sessionClosed.TrySetException(
            new WebTransportException(WebTransportError.SessionReset, "session reset")
        );
        await waiting.Bound().ConfigureAwait(false);

        Expect.That(published, "publishSessionEnd was not called when sessionClosed faulted");
    }

    [Test]
    public async Task WaitForSessionEndAsync_ForgedSessionGoneTimesOutAtInjectedClockBoundWithoutPublishing()
    {
        var clock = new TrackingClock();
        var sessionClosed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var published = false;

        var waiting = WebTransportFrameStream
            .WaitForSessionEndAsync(
                sessionClosed.Task,
                () => published = true,
                clock,
                waitArmed: null,
                CancellationToken.None
            )
            .AsTask();

        var armedDelay = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        Expect.That(
            armedDelay == WebTransportFrameStream.SessionCloseWaitTimeout,
            $"expected wait bound {WebTransportFrameStream.SessionCloseWaitTimeout}, got {armedDelay}"
        );

        clock.Advance(
            WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(!waiting.IsCompleted, "wait timed out before the injected-clock bound");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await waiting.Bound().ConfigureAwait(false);

        Expect.That(!published, "publishSessionEnd must not run when session never closed");
    }

    [Test]
    public async Task WaitForSessionEndAsync_CallerCancellationEndsWaitBeforeBound()
    {
        var clock = new TrackingClock();
        var sessionClosed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var published = false;
        using var cts = new CancellationTokenSource();

        var waiting = WebTransportFrameStream
            .WaitForSessionEndAsync(
                sessionClosed.Task,
                () => published = true,
                clock,
                waitArmed: null,
                cts.Token
            )
            .AsTask();

        _ = await clock.WaitForArmedDelayAsync().ConfigureAwait(false);
        await cts.CancelAsync().ConfigureAwait(false);

        OperationCanceledException? thrown = null;
        try
        {
            await waiting.Bound().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is not null, "expected OperationCanceledException on caller cancel");
        Expect.That(!published, "publishSessionEnd must not run on caller cancellation");
    }

    /// <summary>
    /// OT-SES-240: the close-capsule task is stored before <c>WhenClosed</c> completes, so a dispose that runs on
    /// that signal still joins the capsule and keeps the claimed close code instead of releasing with code 0.
    /// </summary>
    [Test]
    public async Task DisposeOnWhenClosedJoinsPendingCloseCapsule()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebTransportDuplex)connected.Server.Transport;

        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        duplex.HoldCloseCapsule = async () =>
        {
            entered.TrySetResult();
            await hold.Task.ConfigureAwait(false);
        };

        // Attached callbacks run inside CloseAsync before WhenClosed completes: the earliest point a dispose can run
        Task? dispose = null;
        duplex.AttachClosed(() => dispose = duplex.DisposeAsync().AsTask());

        try
        {
            await duplex
                .CloseAsync(SessionCloseCode.AuthExpired, CancellationToken.None)
                .ConfigureAwait(false);
            await entered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
            Expect.That(dispose is not null, "dispose did not start on the close");
            Expect.That(
                !dispose!.IsCompleted,
                "dispose finished without joining the pending close capsule"
            );
        }
        finally
        {
            hold.TrySetResult();
        }

        await dispose.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        await connected.Client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            connected.Client.Transport.CloseCode == SessionCloseCode.AuthExpired,
            $"the peer expected AuthExpired, got {connected.Client.Transport.CloseCode?.ToString() ?? "null"}"
        );
    }

    /// <summary>
    /// OT-SES-240: a <see cref="QuicException"/> from the close capsule must not abort <c>DisposeAsync</c>
    /// (Join swallows it so the session is still released).
    /// </summary>
    [Test]
    public async Task QuicExceptionFromCloseCapsule_DoesNotAbortDisposeAsync()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebTransportDuplex)connected.Server.Transport;

        duplex.HoldCloseCapsule = () =>
            throw new QuicException(QuicError.InternalError, null, "capsule-boom");

        await duplex
            .CloseAsync(SessionCloseCode.AuthExpired, CancellationToken.None)
            .ConfigureAwait(false);

        await duplex.DisposeAsync().AsTask().WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        Expect.That(
            duplex.CloseCode == SessionCloseCode.AuthExpired,
            $"local close lost after capsule QuicException: {duplex.CloseCode}"
        );
    }

    /// <summary>
    /// OT-SES-240 / N19: a caller that cancels and disposes its CTS immediately after the non-blocking
    /// <c>CloseAsync</c> return must not cancel or fault the detached close capsule (R3 B1).
    /// </summary>
    [Test]
    public async Task CloseAsync_CallerCtsDisposedAfterReturn_StillSendsCloseCapsule()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebTransportDuplex)connected.Server.Transport;

        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        duplex.HoldCloseCapsule = async () =>
        {
            entered.TrySetResult();
            await hold.Task.ConfigureAwait(false);
        };

        using var cts = new CancellationTokenSource();
        await duplex.CloseAsync(SessionCloseCode.AuthExpired, cts.Token).ConfigureAwait(false);
        await cts.CancelAsync().ConfigureAwait(false);
        cts.Dispose();

        await entered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        hold.TrySetResult();

        ObjectDisposedException? disposeFault = null;
        try
        {
            await duplex.DisposeAsync().AsTask().WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        }
        catch (ObjectDisposedException ex)
        {
            disposeFault = ex;
        }

        Expect.That(
            disposeFault is null,
            $"DisposeAsync threw ObjectDisposedException: {disposeFault}"
        );
        await connected.Client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            connected.Client.Transport.CloseCode == SessionCloseCode.AuthExpired,
            $"the peer expected AuthExpired, got {connected.Client.Transport.CloseCode?.ToString() ?? "null"}"
        );
    }

    [Test]
    public async Task GenuineSessionClose_PublishesCloseCodeBeforeFailingWrite()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        var control = await HandshakeControlStreamAsync(peer).ConfigureAwait(false);
        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        // Send STOP_SENDING 0x170D7B68 on the control stream while keeping CONNECT open.
        control.Abort(QuicAbortDirection.Read, WtSessionGone);

        var writesClosed = duplex.ControlWritesClosed;
        Expect.That(writesClosed is not null, "server control stream was not initialized");
        await ObserveFaultOrCompletionAsync(writesClosed!).ConfigureAwait(false);
        Expect.That(
            serverSession.Transport.CloseCode is null,
            $"expected session still open before close capsule, got {serverSession.Transport.CloseCode}"
        );

        var writeTask = serverSession
            .Transport.Control.WriteAsync(
                FrameBytes.Encode(SessionFrame.Drain),
                CancellationToken.None
            )
            .AsTask();

        await waitArmed.Task.Bound().ConfigureAwait(false);
        Expect.That(!writeTask.IsCompleted, "write completed before close capsule arrived");
        Expect.That(
            serverSession.Transport.CloseCode is null,
            $"expected no close code before close capsule, got {serverSession.Transport.CloseCode}"
        );

        // Deliver the genuine close capsule on CONNECT without advancing the injected clock.
        await peer.SendCloseCapsuleAsync(SessionCloseCode.SubjectChanged).ConfigureAwait(false);

        OperationCanceledException? thrown = null;
        try
        {
            await writeTask.Bound().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is not null, "write after genuine session close did not fail");
        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.SubjectChanged,
            $"expected SubjectChanged, got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
        );
    }

    [Test]
    public async Task ForgedSessionGoneOnIdleControlStream_TimesOutAtClockBoundWithoutOutgoingWrite()
    {
        // OT-SES-201 N20 / S1: idle STOP_SENDING WT_SESSION_GONE on stream 0 must start the 5 s wait without an
        // outgoing control write (Watch WritesClosed on Control construction).
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var control = await HandshakeControlStreamAsync(peer).ConfigureAwait(false);
        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        // Forge STOP_SENDING while the session is idle — no server control write follows.
        control.Abort(QuicAbortDirection.Read, WtSessionGone);

        var writesClosed = duplex.ControlWritesClosed;
        Expect.That(writesClosed is not null, "server control stream was not initialized");
        await ObserveFaultOrCompletionAsync(writesClosed!).ConfigureAwait(false);

        await waitArmed.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed before the injected-clock bound expired"
        );

        loop.Time.Advance(
            WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed 1 ms before the injected-clock bound"
        );

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);

        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.ProtocolViolation,
            $"expected ProtocolViolation after idle control WT_SESSION_GONE wait (OT-SES-201), got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
        );
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot to be freed, got {loop.ActiveSessions}"
        );

        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            second.Client.Client.CloseCode is null,
            $"second client closed with {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task ForgedSessionGoneOnControlStream_TimesOutAtClockBoundFailsWriteAndFreesSessionSlot()
    {
        var holdAuth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var loop = await Loopback
            .StartAsync(maxSessions: 1, holdAuthentication: holdAuth.Task)
            .ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        var control = await peer.OpenWebTransportStreamAsync().ConfigureAwait(false);
        var hello = FrameBytes.Encode(
            FrameType.Hello,
            SessionCodecKind.MessagePack,
            static (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
        );
        var authenticate = FrameBytes.Encode(
            FrameType.Authenticate,
            SessionCodecKind.MessagePack,
            static (codec, output) =>
                ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate("member"))
        );
        byte[] initialFrames = [.. hello, .. authenticate];
        await control
            .WriteAsync(initialFrames, completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        // Server HELLO confirms the server opened its control stream and reached AUTHENTICATE.
        var serverHelloType = await ReadSessionFrameTypeAsync(control).ConfigureAwait(false);
        Expect.That(
            serverHelloType == FrameType.Hello,
            $"expected server HELLO, got {serverHelloType}"
        );

        // Forge STOP_SENDING 0x170D7B68 (WT_SESSION_GONE) on control stream while leaving CONNECT open.
        control.Abort(QuicAbortDirection.Read, WtSessionGone);

        var writesClosed = duplex.ControlWritesClosed;
        Expect.That(writesClosed is not null, "server control stream was not initialized");
        await ObserveFaultOrCompletionAsync(writesClosed!).ConfigureAwait(false);

        // Release authentication so SessionServer writes AUTHENTICATED onto the aborted control stream.
        holdAuth.TrySetResult();

        await waitArmed.Task.Bound().ConfigureAwait(false);
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed before the injected-clock bound expired"
        );
        Expect.That(
            loop.ActiveSessions == 1,
            $"expected slot still held before bound, got {loop.ActiveSessions}"
        );

        loop.Time.Advance(
            WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed 1 ms before the injected-clock bound"
        );

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);

        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.ProtocolViolation,
            $"expected ProtocolViolation after control WT_SESSION_GONE wait (OT-SES-201), got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
        );
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot to be freed, got {loop.ActiveSessions}"
        );

        // Prove the maxSessions=1 slot is genuinely reusable by a new client.
        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            second.Client.Client.CloseCode is null,
            $"second client closed with {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task ForgedSessionGoneOnOperationStream_TimesOutAtClockBoundFailsWriteAndFreesSessionSlot()
    {
        var handler = new GateHandler(writeUntilRefused: true);
        await using var loop = await Loopback
            .StartAsync(handler: handler, maxSessions: 1)
            .ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var control = await peer.OpenWebTransportStreamAsync().ConfigureAwait(false);
        var hello = FrameBytes.Encode(
            FrameType.Hello,
            SessionCodecKind.MessagePack,
            static (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
        );
        var authenticate = FrameBytes.Encode(
            FrameType.Authenticate,
            SessionCodecKind.MessagePack,
            static (codec, output) =>
                ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate("member"))
        );
        byte[] initialFrames = [.. hello, .. authenticate];
        await control
            .WriteAsync(initialFrames, completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var serverHelloType = await ReadSessionFrameTypeAsync(control).ConfigureAwait(false);
        Expect.That(
            serverHelloType == FrameType.Hello,
            $"expected server HELLO, got {serverHelloType}"
        );
        var authenticatedType = await ReadSessionFrameTypeAsync(control).ConfigureAwait(false);
        Expect.That(
            authenticatedType == FrameType.Authenticated,
            $"expected server AUTHENTICATED, got {authenticatedType}"
        );

        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        var operationStream = await peer.OpenWebTransportStreamAsync().ConfigureAwait(false);
        await operationStream
            .WriteAsync(Frames.Get(), completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await handler.Entered.Task.Bound().ConfigureAwait(false);

        // Forge STOP_SENDING 0x170D7B68 (WT_SESSION_GONE) on the operation stream while leaving CONNECT open.
        operationStream.Abort(QuicAbortDirection.Read, WtSessionGone);

        try
        {
            handler.Gate.TrySetResult();

            await waitArmed.Task.Bound().ConfigureAwait(false);
            Expect.That(
                !handler.Ended.IsCompleted,
                "operation write ended before the injected-clock bound expired"
            );

            loop.Time.Advance(
                WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(
                !handler.Ended.IsCompleted,
                "operation write ended 1 ms before the injected-clock bound"
            );

            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            // OT-SES-266: past the bound the reset is a reset of the call, so the write fails and the call is cancelled
            // (OT-SES-501).
            await handler.Cancelled.Task.Bound().ConfigureAwait(false);
            Expect.That(
                handler.ResetSeen == StreamResetCode.InternalError,
                $"expected internal-error, got {handler.ResetSeen?.ToString() ?? "no reset"}"
            );
        }
        finally
        {
            handler.Gate.TrySetResult();
        }

        await serverSession
            .Transport.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot to be freed, got {loop.ActiveSessions}"
        );

        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            second.Client.Client.CloseCode is null,
            $"second client closed with {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task ForgedSessionGoneOnControlStream_AcceptedRefreshClosesSessionAndFreesSlot()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var control = await HandshakeControlStreamAsync(peer).ConfigureAwait(false);
        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        // Advance the clock so the renewed credential has a strictly later expiry than the handshake token.
        loop.Time.Advance(TimeSpan.FromSeconds(1));

        // Forge STOP_SENDING 0x170D7B68 on the control stream while keeping CONNECT open.
        control.Abort(QuicAbortDirection.Read, WtSessionGone);

        var writesClosed = duplex.ControlWritesClosed;
        Expect.That(writesClosed is not null, "server control stream was not initialized");
        await ObserveFaultOrCompletionAsync(writesClosed!).ConfigureAwait(false);

        var refresh = FrameBytes.Encode(
            FrameType.Refresh,
            SessionCodecKind.MessagePack,
            static (codec, output) =>
                ProtocolCodec.WriteRefresh(codec, output, new Refresh("member-renewed"))
        );
        await control
            .WriteAsync(refresh, completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await waitArmed.Task.Bound().ConfigureAwait(false);
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed before the injected-clock bound expired"
        );
        Expect.That(
            loop.ActiveSessions == 1,
            $"expected slot still held before bound, got {loop.ActiveSessions}"
        );

        loop.Time.Advance(
            WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed 1 ms before the injected-clock bound"
        );

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);

        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.ProtocolViolation,
            $"expected ProtocolViolation, got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
        );
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot to be freed, got {loop.ActiveSessions}"
        );

        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            second.Client.Client.CloseCode is null,
            $"second client closed with {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task ForgedSessionGoneOnControlStream_ChangedSubjectRefreshClosesProtocolViolationAndFreesSlot()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var control = await HandshakeControlStreamAsync(peer).ConfigureAwait(false);
        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        // Forge STOP_SENDING 0x170D7B68 on the control stream while keeping CONNECT open.
        control.Abort(QuicAbortDirection.Read, WtSessionGone);

        var writesClosed = duplex.ControlWritesClosed;
        Expect.That(writesClosed is not null, "server control stream was not initialized");
        await ObserveFaultOrCompletionAsync(writesClosed!).ConfigureAwait(false);

        // "admin" validates to subject "s2", different from the handshake subject "s1".
        var refresh = FrameBytes.Encode(
            FrameType.Refresh,
            SessionCodecKind.MessagePack,
            static (codec, output) =>
                ProtocolCodec.WriteRefresh(codec, output, new Refresh("admin"))
        );
        await control
            .WriteAsync(refresh, completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await waitArmed.Task.Bound().ConfigureAwait(false);
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed before the injected-clock bound expired"
        );
        Expect.That(
            loop.ActiveSessions == 1,
            $"expected slot still held before bound, got {loop.ActiveSessions}"
        );

        loop.Time.Advance(
            WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed 1 ms before the injected-clock bound"
        );

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);

        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.ProtocolViolation,
            $"expected ProtocolViolation after control WT_SESSION_GONE wait (OT-SES-201), got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
        );
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot to be freed, got {loop.ActiveSessions}"
        );

        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            second.Client.Client.CloseCode is null,
            $"second client closed with {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task ForgedSessionGoneOnControlStream_DrainClosesProtocolViolationAndFreesSlot()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var control = await HandshakeControlStreamAsync(peer).ConfigureAwait(false);
        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        // Forge STOP_SENDING 0x170D7B68 on the control stream while keeping CONNECT open.
        control.Abort(QuicAbortDirection.Read, WtSessionGone);

        var writesClosed = duplex.ControlWritesClosed;
        Expect.That(writesClosed is not null, "server control stream was not initialized");
        await ObserveFaultOrCompletionAsync(writesClosed!).ConfigureAwait(false);

        var drainTask = serverSession.Server.DrainAsync(CancellationToken.None).AsTask();

        await waitArmed.Task.Bound().ConfigureAwait(false);
        Expect.That(!drainTask.IsCompleted, "drain completed before the injected-clock bound");
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed before the injected-clock bound expired"
        );
        Expect.That(
            loop.ActiveSessions == 1,
            $"expected slot still held before bound, got {loop.ActiveSessions}"
        );

        loop.Time.Advance(
            WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed 1 ms before the injected-clock bound"
        );

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await drainTask.Bound().ConfigureAwait(false);
        await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);

        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.ProtocolViolation,
            $"expected ProtocolViolation after control WT_SESSION_GONE wait (OT-SES-201), got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
        );
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot to be freed, got {loop.ActiveSessions}"
        );

        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            second.Client.Client.CloseCode is null,
            $"second client closed with {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task ForgedSessionGoneOnControlStream_RefusedAuthenticationClosesProtocolViolationAndFreesSlot()
    {
        var holdAuth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var loop = await Loopback
            .StartAsync(
                maxSessions: 1,
                validator: new HeldRefuseValidator(holdAuth.Task),
                holdAuthentication: holdAuth.Task
            )
            .ConfigureAwait(false);

        try
        {
            var acceptPending = loop.AcceptServerAsync();
            await using var peer = await RawWebTransportPeer
                .ConnectAsync(loop)
                .ConfigureAwait(false);
            await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

            Expect.That(
                loop.ActiveSessions == 1,
                $"expected 1 active session slot, got {loop.ActiveSessions}"
            );

            var duplex = (WebTransportDuplex)serverSession.Transport;
            var waitArmed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

            var control = await peer.OpenWebTransportStreamAsync().ConfigureAwait(false);
            var hello = FrameBytes.Encode(
                FrameType.Hello,
                SessionCodecKind.MessagePack,
                static (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
            );
            var authenticate = FrameBytes.Encode(
                FrameType.Authenticate,
                SessionCodecKind.MessagePack,
                static (codec, output) =>
                    ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate("refused"))
            );
            byte[] initialFrames = [.. hello, .. authenticate];
            await control
                .WriteAsync(initialFrames, completeWrites: false, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);

            var serverHelloType = await ReadSessionFrameTypeAsync(control).ConfigureAwait(false);
            Expect.That(
                serverHelloType == FrameType.Hello,
                $"expected server HELLO, got {serverHelloType}"
            );

            // Forge STOP_SENDING 0x170D7B68 on the control stream while keeping CONNECT open.
            control.Abort(QuicAbortDirection.Read, WtSessionGone);

            var writesClosed = duplex.ControlWritesClosed;
            Expect.That(writesClosed is not null, "server control stream was not initialized");
            await ObserveFaultOrCompletionAsync(writesClosed!).ConfigureAwait(false);

            // Release authentication so RefuseAuthenticateAsync writes PROBLEM onto the aborted stream.
            holdAuth.TrySetResult();

            await waitArmed.Task.Bound().ConfigureAwait(false);
            Expect.That(
                !serverSession.Transport.WhenClosed.IsCompleted,
                "session closed before the injected-clock bound expired"
            );
            Expect.That(
                loop.ActiveSessions == 1,
                $"expected slot still held before bound, got {loop.ActiveSessions}"
            );

            loop.Time.Advance(
                WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(
                !serverSession.Transport.WhenClosed.IsCompleted,
                "session closed 1 ms before the injected-clock bound"
            );

            loop.Time.Advance(TimeSpan.FromMilliseconds(1));
            await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);

            Expect.That(
                serverSession.Transport.CloseCode == SessionCloseCode.ProtocolViolation,
                $"expected ProtocolViolation after control WT_SESSION_GONE wait (OT-SES-201), got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
            );
            Expect.That(
                loop.ActiveSessions == 0,
                $"expected session slot to be freed, got {loop.ActiveSessions}"
            );

            // Prove the maxSessions=1 slot is genuinely reusable by a subsequent session.
            await using var second = await loop.OpenAsync().ConfigureAwait(false);
            Expect.That(
                second.Client.Client.CloseCode is null,
                $"second client closed with {second.Client.Client.CloseCode}"
            );
        }
        finally
        {
            holdAuth.TrySetResult();
        }
    }

    [Test]
    public async Task ForgedSessionGoneOnControlStream_VersionMismatchClosesProtocolViolationAndFreesSlot()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        var control = await peer.OpenWebTransportStreamAsync().ConfigureAwait(false);
        var hello = FrameBytes.Encode(
            FrameType.Hello,
            SessionCodecKind.MessagePack,
            static (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("99.0"))
        );
        Expect.That(hello.Length > 2, $"expected HELLO frame > 2 bytes, got {hello.Length}");

        // Send only part of HELLO so the server accepts the control stream and waits for the rest.
        await control
            .WriteAsync(hello.AsMemory(0, 2), completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var writesClosed = await duplex
            .GetControlWritesClosedAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        Expect.That(writesClosed is not null, "server control stream was not initialized");

        // Forge STOP_SENDING 0x170D7B68 on the control stream while keeping CONNECT open.
        control.Abort(QuicAbortDirection.Read, WtSessionGone);
        await ObserveFaultOrCompletionAsync(writesClosed!).ConfigureAwait(false);

        await control
            .WriteAsync(hello.AsMemory(2), completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        await waitArmed.Task.Bound().ConfigureAwait(false);
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed before the injected-clock bound expired"
        );
        Expect.That(
            loop.ActiveSessions == 1,
            $"expected slot still held before bound, got {loop.ActiveSessions}"
        );

        loop.Time.Advance(
            WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed 1 ms before the injected-clock bound"
        );

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);

        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.ProtocolViolation,
            $"expected ProtocolViolation after control WT_SESSION_GONE wait (OT-SES-201), got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
        );
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot to be freed, got {loop.ActiveSessions}"
        );

        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            second.Client.Client.CloseCode is null,
            $"second client closed with {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task LateHandshakeTimerCallbackAfterHandshakeCompletes_DoesNotThrowAndSessionStaysOpen()
    {
        var handshakeTimeout = TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds);
        var serverClock = new CapturingClock(handshakeTimeout);
        await using var loop = await Loopback
            .StartAsync(serverTimeProvider: serverClock)
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        // Complete a refresh so ControlLoopAsync is running and HandshakeAsync has exited and disposed handshakeCts.
        serverClock.Advance(TimeSpan.FromSeconds(1));
        loop.Tokens.Next = "member-renewed";
        _ = await connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var (callback, state) = await serverClock.CapturedTimer.ConfigureAwait(false);
        callback(state);

        Expect.That(
            connected.Server.Server.CloseCode is null,
            $"server closed with {connected.Server.Server.CloseCode}"
        );
        Expect.That(
            connected.Client.Client.CloseCode is null,
            $"client closed with {connected.Client.Client.CloseCode}"
        );

        await LoopbackTests.RoundTripAsync(connected.Client).Bound().ConfigureAwait(false);
        Expect.That(
            connected.Server.Server.CloseCode is null,
            $"server closed after round-trip with {connected.Server.Server.CloseCode}"
        );
        Expect.That(
            connected.Client.Client.CloseCode is null,
            $"client closed after round-trip with {connected.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task ForgedResetStreamSessionGoneOnServerControlRead_TimesOutAtClockBoundClosesSessionAndFreesSlot()
    {
        await using var loop = await Loopback.StartAsync(maxSessions: 1).ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await RawWebTransportPeer.ConnectAsync(loop).ConfigureAwait(false);
        await using var serverSession = await acceptPending.Bound().ConfigureAwait(false);

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var control = await HandshakeControlStreamAsync(peer).ConfigureAwait(false);
        var duplex = (WebTransportDuplex)serverSession.Transport;
        var waitArmed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

        // Forge RESET_STREAM 0x170D7B68 on the peer's send side while keeping CONNECT open.
        control.Abort(QuicAbortDirection.Write, WtSessionGone);

        await waitArmed.Task.Bound().ConfigureAwait(false);
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed before the injected-clock bound expired"
        );
        Expect.That(
            loop.ActiveSessions == 1,
            $"expected slot still held before bound, got {loop.ActiveSessions}"
        );

        loop.Time.Advance(
            WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(
            !serverSession.Transport.WhenClosed.IsCompleted,
            "session closed 1 ms before the injected-clock bound"
        );

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await serverSession.Transport.WhenClosed.Bound().ConfigureAwait(false);

        Expect.That(
            serverSession.Transport.CloseCode == SessionCloseCode.ProtocolViolation,
            $"expected ProtocolViolation, got {serverSession.Transport.CloseCode?.ToString() ?? "null"}"
        );
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot to be freed, got {loop.ActiveSessions}"
        );

        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        Expect.That(
            second.Client.Client.CloseCode is null,
            $"second client closed with {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public Task OtSes266_SlowGenuineSessionCloseOnClientRead_PublishesRealCloseCodeWithinTheBound() =>
        ClientReadsSessionGoneAsync(onOperationStream: false);

    // Scenario wt-session-gone-reset-with-the-session-open-fails-the-call (operations.json).
    [Test]
    public Task OtSes266_SessionGoneResetWithTheSessionOpenEndsTheCallInternalError() =>
        ClientReadsSessionGoneAsync(onOperationStream: true);

    private static async Task ClientReadsSessionGoneAsync(bool onOperationStream)
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var cts = new CancellationTokenSource(TestBounds.Limit);

        await using var listener = await QuicListener
            .ListenAsync(
                new QuicListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ApplicationProtocols = [SslApplicationProtocol.Http3],
                    ConnectionOptionsCallback = (_, _, _) =>
                        ValueTask.FromResult(
                            new QuicServerConnectionOptions
                            {
                                DatagramReceiveEnabled = true,
                                MaxInboundBidirectionalStreams = 16,
                                MaxInboundUnidirectionalStreams = 16,
                                DefaultCloseErrorCode = 0x100,
                                DefaultStreamErrorCode = 0x100,
                                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                                {
                                    ServerCertificate = certificate,
                                    ApplicationProtocols = [SslApplicationProtocol.Http3],
                                },
                            }
                        ),
                },
                cts.Token
            )
            .Within("start raw loopback QUIC listener")
            .ConfigureAwait(false);

        var abortControlStream = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var sendCloseCapsule = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var serverDone = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var serverTask = Task.Run(
            async () =>
            {
                var accepted = new List<IAsyncDisposable>();
                try
                {
                    await using var connection = await listener
                        .AcceptConnectionAsync(cts.Token)
                        .ConfigureAwait(false);

                    await using var h3Control = await connection
                        .OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cts.Token)
                        .ConfigureAwait(false);
                    await h3Control
                        .WriteAsync(ClientControlSettingsFrame, completeWrites: false, cts.Token)
                        .ConfigureAwait(false);

                    await using var connect = await AcceptBidirectionalStreamAsync(
                            connection,
                            accepted,
                            cts.Token
                        )
                        .ConfigureAwait(false);
                    await ReadHttp3HeadersFrameAsync(connect).ConfigureAwait(false);
                    await connect
                        .WriteAsync(
                            BuildConnectOkHeadersFrame(ProtocolTokens.MessagePack),
                            completeWrites: false,
                            cts.Token
                        )
                        .ConfigureAwait(false);

                    await using var clientControl = await AcceptBidirectionalStreamAsync(
                            connection,
                            accepted,
                            cts.Token
                        )
                        .ConfigureAwait(false);

                    var streamType = await ReadQuicVarintAsync(clientControl).ConfigureAwait(false);
                    Expect.That(
                        streamType == 0x41,
                        $"expected WT bidi stream 0x41, got {streamType}"
                    );
                    var sessionId = await ReadQuicVarintAsync(clientControl).ConfigureAwait(false);
                    Expect.That(
                        (long)sessionId == connect.Id,
                        $"expected session id {connect.Id}, got {sessionId}"
                    );

                    var clientHello = await ReadSessionFrameTypeAsync(clientControl)
                        .ConfigureAwait(false);
                    Expect.That(
                        clientHello == FrameType.Hello,
                        $"expected client HELLO, got {clientHello}"
                    );

                    var serverHello = FrameBytes.Encode(
                        FrameType.Hello,
                        SessionCodecKind.MessagePack,
                        static (codec, output) =>
                            ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
                    );
                    await clientControl
                        .WriteAsync(serverHello, completeWrites: false, cts.Token)
                        .ConfigureAwait(false);

                    var clientAuth = await ReadSessionFrameTypeAsync(clientControl)
                        .ConfigureAwait(false);
                    Expect.That(
                        clientAuth == FrameType.Authenticate,
                        $"expected client AUTHENTICATE, got {clientAuth}"
                    );

                    var authenticated = FrameBytes.Encode(
                        FrameType.Authenticated,
                        SessionCodecKind.MessagePack,
                        static (codec, output) =>
                            ProtocolCodec.WriteAuthenticated(
                                codec,
                                output,
                                new Authenticated(300_000_000L)
                            )
                    );
                    await clientControl
                        .WriteAsync(authenticated, completeWrites: false, cts.Token)
                        .ConfigureAwait(false);

                    if (onOperationStream)
                    {
                        await using var operation = await AcceptBidirectionalStreamAsync(
                                connection,
                                accepted,
                                cts.Token
                            )
                            .ConfigureAwait(false);
                        await abortControlStream.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                        operation.Abort(QuicAbortDirection.Write, WtSessionGone);
                        await serverDone.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                        return;
                    }

                    await abortControlStream.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                    clientControl.Abort(QuicAbortDirection.Write, WtSessionGone);

                    await sendCloseCapsule.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                    await connect
                        .WriteAsync(
                            BuildCloseCapsuleDataFrame(SessionCloseCode.AuthExpired),
                            completeWrites: true,
                            cts.Token
                        )
                        .ConfigureAwait(false);

                    await serverDone.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    for (var i = accepted.Count - 1; i >= 0; i--)
                    {
                        await accepted[i].DisposeAsync().ConfigureAwait(false);
                    }
                }
            },
            cts.Token
        );

        try
        {
            var clock = new ManualTimeProvider(BaseTime);
            var transportOptions = new WebTransportClientOptions();
            transportOptions.ServerCertificateHashes.Add(hash);
            var sessionOptions = new SessionClientOptions
            {
                TimeProvider = clock,
                CatalogVersion = "2.1",
                EnableAutoRefresh = false,
            };
            var uri = new Uri($"https://127.0.0.1:{listener.LocalEndPoint.Port}/desk");

            await using var client = await WebTransportSessionConnector
                .ConnectAsync(
                    uri,
                    transportOptions,
                    sessionOptions,
                    tokens: static (_, _) => new ValueTask<string?>("member"),
                    [ProtocolTokens.MessagePack],
                    cts.Token
                )
                .Bound()
                .ConfigureAwait(false);

            await client.Client.HandshakeAsync(cts.Token).Bound().ConfigureAwait(false);

            var duplex = (WebTransportDuplex)client.Transport;
            var waitArmed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            duplex.SessionCloseWaitArmed = () => waitArmed.TrySetResult();

            if (onOperationStream)
            {
                var call = await client
                    .Client.OpenCallAsync(
                        new Open(
                            "v1/items/get/{id}",
                            [new OpenParameter("id", new SlotValue.UuidValue(Guid.NewGuid()))]
                        ),
                        cts.Token
                    )
                    .Bound()
                    .ConfigureAwait(false);
                var read = call.ReadAsync(cts.Token).AsTask();
                abortControlStream.TrySetResult();
                await waitArmed.Task.Bound().ConfigureAwait(false);

                clock.Advance(
                    WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
                );
                Expect.That(!read.IsCompleted, "the call ended before the five seconds passed");

                clock.Advance(TimeSpan.FromMilliseconds(1));
                var frame = await read.Bound().ConfigureAwait(false);
                Expect.That(frame.Length == 0, "the read did not end");
                Expect.That(
                    call.PeerReset == StreamResetCode.InternalError,
                    $"expected internal-error, got {call.PeerReset?.ToString() ?? "no reset"}"
                );
                Expect.That(
                    client.Transport.CloseCode is null,
                    $"the session closed with {client.Transport.CloseCode}"
                );
                return;
            }

            abortControlStream.TrySetResult();

            await waitArmed.Task.Bound().ConfigureAwait(false);
            Expect.That(
                client.Transport.CloseCode is null,
                $"expected no close code before close capsule, got {client.Transport.CloseCode}"
            );
            Expect.That(
                !client.Transport.WhenClosed.IsCompleted,
                "client closed before close capsule arrived"
            );

            // One millisecond short of the bound the read still waits for the real close (OT-SES-266).
            clock.Advance(
                WebTransportFrameStream.SessionCloseWaitTimeout - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(
                client.Transport.CloseCode is null,
                $"client read timed out prematurely with {client.Transport.CloseCode}"
            );
            Expect.That(
                !client.Transport.WhenClosed.IsCompleted,
                "client closed prematurely before genuine close capsule arrived"
            );

            sendCloseCapsule.TrySetResult();
            await client.Transport.WhenClosed.Bound().ConfigureAwait(false);
            serverDone.TrySetResult();
            await serverTask.Bound().ConfigureAwait(false);

            Expect.That(
                client.Transport.CloseCode == SessionCloseCode.AuthExpired,
                $"expected AuthExpired, got {client.Transport.CloseCode?.ToString() ?? "null"}"
            );
            Expect.That(
                client.Client.CloseCode == SessionCloseCode.AuthExpired,
                $"expected client AuthExpired, got {client.Client.CloseCode?.ToString() ?? "null"}"
            );
        }
        finally
        {
            abortControlStream.TrySetResult();
            sendCloseCapsule.TrySetResult();
            serverDone.TrySetResult();
            await cts.CancelAsync().ConfigureAwait(false);
            try
            {
                await serverTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Server task was cancelled during test teardown.
            }
        }
    }

    private static async Task<QuicStream> HandshakeControlStreamAsync(RawWebTransportPeer peer)
    {
        var control = await peer.OpenWebTransportStreamAsync().ConfigureAwait(false);
        var hello = FrameBytes.Encode(
            FrameType.Hello,
            SessionCodecKind.MessagePack,
            static (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
        );
        var authenticate = FrameBytes.Encode(
            FrameType.Authenticate,
            SessionCodecKind.MessagePack,
            static (codec, output) =>
                ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate("member"))
        );
        byte[] initialFrames = [.. hello, .. authenticate];
        await control
            .WriteAsync(initialFrames, completeWrites: false, CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);

        var serverHelloType = await ReadSessionFrameTypeAsync(control).ConfigureAwait(false);
        Expect.That(
            serverHelloType == FrameType.Hello,
            $"expected server HELLO, got {serverHelloType}"
        );
        var authenticatedType = await ReadSessionFrameTypeAsync(control).ConfigureAwait(false);
        Expect.That(
            authenticatedType == FrameType.Authenticated,
            $"expected server AUTHENTICATED, got {authenticatedType}"
        );
        return control;
    }

    private static async Task<QuicStream> AcceptBidirectionalStreamAsync(
        QuicConnection connection,
        List<IAsyncDisposable> keepAlive,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            var stream = await connection
                .AcceptInboundStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            if (stream.Type == QuicStreamType.Bidirectional)
            {
                return stream;
            }

            keepAlive.Add(stream);
        }
    }

    private static async Task ReadHttp3HeadersFrameAsync(QuicStream stream)
    {
        var headerType = new byte[1];
        await ReadExactAsync(stream, headerType).ConfigureAwait(false);
        Expect.That(headerType[0] == 0x01, $"expected HEADERS frame, got {headerType[0]}");
        var headersLength = await ReadQuicVarintAsync(stream).ConfigureAwait(false);
        if (headersLength > 0)
        {
            var headersPayload = new byte[(int)headersLength];
            await ReadExactAsync(stream, headersPayload).ConfigureAwait(false);
        }
    }

    private static async Task<ulong> ReadQuicVarintAsync(QuicStream stream)
    {
        var first = new byte[1];
        await ReadExactAsync(stream, first).ConfigureAwait(false);
        var length = 1 << (first[0] >> 6);
        var bytes = new byte[length];
        bytes[0] = first[0];
        if (length > 1)
        {
            await ReadExactAsync(stream, bytes.AsMemory(1)).ConfigureAwait(false);
        }

        var cursor = 0;
        var reason = SessionVarint.TryRead(bytes, ref cursor, out var value);
        Expect.That(reason == FrameReason.None, $"invalid QUIC varint: {reason}");
        return value;
    }

    private static byte[] BuildConnectOkHeadersFrame(string protocol)
    {
        var name = Encoding.ASCII.GetBytes("wt-protocol");
        var value = Encoding.ASCII.GetBytes($"\"{protocol}\"");
        var payload = new List<byte>
        {
            0x00, // QPACK Required Insert Count = 0
            0x00, // QPACK Delta Base = 0
            0xD9, // Indexed static table entry 25 (:status: 200)
            0x27, // Literal field line with literal name (N=0, H=0, 3-bit prefix max 7)
            (byte)(name.Length - 7),
        };
        payload.AddRange(name);
        payload.Add((byte)value.Length);
        payload.AddRange(value);

        var frame = new byte[2 + payload.Count];
        frame[0] = 0x01; // HTTP/3 HEADERS frame
        frame[1] = (byte)payload.Count;
        payload.CopyTo(frame, 2);
        return frame;
    }

    private static byte[] BuildCloseCapsuleDataFrame(SessionCloseCode code)
    {
        var reasonBytes = Encoding.UTF8.GetBytes(code.ToReason());
        var capsuleValue = new byte[4 + reasonBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(capsuleValue, (uint)code);
        reasonBytes.CopyTo(capsuleValue, 4);

        var capsule = new List<byte>(8 + capsuleValue.Length);
        WriteQuicVarint(capsule, CloseWebTransportSessionCapsuleType);
        WriteQuicVarint(capsule, capsuleValue.Length);
        capsule.AddRange(capsuleValue);

        var dataFrame = new List<byte>(2 + capsule.Count) { 0x00 };
        WriteQuicVarint(dataFrame, capsule.Count);
        dataFrame.AddRange(capsule);
        return [.. dataFrame];
    }

    private static async Task ObserveFaultOrCompletionAsync(Task task)
    {
        try
        {
            await task.Bound().ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // Expected: peer STOP_SENDING(WT_SESSION_GONE) faulted the send side.
        }
    }

    private static async Task<FrameType> ReadSessionFrameTypeAsync(QuicStream stream)
    {
        var typeByte = new byte[1];
        await ReadExactAsync(stream, typeByte).ConfigureAwait(false);
        var firstLen = new byte[1];
        await ReadExactAsync(stream, firstLen).ConfigureAwait(false);
        var varintLength = 1 << (firstLen[0] >> 6);
        var varintBytes = new byte[varintLength];
        varintBytes[0] = firstLen[0];
        if (varintLength > 1)
        {
            await ReadExactAsync(stream, varintBytes.AsMemory(1)).ConfigureAwait(false);
        }

        var cursor = 0;
        var reason = SessionVarint.TryRead(varintBytes, ref cursor, out var payloadLength);
        Expect.That(reason == FrameReason.None, $"invalid session frame length: {reason}");
        if (payloadLength > 0)
        {
            var payload = new byte[(int)payloadLength];
            await ReadExactAsync(stream, payload).ConfigureAwait(false);
        }

        return (FrameType)typeByte[0];
    }

    private static async Task ReadExactAsync(QuicStream stream, Memory<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream
                .ReadAsync(buffer[offset..], CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(read > 0, "unexpected EOF while reading QUIC stream");
            offset += read;
        }
    }

    private static byte[] BuildConnectRequestHeadersFrame(int port)
    {
        var payload = new List<byte>
        {
            0x00, // QPACK Required Insert Count = 0
            0x00, // QPACK Delta Base = 0
        };
        AppendLiteralHeader(payload, ":method", "CONNECT");
        AppendLiteralHeader(payload, ":protocol", "webtransport");
        AppendLiteralHeader(payload, ":scheme", "https");
        AppendLiteralHeader(
            payload,
            ":authority",
            "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)
        );
        AppendLiteralHeader(payload, ":path", "/desk");
        AppendLiteralHeader(payload, "origin", "https://app.example");
        AppendLiteralHeader(payload, "wt-available-protocols", $"\"{ProtocolTokens.MessagePack}\"");

        var frame = new List<byte>(2 + payload.Count) { 0x01 };
        WriteQuicVarint(frame, payload.Count);
        frame.AddRange(payload);
        return [.. frame];
    }

    private static void AppendLiteralHeader(List<byte> target, string name, string value)
    {
        var nameBytes = Encoding.ASCII.GetBytes(name);
        var valueBytes = Encoding.ASCII.GetBytes(value);
        if (nameBytes.Length < 7)
        {
            target.Add((byte)(0x20 | nameBytes.Length));
        }
        else
        {
            target.Add(0x27);
            WriteQpackIntContinuation(target, nameBytes.Length - 7);
        }

        target.AddRange(nameBytes);
        if (valueBytes.Length < 127)
        {
            target.Add((byte)valueBytes.Length);
        }
        else
        {
            target.Add(0x7F);
            WriteQpackIntContinuation(target, valueBytes.Length - 127);
        }

        target.AddRange(valueBytes);
    }

    private static void WriteQpackIntContinuation(List<byte> target, int remaining)
    {
        while (remaining >= 128)
        {
            target.Add((byte)((remaining & 0x7F) | 0x80));
            remaining >>= 7;
        }

        target.Add((byte)remaining);
    }

    private static void WriteQuicVarint(List<byte> target, long value)
    {
        if (value < 64)
        {
            target.Add((byte)value);
        }
        else if (value < 16_384)
        {
            target.Add((byte)(0x40 | (value >> 8)));
            target.Add((byte)(value & 0xFF));
        }
        else if (value < 1_073_741_824)
        {
            target.Add((byte)(0x80 | (value >> 24)));
            target.Add((byte)((value >> 16) & 0xFF));
            target.Add((byte)((value >> 8) & 0xFF));
            target.Add((byte)(value & 0xFF));
        }
        else
        {
            target.Add((byte)(0xC0 | (value >> 56)));
            target.Add((byte)((value >> 48) & 0xFF));
            target.Add((byte)((value >> 40) & 0xFF));
            target.Add((byte)((value >> 32) & 0xFF));
            target.Add((byte)((value >> 24) & 0xFF));
            target.Add((byte)((value >> 16) & 0xFF));
            target.Add((byte)((value >> 8) & 0xFF));
            target.Add((byte)(value & 0xFF));
        }
    }

    internal sealed class RawWebTransportPeer : IAsyncDisposable
    {
        private readonly QuicConnection _connection;
        private readonly QuicStream _h3Control;
        private readonly QuicStream _connect;
        private readonly List<QuicStream> _streams = [];
        private readonly long _sessionId;

        private RawWebTransportPeer(
            QuicConnection connection,
            QuicStream h3Control,
            QuicStream connect
        )
        {
            _connection = connection;
            _h3Control = h3Control;
            _connect = connect;
            _sessionId = connect.Id;
        }

        [SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "Ownership of the QUIC connection and streams transfers to the returned RawWebTransportPeer; the catch disposes them on failure."
        )]
        internal static async Task<RawWebTransportPeer> ConnectAsync(Loopback loop)
        {
            var endPoint = loop.Listener.LocalEndPoint;
            var expectedHash = loop.TransportOptions().ServerCertificateHashes[0];
            var connection = await QuicConnection
                .ConnectAsync(
                    new QuicClientConnectionOptions
                    {
                        RemoteEndPoint = endPoint,
                        DefaultCloseErrorCode = 0x100,
                        DefaultStreamErrorCode = 0x100,
                        MaxInboundBidirectionalStreams = 16,
                        MaxInboundUnidirectionalStreams = 16,
                        DatagramReceiveEnabled = true,
                        ClientAuthenticationOptions = new SslClientAuthenticationOptions
                        {
                            ApplicationProtocols = [SslApplicationProtocol.Http3],
                            TargetHost = "127.0.0.1",
                            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                                certificate is not null
                                && CryptographicOperations.FixedTimeEquals(
                                    SHA256.HashData(certificate.GetRawCertData()),
                                    expectedHash
                                ),
                        },
                    },
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            QuicStream? h3Control = null;
            QuicStream? connect = null;
            try
            {
                h3Control = await connection
                    .OpenOutboundStreamAsync(QuicStreamType.Unidirectional, CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                await h3Control
                    .WriteAsync(
                        ClientControlSettingsFrame,
                        completeWrites: false,
                        CancellationToken.None
                    )
                    .Bound()
                    .ConfigureAwait(false);

                connect = await connection
                    .OpenOutboundStreamAsync(QuicStreamType.Bidirectional, CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                await connect
                    .WriteAsync(
                        BuildConnectRequestHeadersFrame(endPoint.Port),
                        completeWrites: false,
                        CancellationToken.None
                    )
                    .Bound()
                    .ConfigureAwait(false);

                // Read HTTP/3 200 OK HEADERS frame on CONNECT and leave CONNECT open.
                var headerType = new byte[1];
                await ReadExactAsync(connect, headerType).ConfigureAwait(false);
                Expect.That(headerType[0] == 0x01, $"expected HEADERS frame, got {headerType[0]}");
                var firstLen = new byte[1];
                await ReadExactAsync(connect, firstLen).ConfigureAwait(false);
                var varintLen = 1 << (firstLen[0] >> 6);
                var lenBytes = new byte[varintLen];
                lenBytes[0] = firstLen[0];
                if (varintLen > 1)
                {
                    await ReadExactAsync(connect, lenBytes.AsMemory(1)).ConfigureAwait(false);
                }

                var cursor = 0;
                var reason = SessionVarint.TryRead(lenBytes, ref cursor, out var headersLength);
                Expect.That(reason == FrameReason.None, $"invalid HEADERS length: {reason}");
                if (headersLength > 0)
                {
                    var headersPayload = new byte[(int)headersLength];
                    await ReadExactAsync(connect, headersPayload).ConfigureAwait(false);
                }

                return new RawWebTransportPeer(connection, h3Control, connect);
            }
            catch
            {
                if (connect is not null)
                {
                    await connect.DisposeAsync().ConfigureAwait(false);
                }

                if (h3Control is not null)
                {
                    await h3Control.DisposeAsync().ConfigureAwait(false);
                }

                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        internal async Task<QuicStream> OpenWebTransportStreamAsync()
        {
            var stream = await _connection
                .OpenOutboundStreamAsync(QuicStreamType.Bidirectional, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            _streams.Add(stream);
            var preface = new List<byte>(4);
            WriteQuicVarint(preface, 0x41);
            WriteQuicVarint(preface, _sessionId);
            byte[] prefaceBytes = [.. preface];
            await stream
                .WriteAsync(prefaceBytes, completeWrites: false, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            return stream;
        }

        internal async Task SendCloseCapsuleAsync(SessionCloseCode code)
        {
            await _connect
                .WriteAsync(
                    BuildCloseCapsuleDataFrame(code),
                    completeWrites: true,
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
        }

        internal async Task<QuicException?> ReadConnectUntilAbortedAsync()
        {
            var buffer = new byte[64];
            try
            {
                while (
                    await _connect
                        .ReadAsync(buffer, CancellationToken.None)
                        .AsTask()
                        .WaitAsync(TestBounds.Limit)
                        .ConfigureAwait(false) > 0
                ) { }
            }
            catch (QuicException ex)
            {
                return ex;
            }

            return null;
        }

        public async ValueTask DisposeAsync()
        {
            for (var i = _streams.Count - 1; i >= 0; i--)
            {
                await _streams[i].DisposeAsync().ConfigureAwait(false);
            }

            await _connect.DisposeAsync().ConfigureAwait(false);
            await _h3Control.DisposeAsync().ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class TrackingClock : TimeProvider
    {
        private readonly ManualTimeProvider _inner = new(BaseTime);
        private readonly Channel<TimeSpan> _armedDelays = Channel.CreateUnbounded<TimeSpan>();
        private int _armedDelayCount;

        internal int ArmedDelayCount => Volatile.Read(ref _armedDelayCount);

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _armedDelayCount);
            _ = _armedDelays.Writer.TryWrite(dueTime);
            return timer;
        }

        internal Task<TimeSpan> WaitForArmedDelayAsync() =>
            _armedDelays.Reader.ReadAsync().AsTask().Within("session close wait timer");

        internal void Advance(TimeSpan delta) => _inner.Advance(delta);
    }

    private sealed class HeldRefuseValidator : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();
        private readonly Task _gate;

        internal HeldRefuseValidator(Task gate) => _gate = gate;

        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            if (string.Equals(token, "refused", StringComparison.Ordinal))
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                return CredentialValidation.Refused;
            }

            return await _inner.ValidateAsync(token, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CapturingClock : TimeProvider
    {
        private readonly ManualTimeProvider _inner = new(BaseTime);
        private readonly TimeSpan _targetDueTime;
        private readonly TaskCompletionSource<(TimerCallback Callback, object? State)> _captured =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CapturingClock(TimeSpan targetDueTime) => _targetDueTime = targetDueTime;

        internal Task<(TimerCallback Callback, object? State)> CapturedTimer =>
            _captured.Task.Within("captured handshake timer");

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime == _targetDueTime)
            {
                _captured.TrySetResult((callback, state));
            }

            return timer;
        }

        internal void Advance(TimeSpan delta) => _inner.Advance(delta);
    }
}
