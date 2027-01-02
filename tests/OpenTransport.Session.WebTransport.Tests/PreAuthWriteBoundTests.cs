// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// P148 / OpenTransport.NET#368 WebTransport mirrors of the OpenTransport@fef6b1ab pre-auth write-bound scenarios.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class PreAuthWriteBoundTests
{
    /// <summary>
    /// session.json::server-stalled-hello-write-handshake-timeout-teardown-with-withheld-connect-credit
    /// </summary>
    [Test]
    public async Task ServerStalledHelloWriteHandshakeTimeoutTeardownWithWithheldConnectCredit()
    {
        await using var loop = await Loopback
            .StartAsync(maxSessions: 1, tuneListener: o => o.SendBufferingEnabled = false)
            .ConfigureAwait(false);

        var acceptPending = loop.AcceptServerAsync();
        await using var peer = await SessionCloseWaitTests
            .RawWebTransportPeer.ConnectAsync(loop)
            .ConfigureAwait(false);
        await using var server = await acceptPending.ConfigureAwait(false);
        var duplex = (WebTransportDuplex)server.Transport;

        Expect.That(
            loop.ActiveSessions == 1,
            $"expected 1 active session slot, got {loop.ActiveSessions}"
        );

        var holdWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.HoldControlWrite = async () =>
        {
            writeEntered.TrySetResult();
            await holdWrite.Task.ConfigureAwait(false);
        };

        // Withhold CONNECT credit: the close-capsule write cannot be taken. HoldCloseCapsule stands in for a
        // peer receive window that never advances; CloseAsync still runs under the cancelled OT-SES-240 token
        // so CONNECT is reset (expect-connect-reset).
        var holdCapsule = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var capsuleEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.HoldCloseCapsule = async () =>
        {
            capsuleEntered.TrySetResult();
            await holdCapsule.Task.ConfigureAwait(false);
        };

        var becameReady = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        server.Server.OnBecameReady = () => becameReady.TrySetResult();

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
            .AsTask()
            .ConfigureAwait(false);

        await writeEntered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        await becameReady.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);

        loop.Time.Advance(
            TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(server.Server.CloseCode is null, "closed before the handshake deadline");
        Expect.That(duplex.CloseCode is null, "transport closed before the handshake deadline");

        loop.Time.Advance(TimeSpan.FromMilliseconds(1));
        await StreamSlotTests
            .WaitUntilAsync(() => server.Server.CloseCode == SessionCloseCode.HandshakeTimeout)
            .ConfigureAwait(false);
        Expect.That(
            duplex.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"transport closed {duplex.CloseCode}"
        );
        await capsuleEntered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        await StreamSlotTests
            .WaitUntilAsync(() =>
                loop.Time.HasTimerDueIn(TimeSpan.FromSeconds(SessionLimits.CloseCapsuleSeconds))
            )
            .ConfigureAwait(false);

        var connectReset = peer.ReadConnectUntilAbortedAsync();
        loop.Time.Advance(TimeSpan.FromSeconds(SessionLimits.CloseCapsuleSeconds));

        // expect-connect-reset: peer observes CONNECT reset / abort.
        var aborted = await connectReset.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        Expect.That(aborted is not null, "expected CONNECT QuicException after OT-SES-240 bound");
        Expect.That(
            aborted!.QuicError == QuicError.StreamAborted,
            $"expected StreamAborted, got {aborted.QuicError}"
        );
        Expect.That(
            aborted.ApplicationErrorCode == 0x100,
            $"expected H3_NO_ERROR (0x100), got {aborted.ApplicationErrorCode}"
        );

        // expect-ended: WebTransport session closed and host slot freed before DisposeAsync.
        await duplex.Session.Closed.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        await duplex.WhenClosed.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        await StreamSlotTests.WaitUntilAsync(() => loop.ActiveSessions == 0).ConfigureAwait(false);
        Expect.That(
            loop.ActiveSessions == 0,
            $"expected session slot freed before DisposeAsync, got {loop.ActiveSessions}"
        );
        Expect.That(
            server.Server.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"session closed {server.Server.CloseCode}"
        );

        holdWrite.TrySetResult();
        holdCapsule.TrySetResult();
        await server.DisposeAsync().ConfigureAwait(false);
    }
}
