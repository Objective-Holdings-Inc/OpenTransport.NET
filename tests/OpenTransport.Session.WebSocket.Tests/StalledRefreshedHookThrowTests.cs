// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// OpenTransport.NET#360 / OT-SES-260 (N18) WebSocket mirror of
/// websocket.json::ws-stalled-refreshed-write-hook-throw-ends-the-session.
/// </summary>
[NotInParallel("session-websocket")]
internal sealed class StalledRefreshedHookThrowTests
{
    /// <summary>
    /// websocket.json::ws-stalled-refreshed-write-hook-throw-ends-the-session
    /// </summary>
    [Test]
    public async Task WsStalledRefreshedWriteHookThrowEndsTheSession()
    {
        await using var loop = await Loopback
            .StartAsync(onCredentialRefreshed: static _ =>
                throw new InvalidOperationException("hook failed")
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebSocketDuplex)connected.Server.Transport;

        var holdWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        duplex.HoldFrameWrite = async () =>
        {
            writeEntered.TrySetResult();
            await holdWrite.Task.ConfigureAwait(false);
        };

        var rejudgeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeFinished = () => rejudgeStarted.TrySetResult();

        loop.Time.Advance(TimeSpan.FromSeconds(10));
        loop.Tokens.Next = "member-renewed";
        var refreshing = connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .AsTask();

        await writeEntered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);

        // Decision is immediate (OT-SES-260 / N18): CloseCode is claimed before the close frame can pass the held
        // REFRESHED write (same ordering as PreAuthWriteBoundTests under a held frame).
        await BudgetTests
            .WaitUntil(
                () => duplex.CloseCode == SessionCloseCode.InternalError,
                "server decided internal-error at once"
            )
            .ConfigureAwait(false);
        Expect.That(
            !rejudgeStarted.Task.IsCompleted,
            "re-judge ran despite stalled REFRESHED and throwing hook"
        );

        await BudgetTests
            .WaitUntil(
                () => loop.Time.HasTimerDueIn(WebSocketDuplex.CloseSendTimeout),
                "close-frame bound armed"
            )
            .ConfigureAwait(false);
        loop.Time.Advance(WebSocketDuplex.CloseSendTimeout);
        await LoopbackTests
            .WaitForClose(connected.Server.Transport, SessionCloseCode.InternalError, "server")
            .ConfigureAwait(false);
        await duplex.WhenConnectionEnded.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        Expect.That(
            connected.Server.Server.CloseCode == SessionCloseCode.InternalError,
            $"session closed {connected.Server.Server.CloseCode}"
        );
        Expect.That(
            !rejudgeStarted.Task.IsCompleted,
            "re-judge ran after the OT-SES-942 close-frame bound"
        );

        holdWrite.TrySetResult();
        try
        {
            await refreshing.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            // The refresh ends with the internal-error close.
        }
        catch (OperationCanceledException)
        {
            // The held REFRESHED write is cancelled by the close.
        }
    }
}
