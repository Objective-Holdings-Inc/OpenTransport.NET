// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// P148 / OpenTransport.NET#368: pre-auth answering <c>HELLO</c> is OT-SES-222's handshake deadline; a refusing
/// <c>PROBLEM</c> 401 after a taken answering <c>HELLO</c> is OT-SES-221's fixed 5 s. Hand-written mirrors of the
/// OpenTransport@fef6b1ab scenarios while the pin stays on ca3fd6e6.
/// </summary>
internal sealed class PreAuthWriteBoundTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    /// <summary>session.json::server-stalled-hello-write-closes-handshake-timeout</summary>
    [Test]
    public async Task ServerStalledHelloWriteClosesHandshakeTimeout()
    {
        await using var harness = SessionHarness.Create();
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        var becameReady = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.OnBecameReady = () => becameReady.TrySetResult();
        harness.Server.Start();

        var handshake = harness.HandshakeAsync();
        await writeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        // AUTHENTICATE has arrived (scenario); wait so the handshake timer is not racing validation.
        await becameReady.Task.WaitAsync(Wait).ConfigureAwait(false);

        harness.Time.Advance(
            TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(harness.Server.CloseCode is null, "closed before the handshake deadline");
        Expect.That(
            harness.Duplex.Server.CloseCode is null,
            "transport closed before the handshake deadline"
        );

        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.HandshakeTimeout).ConfigureAwait(false);
        write.TrySetResult();
        await ObserveHandshakeEndAsync(handshake).ConfigureAwait(false);
    }

    /// <summary>
    /// session.json::server-stalled-hello-write-with-refused-authenticate-closes-handshake-timeout
    /// </summary>
    [Test]
    public async Task ServerStalledHelloWriteWithRefusedAuthenticateClosesHandshakeTimeout()
    {
        var refusedEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(
            validator: new SignallingRefuseValidator(refusedEntered)
        );
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;

        await harness.WriteHelloAsync().ConfigureAwait(false);
        await writeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("refused").ConfigureAwait(false);
        await refusedEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        harness.Time.Advance(
            TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(harness.Server.CloseCode is null, "closed before the handshake deadline");

        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.HandshakeTimeout).ConfigureAwait(false);
        write.TrySetResult();

        // OT-SES-221 / OT-SES-222: a stalled answering HELLO closes handshake-timeout with no PROBLEM 401.
        SessionFrame? after = null;
        try
        {
            after = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The peer side ended with the session; no further control frame.
        }
        catch (InvalidOperationException)
        {
            // The held HELLO never reached the client; the duplex is closed.
        }

        Expect.That(
            after is null || after.Type != FrameType.Problem,
            $"expected no PROBLEM 401 after stalled HELLO, got {after?.Type}"
        );
    }

    /// <summary>session.json::server-stalled-refusing-problem-write-closes-overloaded (5 s)</summary>
    [Test]
    public async Task ServerStalledRefusingProblemWriteClosesOverloadedAtFiveSeconds()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        var serverHello = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            serverHello is { Type: FrameType.Hello },
            $"expected server HELLO, got {serverHello?.Type}"
        );

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;

        await harness.WriteAuthenticateAsync("refused").ConfigureAwait(false);
        await writeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        harness.Time.Advance(
            TimeSpan.FromSeconds(SessionLimits.RefusingProblemWriteSeconds)
                - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(harness.Server.CloseCode is null, "closed before the 5 s bound");

        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
        write.TrySetResult();
    }

    private static async Task ObserveHandshakeEndAsync(Task handshake)
    {
        try
        {
            await handshake.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            // Expected when the session closes mid-handshake.
        }
        catch (OperationCanceledException)
        {
            // The held write is cancelled by the close.
        }
        catch (InvalidOperationException)
        {
            // Held HELLO never reached the client.
        }
    }

    private sealed class SignallingRefuseValidator(TaskCompletionSource refusedEntered)
        : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();

        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            if (token == "refused")
            {
                refusedEntered.TrySetResult();
            }

            return await _inner.ValidateAsync(token, now, cancellationToken).ConfigureAwait(false);
        }
    }
}
