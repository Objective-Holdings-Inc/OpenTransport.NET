// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// OpenTransport.NET#360 / OT-SES-260 (N18) WebTransport mirrors of the OpenTransport@fef6b1ab stalled-write
/// refresh-hook scenarios: close <c>internal-error</c> at once while <c>REFRESHED</c> is untaken.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class StalledRefreshedHookThrowTests
{
    /// <summary>
    /// refresh.json::server-stalled-refreshed-write-hook-throw-closes-internal-error
    /// </summary>
    [Test]
    public async Task ServerStalledRefreshedWriteHookThrowClosesInternalError()
    {
        await using var loop = await Loopback
            .StartAsync(onCredentialRefreshed: static _ =>
                throw new InvalidOperationException("hook failed")
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebTransportDuplex)connected.Server.Transport;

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
        await connected
            .Server.Transport.WhenClosed.WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        Expect.That(
            connected.Server.Server.CloseCode == SessionCloseCode.InternalError,
            $"server closed {connected.Server.Server.CloseCode}"
        );
        Expect.That(
            duplex.CloseCode == SessionCloseCode.InternalError,
            $"transport closed {duplex.CloseCode}"
        );
        Expect.That(
            !rejudgeStarted.Task.IsCompleted,
            "re-judge ran despite stalled REFRESHED and throwing hook"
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

    /// <summary>
    /// refresh.json::server-stalled-refreshed-write-hook-throw-cancels-demoted-stream
    /// </summary>
    [Test]
    public async Task ServerStalledRefreshedWriteHookThrowCancelsDemotedStream()
    {
        var handler = new GateHandler();
        await using var loop = await Loopback
            .StartAsync(
                handler,
                onCredentialRefreshed: static _ =>
                    throw new InvalidOperationException("hook failed")
            )
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);
        var duplex = (WebTransportDuplex)connected.Server.Transport;

        _ = await connected
            .Client.Client.OpenCallAsync(new Open("v1/items/watch", []), CancellationToken.None)
            .AsTask()
            .ConfigureAwait(false);
        await handler.Entered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);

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

        var rejudgeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        connected.Server.Server.OnRejudgeFinished = () => rejudgeStarted.TrySetResult();

        loop.Time.Advance(TimeSpan.FromSeconds(10));
        loop.Tokens.Next = "member-demoted";
        var refreshing = connected
            .Client.Client.RefreshAuthenticationAsync(CancellationToken.None)
            .AsTask();

        await writeEntered.Task.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        await connected
            .Server.Transport.WhenClosed.WaitAsync(TestBounds.Limit)
            .ConfigureAwait(false);
        Expect.That(
            connected.Server.Server.CloseCode == SessionCloseCode.InternalError,
            $"server closed {connected.Server.Server.CloseCode}"
        );
        Expect.That(
            !rejudgeStarted.Task.IsCompleted,
            "re-judge ran despite stalled REFRESHED and throwing hook"
        );

        await handler.Ended.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        Expect.That(
            handler.Cancelled.Task.IsCompleted,
            "demoted call was not cancelled by the close"
        );
        Expect.That(!handler.Gate.Task.IsCompleted, "the gate was released");

        holdWrite.TrySetResult();
        handler.Gate.TrySetResult();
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
