// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OpenTransport.NET-archive#88: the client closes <c>protocol-violation</c> only for a frame the peer got wrong. A refresh callback that
/// throws is the application's fault. The server side is written by hand so it can grant any lifetime.
/// </summary>
[NotInParallel]
internal sealed partial class ClientRefreshFaultTests
{
    // OpenTransport.NET-archive#88 round 2: a refresh callback that throws does not stop the client. The control loop keeps reading (a DRAIN
    // and the next REFRESHED are read), the next RefreshAuthenticationAsync fails at once with the callback's
    // exception and sends nothing, the one after it refreshes, and DisposeAsync raises a fault nobody took. Every
    // wait is bounded, so a hang is a failure, not a stuck run.
    [Test]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The test disposes the client itself to observe what its dispose raises; the finally disposes it when an assertion fails first."
    )]
    public async Task ARefreshCallbackThatThrowsKeepsTheClientWorkingAndIsRaisedOnce()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var calls = 0;
        SessionClient? client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>("member-" + Interlocked.Increment(ref calls))
        );
        Exception? raised;
        try
        {
            client.AuthenticationRefreshed += _ =>
                throw new ArgumentOutOfRangeException("lifetime", "the application's own fault");
            await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);

            // The first refresh completes; its callback throws.
            var first = await RefreshOnceAsync(pair, client).ConfigureAwait(false);
            Expect.That(first == TimeSpan.FromSeconds(300), $"{first}");

            // The control loop still reads: a DRAIN is read, and the client did not close.
            await WriteServerControlAsync(pair, FrameType.Drain, null).ConfigureAwait(false);

            // The next call fails at once with the callback's exception and sends nothing.
            Exception? surfaced = null;
            try
            {
                _ = await client
                    .RefreshAuthenticationAsync(CancellationToken.None)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(10))
                    .ConfigureAwait(false);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                surfaced = ex;
            }

            Expect.That(
                surfaced is not null,
                "the callback's exception was not raised by the next refresh"
            );
            var nothing = pair.Server.Control.ReadAsync(CancellationToken.None).AsTask();
            Expect.That(!nothing.IsCompleted, "the failed call sent a REFRESH");

            // The one after it refreshes: the loop read the DRAIN and reads this REFRESHED.
            var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
            var sent = Read(
                pair,
                await nothing.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false)
            );
            Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
            await WriteServerControlAsync(
                    pair,
                    FrameType.Refreshed,
                    (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
                )
                .ConfigureAwait(false);
            var second = await refresh.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Expect.That(second == TimeSpan.FromSeconds(300), $"{second}");
            Expect.That(pair.Client.CloseCode is null, $"client closed {pair.Client.CloseCode}");

            // That callback threw too, and no call took it: DisposeAsync raises it.
            raised = null;
            try
            {
                var disposing = client;
                client = null;
                await disposing
                    .DisposeAsync()
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(10))
                    .ConfigureAwait(false);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                raised = ex;
            }
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }

        Expect.That(raised is not null, "dispose did not raise the untaken callback exception");
        Expect.That(pair.Client.CloseCode is null, $"client closed {pair.Client.CloseCode}");
    }

    // OpenTransport.NET-archive#88 round 2: after DisposeAsync no refresh timer is armed again and no refresh runs on the disposed client.
    [Test]
    public async Task NoRefreshRunsAfterTheClientIsDisposed()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = true,
            },
            (_, _) => new ValueTask<string?>("member")
        );
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        await client.DisposeAsync().ConfigureAwait(false);

        // The refresh was due at 150 s. The timer is stopped, so advancing past it starts nothing: no REFRESH,
        // and no refresh on the disposed client's cancellation source.
        time.Advance(TimeSpan.FromSeconds(600));
        var next = pair.Server.Control.ReadAsync(CancellationToken.None).AsTask();
        Expect.That(!next.IsCompleted, "a REFRESH was sent after the client was disposed");
    }

    // OpenTransport.NET-archive#176: the server closes the session right after its PROBLEM, and the close arrives first (here the PROBLEM is
    // never read). The pending refresh fails with the session's close code instead of waiting for ever.
    private static async Task APendingRefreshFailsWithTheCloseCodeWhenTheSessionClosesScenario()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");

        await pair
            .Server.CloseAsync(SessionCloseCode.SubjectChanged, CancellationToken.None)
            .ConfigureAwait(false);
        var closed = await Caught(refresh).ConfigureAwait(false);
        Expect.That(
            closed is SessionClosedException { CloseCode: SessionCloseCode.SubjectChanged },
            $"the pending refresh ended with {closed?.GetType().Name}: {closed?.Message}"
        );

        // A refresh after the end fails the same way at once.
        var late = await Caught(client.RefreshAuthenticationAsync(CancellationToken.None).AsTask())
            .ConfigureAwait(false);
        Expect.That(
            late is SessionClosedException { CloseCode: SessionCloseCode.SubjectChanged },
            $"a later refresh ended with {late?.GetType().Name}: {late?.Message}"
        );
    }

    // OpenTransport.NET-archive#176: a refresh waiting for the gate behind another one ends with the session too, on DisposeAsync.
    private static async Task ARefreshWaitingForTheGateFailsWhenTheClientIsDisposedScenario()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        var first = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        _ = await ReadServerControlAsync(pair).ConfigureAwait(false);
        var second = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        Expect.That(!second.IsCompleted, "the second refresh did not wait for the first");

        await client
            .DisposeAsync()
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10))
            .ConfigureAwait(false);
        var firstEnd = await Caught(first).ConfigureAwait(false);
        var secondEnd = await Caught(second).ConfigureAwait(false);
        Expect.That(
            firstEnd is SessionClosedException,
            $"the first refresh ended with {firstEnd?.GetType().Name}"
        );
        Expect.That(
            secondEnd is SessionClosedException,
            $"the waiting refresh ended with {secondEnd?.GetType().Name}"
        );
    }

    // OpenTransport.NET-archive#88 round 3: an automatic refresh whose token provider throws keeps that failure instead of faulting its task,
    // so DisposeAsync awaits the control loop and raises the first kept fault: here the callback's, kept earlier.
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The test disposes the client itself to observe what its dispose raises; the finally disposes it when an assertion fails first."
    )]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test asserts which exception comes out; a wrong one must be reported, not thrown past the assertion."
    )]
    private static async Task AnAutomaticRefreshFailureDoesNotHideTheKeptCallbackFaultScenario()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var calls = 0;
        var autoEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        SessionClient? client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = true,
            },
            (_, _) =>
            {
                if (Interlocked.Increment(ref calls) < 3)
                {
                    return new ValueTask<string?>("member-" + calls);
                }

                autoEntered.TrySetResult();
                throw new System.Net.Http.HttpRequestException("the token endpoint is down");
            }
        );
        Exception? raised = null;
        try
        {
            client.AuthenticationRefreshed += _ =>
                throw new ArgumentOutOfRangeException("lifetime", "the application's own fault");
            await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
            _ = await RefreshOnceAsync(pair, client).ConfigureAwait(false);

            // The refresh scheduled from that lifetime is due at 150 s; its provider throws.
            time.Advance(TimeSpan.FromSeconds(150));
            await autoEntered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            try
            {
                var disposing = client;
                client = null;
                await disposing
                    .DisposeAsync()
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(10))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                raised = ex;
            }
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }

        Expect.That(
            raised is ArgumentOutOfRangeException,
            $"dispose raised {raised?.GetType().Name}: {raised?.Message}"
        );
    }

    // OpenTransport.NET-archive#176 round 3: a refresh still in its token provider when DisposeAsync runs ends with SessionClosedException,
    // not with an ObjectDisposedException of the client's write gate.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test asserts which exception comes out; a wrong one must be reported, not thrown past the assertion."
    )]
    private static async Task ARefreshInTheProviderDuringDisposeFailsWithSessionClosedScenario()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = false,
            },
            async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return "member-1";
                }

                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return "member-" + calls;
            }
        );
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await client
            .DisposeAsync()
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10))
            .ConfigureAwait(false);
        release.TrySetResult();

        Exception? ended = null;
        try
        {
            await refresh.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ended = ex;
        }

        Expect.That(
            ended is SessionClosedException,
            $"the refresh ended with {ended?.GetType().Name}: {ended?.Message}"
        );
    }

    // OpenTransport.NET-archive#88/#176 round 4: no dispose path leaves a faulted task nobody observes. Each scenario runs, then the
    // finalizers run; a task exception that reaches them fails the test. Leaks of earlier tests are drained before
    // the handler is subscribed, and the class runs alone, as the observed-task tests of SessionHardeningTests do.
    [Test]
    public Task APendingRefreshFailsWithTheCloseCodeWhenTheSessionCloses() =>
        ExpectNoUnobservedAsync(APendingRefreshFailsWithTheCloseCodeWhenTheSessionClosesScenario);

    [Test]
    public Task ARefreshWaitingForTheGateFailsWhenTheClientIsDisposed() =>
        ExpectNoUnobservedAsync(ARefreshWaitingForTheGateFailsWhenTheClientIsDisposedScenario);

    [Test]
    public Task AnAutomaticRefreshFailureDoesNotHideTheKeptCallbackFault() =>
        ExpectNoUnobservedAsync(AnAutomaticRefreshFailureDoesNotHideTheKeptCallbackFaultScenario);

    [Test]
    public Task ARefreshInTheProviderDuringDisposeFailsWithSessionClosed() =>
        ExpectNoUnobservedAsync(ARefreshInTheProviderDuringDisposeFailsWithSessionClosedScenario);

    [Test]
    public async Task DisposeAndCloseAreNoOpsAfterTheFirstAndTogether()
    {
        for (var i = 0; i < 20; i++)
        {
            var (pair, client) = await ConnectedClientAsync(autoRefresh: false)
                .ConfigureAwait(false);
            if (i == 0)
            {
                await client.DisposeAsync().ConfigureAwait(false);
                await client.DisposeAsync().ConfigureAwait(false);
                await client.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                // A close and a dispose at the same time.
                var close = Task.Run(async () =>
                    await client.CloseAsync(CancellationToken.None).ConfigureAwait(false)
                );
                var dispose = Task.Run(async () =>
                    await client.DisposeAsync().ConfigureAwait(false)
                );
                await Task.WhenAll(close, dispose)
                    .WaitAsync(TimeSpan.FromSeconds(10))
                    .ConfigureAwait(false);
                await client.DisposeAsync().ConfigureAwait(false);
            }

            _ = pair;
        }
    }

    // OT-SES-263 (it replaces the keeping of OpenTransport.NET-archive#88 round 4): a provider failure of the automatic refresh is a
    // failed attempt, reported once and not kept for DisposeAsync: a null token, an InvalidOperationException of the
    // provider, and a timeout of the provider (a cancellation of its own token).
    [Test]
    [Arguments("null")]
    [Arguments("invalid")]
    [Arguments("timeout")]
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test asserts which exception comes out; a wrong one must be reported, not thrown past the assertion."
    )]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The test disposes the client itself, which is what it observes."
    )]
    public async Task AnAutomaticRefreshProviderFailureIsReportedOnceAndNotKept(string failure)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource();
        await timeout.CancelAsync().ConfigureAwait(false);
        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = true,
            },
            async (_, _) =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call != 2)
                {
                    return "member-" + call;
                }

                // The automatic refresh: it fails once the test let a user refresh queue behind it.
                entered.TrySetResult();
                await proceed.Task.ConfigureAwait(false);
                return failure switch
                {
                    "null" => (string)null!,
                    "invalid" => throw new InvalidOperationException(
                        "the provider is misconfigured"
                    ),
                    _ => throw new TaskCanceledException(
                        "the token endpoint timed out",
                        null,
                        timeout.Token
                    ),
                };
            }
        );
        var reported = 0;
        client.AuthenticationRefreshFailed += problem =>
        {
            if (problem?.Title == "token-provider-failed")
            {
                Interlocked.Increment(ref reported);
            }
        };
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(150));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        // A user refresh passes its check for a kept fault and waits for the gate the automatic one holds. The
        // automatic refresh then fails and reports its failure before it lets the gate go; the user refresh completes,
        // and only then does the client stop, so the failure is never the client's own stop.
        var user = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        proceed.TrySetResult();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await WriteServerControlAsync(
                pair,
                FrameType.Refreshed,
                (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
            )
            .ConfigureAwait(false);
        _ = await user.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        Exception? raised = null;
        try
        {
            await client
                .DisposeAsync()
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            raised = ex;
        }

        Expect.That(
            raised is null,
            $"{failure}: dispose raised {raised?.GetType().Name}: {raised?.Message}"
        );
        Expect.That(Volatile.Read(ref reported) == 1, $"{failure}: reported {reported}");
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The test disposes the client itself, which is what it observes."
    )]
    private static async Task<(MemoryDuplexPair Pair, SessionClient Client)> ConnectedClientAsync(
        bool autoRefresh
    )
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = "2.1",
                TimeProvider = time,
                EnableAutoRefresh = autoRefresh,
            },
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        await HandshakeAsync(pair, client, TimeSpan.FromSeconds(300)).ConfigureAwait(false);
        return (pair, client);
    }

    private static async Task ExpectNoUnobservedAsync(Func<Task> scenario)
    {
        Collect();
        var unobserved = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            lock (unobserved)
            {
                unobserved.Add(args.Exception);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await RunAsync(scenario).ConfigureAwait(false);
            Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        lock (unobserved)
        {
            Expect.That(
                unobserved.Count == 0,
                "unobserved task exceptions: "
                    + string.Join(
                        " | ",
                        unobserved.Select(e =>
                            e.InnerException?.GetType().Name + ": " + e.InnerException?.Message
                        )
                    )
            );
        }
    }

    // On a pool thread and not inlined, so nothing the scenario created stays reachable from this frame or its stack
    // when the finalizers run.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task RunAsync(Func<Task> scenario) => Task.Run(scenario);

    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    // Waits at most 10 s, so a refresh that hangs is a failure.
    private static async Task<Exception?> Caught(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            return null;
        }
        catch (TimeoutException ex)
        {
            return ex;
        }
        catch (InvalidOperationException ex)
        {
            return ex;
        }
    }

    private static async Task<TimeSpan> RefreshOnceAsync(
        MemoryDuplexPair pair,
        SessionClient client
    )
    {
        var refresh = client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        var sent = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(sent.Type == FrameType.Refresh, $"got {sent.Type}");
        await WriteServerControlAsync(
                pair,
                FrameType.Refreshed,
                (c, o) => ProtocolCodec.WriteRefreshed(c, o, new Refreshed(300_000_000))
            )
            .ConfigureAwait(false);
        return await refresh.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    }

    /// <summary>
    /// OT-SES-228: a provider that throws for <c>AUTHENTICATE</c> fails the handshake with its own exception, and the
    /// client closes the session <c>internal-error</c> without an <c>AUTHENTICATE</c>.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes228_AProviderThatThrowsAtTheHandshakeClosesInternalError(
        SessionTransportKind transport
    )
    {
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.MessagePack);
        var answer = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions { CatalogVersion = "2.1" },
            (_, _) => new ValueTask<string?>(answer.Task)
        );
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        var hello = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(hello.Type == FrameType.Hello, $"got {hello.Type}");

        var failure = new InvalidOperationException("the token source is down");
        answer.SetException(failure);
        Exception? caught = null;
        try
        {
            await handshake.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        Expect.That(ReferenceEquals(caught, failure), $"the handshake threw {caught}");
        Expect.That(
            client.CloseCode == SessionCloseCode.InternalError,
            $"client close code {client.CloseCode}"
        );
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.InternalError,
            $"server close code {pair.Server.CloseCode}"
        );
        Expect.That(client.RunToken.IsCancellationRequested, "the run token is not cancelled");
        var next = await pair
            .Server.Control.ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10))
            .ConfigureAwait(false);
        Expect.That(next.Length == 0, "an AUTHENTICATE followed the failure of the provider");
    }

    /// <summary>
    /// OT-SES-228: the failure of the provider is thrown while the close is still pending in the transport. Neither a
    /// caller that cancels then nor a close that fails replaces it, the client session has ended, and the dispose waits
    /// for the close without raising a close failure (that would replace the provider's exception in an await using).
    /// </summary>
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task OtSes228_AProviderThatThrowsIsReportedWhileTheCloseIsPending(
        bool callerCancels,
        bool closeFails
    )
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        using var caller = new CancellationTokenSource();
        PendingCloseSession? transport = null;
        SessionClient? client = null;
        try
        {
            transport = new PendingCloseSession(
                pair.Client,
                () =>
                {
                    if (callerCancels)
                    {
                        caller.Cancel();
                    }
                }
            );
            var failure = new InvalidOperationException("the token source is down");
            var calls = 0;
            client = new SessionClient(
                transport,
                new SessionClientOptions { CatalogVersion = "2.1" },
                (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return ValueTask.FromException<string?>(failure);
                }
            );

            var thrown = await Catch(client.HandshakeAsync(caller.Token).AsTask())
                .ConfigureAwait(false);
            Expect.That(ReferenceEquals(thrown, failure), $"the handshake threw {thrown}");
            Expect.That(
                transport.CloseCode == SessionCloseCode.InternalError,
                $"close code {transport.CloseCode}"
            );
            Expect.That(!client.HandshakeCloseEnded.IsCompleted, "the close is not pending");
            Expect.That(client.RunToken.IsCancellationRequested, "the run token is not cancelled");

            var refresh = await Catch(
                    client.RefreshAuthenticationAsync(CancellationToken.None).AsTask()
                )
                .ConfigureAwait(false);
            Expect.That(
                refresh is SessionClosedException { CloseCode: SessionCloseCode.InternalError },
                $"the refresh threw {refresh}"
            );
            Expect.That(calls == 1, $"provider calls {calls}");

            var disposedClient = client;
            var dispose = disposedClient.DisposeAsync().AsTask();
            client = null;
            Expect.That(!dispose.IsCompleted, "the dispose left the close running");
            transport.EndClose(closeFails ? new InvalidOperationException("close-boom") : null);
            var raised = await Catch(dispose).ConfigureAwait(false);
            Expect.That(raised is null, $"the dispose raised {raised}");
            Expect.That(
                disposedClient.HandshakeCloseEnded.IsCompleted,
                "the close is still running"
            );
        }
        finally
        {
            if (client is not null)
            {
                transport?.EndClose(null);
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// OT-SES-228: while the failed-provider close is still pending, an explicit <see cref="SessionClient.CloseAsync"/>
    /// must not overwrite <c>internal-error</c> with <c>done</c> or send a second transport close.
    /// </summary>
    [Test]
    public async Task OtSes228_CloseAsyncDuringPendingProviderFailureCloseDoesNotSendDone()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        PendingCloseSession? transport = null;
        SessionClient? client = null;
        try
        {
            transport = new PendingCloseSession(pair.Client, static () => { });
            var failure = new InvalidOperationException("the token source is down");
            client = new SessionClient(
                transport,
                new SessionClientOptions { CatalogVersion = "2.1" },
                (_, _) => ValueTask.FromException<string?>(failure)
            );

            var thrown = await Catch(client.HandshakeAsync(CancellationToken.None).AsTask())
                .ConfigureAwait(false);
            Expect.That(ReferenceEquals(thrown, failure), $"the handshake threw {thrown}");
            Expect.That(
                transport.CloseCode == SessionCloseCode.InternalError,
                $"close code {transport.CloseCode}"
            );
            Expect.That(transport.CloseCount == 1, $"close count {transport.CloseCount}");
            Expect.That(!client.HandshakeCloseEnded.IsCompleted, "the close is not pending");

            await client.CloseAsync(CancellationToken.None).ConfigureAwait(false);

            Expect.That(
                transport.CloseCode == SessionCloseCode.InternalError,
                $"close code after CloseAsync {transport.CloseCode}"
            );
            Expect.That(
                transport.CloseCount == 1,
                $"CloseAsync sent a second close (count {transport.CloseCount})"
            );
            Expect.That(
                transport.CloseCodes.All(code => code == SessionCloseCode.InternalError),
                $"close codes {string.Join(',', transport.CloseCodes)}"
            );

            var dispose = client.DisposeAsync().AsTask();
            client = null;
            transport.EndClose(null);
            var raised = await Catch(dispose).ConfigureAwait(false);
            Expect.That(raised is null, $"the dispose raised {raised}");
        }
        finally
        {
            if (client is not null)
            {
                transport?.EndClose(null);
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>A provider that fails after its caller cancelled has still failed: the session is closed.</summary>
    [Test]
    public async Task OtSes228_AProviderThatThrowsAfterTheCallerCancelledStillCloses()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        using var caller = new CancellationTokenSource();
        var failure = new InvalidOperationException("the token source is down");
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions { CatalogVersion = "2.1" },
            async (_, _) =>
            {
                await caller.CancelAsync().ConfigureAwait(false);
                throw failure;
            }
        );

        var thrown = await Catch(client.HandshakeAsync(caller.Token).AsTask())
            .ConfigureAwait(false);
        Expect.That(ReferenceEquals(thrown, failure), $"the handshake threw {thrown}");
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.InternalError,
            $"server close code {pair.Server.CloseCode}"
        );
    }

    /// <summary>
    /// A session that records its close code at once and whose close then stays pending until the test ends it or its
    /// token is cancelled, as a WebTransport close does while the peer leaves the CONNECT stream open.
    /// </summary>
    private sealed class PendingCloseSession(IDuplexSession inner, Action closing) : IDuplexSession
    {
        private readonly TaskCompletionSource _end = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly List<SessionCloseCode> _closeCodes = [];
        private SessionCloseCode? _closeCode;

        internal int CloseCount => _closeCodes.Count;

        internal IReadOnlyList<SessionCloseCode> CloseCodes => _closeCodes;

        internal void EndClose(Exception? fault)
        {
            if (fault is null)
            {
                _end.TrySetResult();
            }
            else
            {
                _end.TrySetException(fault);
            }
        }

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IDuplexStream Control => inner.Control;

        public SessionCloseCode? CloseCode => _closeCode ?? inner.CloseCode;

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

        public async ValueTask CloseAsync(
            SessionCloseCode code,
            CancellationToken cancellationToken
        )
        {
            _closeCodes.Add(code);
            _closeCode = code;
            closing();
            await _end.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await inner.CloseAsync(code, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A handshake that its caller cancels is no failure of the provider: no <c>internal-error</c> is sent.</summary>
    [Test]
    public async Task OtSes228_ACancelledHandshakeIsNoFailureOfTheProvider()
    {
        var pair = new MemoryDuplexPair(
            SessionTransportKind.WebTransport,
            SessionCodecKind.MessagePack
        );
        await using var client = new SessionClient(
            pair.Client,
            new SessionClientOptions { CatalogVersion = "2.1" },
            async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return "never";
            }
        );
        using var caller = new CancellationTokenSource();
        var handshake = client.HandshakeAsync(caller.Token).AsTask();
        var hello = await ReadServerControlAsync(pair).ConfigureAwait(false);
        Expect.That(hello.Type == FrameType.Hello, $"got {hello.Type}");

        await caller.CancelAsync().ConfigureAwait(false);
        var cancelled = false;
        try
        {
            await handshake.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(cancelled, "the cancelled handshake did not throw");
        Expect.That(
            pair.Server.CloseCode is null,
            $"the client closed {pair.Server.CloseCode} for a cancelled handshake"
        );
    }

    private static async Task HandshakeAsync(
        MemoryDuplexPair pair,
        SessionClient client,
        TimeSpan lifetime
    )
    {
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        Expect.That(
            (await ReadServerControlAsync(pair).ConfigureAwait(false)).Type == FrameType.Hello,
            "HELLO"
        );
        Expect.That(
            (await ReadServerControlAsync(pair).ConfigureAwait(false)).Type
                == FrameType.Authenticate,
            "AUTHENTICATE"
        );
        await WriteServerControlAsync(
                pair,
                FrameType.Hello,
                (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("2.1"))
            )
            .ConfigureAwait(false);
        await WriteServerControlAsync(
                pair,
                FrameType.Authenticated,
                (c, o) =>
                    ProtocolCodec.WriteAuthenticated(c, o, new Authenticated(lifetime.Ticks / 10))
            )
            .ConfigureAwait(false);
        await handshake.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    }

    private static async Task<SessionFrame> ReadServerControlAsync(MemoryDuplexPair pair)
    {
        var raw = await pair
            .Server.Control.ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10))
            .ConfigureAwait(false);
        return Read(pair, raw);
    }

    private static SessionFrame Read(MemoryDuplexPair pair, ReadOnlyMemory<byte> raw)
    {
        var reason = FrameCodec.TryRead(
            raw.Span,
            pair.Server.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None && frame is not null, $"control read {reason}");
        return frame!;
    }

    private static Task WriteServerControlAsync(
        MemoryDuplexPair pair,
        FrameType type,
        Func<SessionCodecKind, IBufferWriter<byte>, WireReason>? write
    ) =>
        pair
            .Server.Control.WriteAsync(
                write is null
                    ? FrameBytes.Encode(new SessionFrame(type, ReadOnlyMemory<byte>.Empty))
                    : FrameBytes.Encode(type, pair.Server.Codec, write),
                CancellationToken.None
            )
            .AsTask();
}
