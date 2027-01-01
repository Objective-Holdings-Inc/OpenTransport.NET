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

    // The close of a handshake whose provider failed. The handshake does not wait for it; the dispose does.
    private Task? _handshakeClose;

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

    // 1 once EndSession ran: the one place that ends every pending wait (OpenTransport.NET-archive#176).
    private int _ended;

    // The code of a local CloseAsync, before the transport reports it, so every path names the same code (OpenTransport.NET-archive#176).
    private SessionCloseCode? _localClose;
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

    private SessionCloseCode? EndedCode => _transport.CloseCode ?? _localClose;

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
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.CatalogVersion);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        options.Validate();
        _transport = transport;
        _options = options;
        _tokens = tokens;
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
    /// When what the server answers, or does not send, fails the handshake, this returns normally with
    /// <see cref="CloseCode"/> set and the client session ended: a later call or refresh fails with
    /// <see cref="SessionClosedException"/> and writes nothing.
    /// <para>
    /// A <c>PROBLEM</c> 401 <c>unauthenticated</c> instead of <c>AUTHENTICATED</c> refuses the token, and the server's
    /// close follows it (OT-SES-221). The client sends no close of its own and waits up to 10 s, on
    /// <see cref="SessionClientOptions.TimeProvider"/>, for the server's. <see cref="CloseCode"/> is then the code the
    /// server closed with: <see cref="SessionCloseCode.Unauthenticated"/> from a server that keeps that rule. The client
    /// closes <see cref="SessionCloseCode.ProtocolViolation"/> instead when another frame follows the <c>PROBLEM</c>,
    /// when the control stream ends with no close of the session, or when the 10 s pass.
    /// </para>
    /// <para>
    /// The client closes <see cref="SessionCloseCode.ProtocolViolation"/> at once for any other <c>PROBLEM</c> there.
    /// A close of the server that has already arrived keeps its code. On WebTransport the close can arrive before the
    /// <c>PROBLEM</c> is read; <see cref="CloseCode"/> is then the server's code.
    /// </para>
    /// <para>
    /// A token provider that throws, or returns an empty string, fails the handshake: the client closes
    /// <see cref="SessionCloseCode.InternalError"/>, the client session ends and this throws the exception
    /// (OT-SES-228). It does not wait for the close; <see cref="DisposeAsync"/> does. A provider that returns
    /// <see langword="null"/> has not failed: <c>AUTHENTICATE</c> carries a null token, as for a client without a
    /// provider (OT-SES-226).
    /// </para>
    /// <para>
    /// Cancelling <paramref name="cancellationToken"/>, or a failure of the transport, during the wait for the close
    /// throws and ends the client session. Any exception this method throws ends the client session.
    /// </para>
    /// </remarks>
    public async ValueTask HandshakeAsync(CancellationToken cancellationToken)
    {
        _transport.DatagramReceived += OnDatagram;
        // No token on Task.Run: a loop always runs, sees the stop itself and runs its own cleanup (OpenTransport.NET-archive#176).
        _loop = Task.Run(() => AcceptPeerStreamsAsync(_runCts.Token), CancellationToken.None);

        TimeSpan lifetime;
        try
        {
            var hello = FrameBytes.Encode(
                FrameType.Hello,
                _transport.Codec,
                (codec, output) =>
                    ProtocolCodec.WriteHello(codec, output, new Hello(_options.CatalogVersion))
            );
            await WriteControlAsync(hello, cancellationToken).ConfigureAwait(false);

            string? token = null;
            if (_tokens is not null)
            {
                try
                {
                    token = await _tokens(false, cancellationToken).ConfigureAwait(false);
                    // Only null is "no token" (OT-SES-226); an empty string is a provider failure (OT-SES-228).
                    if (token is { Length: 0 })
                    {
                        throw new InvalidOperationException(
                            "The access token provider returned an empty token for AUTHENTICATE; return null for an anonymous session (OT-SES-226, OT-SES-228)."
                        );
                    }
                }
                catch (Exception ex)
                    when (ex is not OperationCanceledException
                        || !cancellationToken.IsCancellationRequested
                    )
                {
                    // OT-SES-228: the failure is reported now, not after the peer or the transport has taken the close.
                    // Claim the public close so an explicit CloseAsync while the failed-provider close is still
                    // pending cannot overwrite _localClose with Done or send a second transport close.
                    _localClose = SessionCloseCode.InternalError;
                    Interlocked.Exchange(ref _closed, 1);
                    Volatile.Write(ref _handshakeClose, CloseAfterProviderFailureAsync());
                    await EndHandshakeAsync().ConfigureAwait(false);
                    throw;
                }

                if (token is null)
                {
                    _providedNoToken = true;
                }
            }

            _lastToken = token;
            var authenticate = FrameBytes.Encode(
                FrameType.Authenticate,
                _transport.Codec,
                (codec, output) =>
                    ProtocolCodec.WriteAuthenticate(codec, output, new Authenticate(token))
            );
            await WriteControlAsync(authenticate, cancellationToken).ConfigureAwait(false);

            var serverHello = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
            if (serverHello is null || serverHello.Type != FrameType.Hello)
            {
                await FailHandshakeAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                    .ConfigureAwait(false);
                return;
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
                await FailHandshakeAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (helloValue.Major != CatalogVersion.Major(_options.CatalogVersion))
            {
                await FailHandshakeAsync(SessionCloseCode.VersionMismatch, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var authenticated = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
            if (authenticated is { Type: FrameType.Problem })
            {
                await ReadRefusedHandshakeAsync(authenticated, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (authenticated is null || authenticated.Type != FrameType.Authenticated)
            {
                await FailHandshakeAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                    .ConfigureAwait(false);
                return;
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
                    out lifetime
                )
            )
            {
                await FailHandshakeAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }
        catch
        {
            await EndHandshakeAsync().ConfigureAwait(false);
            throw;
        }

        // The floor of the first automatic REFRESH counts from the moment AUTHENTICATED was read (OT-SES-265).
        ApplyLifetime(lifetime, _options.TimeProvider.GetTimestamp());
        _loop = Task.WhenAll(
            _loop,
            Task.Run(() => ControlLoopAsync(_runCts.Token), CancellationToken.None)
        );
    }

    // OT-SES-221: a PROBLEM 401 unauthenticated that answers AUTHENTICATE refuses it, and the server's close follows.
    // The client sends no close of its own (it would race the server's) and reads to the end of the control stream,
    // bounded by the handshake budget of OT-SES-222 as RFC 6455 section 7.1.1 lets a client do. Another PROBLEM, a frame
    // after the refusal, or an end of the stream with no close of the session (OT-SES-201) is a fault on the control
    // stream (OT-SES-202). The client decides on status and type, never on a text (OT-SES-403). However this ends, the
    // session is over.
    private async ValueTask ReadRefusedHandshakeAsync(
        SessionFrame answer,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var reason = ProtocolCodec.ReadProblem(
                _transport.Codec,
                answer.Payload.Span,
                out var problem
            );
            if (
                reason != WireReason.None
                || problem is not { Status: 401 }
                || !IsProtocolProblem(problem, "unauthenticated")
                || !await ReadCloseAfterRefusalAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            await EndHandshakeAsync().ConfigureAwait(false);
        }
    }

    // True when the control stream ended on a close of the session, with no frame before it and inside the budget.
    private async ValueTask<bool> ReadCloseAfterRefusalAsync(CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(
            TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds),
            _options.TimeProvider
        );
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            budget.Token
        );
        try
        {
            return await ReadControlAsync(wait.Token).ConfigureAwait(false) is null
                && _transport.CloseCode is not null;
        }
        catch (OperationCanceledException)
            when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    // The handshake failed: the client closes, unless the session already closed, and nothing is written afterwards.
    private async ValueTask FailHandshakeAsync(
        SessionCloseCode code,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await CloseAsync(code, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await EndHandshakeAsync().ConfigureAwait(false);
        }
    }

    // Ignores the caller's token: a caller that cancels now must not cut off the close.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The handshake throws the provider's exception, which is the failure to report (OT-SES-228): raising a failure of the close from the dispose would replace it in an await using. The client session has ended either way, and the dispose of the transport releases the connection."
    )]
    private async Task CloseAfterProviderFailureAsync()
    {
        try
        {
            await CloseAsync(SessionCloseCode.InternalError, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Not reported, see the justification above.
        }
    }

    /// <summary>
    /// Completes when the close of a handshake whose token provider failed has ended, and never faults. The owner of the
    /// transport waits for it before it disposes the transport, which would cut the close off.
    /// </summary>
    internal Task HandshakeCloseEnded => Volatile.Read(ref _handshakeClose) ?? Task.CompletedTask;

    private async ValueTask EndHandshakeAsync()
    {
        EndSession();
        await _runCts.CancelAsync().ConfigureAwait(false);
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
                _runCts.Token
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

        _localClose = SessionCloseCode.Done;
        EndSession();
        await _runCts.CancelAsync().ConfigureAwait(false);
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
    /// Raises the exception a refresh callback threw when no <see cref="RefreshAuthenticationAsync"/> took it. After a
    /// handshake that failed because the token provider threw, it waits until the transport has ended the close.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        EndSession();
        var autoRefresh = StopRefresh();
        await _runCts.CancelAsync().ConfigureAwait(false);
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
            await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                .ConfigureAwait(false);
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
            await _controlWrite.WaitAsync(_runCts.Token).ConfigureAwait(false);
            try
            {
                pending.MarkSent(_options.TimeProvider);
                begun = true;
                await WriteControlFrameAsync(refresh, _runCts.Token).ConfigureAwait(false);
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
    /// Writes one control-stream frame with the fixed 30 s bound of OT-SES-945, counted from the start of this write.
    /// An untaken write closes <c>overloaded</c>; a transport failure stays OT-SES-264 (<c>going-away</c>).
    /// </summary>
    private async ValueTask WriteControlFrameAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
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
                _localClose = SessionCloseCode.Overloaded;
                EndSession();
                CloseFireAndForget(SessionCloseCode.Overloaded);
                // OT-SES-266: stop ControlLoop / AcceptPeerStreams / abandoned write once overloaded closes.
                await _runCts.CancelAsync().ConfigureAwait(false);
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

    private async ValueTask<SessionFrame?> ReadControlAsync(CancellationToken cancellationToken)
    {
        var raw = await _transport.Control.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (raw.Length == 0)
        {
            return null;
        }

        var reason = FrameCodec.TryRead(
            raw.Span,
            _transport.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out var consumed
        );
        if (reason != FrameReason.None || frame is null || consumed != raw.Length)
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
        CloseFireAndForget(SessionCloseCode.ProtocolViolation);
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
}

/// <summary>The server refused a <c>REFRESH</c> with a <c>PROBLEM</c>; <c>AuthenticationRefreshFailed</c> reported it.</summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Internal: only the client raises it, with the refusal text."
)]
internal sealed class RefreshRefusedException(string message) : InvalidOperationException(message);
