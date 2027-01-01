// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-228: the client's single configurable handshake budget and immediate failure reporting.
/// </summary>
internal sealed class ClientHandshakeBudgetTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public void OtSes228_HandshakeTimeoutNotGreaterThanZeroIsRefused(int milliseconds)
    {
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                HandshakeTimeout = TimeSpan.FromMilliseconds(milliseconds),
            }.Validate()
        );
    }

    [Test]
    public void OtSes228_HandshakeTimeoutAboveThirtySecondsIsRefused()
    {
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                HandshakeTimeout = TimeSpan.FromSeconds(30) + TimeSpan.FromMilliseconds(1),
            }.Validate()
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            _ = new SessionClient(
                new MemoryDuplexPair().Client,
                new SessionClientOptions
                {
                    CatalogVersion = "2.1",
                    HandshakeTimeout = TimeSpan.FromSeconds(31),
                },
                static (_, _) => new ValueTask<string?>("member")
            )
        );
    }

    [Test]
    public void OtSes228_HandshakeTimeoutAtThirtySecondsIsAccepted()
    {
        var options = new SessionClientOptions
        {
            CatalogVersion = "2.1",
            HandshakeTimeout = TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutCeilingSeconds),
        };
        options.Validate();
        Expect.That(
            options.HandshakeTimeout
                == TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutCeilingSeconds),
            $"{options.HandshakeTimeout}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_NoHelloClosesHandshakeTimeoutAtTenSeconds(
        SessionTransportKind transport
    )
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(transport);
        await using var client = NewClient(pair.Client, time);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        _ = await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        time.Advance(TimeSpan.FromMilliseconds(9999));
        Expect.That(!handshake.IsCompleted, "completed before the budget");
        Expect.That(client.CloseCode is null, $"closed early {client.CloseCode}");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"threw {thrown}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"client {client.CloseCode}"
        );
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"server {pair.Server.CloseCode}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_HelloAtFourSecondsStillTimesOutAtTenSecondsTotal(
        SessionTransportKind transport
    )
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(transport);
        await using var client = NewClient(pair.Client, time);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        _ = await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        _ = await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        time.Advance(TimeSpan.FromMilliseconds(4000));
        await WriteServerHelloAsync(pair).ConfigureAwait(false);
        time.Advance(TimeSpan.FromMilliseconds(5999));
        Expect.That(!handshake.IsCompleted, "completed before the budget");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);

        Expect.That(thrown is { CloseCode: SessionCloseCode.HandshakeTimeout }, $"threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"client {client.CloseCode}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_ConfiguredFourSecondTimeoutClosesAtFourSeconds(
        SessionTransportKind transport
    )
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(transport);
        await using var client = NewClient(
            pair.Client,
            time,
            handshakeTimeout: TimeSpan.FromSeconds(4)
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromMilliseconds(3999));
        Expect.That(!handshake.IsCompleted, "completed before the budget");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);

        Expect.That(thrown is { CloseCode: SessionCloseCode.HandshakeTimeout }, $"threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"client {client.CloseCode}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_BlockedHelloWriteTimesOutAtTenSeconds(SessionTransportKind transport)
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(transport);
        var gate = new ControlWriteGateSession(pair.Client);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.HoldWrites = hold;
        await using var client = NewClient(gate, time);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromMilliseconds(9999));
        Expect.That(!handshake.IsCompleted, "completed before the budget");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);
        hold.TrySetResult();

        Expect.That(thrown is { CloseCode: SessionCloseCode.HandshakeTimeout }, $"threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"client {client.CloseCode}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_StalledTokenProviderTimesOutAndWritesNoAuthenticate(
        SessionTransportKind transport
    )
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(transport);
        var provider = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>(provider.Task)
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        Expect.That(
            (
                await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false)
            ).Length > 0,
            "no HELLO"
        );
        var authenticateArrived = false;
        var watch = pair
            .Server.Control.ReadAsync(CancellationToken.None)
            .AsTask()
            .ContinueWith(
                task =>
                {
                    if (task is { IsCompletedSuccessfully: true, Result.Length: > 0 })
                    {
                        authenticateArrived = true;
                    }
                },
                TaskScheduler.Default
            );
        time.Advance(TimeSpan.FromMilliseconds(9999));
        Expect.That(!handshake.IsCompleted, "completed before the budget");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);
        provider.TrySetResult("member");
        await watch.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(thrown is { CloseCode: SessionCloseCode.HandshakeTimeout }, $"threw {thrown}");
        Expect.That(!authenticateArrived, "AUTHENTICATE was written after the budget");
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"client {client.CloseCode}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_ProblemBeforeHelloClosesProtocolViolation(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport);
        await WriteServerProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        await using var client = NewClient(
            pair.Client,
            new ManualTimeProvider(SessionHarness.Start)
        );

        var thrown = await CatchAsync(client.HandshakeAsync(CancellationToken.None).AsTask())
            .ConfigureAwait(false);

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.ProtocolViolation,
            $"threw {thrown}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            $"client {client.CloseCode}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_VersionMismatchFailsAtOnce(SessionTransportKind transport)
    {
        var pair = new MemoryDuplexPair(transport);
        await WriteServerHelloAsync(pair, version: "3.0").ConfigureAwait(false);
        await using var client = NewClient(
            pair.Client,
            new ManualTimeProvider(SessionHarness.Start)
        );

        var thrown = await CatchAsync(client.HandshakeAsync(CancellationToken.None).AsTask())
            .ConfigureAwait(false);

        Expect.That(thrown is { CloseCode: SessionCloseCode.VersionMismatch }, $"threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.VersionMismatch,
            $"client {client.CloseCode}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_BudgetStartsAtConstructionBeforeHandshake(
        SessionTransportKind transport
    )
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(transport);
        await using var client = NewClient(
            pair.Client,
            time,
            handshakeTimeout: TimeSpan.FromSeconds(4)
        );

        time.Advance(TimeSpan.FromMilliseconds(2000));
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromMilliseconds(1999));
        Expect.That(!handshake.IsCompleted, "completed before the remaining budget");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);

        Expect.That(thrown is { CloseCode: SessionCloseCode.HandshakeTimeout }, $"threw {thrown}");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_BudgetExpiringBeforeHandshakeFailsImmediately(
        SessionTransportKind transport
    )
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(transport);
        await using var client = NewClient(
            pair.Client,
            time,
            handshakeTimeout: TimeSpan.FromSeconds(4)
        );

        time.Advance(TimeSpan.FromSeconds(4));
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"client {client.CloseCode}"
        );
        var thrown = await CatchAsync(client.HandshakeAsync(CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        Expect.That(thrown is { CloseCode: SessionCloseCode.HandshakeTimeout }, $"threw {thrown}");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_PeerCloseWhileTokenProviderPendingFailsWithPeerCode(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport);
        var provider = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>(provider.Task)
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        Expect.That(
            (
                await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false)
            ).Length > 0,
            "no HELLO"
        );
        await pair
            .Server.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
            .ConfigureAwait(false);
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);
        provider.TrySetResult("member");

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.GoingAway,
            $"threw {thrown}"
        );
        Expect.That(client.CloseCode == SessionCloseCode.GoingAway, $"client {client.CloseCode}");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_PeerCloseWhileHelloWriteBlockedFailsWithPeerCode(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport);
        var gate = new ControlWriteGateSession(pair.Client);
        gate.HoldWrites = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = NewClient(gate, new ManualTimeProvider(SessionHarness.Start));

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await Task.Yield();
        await pair
            .Server.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
            .ConfigureAwait(false);
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);

        Expect.That(thrown is { CloseCode: SessionCloseCode.GoingAway }, $"threw {thrown}");
        Expect.That(client.CloseCode == SessionCloseCode.GoingAway, $"client {client.CloseCode}");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_BudgetEndsOnAuthenticatedDespitePendingAuthenticateWrite(
        SessionTransportKind transport
    )
    {
        await using var harness = SessionHarness.StartReady(transport: transport);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticateHeld = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var delayed = new DelayedAuthenticateCompletionSession(
            harness.Duplex.Client,
            release,
            () => authenticateHeld.TrySetResult()
        );
        await using var client = NewClient(delayed, harness.Time);

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await authenticateHeld.Task.WaitAsync(Wait).ConfigureAwait(false);
        await handshake.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(client.CloseCode is null, $"closed {client.CloseCode}");
        Expect.That(client.Lifetime is not null, "no lifetime after AUTHENTICATED");
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        Expect.That(client.CloseCode is null, "the spent budget closed a ready session");
        Expect.That(harness.Server.CloseCode is null, "the server closed after the spent budget");
        release.TrySetResult();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes228_ProviderThrowingHandshakeFailedClosesInternalErrorAndRethrows(
        bool synchronous
    )
    {
        var failure = new HandshakeFailedException(SessionCloseCode.Unauthenticated);
        var pair = new MemoryDuplexPair();
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            (_, _) =>
            {
                if (synchronous)
                {
                    throw failure;
                }

                return ValueTask.FromException<string?>(failure);
            }
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        _ = await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        HandshakeFailedException? thrown = null;
        try
        {
            await handshake.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            thrown = ex;
        }

        Expect.That(ReferenceEquals(thrown, failure), $"threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.InternalError,
            $"client {client.CloseCode}"
        );
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.InternalError,
            $"server {pair.Server.CloseCode}"
        );
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OtSes228_ProviderOwnCancellationClosesInternalErrorAndRethrows(
        bool synchronous
    )
    {
        using var providerOwned = new CancellationTokenSource();
        await providerOwned.CancelAsync().ConfigureAwait(false);
        var failure = new OperationCanceledException("provider timeout", providerOwned.Token);
        var pair = new MemoryDuplexPair();
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            (_, _) =>
            {
                if (synchronous)
                {
                    throw failure;
                }

                return ValueTask.FromException<string?>(failure);
            }
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        _ = await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        OperationCanceledException? thrown = null;
        try
        {
            await handshake.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Expect.That(ReferenceEquals(thrown, failure), $"threw {thrown}");
        Expect.That(
            client.CloseCode == SessionCloseCode.InternalError,
            $"client {client.CloseCode}"
        );
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.InternalError,
            $"server {pair.Server.CloseCode}"
        );
    }

    [Test]
    [Arguments("timeout")]
    [Arguments("peer-close")]
    [Arguments("dispose")]
    public async Task OtSes228_StalledProviderIsCancelledWhenHandshakeEnds(string end)
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        var providerCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
            },
            async (_, ct) =>
            {
                providerEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    providerCancelled.TrySetResult();
                    throw;
                }

                return "member";
            }
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        _ = await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        switch (end)
        {
            case "timeout":
                time.Advance(TimeSpan.FromSeconds(10));
                _ = await CatchAsync(handshake).ConfigureAwait(false);
                break;
            case "peer-close":
                await pair
                    .Server.CloseAsync(SessionCloseCode.GoingAway, CancellationToken.None)
                    .ConfigureAwait(false);
                _ = await CatchAsync(handshake).ConfigureAwait(false);
                break;
            default:
                await client.DisposeAsync().ConfigureAwait(false);
                _ = await CatchAsync(handshake).ConfigureAwait(false);
                break;
        }

        await providerCancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    [Arguments("version-mismatch", SessionCloseCode.VersionMismatch)]
    [Arguments("protocol-violation", SessionCloseCode.ProtocolViolation)]
    [Arguments("frame-after-refusal", SessionCloseCode.ProtocolViolation)]
    public async Task OtSes228_FailureDoesNotWaitForHeldClose(
        string scenario,
        SessionCloseCode expectedClose
    )
    {
        var pair = new MemoryDuplexPair();
        var gate = new ControlWriteGateSession(pair.Client);
        var holdClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var closeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        gate.HoldClose = holdClose;
        gate.CloseEntered = closeEntered;

        switch (scenario)
        {
            case "version-mismatch":
                await WriteServerHelloAsync(pair, version: "3.0").ConfigureAwait(false);
                break;
            case "protocol-violation":
                await WriteServerProblemAsync(pair, ProblemCodes.Unauthenticated)
                    .ConfigureAwait(false);
                break;
            default:
                await WriteServerHelloAsync(pair).ConfigureAwait(false);
                await WriteServerProblemAsync(pair, ProblemCodes.Unauthenticated)
                    .ConfigureAwait(false);
                await pair
                    .Server.Control.WriteAsync(
                        FrameBytes.Encode(SessionFrame.End),
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
                break;
        }

        await using var client = NewClient(gate, new ManualTimeProvider(SessionHarness.Start));
        try
        {
            var thrown = await CatchAsync(client.HandshakeAsync(CancellationToken.None).AsTask())
                .ConfigureAwait(false);
            await closeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            if (string.Equals(scenario, "frame-after-refusal", StringComparison.Ordinal))
            {
                Expect.That(thrown?.Problem is not null, $"expected problem, got {thrown}");
            }
            else
            {
                Expect.That(
                    thrown is not null
                        && thrown.Problem is null
                        && thrown.CloseCode == expectedClose,
                    $"expected {expectedClose}, got {thrown}"
                );
            }

            Expect.That(!client.HandshakeCloseEnded.IsCompleted, "close already completed");
        }
        finally
        {
            holdClose.TrySetResult();
        }

        await client.DisposeAsync().ConfigureAwait(false);
        Expect.That(client.CloseCode == expectedClose, $"client close code {client.CloseCode}");
    }

    [Test]
    [Arguments("hello-write")]
    [Arguments("hello-read")]
    [Arguments("authenticate-write")]
    public async Task OtSes228_TransportFaultEndsAsLostConnectionWithCause(string step)
    {
        var fault = new IOException("socket reset");
        var pair = new MemoryDuplexPair();
        var session = new FaultingControlSession(
            pair.Client,
            failWriteNumber: step switch
            {
                "hello-write" => 1,
                "authenticate-write" => 2,
                _ => 0,
            },
            failReadNumber: string.Equals(step, "hello-read", StringComparison.Ordinal) ? 1 : 0,
            fault
        );
        await using var client = NewClient(session, new ManualTimeProvider(SessionHarness.Start));

        var thrown = await CatchAsync(client.HandshakeAsync(CancellationToken.None).AsTask())
            .ConfigureAwait(false);

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.GoingAway
                && ReferenceEquals(thrown.InnerException, fault),
            $"threw {thrown}"
        );
        Expect.That(client.CloseCode == SessionCloseCode.GoingAway, $"client {client.CloseCode}");
        Expect.That(client.RunToken.IsCancellationRequested, "run token not cancelled");
    }

    [Test]
    [Arguments("peer-close")]
    [Arguments("transport-fault")]
    public async Task OtSes228_EndAfterRefusalPreservesProblem(string kind)
    {
        var pair = new MemoryDuplexPair();
        await WriteServerHelloAsync(pair).ConfigureAwait(false);
        await WriteServerProblemAsync(pair, ProblemCodes.Unauthenticated).ConfigureAwait(false);
        var waitAfterRefusal = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var fault = new IOException("read lost after refusal");
        var session = new FaultingControlSession(
            pair.Client,
            failWriteNumber: 0,
            failReadNumber: string.Equals(kind, "transport-fault", StringComparison.Ordinal)
                ? 3
                : 0,
            fault,
            onReadNumber: read =>
            {
                if (read == 3)
                {
                    waitAfterRefusal.TrySetResult();
                }
            }
        );
        await using var client = NewClient(session, new ManualTimeProvider(SessionHarness.Start));

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        if (string.Equals(kind, "peer-close", StringComparison.Ordinal))
        {
            // Wait until both HELLO and PROBLEM have been read so a ProtocolViolation close cannot drop them in flight.
            await waitAfterRefusal.Task.WaitAsync(Wait).ConfigureAwait(false);
            await pair
                .Server.CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
        }

        var thrown = await CatchAsync(handshake).ConfigureAwait(false);
        Expect.That(
            thrown?.Problem is { Status: 401, Detail: null }
                && string.Equals(
                    thrown.Problem.Type,
                    ProblemCodes.TypePrefix + "unauthenticated",
                    StringComparison.Ordinal
                ),
            $"expected refusing problem, got {thrown}"
        );
        var expectedClose = string.Equals(kind, "peer-close", StringComparison.Ordinal)
            ? SessionCloseCode.ProtocolViolation
            : SessionCloseCode.GoingAway;
        Expect.That(client.CloseCode == expectedClose, $"client {client.CloseCode}");
    }

    [Test]
    [Arguments("hello-write")]
    [Arguments("token-provider")]
    [Arguments("hello-read")]
    [Arguments("authenticated-read")]
    [Arguments("after-refusal")]
    public async Task OtSes228_DisposeDuringEachHandshakeWaitEndsCleanly(string stage)
    {
        var pair = new MemoryDuplexPair();
        var gate = new ControlWriteGateSession(pair.Client);
        var holdWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var targetRead = stage switch
        {
            "hello-read" => 1,
            "authenticated-read" => 2,
            "after-refusal" => 3,
            _ => 0,
        };
        var readEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerPending = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        if (string.Equals(stage, "hello-write", StringComparison.Ordinal))
        {
            gate.HoldWrites = holdWrite;
            gate.WriteEntered = writeEntered;
        }
        else if (
            string.Equals(stage, "authenticated-read", StringComparison.Ordinal)
            || string.Equals(stage, "after-refusal", StringComparison.Ordinal)
        )
        {
            await WriteServerHelloAsync(pair).ConfigureAwait(false);
            if (string.Equals(stage, "after-refusal", StringComparison.Ordinal))
            {
                await WriteServerProblemAsync(pair, ProblemCodes.Unauthenticated)
                    .ConfigureAwait(false);
            }
        }

        var session = new FaultingControlSession(
            gate,
            failWriteNumber: 0,
            failReadNumber: 0,
            new IOException("unused"),
            onReadNumber: read =>
            {
                if (targetRead > 0 && read == targetRead)
                {
                    readEntered.TrySetResult();
                }
            }
        );

        AccessTokenProvider tokens = string.Equals(
            stage,
            "token-provider",
            StringComparison.Ordinal
        )
            ? (_, _) =>
            {
                providerEntered.TrySetResult();
                return new ValueTask<string?>(providerPending.Task);
            }
            : static (_, _) => new ValueTask<string?>("member");

        await using var client = new SessionClient(
            session,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            tokens
        );
        try
        {
            var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
            if (string.Equals(stage, "token-provider", StringComparison.Ordinal))
            {
                await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            }
            else if (string.Equals(stage, "hello-write", StringComparison.Ordinal))
            {
                await writeEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            }
            else
            {
                await readEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
            }

            await client.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
            var thrown = await CatchAsync(handshake).ConfigureAwait(false);
            if (string.Equals(stage, "after-refusal", StringComparison.Ordinal))
            {
                Expect.That(thrown?.Problem is not null, $"expected problem, got {thrown}");
            }
            else
            {
                Expect.That(thrown is not null, $"expected handshake failure at {stage}");
            }

            Expect.That(client.RunToken.IsCancellationRequested, "run token not cancelled");
        }
        finally
        {
            holdWrite.TrySetResult();
            providerPending.TrySetResult("member");
        }
    }

    [Test]
    public async Task OtSes228_TimerRacingAuthenticatedNeverReportsBothSuccessAndTimeout()
    {
        for (var i = 0; i < 64; i++)
        {
            var time = new ManualTimeProvider(SessionHarness.Start);
            var pair = new MemoryDuplexPair();
            await WriteServerHelloAsync(pair).ConfigureAwait(false);
            await WriteServerAuthenticatedAsync(pair).ConfigureAwait(false);
            await using var client = NewClient(
                pair.Client,
                time,
                handshakeTimeout: TimeSpan.FromMilliseconds(10)
            );
            var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
            var timerTask = Task.Run(() => time.Advance(TimeSpan.FromMilliseconds(10)));
            var thrown = await CatchAsync(handshake).ConfigureAwait(false);
            await timerTask.WaitAsync(Wait).ConfigureAwait(false);

            if (thrown is null)
            {
                Expect.That(
                    client.CloseCode is null && !client.RunToken.IsCancellationRequested,
                    $"iteration {i}: handshake succeeded but client closed {client.CloseCode}"
                );
            }
            else
            {
                Expect.That(
                    thrown.CloseCode == SessionCloseCode.HandshakeTimeout
                        && client.CloseCode == SessionCloseCode.HandshakeTimeout,
                    $"iteration {i}: threw {thrown}, client {client.CloseCode}"
                );
            }
        }
    }

    [Test]
    public async Task OtSes228_CloseAsyncAfterCancelledHandshakeStillSendsDone()
    {
        var pair = new MemoryDuplexPair();
        using var caller = new CancellationTokenSource();
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            async (_, token) =>
            {
                providerEntered.TrySetResult();
                await providerRelease.Task.WaitAsync(token).ConfigureAwait(false);
                return "member";
            }
        );

        var handshake = client.HandshakeAsync(caller.Token).AsTask();
        _ = await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await caller.CancelAsync().ConfigureAwait(false);

        OperationCanceledException? cancelled = null;
        try
        {
            await handshake.WaitAsync(Wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            cancelled = ex;
        }

        Expect.That(cancelled is not null, $"handshake threw {cancelled}");
        Expect.That(pair.Server.CloseCode is null, $"server closed early {pair.Server.CloseCode}");

        await client.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.Done,
            $"server close code {pair.Server.CloseCode}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.Done,
            $"client close code {client.CloseCode}"
        );
        providerRelease.TrySetResult();
    }

    [Test]
    public async Task OtSes228_SecondHandshakeAsyncOnReadyClientThrowsWithoutEnding()
    {
        var pair = new MemoryDuplexPair();
        await WriteServerHelloAsync(pair).ConfigureAwait(false);
        await WriteServerAuthenticatedAsync(pair).ConfigureAwait(false);
        await using var client = NewClient(
            pair.Client,
            new ManualTimeProvider(SessionHarness.Start)
        );
        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        Expect.That(client.CloseCode is null, $"client closed {client.CloseCode}");

        InvalidOperationException? refused = null;
        try
        {
            await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, $"second handshake threw {refused}");
        Expect.That(client.CloseCode is null, $"second handshake closed {client.CloseCode}");
        Expect.That(!client.RunToken.IsCancellationRequested, "run token was cancelled");
    }

    [Test]
    public async Task OtSes228_ConcurrentHandshakeAsyncIsRejectedWithoutEnding()
    {
        var pair = new MemoryDuplexPair();
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            async (_, token) =>
            {
                providerEntered.TrySetResult();
                await providerRelease.Task.WaitAsync(token).ConfigureAwait(false);
                return "member";
            }
        );

        var first = client.HandshakeAsync(CancellationToken.None).AsTask();
        await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        InvalidOperationException? refused = null;
        try
        {
            await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            refused = ex;
        }

        Expect.That(refused is not null, $"concurrent handshake threw {refused}");
        Expect.That(client.CloseCode is null, $"concurrent handshake closed {client.CloseCode}");
        Expect.That(
            !first.IsCompleted,
            "first handshake ended when the concurrent call was refused"
        );

        providerRelease.TrySetResult();
        await WriteServerHelloAsync(pair).ConfigureAwait(false);
        await WriteServerAuthenticatedAsync(pair).ConfigureAwait(false);
        await first.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(client.CloseCode is null, $"first handshake closed {client.CloseCode}");
    }

    [Test]
    public async Task OtSes228_PeerClosedBeforeProviderThrowsReportsPeerClose()
    {
        var pair = new MemoryDuplexPair();
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var helloObserved = new ManualResetEventSlim(false);
        var failure = new InvalidOperationException("provider failed after peer close");
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = new ManualTimeProvider(SessionHarness.Start),
                EnableAutoRefresh = false,
            },
            (_, _) =>
            {
                // HELLO is already on the wire; wait until the test has read it so EndBothDirections
                // cannot race the assertion, then close the peer and throw synchronously. That hits
                // FailProviderHandshake (SessionClient AcquireTokenAsync catch around tokens(...).AsTask())
                // every run, independent of Task.WhenAny / ThreadPool scheduling.
                providerEntered.TrySetResult();
                if (!helloObserved.Wait(Wait, CancellationToken.None))
                {
                    throw new TimeoutException("HELLO was not observed before provider close");
                }

                // Synchronous peer-close on the client transport (same CloseCode SessionClient reads),
                // then a synchronous throw — hits FailProviderHandshake every run.
                pair.Client.ObservePeerClose(SessionCloseCode.GoingAway);
                throw failure;
            }
        );

        // Run HandshakeAsync on the thread pool: a sync provider that waits would otherwise block the
        // test thread inside HandshakeAsync().AsTask() before HELLO can be read (HELLO write completes
        // synchronously on MemoryDuplex, so AcquireTokenAsync runs on the initiator).
        var handshake = Task.Run(
            () => client.HandshakeAsync(CancellationToken.None).AsTask(),
            CancellationToken.None
        );
        Expect.That(
            (
                await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false)
            ).Length > 0,
            "no HELLO"
        );
        await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        helloObserved.Set();

        var thrown = await CatchAsync(handshake).ConfigureAwait(false);
        Expect.That(
            thrown is { CloseCode: SessionCloseCode.GoingAway },
            $"expected peer GoingAway, got {thrown}"
        );
        Expect.That(
            !ReferenceEquals(thrown, failure),
            "provider exception won over HandshakeFailedException(peer)"
        );
    }

    [Test]
    public async Task OtSes945_HandshakePendingControlWriteTimeoutClaimsOverloaded()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport);
        // heldWrite: 2 = AUTHENTICATE. On R1, AuthenticateWrite + cause took EndAsLostConnection (GoingAway)
        // and/or await _runCts.CancelAsync() deadlocked on a blocking RunToken callback.
        var transport = new CancellingHeldWriteSession(pair.Client, heldWrite: 2, holdClose: true);
        var establishedAt =
            time.GetTimestamp()
            + TimeSpan.FromSeconds(10).Ticks * time.TimestampFrequency / TimeSpan.TicksPerSecond;
        using var releaseCallback = new ManualResetEventSlim(false);
        await using var client = new SessionClient(
            transport,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
                HandshakeTimeout = TimeSpan.FromSeconds(
                    SessionLimits.HandshakeTimeoutCeilingSeconds
                ),
            },
            static (_, _) => new ValueTask<string?>("member"),
            establishedAt
        );
        using var registration = client.RunToken.Register(() => releaseCallback.Wait(Wait + Wait));
        try
        {
            var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
            await transport.Holding.WaitAsync(Wait).ConfigureAwait(false);
            time.Advance(TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds));
            var thrown = await CatchAsync(handshake).ConfigureAwait(false);

            Expect.That(
                thrown is not null
                    && thrown.Problem is null
                    && thrown.CloseCode == SessionCloseCode.Overloaded,
                $"expected Overloaded, got {thrown}"
            );
            Expect.That(
                transport.LostConnections == 0,
                $"EndAsLostConnection ran ({transport.LostConnections})"
            );
            Expect.That(
                !client.HandshakeCloseEnded.IsCompleted,
                "close should still be pending without EndClose"
            );
            // SessionClient.CloseCode is the transport code; with holdClose it stays unset until EndClose.
            Expect.That(
                client.CloseCode is null,
                $"transport closed before EndClose ({client.CloseCode})"
            );

            var dispose = client.DisposeAsync().AsTask();
            Expect.That(!dispose.IsCompleted, "DisposeAsync did not await HandshakeCloseEnded");
            transport.EndClose(null);
            await dispose.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                client.CloseCode == SessionCloseCode.Overloaded,
                $"client close {client.CloseCode}"
            );
        }
        finally
        {
            releaseCallback.Set();
            transport.EndClose(null);
        }
    }

    [Test]
    public async Task OtSes228_AbandonedAuthenticateWriteCancelsAndReleasesControlWrite()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport);
        var transport = new CancellingHeldWriteSession(pair.Client, heldWrite: 2);
        await using var client = NewClient(
            transport,
            time,
            handshakeTimeout: TimeSpan.FromSeconds(4)
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await transport.Holding.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(!transport.WriteCancelled.Task.IsCompleted, "write cancelled before failure");

        time.Advance(TimeSpan.FromSeconds(4));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);
        Expect.That(
            thrown is { CloseCode: SessionCloseCode.HandshakeTimeout },
            $"expected HandshakeTimeout, got {thrown}"
        );
        await transport.WriteCancelled.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            transport.WriteCancelled.Task.IsCompletedSuccessfully,
            "AUTHENTICATE write token was not cancelled on handshake failure"
        );
    }

    [Test]
    public async Task OtSes228_ProviderThrowAfterBudgetLostReportsHandshakeTimeout()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var failure = new InvalidOperationException("provider late");
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
                HandshakeTimeout = TimeSpan.FromSeconds(4),
            },
            async (_, token) =>
            {
                providerEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw failure;
                }

                return "member";
            }
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        _ = await pair.Server.Control.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(4));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"expected HandshakeTimeout, got {thrown}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"client {client.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes228_InternalConstructorArmsOnlyRemainingBudget()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var establishedAt = time.GetTimestamp();
        var pair = new MemoryDuplexPair();
        time.Advance(TimeSpan.FromMilliseconds(1500));
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
                HandshakeTimeout = TimeSpan.FromSeconds(4),
            },
            static (_, _) => new ValueTask<string?>("member"),
            establishedAt
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromMilliseconds(2499));
        Expect.That(!handshake.IsCompleted, "timed out before remaining budget elapsed");
        time.Advance(TimeSpan.FromMilliseconds(1));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"threw {thrown}"
        );
    }

    [Test]
    public async Task OtSes228_HandshakeCloseFaultIsNullOnSuccessfulHandshake()
    {
        var pair = new MemoryDuplexPair();
        await WriteServerHelloAsync(pair).ConfigureAwait(false);
        await WriteServerAuthenticatedAsync(pair).ConfigureAwait(false);
        await using var client = NewClient(
            pair.Client,
            new ManualTimeProvider(SessionHarness.Start)
        );

        await client.HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            client.HandshakeCloseFault is null,
            $"expected null, got {client.HandshakeCloseFault}"
        );

        await client.DisposeAsync().ConfigureAwait(false);
        Expect.That(
            client.HandshakeCloseFault is null,
            $"expected null after dispose, got {client.HandshakeCloseFault}"
        );
    }

    [Test]
    public async Task OtSes228_HandshakeCloseFaultRecordsCloseFailureWithoutReplacingHandshakeError()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        var closeFault = new IOException("close failed");
        await using var client = NewClient(
            new ThrowingCloseSession(pair.Client, closeFault),
            time,
            handshakeTimeout: TimeSpan.FromSeconds(4)
        );

        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromSeconds(4));
        var thrown = await CatchAsync(handshake).ConfigureAwait(false);

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
            $"expected HandshakeTimeout, got {thrown}"
        );

        await client.DisposeAsync().ConfigureAwait(false);
        var fault = client.HandshakeCloseFault;
        Expect.That(
            fault is not null && ReferenceEquals(fault.SourceException, closeFault),
            $"expected close fault, got {fault?.SourceException}"
        );
    }

    [Test]
    public async Task OtSes228_DisposeAsyncDoesNotWaitForACancelCallbackAndRecordsItsLateFault()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        using var releaseCallback = new ManualResetEventSlim();
        var callbackFault = new InvalidOperationException("cancel failed");
        await using var client = NewClient(pair.Client, time);
        using var registration = client.RunToken.Register(() =>
        {
            releaseCallback.Wait(Wait + Wait);
            throw callbackFault;
        });

        try
        {
            await client.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                client.HandshakeCloseFault is null,
                "the callback is still blocked, so no fault can have been recorded"
            );

            releaseCallback.Set();
            await client.CancelFaultRecorded.WaitAsync(Wait).ConfigureAwait(false);

            var fault = client.HandshakeCloseFault;
            Expect.That(
                fault is not null && ContainsException(fault.SourceException, callbackFault),
                $"expected cancel callback fault, got {fault?.SourceException}"
            );
        }
        finally
        {
            releaseCallback.Set();
        }
    }

    [Test]
    public async Task OtSes228_CancelCallbackCallingCloseAndDisposeSynchronouslyDoesNotDeadlock()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        var reentrantCompleted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = NewClient(
            pair.Client,
            time,
            handshakeTimeout: TimeSpan.FromSeconds(4)
        );
        using var registration = client.RunToken.Register(() =>
        {
            var closeCompleted = client.CloseAsync(CancellationToken.None).AsTask().Wait(Wait);
            var disposeCompleted = closeCompleted && client.DisposeAsync().AsTask().Wait(Wait);
            reentrantCompleted.TrySetResult(disposeCompleted);
        });

        time.Advance(TimeSpan.FromSeconds(4));

        var completed = await reentrantCompleted.Task.WaitAsync(Wait + Wait).ConfigureAwait(false);
        Expect.That(
            completed,
            "cancel callback calling CloseAsync/DisposeAsync synchronously deadlocked"
        );
        await client.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes228_PendingHandshakeDisposeAndHandshakeDoNotWaitForBlockedProviderCallback()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        var acceptEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var releaseCallback = new ManualResetEventSlim();
        var callbackFault = new InvalidOperationException("provider cancel failed");
        CancellationTokenRegistration registration = default;
        await using var client = new SessionClient(
            new SignallingAcceptSession(pair.Client, acceptEntered),
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
            },
            async (_, providerToken) =>
            {
                await acceptEntered
                    .Task.WaitAsync(Wait, CancellationToken.None)
                    .ConfigureAwait(false);
                registration = providerToken.Register(() =>
                {
                    releaseCallback.Wait(Wait + Wait);
                    throw callbackFault;
                });
                providerEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, providerToken).ConfigureAwait(false);
                return "member";
            }
        );

        try
        {
            var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
            await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            await client.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
            var thrown = await CatchAsync(handshake).ConfigureAwait(false);
            Expect.That(thrown is not null, "expected handshake failure on dispose");
            Expect.That(
                client.HandshakeCloseFault is null,
                "the callback is still blocked, so no fault can have been recorded"
            );

            releaseCallback.Set();
            await client.CancelFaultRecorded.WaitAsync(Wait).ConfigureAwait(false);

            var fault = client.HandshakeCloseFault;
            Expect.That(
                fault is not null && ContainsException(fault.SourceException, callbackFault),
                $"expected cancel callback fault, got {fault?.SourceException}"
            );
        }
        finally
        {
            releaseCallback.Set();
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes228_FailedHandshakeWithBlockedProviderCallbackReturnsAndRecordsLateFault()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        var acceptEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var releaseCallback = new ManualResetEventSlim();
        var callbackFault = new InvalidOperationException("provider cancel failed");
        CancellationTokenRegistration registration = default;
        await using var client = new SessionClient(
            new SignallingAcceptSession(pair.Client, acceptEntered),
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
                HandshakeTimeout = TimeSpan.FromSeconds(4),
            },
            async (_, providerToken) =>
            {
                await acceptEntered
                    .Task.WaitAsync(Wait, CancellationToken.None)
                    .ConfigureAwait(false);
                registration = providerToken.Register(() =>
                {
                    releaseCallback.Wait(Wait + Wait);
                    throw callbackFault;
                });
                providerEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, providerToken).ConfigureAwait(false);
                return "member";
            }
        );

        try
        {
            var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
            await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            time.Advance(TimeSpan.FromSeconds(4));
            var thrown = await CatchAsync(handshake).ConfigureAwait(false);
            Expect.That(
                thrown is not null
                    && thrown.Problem is null
                    && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
                $"expected HandshakeTimeout, got {thrown}"
            );

            await client.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                client.HandshakeCloseFault is null,
                "the callback is still blocked, so no fault can have been recorded"
            );

            releaseCallback.Set();
            await client.CancelFaultRecorded.WaitAsync(Wait).ConfigureAwait(false);

            var fault = client.HandshakeCloseFault;
            Expect.That(
                fault is not null && ContainsException(fault.SourceException, callbackFault),
                $"expected cancel callback fault, got {fault?.SourceException}"
            );
        }
        finally
        {
            releaseCallback.Set();
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes228_FailedHandshakeWithThrowingCloseAndBlockedProviderCallbackDoesNotWait()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        var closeFault = new IOException("close failed");
        var acceptEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var releaseCallback = new ManualResetEventSlim();
        var callbackFault = new InvalidOperationException("provider cancel failed");
        CancellationTokenRegistration registration = default;
        await using var client = new SessionClient(
            new SignallingAcceptSession(
                new ThrowingCloseSession(pair.Client, closeFault),
                acceptEntered
            ),
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
                HandshakeTimeout = TimeSpan.FromSeconds(4),
            },
            async (_, providerToken) =>
            {
                await acceptEntered
                    .Task.WaitAsync(Wait, CancellationToken.None)
                    .ConfigureAwait(false);
                registration = providerToken.Register(() =>
                {
                    releaseCallback.Wait(Wait + Wait);
                    throw callbackFault;
                });
                providerEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, providerToken).ConfigureAwait(false);
                return "member";
            }
        );

        try
        {
            var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
            await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            time.Advance(TimeSpan.FromSeconds(4));
            var thrown = await CatchAsync(handshake).ConfigureAwait(false);
            Expect.That(
                thrown is not null
                    && thrown.Problem is null
                    && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
                $"expected HandshakeTimeout, got {thrown}"
            );

            await client.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
            var first = client.HandshakeCloseFault;
            Expect.That(
                first is not null && ReferenceEquals(first.SourceException, closeFault),
                $"expected close fault first, got {first?.SourceException}"
            );

            releaseCallback.Set();
            await client.CancelFaultRecorded.WaitAsync(Wait).ConfigureAwait(false);

            var after = client.HandshakeCloseFault;
            Expect.That(
                after is not null && ReferenceEquals(after.SourceException, closeFault),
                $"expected first close fault kept, got {after?.SourceException}"
            );
        }
        finally
        {
            releaseCallback.Set();
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes228_ActiveHandshakeProviderCallbackCallingDisposeSynchronouslyDoesNotDeadlock()
    {
        var time = new ManualTimeProvider(SessionHarness.Start);
        var pair = new MemoryDuplexPair();
        var closeFault = new IOException("close failed");
        var acceptEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var reentrantCompleted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationTokenRegistration registration = default;
        SessionClient? clientHolder = null;
        await using var client = clientHolder = new SessionClient(
            new SignallingAcceptSession(
                new ThrowingCloseSession(pair.Client, closeFault),
                acceptEntered
            ),
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
                HandshakeTimeout = TimeSpan.FromSeconds(4),
            },
            async (_, providerToken) =>
            {
                await acceptEntered
                    .Task.WaitAsync(Wait, CancellationToken.None)
                    .ConfigureAwait(false);
                registration = providerToken.Register(() =>
                {
                    var active = clientHolder!;
                    var closeCompleted = active
                        .CloseAsync(CancellationToken.None)
                        .AsTask()
                        .Wait(Wait);
                    var disposeCompleted =
                        closeCompleted && active.DisposeAsync().AsTask().Wait(Wait);
                    reentrantCompleted.TrySetResult(disposeCompleted);
                });
                providerEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, providerToken).ConfigureAwait(false);
                return "member";
            }
        );

        try
        {
            var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
            await providerEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            time.Advance(TimeSpan.FromSeconds(4));
            var completed = await reentrantCompleted
                .Task.WaitAsync(Wait + Wait)
                .ConfigureAwait(false);
            Expect.That(
                completed,
                "active-handshake provider callback calling CloseAsync/DisposeAsync synchronously deadlocked"
            );
            var thrown = await CatchAsync(handshake).ConfigureAwait(false);
            Expect.That(
                thrown is not null
                    && thrown.Problem is null
                    && thrown.CloseCode == SessionCloseCode.HandshakeTimeout,
                $"expected HandshakeTimeout, got {thrown}"
            );
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class SignallingAcceptSession(
        IDuplexSession inner,
        TaskCompletionSource acceptEntered
    ) : IDuplexSession
    {
        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await using var enumerator = inner
                .AcceptStreamsAsync(cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            var next = enumerator.MoveNextAsync();
            acceptEntered.TrySetResult();
            while (await next.ConfigureAwait(false))
            {
                yield return enumerator.Current;
                next = enumerator.MoveNextAsync();
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);
    }

    private static bool ContainsException(Exception actual, Exception expected)
    {
        if (ReferenceEquals(actual, expected))
        {
            return true;
        }

        if (actual is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                if (ReferenceEquals(inner, expected))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class ThrowingCloseSession(IDuplexSession inner, Exception fault)
        : IDuplexSession
    {
        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            ValueTask.FromException(fault);
    }

    /// <summary>
    /// Holds one control write and completes it only when its cancellation token fires (so an abandoned
    /// AUTHENTICATE / HELLO write can prove the handshake cancelled its token immediately).
    /// </summary>
    private sealed class CancellingHeldWriteSession(
        IDuplexSession inner,
        int heldWrite,
        bool holdClose = false
    ) : IDuplexSession, ILostConnection
    {
        private readonly CancellingHeldWriteStream _control = new(inner.Control, heldWrite);
        private readonly TaskCompletionSource _closeEnd = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _lostConnections;

        internal Task Holding => _control.Holding.Task;

        internal TaskCompletionSource WriteCancelled => _control.WriteCancelled;

        internal int LostConnections => Volatile.Read(ref _lostConnections);

        internal void EndClose(Exception? fault)
        {
            if (fault is null)
            {
                _closeEnd.TrySetResult();
            }
            else
            {
                _closeEnd.TrySetException(fault);
            }
        }

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => _control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public void LoseConnection()
        {
            Interlocked.Increment(ref _lostConnections);
            (inner as ILostConnection)?.LoseConnection();
        }

        public async ValueTask CloseAsync(
            SessionCloseCode code,
            CancellationToken cancellationToken
        )
        {
            if (holdClose)
            {
                await _closeEnd.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await inner.CloseAsync(code, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CancellingHeldWriteStream(IDuplexStream inner, int heldWrite)
        : IDuplexStream
    {
        private int _writes;

        internal TaskCompletionSource Holding { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource WriteCancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StreamResetCode? PeerReset => inner.PeerReset;

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            if (Interlocked.Increment(ref _writes) == heldWrite)
            {
                Holding.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    WriteCancelled.TrySetResult();
                    throw;
                }
            }

            await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }

    private static SessionClient NewClient(
        IDuplexSession transport,
        ManualTimeProvider time,
        TimeSpan? handshakeTimeout = null
    ) =>
        new(
            transport,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
                HandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(10),
            },
            static (_, _) => new ValueTask<string?>("member")
        );

    private static async Task<HandshakeFailedException?> CatchAsync(Task handshake)
    {
        try
        {
            await handshake.WaitAsync(Wait).ConfigureAwait(false);
            return null;
        }
        catch (HandshakeFailedException ex)
        {
            return ex;
        }
    }

    private static async Task WriteServerHelloAsync(MemoryDuplexPair pair, string version = "2.1")
    {
        await pair
            .Server.Control.WriteAsync(
                FrameBytes.Encode(
                    FrameType.Hello,
                    pair.Server.Codec,
                    (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello(version))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    private static async Task WriteServerAuthenticatedAsync(MemoryDuplexPair pair)
    {
        await pair
            .Server.Control.WriteAsync(
                FrameBytes.Encode(
                    FrameType.Authenticated,
                    pair.Server.Codec,
                    static (codec, output) =>
                        ProtocolCodec.WriteAuthenticated(
                            codec,
                            output,
                            new Authenticated(60_000_000)
                        )
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    private sealed class FaultingControlSession(
        IDuplexSession inner,
        int failWriteNumber,
        int failReadNumber,
        Exception fault,
        Action<int>? onReadNumber = null
    ) : IDuplexSession, ILostConnection
    {
        private readonly FaultingControlStream _control = new(
            inner.Control,
            failWriteNumber,
            failReadNumber,
            fault,
            onReadNumber
        );

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => _control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public void LoseConnection() => ((ILostConnection)inner).LoseConnection();

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);
    }

    private sealed class FaultingControlStream(
        IDuplexStream inner,
        int failWriteNumber,
        int failReadNumber,
        Exception fault,
        Action<int>? onReadNumber
    ) : IDuplexStream
    {
        private int _writes;
        private int _reads;

        public StreamResetCode? PeerReset => inner.PeerReset;

        public ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        ) =>
            failWriteNumber > 0 && Interlocked.Increment(ref _writes) == failWriteNumber
                ? ValueTask.FromException(fault)
                : inner.WriteAsync(frame, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
        {
            var read = Interlocked.Increment(ref _reads);
            onReadNumber?.Invoke(read);
            return failReadNumber > 0 && read == failReadNumber
                ? ValueTask.FromException<ReadOnlyMemory<byte>>(fault)
                : inner.ReadAsync(cancellationToken);
        }

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }

    private static async Task WriteServerProblemAsync(MemoryDuplexPair pair, Problem problem)
    {
        await pair
            .Server.Control.WriteAsync(
                FrameBytes.Encode(
                    FrameType.Problem,
                    pair.Server.Codec,
                    (codec, output) => ProtocolCodec.WriteProblem(codec, output, problem)
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes every control frame to the peer at once, then holds the completion of the second write
    /// (<c>AUTHENTICATE</c>) until released, so AUTHENTICATED can arrive while that write is still pending.
    /// </summary>
    private sealed class DelayedAuthenticateCompletionSession(
        IDuplexSession inner,
        TaskCompletionSource release,
        Action authenticateHeld
    ) : IDuplexSession
    {
        private readonly DelayedAuthenticateCompletionStream _control = new(
            inner.Control,
            release,
            authenticateHeld
        );

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => _control;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);
    }

    private sealed class DelayedAuthenticateCompletionStream(
        IDuplexStream inner,
        TaskCompletionSource release,
        Action authenticateHeld
    ) : IDuplexStream
    {
        private int _writes;

        public StreamResetCode? PeerReset => inner.PeerReset;

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            if (Interlocked.Increment(ref _writes) == 2)
            {
                authenticateHeld();
                await release.Task.ConfigureAwait(false);
            }
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }
}
