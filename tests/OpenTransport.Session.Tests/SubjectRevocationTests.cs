using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class SubjectRevocationTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Test]
    public async Task OtSes225_RevokeBySubjectStartsAllClosesConcurrently()
    {
        await using var first = SessionHarness.StartReady();
        await using var second = SessionHarness.StartReady();
        await first.HandshakeAsync("member").ConfigureAwait(false);
        await second.HandshakeAsync("member").ConfigureAwait(false);

        first.HoldServerClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        first.ServerCloseEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var tracked = new List<SessionServer> { first.Server, second.Server };
        var revoking = SubjectRevocation
            .RevokeAsync(
                tracked,
                new HeldSessions(),
                static s => s,
                "s1",
                FixtureValidator.ISSUER,
                default
            )
            .AsTask();

        await first.ServerCloseEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
        // Second target must finish closing while the first target's close write is still stalled.
        await second.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
        Expect.That(!revoking.IsCompleted, "revoke returned before the stalled target ended");
        Expect.That(
            SubjectRevocation.Count(tracked, static s => s, "s1", FixtureValidator.ISSUER) == 0,
            "closing targets were still counted"
        );

        first.HoldServerClose.TrySetResult();
        var revoked = await revoking.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(revoked == 2, $"revoked {revoked}");
        await first.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectIsolatesThrowingTargetAndClosesOthers()
    {
        var firstPair = new MemoryDuplexPair();
        var secondPair = new MemoryDuplexPair();
        var options = new SessionOptions
        {
            TimeProvider = new ManualTimeProvider(SessionHarness.Start),
        };
        var failing = new FaultingCloseSession(
            firstPair.Server,
            _ => ValueTask.FromException(new InvalidOperationException("boom"))
        );
        await using var firstServer = new SessionServer(
            failing,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        await using var secondServer = new SessionServer(
            secondPair.Server,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        firstServer.Start();
        secondServer.Start();

        await HandshakeAsync(firstPair.Client, "member").ConfigureAwait(false);
        await HandshakeAsync(secondPair.Client, "member").ConfigureAwait(false);

        var tracked = new List<SessionServer> { firstServer, secondServer };
        Exception? thrown = null;
        try
        {
            _ = await SubjectRevocation
                .RevokeAsync(
                    tracked,
                    new HeldSessions(),
                    static s => s,
                    "s1",
                    FixtureValidator.ISSUER,
                    default
                )
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        Expect.That(thrown is not null, "first target's exception was swallowed");
        await secondPair.Server.WhenClosed.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            secondPair.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"second close {secondPair.Server.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectMarksAllClosingEvenWhenAlreadyCancelled()
    {
        var firstPair = new MemoryDuplexPair();
        var secondPair = new MemoryDuplexPair();
        var options = new SessionOptions
        {
            TimeProvider = new ManualTimeProvider(SessionHarness.Start),
        };
        var cancelFirst = new FaultingCloseSession(
            firstPair.Server,
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }
        );
        var cancelSecond = new FaultingCloseSession(
            secondPair.Server,
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }
        );
        await using var firstServer = new SessionServer(
            cancelFirst,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        await using var secondServer = new SessionServer(
            cancelSecond,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        firstServer.Start();
        secondServer.Start();

        await HandshakeAsync(firstPair.Client, "member").ConfigureAwait(false);
        await HandshakeAsync(secondPair.Client, "member").ConfigureAwait(false);

        var tracked = new List<SessionServer> { firstServer, secondServer };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync().ConfigureAwait(false);

        OperationCanceledException? thrown = null;
        try
        {
            _ = await SubjectRevocation
                .RevokeAsync(
                    tracked,
                    new HeldSessions(),
                    static s => s,
                    "s1",
                    FixtureValidator.ISSUER,
                    cts.Token
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null,
            "expected OperationCanceledException for 2+ cancelled targets"
        );
        Expect.That(
            SubjectRevocation.Count(tracked, static s => s, "s1", FixtureValidator.ISSUER) == 0,
            "cancelled revoke did not mark every target closing"
        );
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectSingleCancelledTargetThrowsOperationCanceled()
    {
        var pair = new MemoryDuplexPair();
        var options = new SessionOptions
        {
            TimeProvider = new ManualTimeProvider(SessionHarness.Start),
        };
        var cancel = new FaultingCloseSession(
            pair.Server,
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }
        );
        await using var server = new SessionServer(
            cancel,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        server.Start();

        await HandshakeAsync(pair.Client, "member").ConfigureAwait(false);

        var tracked = new List<SessionServer> { server };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync().ConfigureAwait(false);

        OperationCanceledException? thrown = null;
        try
        {
            _ = await SubjectRevocation
                .RevokeAsync(
                    tracked,
                    new HeldSessions(),
                    static s => s,
                    "s1",
                    FixtureValidator.ISSUER,
                    cts.Token
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null,
            "expected OperationCanceledException for single cancelled target"
        );
        Expect.That(
            SubjectRevocation.Count(tracked, static s => s, "s1", FixtureValidator.ISSUER) == 0,
            "cancelled revoke did not mark target closing"
        );
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectAggregatesMultipleNonCancellationFailures()
    {
        var firstPair = new MemoryDuplexPair();
        var secondPair = new MemoryDuplexPair();
        var options = new SessionOptions
        {
            TimeProvider = new ManualTimeProvider(SessionHarness.Start),
        };
        var failFirst = new FaultingCloseSession(
            firstPair.Server,
            _ => ValueTask.FromException(new InvalidOperationException("first"))
        );
        var failSecond = new FaultingCloseSession(
            secondPair.Server,
            _ => ValueTask.FromException(new TimeoutException("second"))
        );
        await using var firstServer = new SessionServer(
            failFirst,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        await using var secondServer = new SessionServer(
            failSecond,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        firstServer.Start();
        secondServer.Start();

        await HandshakeAsync(firstPair.Client, "member").ConfigureAwait(false);
        await HandshakeAsync(secondPair.Client, "member").ConfigureAwait(false);

        var tracked = new List<SessionServer> { firstServer, secondServer };
        AggregateException? thrown = null;
        try
        {
            _ = await SubjectRevocation
                .RevokeAsync(
                    tracked,
                    new HeldSessions(),
                    static s => s,
                    "s1",
                    FixtureValidator.ISSUER,
                    default
                )
                .ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null && thrown.InnerExceptions.Count == 2,
            $"expected AggregateException with 2 inner exceptions, got {thrown?.InnerExceptions.Count}"
        );
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectAggregatesMixedCancellationAndFailure()
    {
        var firstPair = new MemoryDuplexPair();
        var secondPair = new MemoryDuplexPair();
        var options = new SessionOptions
        {
            TimeProvider = new ManualTimeProvider(SessionHarness.Start),
        };
        var failFirst = new FaultingCloseSession(
            firstPair.Server,
            _ => ValueTask.FromException(new InvalidOperationException("first"))
        );
        var cancelSecond = new FaultingCloseSession(
            secondPair.Server,
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }
        );
        await using var firstServer = new SessionServer(
            failFirst,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        await using var secondServer = new SessionServer(
            cancelSecond,
            options,
            new FixtureValidator(),
            new DeskCatalog()
        );
        firstServer.Start();
        secondServer.Start();

        await HandshakeAsync(firstPair.Client, "member").ConfigureAwait(false);
        await HandshakeAsync(secondPair.Client, "member").ConfigureAwait(false);

        var tracked = new List<SessionServer> { firstServer, secondServer };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync().ConfigureAwait(false);

        AggregateException? thrown = null;
        try
        {
            _ = await SubjectRevocation
                .RevokeAsync(
                    tracked,
                    new HeldSessions(),
                    static s => s,
                    "s1",
                    FixtureValidator.ISSUER,
                    cts.Token
                )
                .ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null && thrown.InnerExceptions.Count == 2,
            $"expected AggregateException for mixed failures, got {thrown?.InnerExceptions.Count}"
        );
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectMidHandshakeClosesMatchingAndKeepsOther()
    {
        var s1Entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var s2Entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validator = new GatedValidator(s1Entered, s2Entered, release.Task);

        await using var matching = SessionHarness.StartReady(validator: validator);
        await using var other = SessionHarness.StartReady(validator: validator);

        await matching.WriteHelloAsync().ConfigureAwait(false);
        await matching.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await other.WriteHelloAsync().ConfigureAwait(false);
        await other.WriteAuthenticateAsync("admin").ConfigureAwait(false);
        await Task.WhenAll(s1Entered.Task, s2Entered.Task).WaitAsync(Bound).ConfigureAwait(false);

        var tracked = new List<SessionServer> { matching.Server, other.Server };
        var revoked = await SubjectRevocation
            .RevokeAsync(
                tracked,
                new HeldSessions(),
                static s => s,
                "s1",
                FixtureValidator.ISSUER,
                default
            )
            .AsTask()
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        Expect.That(revoked == 0, $"mid-handshake revoke returned {revoked}");

        release.TrySetResult();
        await matching.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
        Expect.That(!matching.Server.IsReady, "revoked handshake became ready");

        var otherHello = await other.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(otherHello is { Type: FrameType.Hello }, $"other hello got {otherHello?.Type}");
        var otherFrame = await other.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            otherFrame is { Type: FrameType.Authenticated },
            $"other handshake got {otherFrame?.Type}"
        );
        Expect.That(other.Server.IsReady, "non-matching handshake did not become ready");
        Expect.That(other.Server.CloseCode is null, $"other closed {other.Server.CloseCode}");
        Expect.That(
            SubjectRevocation.Count(tracked, static s => s, "s2", FixtureValidator.ISSUER) == 1,
            "non-matching session not counted"
        );
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectExcludesAnonymousAndClosingSessions()
    {
        await using var anonymous = SessionHarness.StartReady(allowAnonymous: true);
        await using var closing = SessionHarness.StartReady();
        await anonymous.HandshakeAsync(null).ConfigureAwait(false);
        await closing.HandshakeAsync("member").ConfigureAwait(false);

        closing.HoldServerClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        closing.ServerCloseEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var drain = closing.Server.RevokeAsync(default).AsTask();
        await closing.ServerCloseEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

        var tracked = new List<SessionServer> { anonymous.Server, closing.Server };
        Expect.That(
            SubjectRevocation.Count(tracked, static s => s, "s1", FixtureValidator.ISSUER) == 0,
            "anonymous or already-closing session was counted"
        );
        var revoked = await SubjectRevocation
            .RevokeAsync(
                tracked,
                new HeldSessions(),
                static s => s,
                "s1",
                FixtureValidator.ISSUER,
                default
            )
            .ConfigureAwait(false);
        Expect.That(revoked == 0, $"revoked {revoked}");
        Expect.That(anonymous.Server.CloseCode is null, "anonymous session was closed");

        closing.HoldServerClose.TrySetResult();
        await drain.WaitAsync(Bound).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_DisposeDuringRevokeDoesNotAbortOtherTargets()
    {
        await using var first = SessionHarness.StartReady();
        await using var second = SessionHarness.StartReady();
        await first.HandshakeAsync("member").ConfigureAwait(false);
        await second.HandshakeAsync("member").ConfigureAwait(false);
        first.HoldServerClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        first.ServerCloseEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var tracked = new List<SessionServer> { first.Server, second.Server };
        var revoking = SubjectRevocation
            .RevokeAsync(
                tracked,
                new HeldSessions(),
                static s => s,
                "s1",
                FixtureValidator.ISSUER,
                default
            )
            .AsTask();
        await first.ServerCloseEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

        var disposing = first.Server.DisposeAsync().AsTask();
        await disposing.WaitAsync(Bound).ConfigureAwait(false);
        first.HoldServerClose.TrySetResult();

        var revoked = await revoking.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(revoked == 2, $"revoked {revoked}");
        await second.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes222_StalledServerHelloWriteTimesOutHandshake()
    {
        // OT-SES-222: client HELLO arrived, AUTHENTICATE has not. Server HELLO write may be untaken; handshake-timeout
        // still fires at 10 s because AUTHENTICATE has not arrived (OT-SES-945 overloaded is only when AUTHENTICATE did).
        await using var harness = SessionHarness.StartReady();
        harness.HoldServerControlWrites = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerControlWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        try
        {
            await harness.WriteHelloAsync().ConfigureAwait(false);
            await harness.ServerControlWriteEntered.Task.WaitAsync(Bound).ConfigureAwait(false);

            harness.Time.Advance(
                TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds)
                    + TimeSpan.FromSeconds(1)
            );
            await harness.WaitClosedAsync(SessionCloseCode.HandshakeTimeout).ConfigureAwait(false);
        }
        finally
        {
            harness.HoldServerControlWrites.TrySetResult();
        }
    }

    [Test]
    public async Task OtSes225_DisposeMidHandshakeClosesTransportDone()
    {
        var s1Entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var s2Entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validator = new GatedValidator(s1Entered, s2Entered, release.Task);

        await using var harness = SessionHarness.StartReady(validator: validator);
        await harness.WriteHelloAsync().ConfigureAwait(false);
        var serverHello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            serverHello is { Type: FrameType.Hello },
            $"expected hello, got {serverHello?.Type}"
        );
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await s1Entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        await harness.Server.DisposeAsync().AsTask().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            harness.Server.CloseCode == SessionCloseCode.Done,
            $"expected Done on mid-handshake dispose, got {harness.Server.CloseCode}"
        );
        release.TrySetResult();
    }

    [Test]
    public async Task OtSes225_DisposeBeforeCancelAtReadinessCommitClosesTransportDone()
    {
        var s1Entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var s2Entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var holdCancel = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var validator = new GatedValidator(s1Entered, s2Entered, release.Task);

        await using var harness = SessionHarness.StartReady(validator: validator);
        harness.Server.BeforeDisposeCancel = () =>
        {
            disposeEntered.TrySetResult();
            holdCancel.Task.WaitAsync(Bound).GetAwaiter().GetResult();
        };

        await harness.WriteHelloAsync().ConfigureAwait(false);
        var serverHello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            serverHello is { Type: FrameType.Hello },
            $"expected hello, got {serverHello?.Type}"
        );
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await s1Entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        var disposing = Task.Run(() => harness.Server.DisposeAsync().AsTask());
        try
        {
            await disposeEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            // _disposed is now 1 while _runCts has not yet been cancelled; let the validator finish
            // so the handshake hits the readiness commit and RunAsync must still close Done.
            release.TrySetResult();
            await harness.WaitClosedAsync(SessionCloseCode.Done).ConfigureAwait(false);
            Expect.That(!harness.Server.IsReady, "disposed handshake became ready");
        }
        finally
        {
            release.TrySetResult();
            holdCancel.TrySetResult();
            await disposing.WaitAsync(Bound).ConfigureAwait(false);
        }
    }

    private static async Task HandshakeAsync(IDuplexSession client, string token)
    {
        var hello = FrameBytes.Encode(
            FrameType.Hello,
            client.Codec,
            (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
        );
        await client.Control.WriteAsync(hello, CancellationToken.None).ConfigureAwait(false);
        var serverHello = await ReadFrameAsync(client.Control, client.Transport)
            .ConfigureAwait(false);
        Expect.That(
            serverHello is { Type: FrameType.Hello },
            $"expected hello, got {serverHello?.Type}"
        );
        var auth = FrameBytes.Encode(
            FrameType.Authenticate,
            client.Codec,
            (codec, output) =>
                ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate(token))
        );
        await client.Control.WriteAsync(auth, CancellationToken.None).ConfigureAwait(false);
        var answered = await ReadFrameAsync(client.Control, client.Transport).ConfigureAwait(false);
        Expect.That(
            answered is { Type: FrameType.Authenticated },
            $"expected authenticated, got {answered?.Type}"
        );
    }

    private static async Task<SessionFrame?> ReadFrameAsync(
        IDuplexStream stream,
        SessionTransportKind transport
    )
    {
        var raw = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            transport,
            SessionLimits.ControlPayload,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None, $"frame decode {reason}");
        return frame;
    }

    private sealed class GatedValidator : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();
        private readonly TaskCompletionSource _s1Entered;
        private readonly TaskCompletionSource _s2Entered;
        private readonly Task _release;

        internal GatedValidator(
            TaskCompletionSource s1Entered,
            TaskCompletionSource s2Entered,
            Task release
        )
        {
            _s1Entered = s1Entered;
            _s2Entered = s2Entered;
            _release = release;
        }

        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            if (token == "member")
            {
                _s1Entered.TrySetResult();
            }
            else if (token == "admin")
            {
                _s2Entered.TrySetResult();
            }

            await _release.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await _inner.ValidateAsync(token, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class FaultingCloseSession : IDuplexSession
    {
        private readonly IDuplexSession _inner;
        private readonly Func<CancellationToken, ValueTask> _close;

        internal FaultingCloseSession(
            IDuplexSession inner,
            Func<CancellationToken, ValueTask> close
        )
        {
            _inner = inner;
            _close = close;
        }

        public SessionTransportKind Transport => _inner.Transport;

        public SessionCodecKind Codec => _inner.Codec;

        public IDuplexStream Control => _inner.Control;

        public SessionCloseCode? CloseCode => _inner.CloseCode;

        public Task WhenClosed => _inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => _inner.DatagramReceived += value;
            remove => _inner.DatagramReceived -= value;
        }

        public IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            CancellationToken cancellationToken
        ) => _inner.AcceptStreamsAsync(cancellationToken);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            _close(cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => _inner.ObservePeerClose(code);

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            _inner.OpenStreamAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => _inner.SendDatagramAsync(payload, cancellationToken);
    }
}
