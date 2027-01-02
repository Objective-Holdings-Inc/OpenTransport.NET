// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>
/// The client side of spec/session.md over an abstract duplex session: handshake, <see cref="AccessTokenProvider"/>,
/// the refresh schedule of OT-SES-258, and the SignalR-parity events of appendix A.
/// </summary>
public sealed class SessionClient : IAsyncDisposable
{
    private readonly IDuplexSession _transport;
    private readonly SessionClientOptions _options;
    private readonly AccessTokenProvider? _tokens;

    // Never disposed: CloseAsync and DisposeAsync may run together or twice, and a late refresh links to its token;
    // it has no timer, so nothing is freed by a dispose (OpenTransport.NET-archive#88).
    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "A close concurrent with a dispose, and a refresh after it, still read or cancel it; it owns no timer."
    )]
    private readonly CancellationTokenSource _runCts = new();

    // Private cancellation source for internal accept/control loops and internal waits. Application code and token
    // providers never receive this token, so a slow or blocked callback on _runCts.Token (or a token linked to it)
    // cannot hold LIFO callbacks that end _loop, _autoRefresh, or internal handshake/refresh waits.
    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "Same lifetime as _runCts: a close concurrent with a dispose still reads or cancels it; it owns no timer."
    )]
    private readonly CancellationTokenSource _loopCts = new();

    // Completed once the first failed-handshake cancel's callbacks have run and any fault has been recorded.
    private readonly TaskCompletionSource _cancelFaultRecorded = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private int _failedCancelStarted;

    // Set once HandshakeAsync begins work, so a concurrent second call cannot double-subscribe or write HELLO twice.
    private int _handshakeStarted;

    // Set once by the first CloseAsync or DisposeAsync; a later call of either does nothing (OpenTransport.NET-archive#88).
    private int _closed;
    private int _disposed;

    // Never disposed, as the refresh gate: a refresh still in the token provider or in WriteControlAsync when
    // DisposeAsync runs takes and releases it after the dispose, and it owns no handle (OpenTransport.NET-archive#176).
    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "A refresh ended by DisposeAsync may still take and release the write gate; the gate owns no handle."
    )]
    private readonly SemaphoreSlim _controlWrite = new(1, 1);

    // Never disposed: a refresh that DisposeAsync ends still releases it in its finally, and a SemaphoreSlim whose
    // wait handle is never asked for holds nothing a dispose would free (OpenTransport.NET-archive#176).
    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "A refresh ended by DisposeAsync releases the gate after the dispose; the gate owns no handle."
    )]
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private string? _lastToken;

    // Set by the handshake when the provider returned null: AUTHENTICATE carried null, so the session is anonymous
    // like one of a client without a provider, and it cannot be refreshed (OT-SES-226).
    private bool _providedNoToken;

    private const int HandshakePending = 0;
    private const int HandshakeCompleted = 1;
    private const int HandshakeFailedNone = 2;
    private const int HandshakeFailedCodeOffset = 3;

    // One state for the whole handshake (OT-SES-228), moved by Interlocked.CompareExchange so success, budget expiry,
    // peer close, dispose, stray datagram, server-opened stream and protocol failures cannot both win or overwrite
    // each other's close. Values >= HandshakeFailedCodeOffset encode (HandshakeFailedCodeOffset + (int)closeCode).
    private int _handshakeState;

    // Completes when the close of a handshake that failed locally has ended, and never faults. Read through
    // HandshakeCloseEnded once _handshakeState >= HandshakeFailedNone so there is no window where a concurrent
    // DisposeAsync could see no task and tear down the transport before the close starts.
    private readonly TaskCompletionSource _handshakeCloseDone = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // The single OT-SES-228 budget timer, armed from session establishment. Disposed when the handshake completes or
    // the client ends.
    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "StopHandshakeBudget disposes it from the handshake completion path, EndHandshake and DisposeAsync."
    )]
    private ITimer? _handshakeTimer;

    private readonly object _scheduleGate = new();
    private ITimer? _refreshTimer;

    // The refresh is due this long after this reading of the monotonic clock. The wait never counts on the wall clock,
    // so a step of that clock neither delays a refresh past its credential nor makes a wait the system timer cannot take.
    private long _refreshArmedAt;
    private TimeSpan _refreshDelay;

    // Guarded by _scheduleGate: no timer is armed and no auto refresh starts once the client stops (OpenTransport.NET-archive#88).
    private bool _refreshStopped;
    private Task? _autoRefresh;

    // The first exception a refresh callback threw that nobody has been given yet (OpenTransport.NET-archive#88).
    private ExceptionDispatchInfo? _callbackFault;

    // Failure of a close that followed a decided handshake failure, or of CancelAsync ending the handshake. Recorded so
    // it is not lost or mistaken for a refresh callback fault; never raised or cleared by DisposeAsync (raising it
    // would replace the handshake error in an await using). Exposed read-only via HandshakeCloseFault.
    private ExceptionDispatchInfo? _handshakeCloseFault;

    // 1 once EndSession ran: the one place that ends every pending wait (OpenTransport.NET-archive#176).
    private int _ended;

    // The code of a local CloseAsync, before the transport reports it, so every path names the same code (OpenTransport.NET-archive#176).
    // -1 when unset, otherwise (int)SessionCloseCode.
    private int _localCloseCode = -1;
    private int _lostConnection;
    private int _lostReported;

    // The problem an automatic refresh has to report, set while it holds the refresh gate and raised after the gate is let
    // go, so a handler that waits for a refresh cannot deadlock the refresh that reported to it.
    private Problem? _pendingReport;

    // A PROBLEM of a reserved type answered a REFRESH (OT-SES-412): the session is closed protocol-violation. The automatic
    // refresh that meets the closed session reports it once with no problem, after the gate is let go, whichever REFRESH
    // the answer was for (its own, or one an application call left unanswered that it waited for).
    private int _reservedRefusal;
    private int _closedReported;
    private int _pendingClosedReport;

    private SessionCloseCode? EndedCode
    {
        get
        {
            if (_transport.CloseCode is { } remote)
            {
                return remote;
            }

            var state = Volatile.Read(ref _handshakeState);
            if (state >= HandshakeFailedCodeOffset)
            {
                return (SessionCloseCode)(state - HandshakeFailedCodeOffset);
            }

            var local = Volatile.Read(ref _localCloseCode);
            return local < 0 ? null : (SessionCloseCode)local;
        }
    }

    private void TrySetLocalClose(SessionCloseCode code) =>
        Interlocked.CompareExchange(ref _localCloseCode, (int)code, -1);

    /// <summary>Tests read whether the client's own work is cancelled. Production does not read it.</summary>
    internal CancellationToken RunToken => _runCts.Token;

    private int _refusalCount;
    private bool _forceNext;

    // One entry per REFRESH sent whose answer, REFRESHED or PROBLEM, the control loop has not read, oldest first
    // (OT-SES-262): an answer completes the wait of the REFRESH it answers. A caller that stopped waiting leaves its entry
    // behind, and that entry takes its answer.
    private readonly ConcurrentQueue<PendingRefresh> _pendingRefreshes = new();
    private Task? _loop;

    /// <summary>Builds a client for one duplex session.</summary>
    /// <param name="transport">The abstract duplex session.</param>
    /// <param name="options">The client options.</param>
    /// <param name="tokens">
    /// The token source; invoked for <c>AUTHENTICATE</c> and for every <c>REFRESH</c> (OT-SES-258).
    /// <see langword="null"/>, or a source that returns <see langword="null"/> for <c>AUTHENTICATE</c>, asks for an
    /// anonymous session (OT-SES-226): <c>AUTHENTICATE</c> carries a null token, the server decides whether to accept
    /// it, and the session is never refreshed. An empty string for <c>AUTHENTICATE</c> fails the handshake
    /// (OT-SES-228).
    /// </param>
    public SessionClient(
        IDuplexSession transport,
        SessionClientOptions options,
        AccessTokenProvider? tokens
    )
        : this(transport, options, tokens, ValidateAndGetTimestamp(transport, options)) { }

    private static long ValidateAndGetTimestamp(
        IDuplexSession transport,
        SessionClientOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.CatalogVersion);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        options.Validate();
        return options.TimeProvider.GetTimestamp();
    }

    internal SessionClient(
        IDuplexSession transport,
        SessionClientOptions options,
        AccessTokenProvider? tokens,
        long establishedAt
    )
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.CatalogVersion);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        options.Validate();
        _transport = transport;
        _options = options;
        _tokens = tokens;
        // OT-SES-228: the budget counts from session establishment on the session clock. For a SessionClient built
        // directly, establishedAt is the construction timestamp; WebTransportSessionConnector passes its connect timestamp.
        var remaining =
            options.HandshakeTimeout - options.TimeProvider.GetElapsedTime(establishedAt);
        if (remaining <= TimeSpan.Zero)
        {
            if (TryClaimHandshakeFailure(SessionCloseCode.HandshakeTimeout))
            {
                EndHandshake();
            }

            return;
        }

        _handshakeTimer = options.TimeProvider.CreateTimer(
            static state => ((SessionClient)state!).OnHandshakeBudgetExpired(),
            this,
            remaining,
            Timeout.InfiniteTimeSpan
        );
    }

    /// <summary>Raised when the client reads <c>REFRESHED</c> (appendix A <c>authenticationRefreshed</c>).</summary>
    /// <remarks>
    /// <see cref="Lifetime"/> already holds the new value when it runs. The server's
    /// <see cref="SessionOptions.OnCredentialRefreshed"/> runs after it has written <c>REFRESHED</c>, so it may not
    /// have run yet.
    /// </remarks>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Appendix A names a callback that receives the remaining lifetime, not EventArgs."
    )]
    public event Action<TimeSpan>? AuthenticationRefreshed;

    /// <summary>
    /// Raised when the client reads a <c>PROBLEM</c> that refuses a <c>REFRESH</c>, and once for each attempt of an
    /// automatic refresh whose token provider threw or returned no token (OT-SES-263). For a provider that failed the
    /// problem is built here: 503 <c>token-provider-failed</c>, <c>detail</c> null. Nothing of the provider's exception
    /// is in it, and it never travels on the wire; the client sends no <c>REFRESH</c> for that attempt and tries again
    /// after 5, 10, 20 and 40 seconds, then every 60 seconds, counting refusals and failures of the provider together.
    /// An automatic refresh that meets a lost connection (OT-SES-264) raises it once with 503 <c>connection-lost</c>,
    /// built here as well, and the session is then closed <c>going-away</c>. The argument is <see langword="null"/> when an
    /// automatic refresh is answered with a <c>PROBLEM</c> of a type OT-SES-412 reserves for those two problems: the client
    /// refuses it, closes the session <c>protocol-violation</c>, and reports the failed refresh once with no problem; the
    /// closed session is the report (<see cref="CloseCode"/>), and no retry follows. An automatic refresh that meets the
    /// session closed by such an answer to a refresh of the application reports the same way.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Appendix A names a callback that receives the PROBLEM, not EventArgs."
    )]
    public event Action<Problem?>? AuthenticationRefreshFailed;

    /// <summary>
    /// The remaining lifetime last read from <c>AUTHENTICATED</c> or <c>REFRESHED</c>. A reader on any thread sees a whole
    /// value, the latest one the control reader published.
    /// </summary>
    public TimeSpan? Lifetime
    {
        get
        {
            var ticks = Volatile.Read(ref _lifetimeTicks);
            return ticks < 0 ? null : TimeSpan.FromTicks(ticks);
        }
    }

    // Ticks of the lifetime, or -1 before the first one. A nullable TimeSpan is wider than a word and could tear.
    private long _lifetimeTicks = -1;

    /// <summary>The close code when the session has closed.</summary>
    public SessionCloseCode? CloseCode => _transport.CloseCode;

    /// <summary>
    /// The first failure recorded when closing the transport after a decided handshake failure or when cancelling the
    /// client's run token during a failed handshake, or <see langword="null"/> when no such failure occurred
    /// (including on a successful handshake).
    /// </summary>
    /// <remarks>
    /// Holds an <see cref="ExceptionDispatchInfo"/> captured when <see cref="IDuplexSession.CloseAsync"/> fails after
    /// a decided handshake failure, or when a cancellation callback of the client's run token throws while a handshake
    /// that did not complete is torn down. Only the first fault is kept; later faults are discarded.
    /// <para>
    /// Neither <see cref="HandshakeAsync"/> nor <see cref="DisposeAsync"/> waits for a cancellation callback of the
    /// application, so a failure thrown by a slow callback can appear here shortly after either returns.
    /// <see cref="DisposeAsync"/> waits for the close, so a failure of the close is there when it returns; await
    /// <see cref="DisposeAsync"/> before reading this property. <see cref="DisposeAsync"/> never raises or clears
    /// this fault (raising it would replace the handshake error in an <c>await using</c>).
    /// </para>
    /// </remarks>
    public ExceptionDispatchInfo? HandshakeCloseFault => Volatile.Read(ref _handshakeCloseFault);

    /// <summary>The session codec named by the chosen protocol token.</summary>
    public SessionCodecKind Codec => _transport.Codec;

    /// <summary>The session transport.</summary>
    public SessionTransportKind Transport => _transport.Transport;

    /// <summary>
    /// Writes <c>HELLO</c> and <c>AUTHENTICATE</c>, reads the server's <c>HELLO</c> and <c>AUTHENTICATED</c>, and
    /// schedules auto-refresh when it is enabled.
    /// </summary>
    /// <param name="cancellationToken">Cancels the handshake.</param>
    /// <remarks>
    /// The entire handshake is bounded by the single timer of <see cref="SessionClientOptions.HandshakeTimeout"/>
    /// counted from session establishment (on <see cref="SessionClientOptions.TimeProvider"/>, OT-SES-228; from
    /// construction when this <see cref="SessionClient"/> is constructed directly). The budget covers opening the
    /// WebTransport control stream, writing <c>HELLO</c>, obtaining the token, reading the server's <c>HELLO</c>,
    /// reading <c>AUTHENTICATED</c> or a refusing <c>PROBLEM</c>, and waiting for the server's close after a refusing
    /// <c>PROBLEM</c>, and ends as soon as a valid <c>AUTHENTICATED</c> is read whole (even if writing
    /// <c>AUTHENTICATE</c> has not yet reported complete).
    /// <para>
    /// Every handshake failure ends the client session and throws <see cref="HandshakeFailedException"/>, except a
    /// token provider that throws (including its own <see cref="HandshakeFailedException"/> or cancellation) or
    /// returns an empty string: that fails with the provider's exception and closes
    /// <see cref="SessionCloseCode.InternalError"/> (OT-SES-228). It does not wait for the close;
    /// <see cref="DisposeAsync"/> does. A failure of that close is recorded in <see cref="HandshakeCloseFault"/> and
    /// is never raised or cleared by dispose (raising it would replace the handshake error in an <c>await using</c>). A provider that returns
    /// <see langword="null"/> has not failed: <c>AUTHENTICATE</c> carries a null token, as for a client without a
    /// provider (OT-SES-226).
    /// </para>
    /// <para>
    /// A <c>PROBLEM</c> 401 <c>unauthenticated</c> with <c>detail</c> null instead of <c>AUTHENTICATED</c> refuses the
    /// token (OT-SES-221). The client sends no close of its own for that refusal and waits for the server's close until
    /// the shared budget passes. It then throws <see cref="HandshakeFailedException"/> carrying that problem. The
    /// client closes <see cref="SessionCloseCode.HandshakeTimeout"/> when the budget passes first, or
    /// <see cref="SessionCloseCode.ProtocolViolation"/> when another frame follows the <c>PROBLEM</c> or the control
    /// stream ends with no close of the session. Any other <c>PROBLEM</c> there is
    /// <see cref="SessionCloseCode.ProtocolViolation"/> at once.
    /// </para>
    /// <para>
    /// Cancelling <paramref name="cancellationToken"/> throws <see cref="OperationCanceledException"/> and ends the
    /// client session. A transport failure ends the session as a lost connection (<see cref="SessionCloseCode.GoingAway"/>)
    /// and throws <see cref="HandshakeFailedException"/> with the transport failure as its inner exception (or with the
    /// refusing <c>PROBLEM</c> if one was already read).
    /// </para>
    /// </remarks>
    /// <exception cref="HandshakeFailedException">The handshake failed for a reason other than the token provider.</exception>
    public async ValueTask HandshakeAsync(CancellationToken cancellationToken)
    {
        var state = Volatile.Read(ref _handshakeState);
        if (state == HandshakeCompleted)
        {
            throw new InvalidOperationException(
                "HandshakeAsync has already completed successfully on this SessionClient."
            );
        }

        if (
            state != HandshakePending
            || Volatile.Read(ref _ended) != 0
            || _transport.CloseCode is not null
        )
        {
            throw FailHandshake(null);
        }

        if (Interlocked.Exchange(ref _handshakeStarted, 1) != 0)
        {
            throw new InvalidOperationException(
                "HandshakeAsync is already in progress on this SessionClient."
            );
        }

        Task? authenticateWrite = null;
        try
        {
            _transport.DatagramReceived += OnDatagram;
            // No token on Task.Run: a loop always runs, sees the stop itself and runs its own cleanup (OpenTransport.NET-archive#176).
            _loop = Task.Run(() => AcceptPeerStreamsAsync(_loopCts.Token), CancellationToken.None);

            var hello = FrameBytes.Encode(
                FrameType.Hello,
                _transport.Codec,
                (codec, output) =>
                    ProtocolCodec.WriteHello(codec, output, new Hello(_options.CatalogVersion))
            );
            await AwaitHandshakeWriteAsync(
                    WriteControlAsync(hello, _loopCts.Token).AsTask(),
                    cancellationToken
                )
                .ConfigureAwait(false);
            ThrowIfHandshakeEnded();

            string? token = null;
            if (_tokens is not null)
            {
                token = await AcquireTokenAsync(_tokens, cancellationToken).ConfigureAwait(false);
                if (token is null)
                {
                    _providedNoToken = true;
                }
            }

            ThrowIfHandshakeEnded();
            _lastToken = token;
            var authenticate = FrameBytes.Encode(
                FrameType.Authenticate,
                _transport.Codec,
                (codec, output) =>
                    ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate(token))
            );
            // Do not await completion of AUTHENTICATE: OT-SES-228 ends the handshake budget as soon as a valid
            // AUTHENTICATED arrives whole, even if the transport reports the write complete late. Keep the task so a
            // write fault before AUTHENTICATED ends the session as a lost connection instead of timing out.
            authenticateWrite = WriteControlAsync(authenticate, _loopCts.Token).AsTask();

            var serverHelloRead = await AwaitHandshakeReadAsync(
                    ReadHandshakeFrameAsync(_loopCts.Token).AsTask(),
                    cancellationToken,
                    authenticateWrite
                )
                .ConfigureAwait(false);
            if (authenticateWrite.IsCompletedSuccessfully)
            {
                authenticateWrite = null;
            }

            if (
                serverHelloRead.Malformed
                || serverHelloRead.Frame is not { Type: FrameType.Hello } serverHello
            )
            {
                throw FailHandshake(SessionCloseCode.ProtocolViolation);
            }

            var helloReason = ProtocolCodec.ReadHello(
                _transport.Codec,
                serverHello.Payload.Span,
                out var helloValue
            );
            if (
                helloReason != WireReason.None
                || helloValue is null
                || !helloValue.IsVersionWellFormed
            )
            {
                throw FailHandshake(SessionCloseCode.ProtocolViolation);
            }

            if (helloValue.Major != CatalogVersion.Major(_options.CatalogVersion))
            {
                throw FailHandshake(SessionCloseCode.VersionMismatch);
            }

            var authenticatedRead = await AwaitHandshakeReadAsync(
                    ReadHandshakeFrameAsync(_loopCts.Token).AsTask(),
                    cancellationToken,
                    authenticateWrite
                )
                .ConfigureAwait(false);
            if (authenticateWrite is { IsCompletedSuccessfully: true })
            {
                authenticateWrite = null;
            }

            if (authenticatedRead.Malformed)
            {
                throw FailHandshake(SessionCloseCode.ProtocolViolation);
            }

            var authenticated = authenticatedRead.Frame;
            if (authenticated is { Type: FrameType.Problem })
            {
                throw await ReadRefusedHandshakeAsync(
                        authenticated,
                        authenticateWrite,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            if (authenticated is null || authenticated.Type != FrameType.Authenticated)
            {
                throw FailHandshake(SessionCloseCode.ProtocolViolation);
            }

            var authReason = ProtocolCodec.ReadAuthenticated(
                _transport.Codec,
                authenticated.Payload.Span,
                out var authenticatedValue
            );
            if (
                authReason != WireReason.None
                || authenticatedValue is null
                || !RefreshSchedule.TryLifetime(
                    authenticatedValue.ExpiresInMicroseconds,
                    out var lifetime
                )
            )
            {
                throw FailHandshake(SessionCloseCode.ProtocolViolation);
            }

            if (
                Interlocked.CompareExchange(
                    ref _handshakeState,
                    HandshakeCompleted,
                    HandshakePending
                ) != HandshakePending
            )
            {
                throw FailHandshake(null);
            }

            StopHandshakeBudget();
            // The floor of the first automatic REFRESH counts from the moment AUTHENTICATED was read (OT-SES-265).
            ApplyLifetime(lifetime, _options.TimeProvider.GetTimestamp());
            _loop = Task.WhenAll(
                _loop!,
                Task.Run(() => ControlLoopAsync(_loopCts.Token), CancellationToken.None)
            );
        }
        finally
        {
            if (authenticateWrite is not null)
            {
                Observe(authenticateWrite);
            }

            if (Volatile.Read(ref _handshakeState) != HandshakeCompleted)
            {
                StopHandshakeBudget();
            }
        }
    }

    private async ValueTask<string?> AcquireTokenAsync(
        AccessTokenProvider tokens,
        CancellationToken cancellationToken
    )
    {
        // Linked to _runCts so a stalled provider is cancelled on budget expiry, peer close or dispose; kept alive
        // until `provide` finishes so the provider never sees ObjectDisposedException on its token.
        CancellationTokenSource? providerCts = null;
        try
        {
            providerCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _runCts.Token
            );
            Task<string?> provide;
            try
            {
                provide = tokens(false, providerCts.Token).AsTask();
            }
            catch (OperationCanceledException ex)
                when (ex.CancellationToken == providerCts.Token && _runCts.IsCancellationRequested)
            {
                throw FailHandshake(null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                FailHandshake(null);
                throw;
            }
            catch (Exception)
            {
                // OT-SES-228: anything the provider throws (including its own HandshakeFailedException or cancellation)
                // is a provider failure; close internal-error and rethrow immediately, unless another end already won.
                if (!FailProviderHandshake())
                {
                    throw FailHandshake(null);
                }

                throw;
            }

            // Do not race the caller's token here: a provider that cancels the caller and then throws has still failed
            // (OT-SES-228). The provider already holds the caller's token via providerCts; budget, peer close and dispose
            // still bound the wait through _runCts.
            var outcome = await RaceHandshakeAsync(
                    provide,
                    CancellationToken.None,
                    racePeerClose: true
                )
                .ConfigureAwait(false);
            if (outcome != HandshakeWaitOutcome.Operation)
            {
                var pending = providerCts;
                providerCts = null;
                ObserveAndDispose(provide, pending!);
                throw FailHandshake(null);
            }

            string? provided;
            try
            {
                provided = await provide.ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
                when (ex.CancellationToken == providerCts.Token && _runCts.IsCancellationRequested)
            {
                throw FailHandshake(null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                FailHandshake(null);
                throw;
            }
            catch (Exception)
            {
                // OT-SES-228: await `provide` outside any HandshakeFailedException/OperationCanceledException filter
                // so the provider's own exception is never mistaken for the client's end. If another end already won,
                // report that end instead of the provider's late throw.
                if (!FailProviderHandshake())
                {
                    throw FailHandshake(null);
                }

                throw;
            }

            ThrowIfHandshakeEnded();
            // Only null is "no token" (OT-SES-226); an empty string is a provider failure (OT-SES-228).
            if (provided is { Length: 0 })
            {
                if (!FailProviderHandshake())
                {
                    throw FailHandshake(null);
                }

                throw new InvalidOperationException(
                    "The access token provider returned an empty token for AUTHENTICATE; return null for an anonymous session (OT-SES-226, OT-SES-228)."
                );
            }

            return provided;
        }
        finally
        {
            providerCts?.Dispose();
        }
    }

    // OT-SES-221 / OT-SES-228: a PROBLEM 401 unauthenticated with detail null that answers AUTHENTICATE refuses it,
    // and the server's close follows. The client sends no close of its own for that refusal and waits on the single
    // shared handshake budget. Another PROBLEM, a frame after the refusal, or an end of the stream with no close of
    // the session (OT-SES-201) is a fault on the control stream (OT-SES-202). Once refused is read, every end except
    // caller cancellation throws HandshakeFailedException(refused).
    private async ValueTask<HandshakeFailedException> ReadRefusedHandshakeAsync(
        SessionFrame answer,
        Task? authenticateWrite,
        CancellationToken cancellationToken
    )
    {
        var reason = ProtocolCodec.ReadProblem(
            _transport.Codec,
            answer.Payload.Span,
            out var problem
        );
        if (
            reason != WireReason.None
            || problem is not { Status: 401, Detail: null }
            || !IsProtocolProblem(problem, "unauthenticated")
        )
        {
            return FailHandshake(SessionCloseCode.ProtocolViolation);
        }

        var refused = problem;
        if (
            Volatile.Read(ref _handshakeState) != HandshakePending
            || Volatile.Read(ref _ended) != 0
        )
        {
            return FailHandshake(null, refused);
        }

        var read = await AwaitHandshakeReadAsync(
                ReadHandshakeFrameAsync(_loopCts.Token).AsTask(),
                cancellationToken,
                authenticateWrite,
                refused
            )
            .ConfigureAwait(false);
        if (read.Malformed)
        {
            return FailHandshake(SessionCloseCode.ProtocolViolation, refused);
        }

        if (read.Frame is null && _transport.CloseCode is not null)
        {
            return FailHandshake(null, refused);
        }

        return FailHandshake(SessionCloseCode.ProtocolViolation, refused);
    }

    private enum HandshakeWaitOutcome
    {
        Operation,
        AuthenticateWrite,
        PeerClosed,
        Ended,
        Cancelled,
    }

    // Races one handshake wait (non-generic core so plain Task works — CS0411) against the run token (budget expiry,
    // dispose, stray datagram, server stream), caller cancellation, and optionally peer close and the in-flight
    // AUTHENTICATE write. Never awaits `operation` itself so callers inspect `operation`'s exception directly.
    private async ValueTask<HandshakeWaitOutcome> RaceHandshakeAsync(
        Task operation,
        CancellationToken cancellationToken,
        bool racePeerClose = false,
        Task? authenticateWrite = null
    )
    {
        if (
            Volatile.Read(ref _handshakeState) != HandshakePending
            || Volatile.Read(ref _ended) != 0
        )
        {
            Observe(operation);
            return HandshakeWaitOutcome.Ended;
        }

        if (racePeerClose && _transport.CloseCode is not null)
        {
            Observe(operation);
            return HandshakeWaitOutcome.PeerClosed;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Observe(operation);
            return HandshakeWaitOutcome.Cancelled;
        }

        if (operation.IsCompleted)
        {
            return HandshakeWaitOutcome.Operation;
        }

        if (IsFailedWrite(authenticateWrite))
        {
            Observe(operation);
            return HandshakeWaitOutcome.AuthenticateWrite;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _loopCts.Token
        );
        var cancelled = Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
        Task winner;
        if (authenticateWrite is { IsCompleted: false } && racePeerClose)
        {
            winner = await Task.WhenAny(
                    operation,
                    authenticateWrite,
                    cancelled,
                    _transport.WhenClosed
                )
                .ConfigureAwait(false);
        }
        else if (authenticateWrite is { IsCompleted: false })
        {
            winner = await Task.WhenAny(operation, authenticateWrite, cancelled)
                .ConfigureAwait(false);
        }
        else if (racePeerClose)
        {
            winner = await Task.WhenAny(operation, cancelled, _transport.WhenClosed)
                .ConfigureAwait(false);
        }
        else
        {
            winner = await Task.WhenAny(operation, cancelled).ConfigureAwait(false);
        }

        if (ReferenceEquals(winner, operation))
        {
            return HandshakeWaitOutcome.Operation;
        }

        if (authenticateWrite is not null && ReferenceEquals(winner, authenticateWrite))
        {
            if (racePeerClose && _transport.CloseCode is not null)
            {
                Observe(operation);
                return HandshakeWaitOutcome.PeerClosed;
            }

            if (IsFailedWrite(authenticateWrite))
            {
                Observe(operation);
                return HandshakeWaitOutcome.AuthenticateWrite;
            }

            return await RaceHandshakeAsync(
                    operation,
                    cancellationToken,
                    racePeerClose,
                    authenticateWrite: null
                )
                .ConfigureAwait(false);
        }

        Observe(operation);
        if (
            racePeerClose
            && (ReferenceEquals(winner, _transport.WhenClosed) || _transport.CloseCode is not null)
        )
        {
            return HandshakeWaitOutcome.PeerClosed;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return HandshakeWaitOutcome.Cancelled;
        }

        return HandshakeWaitOutcome.Ended;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A transport failure during the handshake ends the session as a lost connection and throws HandshakeFailedException (OT-SES-228, OT-SES-264)."
    )]
    private async ValueTask AwaitHandshakeWriteAsync(
        Task write,
        CancellationToken cancellationToken
    )
    {
        var outcome = await RaceHandshakeAsync(write, cancellationToken, racePeerClose: true)
            .ConfigureAwait(false);
        if (outcome == HandshakeWaitOutcome.Cancelled)
        {
            FailHandshake(null);
            throw new OperationCanceledException(cancellationToken);
        }

        if (outcome != HandshakeWaitOutcome.Operation)
        {
            throw FailHandshake(null);
        }

        try
        {
            await write.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FailHandshake(null);
            throw;
        }
        catch (Exception ex)
        {
            if (
                Volatile.Read(ref _handshakeState) != HandshakePending
                || Volatile.Read(ref _ended) != 0
                || _transport.CloseCode is not null
            )
            {
                throw FailHandshake(null);
            }

            throw FailHandshake(null, cause: ex);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A transport failure during the handshake ends the session as a lost connection and throws HandshakeFailedException (OT-SES-228, OT-SES-264); a refusing PROBLEM already read is preserved."
    )]
    private async ValueTask<ControlRead> AwaitHandshakeReadAsync(
        Task<ControlRead> read,
        CancellationToken cancellationToken,
        Task? authenticateWrite = null,
        Problem? refused = null
    )
    {
        var outcome = await RaceHandshakeAsync(
                read,
                cancellationToken,
                racePeerClose: false,
                authenticateWrite
            )
            .ConfigureAwait(false);
        if (outcome == HandshakeWaitOutcome.Cancelled)
        {
            FailHandshake(null);
            throw new OperationCanceledException(cancellationToken);
        }

        if (outcome == HandshakeWaitOutcome.AuthenticateWrite)
        {
            throw FailHandshake(null, refused, WriteFailureException(authenticateWrite!));
        }

        if (outcome != HandshakeWaitOutcome.Operation)
        {
            throw FailHandshake(null, refused);
        }

        try
        {
            return await read.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FailHandshake(null);
            throw;
        }
        catch (Exception ex)
        {
            if (
                Volatile.Read(ref _handshakeState) != HandshakePending
                || Volatile.Read(ref _ended) != 0
                || _transport.CloseCode is not null
            )
            {
                throw FailHandshake(null, refused);
            }

            throw FailHandshake(null, refused, cause: ex);
        }
    }

    private static bool IsFailedWrite(Task? write) =>
        write is { IsCompleted: true, IsCompletedSuccessfully: false };

    private static Exception WriteFailureException(Task write)
    {
        if (write.Exception is { } aggregate)
        {
            return aggregate.InnerExceptions.Count == 1 ? aggregate.InnerExceptions[0] : aggregate;
        }

        return new OperationCanceledException("The AUTHENTICATE write was cancelled.");
    }

    private void ThrowIfHandshakeEnded()
    {
        if (
            Volatile.Read(ref _handshakeState) != HandshakePending
            || _transport.CloseCode is not null
            || Volatile.Read(ref _ended) != 0
        )
        {
            throw FailHandshake(null);
        }
    }

    // Returns whether this call claimed the handshake failure. When false, another end already won and the caller must
    // throw that end's HandshakeFailedException instead of the provider's exception.
    private bool FailProviderHandshake()
    {
        // Peer closed first: align with the empty-string path (ThrowIfHandshakeEnded) so the provider's
        // exception does not win over HandshakeFailedException(peerCloseCode).
        if (_transport.CloseCode is not null)
        {
            return false;
        }

        var claimed = TryClaimHandshakeFailure(SessionCloseCode.InternalError);
        EndHandshake();
        return claimed;
    }

    private void OnHandshakeBudgetExpired()
    {
        if (TryClaimHandshakeFailure(SessionCloseCode.HandshakeTimeout))
        {
            EndHandshake();
        }
    }

    // Moves HandshakePending -> HandshakeFailed once. The winner encodes its local close code in _handshakeState and
    // starts the close without waiting for it or for the peer; losers leave the winner's close alone.
    private bool TryClaimHandshakeFailure(SessionCloseCode? code)
    {
        var toSend = _transport.CloseCode is null ? code : null;
        var target = toSend is { } sendCode
            ? HandshakeFailedCodeOffset + (int)sendCode
            : HandshakeFailedNone;
        if (
            Interlocked.CompareExchange(ref _handshakeState, target, HandshakePending)
            != HandshakePending
        )
        {
            return false;
        }

        if (toSend is { } send)
        {
            TrySetLocalClose(send);
            // Started synchronously up to its first await so _transport.CloseCode is recorded before returning.
            _ = CloseAfterHandshakeFailureAsync(send);
        }
        else
        {
            _handshakeCloseDone.TrySetResult();
        }

        StopHandshakeBudget();
        EndSession();
        return true;
    }

    private void StopHandshakeBudget() =>
        Interlocked.Exchange(ref _handshakeTimer, null)?.Dispose();

    // The single failure exit for handshake failures other than a token provider fault (OT-SES-228). Starts any needed
    // close without waiting for it or for the peer, ends the client session and cancels _runCts, then returns the
    // exception to throw.
    private HandshakeFailedException FailHandshake(
        SessionCloseCode? code,
        Problem? refused = null,
        Exception? cause = null
    )
    {
        if (cause is not null)
        {
            if (
                Interlocked.CompareExchange(
                    ref _handshakeState,
                    HandshakeFailedNone,
                    HandshakePending
                ) == HandshakePending
            )
            {
                _handshakeCloseDone.TrySetResult();
                EndAsLostConnection();
                StopHandshakeBudget();
            }
        }
        else
        {
            TryClaimHandshakeFailure(code);
        }

        EndHandshake();
        if (refused is not null)
        {
            return new HandshakeFailedException(refused);
        }

        var ended = EndedCode ?? code;
        return cause is not null
            ? new HandshakeFailedException(ended ?? SessionCloseCode.GoingAway, cause)
            : new HandshakeFailedException(ended);
    }

    private static void Observe(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private static void ObserveAndDispose(Task task, CancellationTokenSource cts) =>
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                _ = completed.Exception;
                ((CancellationTokenSource)state!).Dispose();
            },
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

    // One close helper for all handshake failure paths (provider failure, budget expiry, protocol violation, version
    // mismatch, frame after refusal, datagram, server stream). Ignores the caller's token so cancelling does not cut
    // off the close. A close failure must not replace the handshake error on HandshakeAsync or DisposeAsync (an await
    // using would lose the refusing PROBLEM or the provider's failure); it is recorded in _handshakeCloseFault.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The handshake already decided its error (OT-SES-228): a close failure must not replace it on HandshakeAsync or DisposeAsync; it is recorded in _handshakeCloseFault."
    )]
    private async Task CloseAfterHandshakeFailureAsync(SessionCloseCode code)
    {
        try
        {
            await CloseAsync(code, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            KeepHandshakeCloseFault(ex);
        }
        finally
        {
            _handshakeCloseDone.TrySetResult();
        }
    }

    /// <summary>
    /// Completes when the close of a handshake that failed has ended, and never faults. The owner of the transport
    /// waits for it before it disposes the transport, which would cut the close off.
    /// </summary>
    internal Task HandshakeCloseEnded =>
        Volatile.Read(ref _handshakeState) >= HandshakeFailedNone
            ? _handshakeCloseDone.Task
            : Task.CompletedTask;

    private void EndHandshake()
    {
        StopHandshakeBudget();
        EndSession();
        StartFailedCancel();
    }

    /// <summary>
    /// Completes when the cancellation callbacks of the first failed-handshake cancel (which neither
    /// <see cref="HandshakeAsync"/> nor <see cref="DisposeAsync"/> waits for) have run and any failure has been
    /// recorded.
    /// </summary>
    internal Task CancelFaultRecorded =>
        Volatile.Read(ref _failedCancelStarted) != 0
            ? _cancelFaultRecorded.Task
            : Task.CompletedTask;

    // After a handshake that did not complete, HandshakeAsync, CloseAsync and DisposeAsync never wait on a
    // cancellation callback of the application: a slow one would hold them, and one that blocks on another thread
    // that disposes would deadlock. Internal loops use _loopCts, cancelled before _runCts.
    private Task CancelRunAsync()
    {
        if (Volatile.Read(ref _handshakeState) < HandshakeFailedNone)
        {
            var loopCancel = _loopCts.CancelAsync();
            var cancel = _runCts.CancelAsync();
            return Task.WhenAll(loopCancel, cancel);
        }

        StartFailedCancel();
        return Task.CompletedTask;
    }

    // Only the first caller triggers the real CancelAsync callback-tracking tasks, so flipping _failedCancelStarted
    // before calling CancelAsync ensures later callers never overwrite CancelFaultRecorded with Task.CompletedTask.
    private void StartFailedCancel()
    {
        if (Interlocked.Exchange(ref _failedCancelStarted, 1) == 0)
        {
            var loopCancel = _loopCts.CancelAsync();
            var cancel = _runCts.CancelAsync();
            _ = RecordCancelFaultAsync(loopCancel, cancel);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing cancellation callback must not replace the handshake error; it is recorded in _handshakeCloseFault."
    )]
    private async Task RecordCancelFaultAsync(Task loopCancel, Task cancel)
    {
        try
        {
            try
            {
                await loopCancel.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                KeepHandshakeCloseFault(ex);
            }

            try
            {
                await cancel.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                KeepHandshakeCloseFault(ex);
            }
        }
        finally
        {
            _cancelFaultRecorded.TrySetResult();
        }
    }

    /// <summary>
    /// Sends one <c>REFRESH</c> and waits for <c>REFRESHED</c> (appendix A <c>refreshAuthentication()</c>), or, while a
    /// <c>REFRESH</c> is still due its answer, waits for that answer and sends none.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the fetch of the token, the wait for the write and the wait for the answer: the call returns at once
    /// when the token is cancelled. A <c>REFRESH</c> whose write has started is not aborted, as a frame that may be on
    /// the wire cannot be taken back: the write goes on and no other <c>REFRESH</c> is written before it ends, its
    /// answer is still due and the client reads it (OT-SES-262), and it answers that <c>REFRESH</c> only. A call that
    /// comes while a <c>REFRESH</c> is still due its answer waits for that answer and writes none of its own.
    /// </param>
    /// <returns>The new remaining lifetime.</returns>
    /// <exception cref="InvalidOperationException">
    /// The session is anonymous (OT-SES-226), because the client has no token source or the source returned
    /// <see langword="null"/> for <c>AUTHENTICATE</c>: it cannot be refreshed. Or the token source returned no token, or returned the token of
    /// the last <c>REFRESH</c> again after the client asked for a new one: a token is never sent twice (OT-SES-258), and
    /// no <c>REFRESH</c> was written.
    /// </exception>
    /// <remarks>
    /// A subscriber of <see cref="AuthenticationRefreshed"/> or <see cref="AuthenticationRefreshFailed"/> that threw
    /// does not stop the session: its exception is kept, as is a failure of the token provider that comes while the client
    /// is stopping (a failure of the provider before that is reported by <see cref="AuthenticationRefreshFailed"/>,
    /// OT-SES-263, and a failure of the transport ends the session, OT-SES-264). Only the first is kept until it is taken;
    /// a later one before then is not. The next
    /// call of this method fails with it (sending
    /// nothing) or, when none comes, <see cref="DisposeAsync"/> raises it.
    /// </remarks>
    public ValueTask<TimeSpan> RefreshAuthenticationAsync(CancellationToken cancellationToken)
    {
        var fault = Interlocked.Exchange(ref _callbackFault, null);
        if (fault is not null)
        {
            return ValueTask.FromException<TimeSpan>(fault.SourceException);
        }

        return RefreshCoreAsync(automatic: false, cancellationToken);
    }

    private async ValueTask<TimeSpan> RefreshCoreAsync(
        bool automatic,
        CancellationToken cancellationToken
    )
    {
        if (_tokens is null || _providedNoToken)
        {
            throw new InvalidOperationException(
                "An anonymous session cannot be refreshed (OT-SES-226); open a new session with a token."
            );
        }

        // A close or a dispose ends the wait for the gate too, with the session's close code (OpenTransport.NET-archive#176).
        using (
            var gateWait = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _loopCts.Token
            )
        )
        {
            try
            {
                await _refreshGate.WaitAsync(gateWait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SessionClosedException(EndedCode);
            }
        }

        TaskCompletionSource<TimeSpan>? wait = null;
        Task? writing = null;
        try
        {
            if (Volatile.Read(ref _ended) != 0)
            {
                // The session already ended: no answer can come.
                throw new SessionClosedException(EndedCode);
            }

            // A REFRESH that was written and has no answer yet is still due one (OT-SES-262). A new call waits for that
            // answer instead of writing another REFRESH, so a server that never answers costs one entry, not one per
            // call.
            if (TryGetOutstandingRefresh(out var outstanding))
            {
                OnWaitingForOutstandingRefresh?.Invoke();
                return await outstanding
                    .Wait.Task.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            wait = new TaskCompletionSource<TimeSpan>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            writing = await SendRefreshAsync(_tokens, wait, automatic, cancellationToken)
                .ConfigureAwait(false);

            // The caller stops waiting here; the write goes on, as a frame that may be on the wire cannot be taken back,
            // and the gate stays held until it ends.
            await writing.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await wait.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (automatic)
        {
            // The automatic refresh classifies its failure before it lets the gate go, so a refresh that takes the
            // gate next, or a DisposeAsync after that, sees the failure kept (OpenTransport.NET-archive#88).
            if (
                ex is SessionClosedException or OperationCanceledException
                && Volatile.Read(ref _reservedRefusal) != 0
            )
            {
                // OT-SES-412: the peer wrote a local problem; it reports once with no problem, also when a dispose
                // cancelled the wait first, and a lost connection that follows the close it caused is not a second report.
                if (Interlocked.Exchange(ref _closedReported, 1) == 0)
                {
                    Volatile.Write(ref _pendingClosedReport, 1);
                }
            }
            else if (
                ex is SessionClosedException or OperationCanceledException
                && Volatile.Read(ref _lostConnection) != 0
                && Interlocked.Exchange(ref _lostReported, 1) == 0
            )
            {
                // OT-SES-264: it reports the failed attempt once, and the closed session is the report after it. The
                // connection was lost before a dispose that cancelled the wait for the failed write, so that dispose does
                // not lose the report (#219).
                Volatile.Write(ref _pendingReport, ConnectionLost);
            }
            else if (
                ex is SessionClosedException or OperationCanceledException
                && EndedCode == SessionCloseCode.Overloaded
                && Interlocked.Exchange(ref _closedReported, 1) == 0
            )
            {
                // OT-SES-945: stalled automatic REFRESH write closed overloaded — report once with no local problem
                // (#219 parity: DisposeAsync may cancel the wait first).
                Volatile.Write(ref _pendingClosedReport, 1);
            }

            KeepAutomaticFailure(ex);
            return TimeSpan.Zero;
        }
        finally
        {
            if (writing is { IsCompleted: false })
            {
                // The write outlives this call: the gate is released when it ends, and its outcome is read here so
                // that a failure nobody awaits is observed (the end of the session reports it).
                _ = writing.ContinueWith(
                    static (task, gate) =>
                    {
                        _ = task.Exception;
                        ((SemaphoreSlim)gate!).Release();
                    },
                    _refreshGate,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
            else
            {
                // A write that failed after the caller stopped waiting is read here, so it is never unobserved.
                _ = writing?.Exception;
                _refreshGate.Release();
            }

            // The end of the session may have failed the wait while this call left before awaiting it (the
            // provider was still running): reading the exception observes it, so it never reaches the finalizer.
            _ = wait?.Task.Exception;
        }
    }

    /// <summary>Closes the session with <c>done</c> and stops local reads (OT-SES-240, OT-SES-241).</summary>
    /// <param name="cancellationToken">Cancels the close write.</param>
    /// <remarks>A second call, or a call after <see cref="DisposeAsync"/>, does nothing.</remarks>
    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        // Encode Done in the handshake state so a concurrent HandshakeAsync cannot briefly report a failure with no code.
        var doneState = HandshakeFailedCodeOffset + (int)SessionCloseCode.Done;
        var prior = Interlocked.CompareExchange(ref _handshakeState, doneState, HandshakePending);
        if (prior == HandshakePending)
        {
            _handshakeCloseDone.TrySetResult();
            TrySetLocalClose(SessionCloseCode.Done);
        }
        else if (prior >= HandshakeFailedCodeOffset)
        {
            // A handshake failure already sent (or is sending) its close; do not send done over it.
            StopHandshakeBudget();
            EndSession();
            await CancelRunAsync().ConfigureAwait(false);
            return;
        }
        else
        {
            // HandshakeCompleted, or HandshakeFailedNone (caller cancelled without sending a close): still send done
            // (OT-SES-228: a close the application asks for is not delayed).
            TrySetLocalClose(SessionCloseCode.Done);
            if (prior == HandshakeFailedNone)
            {
                Interlocked.CompareExchange(ref _handshakeState, doneState, HandshakeFailedNone);
            }
        }

        StopHandshakeBudget();
        EndSession();
        await CancelRunAsync().ConfigureAwait(false);
        await _transport.CloseAsync(SessionCloseCode.Done, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a call and writes its <c>OPEN</c> (OT-SES-300).</summary>
    /// <param name="open">The operation and its parameters.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The call stream.</returns>
    public async ValueTask<IDuplexStream> OpenCallAsync(
        Open open,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(open);
        if (Volatile.Read(ref _ended) != 0 || _transport.CloseCode is not null)
        {
            // OT-SES-264: no call is opened on a session that ended; it fails at once with the report and writes nothing.
            throw new SessionClosedException(EndedCode);
        }

        // OT-SES-343: the OPEN is encoded before a stream is opened, so parameters that cannot be encoded open no stream
        // and write nothing.
        var bytes = FrameBytes.Encode(
            FrameType.Open,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteOpen(codec, output, open)
        );
        var stream = await _transport.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        return stream;
    }

    /// <summary>
    /// Opens <c>&lt;hub&gt;/client</c>, writes <c>END</c>, and reads the server's pushes (OT-SES-610).
    /// </summary>
    /// <param name="operationKey">The client-channel key.</param>
    /// <param name="pushOperations">The <c>push</c> keys of that hub. Any other <c>PUSH</c> resets <c>frame-error</c>.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The channel.</returns>
    public async ValueTask<SessionClientChannel> OpenClientChannelAsync(
        string operationKey,
        IReadOnlySet<string> pushOperations,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(operationKey);
        ArgumentNullException.ThrowIfNull(pushOperations);
        var stream = await OpenCallAsync(new Open(operationKey, []), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            // OT-SES-330: END and the direction finish together so FIN travels with the final byte.
            await stream
                .WriteAndFinishAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The server refused the OPEN and stopped reading (OT-SES-332): its PROBLEM is the answer.
            await RaiseRefusalAsync(stream, cancellationToken).ConfigureAwait(false);
            throw;
        }

        return new SessionClientChannel(
            stream,
            _transport.Codec,
            _transport.Transport,
            pushOperations
        );
    }

    // Raises the PROBLEM the server answered a refused OPEN with; on anything else the caller rethrows the write fault.
    private async ValueTask RaiseRefusalAsync(
        IDuplexStream stream,
        CancellationToken cancellationToken
    )
    {
        var raw = await stream.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (
            FrameCodec.TryRead(
                raw.Span,
                _transport.Transport,
                SessionLimits.MessagePayload,
                out var frame,
                out var consumed
            ) == FrameReason.None
            && frame is { Type: FrameType.Problem }
            && consumed == raw.Length
            && ProtocolCodec.ReadProblem(_transport.Codec, frame.Payload.Span, out var problem)
                == WireReason.None
            && problem is { HasAllowedStatus: true }
        )
        {
            throw new RemoteProblemException(problem);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Raises the exception a refresh callback threw when no <see cref="RefreshAuthenticationAsync"/> took it. After any
    /// handshake failure that sent a close, it waits until the transport has ended that close. A failure of the close
    /// itself is recorded in <see cref="HandshakeCloseFault"/> and is never raised or cleared here (raising it would
    /// replace the handshake error in an <c>await using</c>).
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (
            Interlocked.CompareExchange(ref _handshakeState, HandshakeFailedNone, HandshakePending)
            == HandshakePending
        )
        {
            _handshakeCloseDone.TrySetResult();
        }

        EndSession();
        StopHandshakeBudget();
        var autoRefresh = StopRefresh();
        await CancelRunAsync().ConfigureAwait(false);
        _transport.DatagramReceived -= OnDatagram;
        if (autoRefresh is not null)
        {
            // It ends with the cancel above and never faults: it keeps what it cannot report.
            await autoRefresh.ConfigureAwait(false);
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The loops end with dispose.
            }
        }

        await HandshakeCloseEnded.ConfigureAwait(false);
        // Kept for HandshakeCloseFault; never raised or cleared here (would replace the handshake error in an await using).
        Interlocked.Exchange(ref _callbackFault, null)?.Throw();
    }

    /// <summary>
    /// The one place that ends every pending wait, run exactly once by DisposeAsync, CloseAsync or the end of the
    /// control loop, whichever comes first (OpenTransport.NET-archive#176). It stops the refresh timer, sets the end with a full fence, and
    /// fails the refresh waiting for its answer with the session's close code; the failed wait is observed at once.
    /// A refresh waiting for the gate ends on the cancel of the run token or, once it holds the gate, on the end.
    /// </summary>
    private void EndSession()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return;
        }

        _ = StopRefresh();
        while (_pendingRefreshes.TryDequeue(out var pending))
        {
            FailWait(pending.Wait, new SessionClosedException(EndedCode));
        }
    }

    // Stops the refresh timer for good and returns the auto refresh still running, if any.
    private Task? StopRefresh()
    {
        ITimer? timer;
        Task? running;
        lock (_scheduleGate)
        {
            _refreshStopped = true;
            timer = _refreshTimer;
            _refreshTimer = null;
            running = _autoRefresh;
        }

        timer?.Dispose();
        return running;
    }

    private async Task ControlLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReadControlFramesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A refresh waiting for REFRESHED or PROBLEM gets no answer now (OpenTransport.NET-archive#176).
            EndSession();
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failure of the client's own transport is the end of the session as a lost connection (OT-SES-264): the closed session is the report. A failure of an unknown kind is kept for DisposeAsync, never lost."
    )]
    private async Task ReadControlFramesAsync(CancellationToken cancellationToken)
    {
        // The loop reads until the stream ends, past a close it already saw, so a PROBLEM the server wrote before
        // its close is still handled (OpenTransport.NET-archive#176).
        while (!cancellationToken.IsCancellationRequested)
        {
            SessionFrame? frame;
            try
            {
                frame = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // A failure of this side's transport, not a reset or a FIN of the server (that is a null frame below):
                // the connection is lost (OT-SES-264) and the closed session is the report, not a rethrown error. A
                // failure that is not one a transport reports for a lost connection is a defect of the binding: it is
                // kept for DisposeAsync as well, so it is never lost.
                if (
                    ex
                    is not (
                        IOException
                        or ObjectDisposedException
                        or SocketException
                        or WebSocketException
                        or OperationCanceledException
                    )
                )
                {
                    Keep(ex);
                }

                EndAsLostConnection();
                return;
            }

            if (frame is null)
            {
                if (_transport.CloseCode is null)
                {
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return;
            }

            // A legal frame never closes the session here: a subscriber of the refresh events that throws
            // is the application's fault, not the peer's (OpenTransport.NET-archive#88); its exception is kept and the loop goes on.
            if (frame.Type is FrameType.Refreshed or FrameType.Problem)
            {
                if (!TryTakeRefreshAnswer(out var answered))
                {
                    if (Volatile.Read(ref _ended) != 0)
                    {
                        // The session ended while this frame was read: there is nothing to refuse.
                        return;
                    }

                    // OT-SES-262: no REFRESH of ours awaits an answer (an anonymous session has none), so the frame is
                    // refused as frame-order, and no lifetime is applied and no event is raised.
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                if (frame.Type == FrameType.Refreshed)
                {
                    HandleRefreshed(frame, answered);
                }
                else
                {
                    HandleRefreshProblem(frame, answered.Wait);
                }

                continue;
            }

            switch (frame.Type)
            {
                case FrameType.Drain:
                    break;
                default:
                    await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
            }
        }
    }

    private async Task AcceptPeerStreamsAsync(CancellationToken cancellationToken)
    {
        await foreach (
            var stream in _transport.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            _ = stream;
            if (TryClaimHandshakeFailure(SessionCloseCode.ProtocolViolation))
            {
                EndHandshake();
                return;
            }

            if (Volatile.Read(ref _handshakeState) == HandshakeCompleted)
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return;
        }
    }

    private void HandleRefreshed(SessionFrame frame, PendingRefresh pending)
    {
        var answered = pending.Wait;
        var reason = ProtocolCodec.ReadRefreshed(
            _transport.Codec,
            frame.Payload.Span,
            out var refreshed
        );
        if (
            reason != WireReason.None
            || refreshed is null
            || !RefreshSchedule.TryLifetime(refreshed.ExpiresInMicroseconds, out var lifetime)
        )
        {
            FailWait(answered, new SessionClosedException(SessionCloseCode.ProtocolViolation));
            CloseFireAndForget(SessionCloseCode.ProtocolViolation);
            return;
        }

        Volatile.Write(ref _refusalCount, 0);
        _forceNext = false;
        // The floor of the next automatic REFRESH counts from the moment the answered REFRESH was sent (OT-SES-265), whoever
        // sent it: the REFRESH of an application call that was answered with REFRESHED moves the floor as the automatic one.
        ApplyLifetime(lifetime, pending.SentAt);
        // The event runs first, as before. A subscriber that throws does not end the control loop (OpenTransport.NET-archive#88).
        RaiseCallback(() => AuthenticationRefreshed?.Invoke(lifetime));
        answered.TrySetResult(lifetime);
    }

    private void HandleRefreshProblem(SessionFrame frame, TaskCompletionSource<TimeSpan> answered)
    {
        var reason = ProtocolCodec.ReadProblem(
            _transport.Codec,
            frame.Payload.Span,
            out var problem
        );
        if (reason != WireReason.None || problem is null || !problem.HasAllowedStatus)
        {
            if (problem is { HasReservedType: true })
            {
                Volatile.Write(ref _reservedRefusal, 1);
            }

            FailWait(answered, new SessionClosedException(SessionCloseCode.ProtocolViolation));
            CloseFireAndForget(SessionCloseCode.ProtocolViolation);
            return;
        }

        // OT-SES-403: the client decides on status and type, never on a text.
        if (IsProtocolProblem(problem, "stale-credential"))
        {
            _forceNext = true;
        }

        if (!IsProtocolProblem(problem, "subject-changed"))
        {
            var refusals = Interlocked.Increment(ref _refusalCount);
            if (_options.EnableAutoRefresh)
            {
                Schedule(RefreshSchedule.Backoff(refusals));
            }
        }

        RaiseCallback(() => AuthenticationRefreshFailed?.Invoke(problem));
        FailWait(
            answered,
            new RefreshRefusedException($"REFRESH refused: {ProblemCodes.Describe(problem)}")
        );
    }

    private static bool IsProtocolProblem(Problem problem, string code) =>
        string.Equals(problem.Type, ProblemCodes.TypePrefix + code, StringComparison.Ordinal);

    private void ApplyLifetime(TimeSpan lifetime, long floorFrom)
    {
        Volatile.Write(ref _lifetimeTicks, lifetime.Ticks);
        if (_options.EnableAutoRefresh && _tokens is not null && !_providedNoToken)
        {
            // OT-SES-258 and OT-SES-265: the later of the schedule and the floor, on the monotonic clock. The lifetime the
            // peer sends never moves the floor.
            var floor = RefreshSchedule.Floor - _options.TimeProvider.GetElapsedTime(floorFrom);
            var delay = RefreshSchedule.Delay(lifetime, _options.RefreshBeforeExpiration);
            Schedule(floor > delay ? floor : delay);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A refresh callback is application code: its exception is kept and raised by the next RefreshAuthenticationAsync or by DisposeAsync, so the control loop goes on reading (OpenTransport.NET-archive#88)."
    )]
    private void RaiseCallback(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            Keep(ex);
        }
    }

    // Fails a refresh wait and observes it at once: the refresh may have left before awaiting it (its provider was
    // still running when the session ended), and a call that does await it still gets the exception (OpenTransport.NET-archive#176).
    private static void FailWait(TaskCompletionSource<TimeSpan>? wait, Exception fault)
    {
        if (wait is not null && wait.TrySetException(fault))
        {
            _ = wait.Task.Exception;
        }
    }

    // Keeps the first fault nobody has taken yet; a later one before it is taken is not kept.
    private void Keep(Exception fault) =>
        Interlocked.CompareExchange(ref _callbackFault, ExceptionDispatchInfo.Capture(fault), null);

    private void KeepHandshakeCloseFault(Exception fault) =>
        Interlocked.CompareExchange(
            ref _handshakeCloseFault,
            ExceptionDispatchInfo.Capture(fault),
            null
        );

    private void Schedule(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        // A system timer takes the whole milliseconds of the wait and drops the rest, so a wait is rounded up to a
        // whole millisecond: one of 0.4 ms would be a timer of 0 ms that fires at once, finds the clock still early
        // and arms again until the clock passes the due time.
        var armedAt = _options.TimeProvider.GetTimestamp();
        var due = delay;
        delay = TimeSpan.FromTicks(
            (delay.Ticks + TimeSpan.TicksPerMillisecond - 1)
                / TimeSpan.TicksPerMillisecond
                * TimeSpan.TicksPerMillisecond
        );
        lock (_scheduleGate)
        {
            if (_refreshStopped)
            {
                return;
            }

            _refreshTimer?.Dispose();
            _refreshArmedAt = armedAt;
            _refreshDelay = due;
            _refreshTimer = _options.TimeProvider.CreateTimer(
                static state => ((SessionClient)state!).OnRefreshTimer(),
                this,
                delay,
                Timeout.InfiniteTimeSpan
            );
        }
    }

    private void OnRefreshTimer()
    {
        TimeSpan rest;
        lock (_scheduleGate)
        {
            rest = _refreshDelay - _options.TimeProvider.GetElapsedTime(_refreshArmedAt);
        }

        if (rest > TimeSpan.Zero)
        {
            Schedule(rest);
            return;
        }

        lock (_scheduleGate)
        {
            // A stopped client starts no refresh; DisposeAsync waits for the one it finds running.
            if (_refreshStopped)
            {
                return;
            }

            _autoRefresh = AutoRefreshAsync(_runCts.Token);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Nobody awaits the automatic refresh but DisposeAsync: a failure that is neither a reported failed attempt (OT-SES-263) nor the end of the session (OT-SES-264) is kept and raised by the next RefreshAuthenticationAsync or by DisposeAsync, never lost and never thrown past the loop (OpenTransport.NET-archive#88)."
    )]
    private async Task AutoRefreshAsync(CancellationToken cancellationToken)
    {
        // Yields first, so the task is stored before it runs and the timer thread never runs the refresh.
        await Task.Yield();
        try
        {
            // The core: a refresh callback's exception stays for the application's own call or DisposeAsync.
            await RefreshCoreAsync(automatic: true, cancellationToken).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _pendingReport, null) is { } report)
            {
                RaiseCallback(() => AuthenticationRefreshFailed?.Invoke(report));
            }

            if (Interlocked.Exchange(ref _pendingClosedReport, 0) != 0)
            {
                RaiseCallback(() => AuthenticationRefreshFailed?.Invoke(null));
            }
        }
        catch (Exception ex)
        {
            // A failure before the gate was taken (the wait for it, an anonymous session).
            KeepAutomaticFailure(ex);
        }
    }

    // The automatic refresh drops its own stop (a cancellation while the client is stopping), a refusal or a failed token
    // provider (both reported by AuthenticationRefreshFailed) and the end of the session (reported by every later call);
    // any other failure, such as a provider that fails while the client stops, is kept, as nobody awaits this refresh
    // (OpenTransport.NET-archive#88).
    private void KeepAutomaticFailure(Exception failure)
    {
        if (
            (failure is OperationCanceledException && _runCts.IsCancellationRequested)
            || failure is RefreshRefusedException
            || failure is SessionClosedException
        )
        {
            return;
        }

        Keep(failure);
    }

    // The token of a REFRESH, which is never null: a provider that returns none has failed this refresh (OT-SES-263).
    // Only AUTHENTICATE may go without a token (OT-SES-226).
    private static async ValueTask<string> ProvideAsync(
        AccessTokenProvider tokens,
        bool forceRefresh,
        CancellationToken cancellationToken
    )
    {
        var token = await tokens(forceRefresh, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrEmpty(token)
            ? throw new InvalidOperationException(
                "The access token provider returned no token for a REFRESH (OT-SES-263)."
            )
            : token;
    }

    // The problem an automatic refresh reports when its token provider failed (OT-SES-263). It carries nothing of the
    // provider's exception and is never written.
    private static readonly Problem TokenProviderFailed = ProblemCodes.Create(
        503,
        ProblemCodes.TokenProviderFailedCode
    );

    private async ValueTask<string> NextTokenAsync(
        AccessTokenProvider tokens,
        bool automatic,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var token = await ProvideAsync(tokens, _forceNext, cancellationToken)
                .ConfigureAwait(false);
            if (string.Equals(token, _lastToken, StringComparison.Ordinal))
            {
                token = await ProvideAsync(tokens, true, cancellationToken).ConfigureAwait(false);
                if (string.Equals(token, _lastToken, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "The access token provider returned the token of the last REFRESH again when asked for a new one; a token is never sent twice (OT-SES-258)."
                    );
                }
            }

            return token;
        }
        catch (Exception ex)
            when (automatic
                && ex is not SessionClosedException
                && !_runCts.IsCancellationRequested
                && Volatile.Read(ref _ended) == 0
            )
        {
            // A failed attempt like a refused REFRESH of another status than subject-changed: counted with the
            // refusals, reported once, tried again on the same schedule (OT-SES-263).
            var failures = Interlocked.Increment(ref _refusalCount);
            Schedule(RefreshSchedule.Backoff(failures));
            Volatile.Write(ref _pendingReport, TokenProviderFailed);
            throw new RefreshRefusedException("The access token provider failed.");
        }
    }

    private async ValueTask<Task> SendRefreshAsync(
        AccessTokenProvider tokens,
        TaskCompletionSource<TimeSpan> wait,
        bool automatic,
        CancellationToken cancellationToken
    )
    {
        var token = await NextTokenAsync(tokens, automatic, cancellationToken)
            .ConfigureAwait(false);

        // The session may have ended while the provider ran: no REFRESH goes out (OpenTransport.NET-archive#176).
        if (_runCts.IsCancellationRequested || Volatile.Read(ref _ended) != 0)
        {
            throw new SessionClosedException(EndedCode);
        }

        // The caller can still stop the refresh here; once the write starts only the end of the session stops it.
        cancellationToken.ThrowIfCancellationRequested();

        var refresh = FrameBytes.Encode(
            FrameType.Refresh,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteRefresh(codec, output, new Refresh(token))
        );
        // Queued before the write, as the answer can be read before the write returns; it takes no answer until its
        // write begins (an answer read before that answers nothing, OT-SES-262), and a write that failed sent no
        // REFRESH, so its entry takes none either. The write follows the session, not the caller: a caller that stops
        // waiting must not abort a frame that may already be on the wire, which would leave an answer that is still
        // due without its entry. The end is read after the entry is queued: the enqueue is a full fence (an
        // interlocked operation), and EndSession sets the end with a full fence, then drains the queue, so at least
        // one side sees the other and the wait cannot be left pending (OpenTransport.NET-archive#176).
        var pending = new PendingRefresh(wait);
        _pendingRefreshes.Enqueue(pending);
        if (Volatile.Read(ref _ended) != 0)
        {
            pending.MarkFailed();
            throw new SessionClosedException(EndedCode);
        }

        return WriteRefreshAsync(refresh, token, pending);
    }

    /// <summary>
    /// Tests run here after a <c>REFRESH</c> is queued and before its write begins. Production leaves it null.
    /// </summary>
    internal Action? BeforeRefreshWrite;

    /// <summary>
    /// Tests run here when a refresh call has found a <c>REFRESH</c> that is still due its answer and is about to wait
    /// for it. Production leaves it null.
    /// </summary>
    internal Action? OnWaitingForOutstandingRefresh;

    private async Task WriteRefreshAsync(
        ReadOnlyMemory<byte> refresh,
        string token,
        PendingRefresh pending
    )
    {
        var written = false;
        var begun = false;
        try
        {
            BeforeRefreshWrite?.Invoke();
            await _controlWrite.WaitAsync(_loopCts.Token).ConfigureAwait(false);
            try
            {
                pending.MarkSent(_options.TimeProvider);
                begun = true;
                await WriteControlFrameAsync(refresh, _loopCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _controlWrite.Release();
            }

            written = true;
            _lastToken = token;
        }
        catch (Exception ex)
            when (ex is not SessionClosedException
                && (begun || Volatile.Read(ref _ended) != 0 || _transport.CloseCode is not null)
            )
        {
            // A write that began and failed leaves the control stream's framing unknown, so the session ends: the entry
            // stays marked sent until the end drains it, and no later REFRESH is written to credit an answer to.
            if (begun && Volatile.Read(ref _ended) == 0 && _transport.CloseCode is null)
            {
                EndAsLostConnection();
            }

            // The session ended while the REFRESH was written: the transport's failure is that end (OpenTransport.NET-archive#176), also
            // when the client is stopping and the transport fails with something other than its cancellation, so an
            // automatic refresh drops it instead of keeping it for DisposeAsync. The write does not follow the
            // caller's token, so a cancellation here is the session's.
            throw new SessionClosedException(
                EndedCode ?? (begun ? SessionCloseCode.GoingAway : null),
                ex
            );
        }
        finally
        {
            if (!written && !begun)
            {
                pending.MarkFailed();
            }
        }
    }

    // OT-SES-262: a REFRESHED or a control PROBLEM answers the oldest REFRESH sent and not yet answered, and nothing else.
    // An entry whose caller stopped waiting is still due its answer; an entry whose write failed is not, and an entry
    // whose write has not begun is not either: a frame read before it is not an answer to it.
    private bool TryTakeRefreshAnswer([NotNullWhen(true)] out PendingRefresh? answered)
    {
        // The end of the session drains the queue: no answer is taken after it, and an entry that the drain took is
        // never credited here.
        while (Volatile.Read(ref _ended) == 0 && _pendingRefreshes.TryPeek(out answered))
        {
            if (answered.IsFailed)
            {
                if (
                    _pendingRefreshes.TryDequeue(out var dropped)
                    && !ReferenceEquals(dropped, answered)
                )
                {
                    // The end of the session drained the failed entry, and this one is the next: the end fails its wait.
                    FailWait(dropped.Wait, new SessionClosedException(EndedCode));
                    answered = null;
                    return false;
                }

                continue;
            }

            if (!answered.IsSent)
            {
                answered = null;
                return false;
            }

            if (_pendingRefreshes.TryDequeue(out var taken))
            {
                if (ReferenceEquals(taken, answered))
                {
                    return true;
                }

                // The end of the session drained the peeked entry: this one belongs to the end, which fails its wait.
                FailWait(taken.Wait, new SessionClosedException(EndedCode));
            }

            answered = null;
            return false;
        }

        answered = null;
        return false;
    }

    // The oldest REFRESH that was written and has no answer yet, if there is one.
    private bool TryGetOutstandingRefresh([NotNullWhen(true)] out PendingRefresh? outstanding)
    {
        foreach (var entry in _pendingRefreshes)
        {
            if (entry.IsSent)
            {
                outstanding = entry;
                return true;
            }
        }

        outstanding = null;
        return false;
    }

    private sealed class PendingRefresh(TaskCompletionSource<TimeSpan> wait)
    {
        private const int Queued = 0;
        private const int Sent = 1;
        private const int Failed = 2;
        private int _state;

        internal TaskCompletionSource<TimeSpan> Wait { get; } = wait;

        internal bool IsSent => Volatile.Read(ref _state) == Sent;

        internal bool IsFailed => Volatile.Read(ref _state) == Failed;

        /// <summary>The monotonic reading of the moment the write of the <c>REFRESH</c> began (OT-SES-265).</summary>
        internal long SentAt { get; private set; }

        internal void MarkSent(TimeProvider time)
        {
            SentAt = time.GetTimestamp();
            Interlocked.CompareExchange(ref _state, Sent, Queued);
        }

        internal void MarkFailed() => Volatile.Write(ref _state, Failed);
    }

    private async ValueTask WriteControlAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        await _controlWrite.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteControlFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _controlWrite.Release();
        }
    }

    /// <summary>
    /// Writes one control-stream frame. Post-authentication writes use the fixed 30 s bound of OT-SES-945. Client
    /// <c>HELLO</c> and <c>AUTHENTICATE</c> stay on the handshake budget of OT-SES-228 (P148). An untaken
    /// post-authentication write closes <c>overloaded</c>; a transport failure stays OT-SES-264 (<c>going-away</c>).
    /// </summary>
    private async ValueTask WriteControlFrameAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        // OT-SES-228 (P148): HELLO and AUTHENTICATE are bounded by the handshake timer, not OT-SES-945 / OT-SES-943.
        // On the WebSocket the per-write suppress keeps the duplex from arming its 30 s stuck-frame timer, so a
        // HandshakeTimeout of 30 s cannot race Overloaded. RaceHandshakeAsync observes the budget.
        if (Volatile.Read(ref _handshakeState) == HandshakePending)
        {
            if (_transport is IControlStreamWriteBound controlBound)
            {
                await controlBound
                    .WriteControlAsync(
                        frame,
                        stuckFrameBound: null,
                        suppressBound: true,
                        SessionCloseCode.Overloaded,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            await _transport.Control.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            return;
        }

        // OT-SES-945: on the WebSocket, once the control frame's write to the transport starts it is governed by
        // OT-SES-943 (abort, no close frame). Priority on the write lock keeps a control frame still queued behind the
        // frame on the wire bounded by that frame's OT-SES-943 timer.
        if (_transport.Transport == SessionTransportKind.WebSocket)
        {
            await _transport.Control.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Arm the 30 s deadline before WriteAsync so a ManualTimeProvider advance cannot race past an unarmed timer.
        // WaitAsync enforces the bound even when the transport WriteAsync ignores cancellation; Observe the abandoned write.
        using var deadline = new CancellationTokenSource(
            TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds),
            _options.TimeProvider
        );
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token
        );
        var write = _transport.Control.WriteAsync(frame, cancellationToken).AsTask();
        try
        {
            await write.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
            when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // OT-SES-945: untaken control-stream write closes overloaded (not going-away of OT-SES-264).
            if (_transport.CloseCode is null && Volatile.Read(ref _ended) == 0)
            {
                TrySetLocalClose(SessionCloseCode.Overloaded);
                EndSession();
                CloseFireAndForget(SessionCloseCode.Overloaded);
                // OT-SES-266: stop ControlLoop / AcceptPeerStreams / abandoned write once overloaded closes.
                await CancelRunAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            // Observe every abandoned write: the 30 s path, a cancelled run token, or a dispose race.
            if (!write.IsCompletedSuccessfully)
            {
                Observe(write);
            }
        }
    }

    private readonly record struct ControlRead(SessionFrame? Frame, bool Malformed);

    private async ValueTask<ControlRead> ReadHandshakeFrameAsync(
        CancellationToken cancellationToken
    )
    {
        var raw = await _transport.Control.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return new ControlRead(null, Malformed: false);
        }

        return TryDecodeControlFrame(raw, out var frame)
            ? new ControlRead(frame, Malformed: false)
            : new ControlRead(null, Malformed: true);
    }

    private bool TryDecodeControlFrame(
        ReadOnlyMemory<byte> raw,
        [NotNullWhen(true)] out SessionFrame? frame
    )
    {
        var reason = FrameCodec.TryRead(
            raw.Span,
            _transport.Transport,
            SessionLimits.MessagePayload,
            out frame,
            out var consumed
        );
        return reason == FrameReason.None && frame is not null && consumed == raw.Length;
    }

    private async ValueTask<SessionFrame?> ReadControlAsync(CancellationToken cancellationToken)
    {
        var raw = await _transport.Control.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        if (!TryDecodeControlFrame(raw, out var frame))
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
            return null;
        }

        return frame;
    }

    private void OnDatagram(ReadOnlyMemory<byte> payload)
    {
        _ = payload;
        if (TryClaimHandshakeFailure(SessionCloseCode.ProtocolViolation))
        {
            EndHandshake();
            return;
        }

        if (Volatile.Read(ref _handshakeState) == HandshakeCompleted)
        {
            CloseFireAndForget(SessionCloseCode.ProtocolViolation);
        }
    }

    // The problem an automatic refresh reports when the connection was lost under it (OT-SES-264). It carries nothing of
    // the transport's exception and is never written.
    private static readonly Problem ConnectionLost = ProblemCodes.Create(
        503,
        ProblemCodes.ConnectionLostCode
    );

    /// <summary>
    /// OT-SES-264: the control stream was lost to a failure of this side's transport, or a write on it failed. The session
    /// ends as a lost connection: the transport closes its side with no session close code and the close is recorded as
    /// <c>going-away</c> (a transport that cannot is only told of it), every wait that had not ended fails with it, and a
    /// call opened afterwards fails at once.
    /// </summary>
    private void EndAsLostConnection()
    {
        Interlocked.Exchange(ref _lostConnection, 1);
        if (_transport is ILostConnection lost)
        {
            lost.LoseConnection();
        }
        else
        {
            _transport.ObservePeerClose(SessionCloseCode.GoingAway);
        }

        EndSession();
    }

    private void CloseFireAndForget(SessionCloseCode code) =>
        Observe(CloseAsync(code, CancellationToken.None).AsTask());

    private ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken)
    {
        _refreshTimer?.Dispose();
        return _transport.CloseAsync(code, cancellationToken);
    }
}

/// <summary>The server refused a <c>REFRESH</c> with a <c>PROBLEM</c>; <c>AuthenticationRefreshFailed</c> reported it.</summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Internal: only the client raises it, with the refusal text."
)]
internal sealed class RefreshRefusedException(string message) : InvalidOperationException(message);
