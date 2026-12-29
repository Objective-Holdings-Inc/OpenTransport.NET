// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// A reset is a <c>RESET_STREAM</c> and a <c>STOP_SENDING</c> (OT-SES-500): the side that resets has abandoned what the
/// peer sent, so the in-memory stream does not deliver a frame that was queued before the reset, as a QUIC stream whose
/// read side was aborted does not. A test that cancels a call and then reads the stream must see its end, whatever the
/// peer had already written (the flake of the generated server-stream cancel test).
/// </summary>
internal sealed class MemoryDuplexResetTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    [Test]
    public async Task AFrameQueuedBeforeALocalResetIsNotDeliveredAfterIt()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var local = await pair.Client.OpenStreamAsync(CancellationToken.None).ConfigureAwait(false);
        var remote = await AcceptOneAsync(pair.Server).ConfigureAwait(false);
        await remote
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);

        await local
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);

        var read = await local
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            read.Length == 0,
            $"a frame of {read.Length} bytes was delivered after the reset"
        );
        Expect.That(remote.PeerReset == StreamResetCode.Cancel, $"peer {remote.PeerReset}");
    }

    [Test]
    public async Task AFrameWrittenAfterALocalResetIsNotDelivered()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var local = await pair.Client.OpenStreamAsync(CancellationToken.None).ConfigureAwait(false);
        var remote = await AcceptOneAsync(pair.Server).ConfigureAwait(false);

        await local
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);
        await remote
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);

        var read = await local
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            read.Length == 0,
            $"a frame of {read.Length} bytes was delivered after the reset"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebSocket)]
    [Arguments(SessionTransportKind.WebTransport)]
    public async Task OtSes342_OverStreamSuppressesPeerReset(SessionTransportKind transport)
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        var local = await pair.Client.OpenStreamAsync(CancellationToken.None).ConfigureAwait(false);
        var remote = await AcceptOneAsync(pair.Server).ConfigureAwait(false);
        await local
            .WriteAndFinishAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        await remote
            .WriteAndFinishAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
            .ConfigureAwait(false);
        _ = await local.ReadAsync(CancellationToken.None).ConfigureAwait(false);

        await local
            .ResetAsync(StreamResetCode.FrameError, CancellationToken.None)
            .ConfigureAwait(false);
        await local
            .StopSendingAsync(StreamResetCode.FrameError, CancellationToken.None)
            .ConfigureAwait(false);
        Expect.That(remote.PeerReset is null, $"{transport}: peer saw {remote.PeerReset}");
    }

    private static async Task<IDuplexStream> AcceptOneAsync(IDuplexSession session)
    {
        using var cancel = new CancellationTokenSource(Wait);
        await foreach (var stream in session.AcceptStreamsAsync(cancel.Token).ConfigureAwait(false))
        {
            return stream;
        }

        throw new InvalidOperationException("No stream was accepted.");
    }
}
