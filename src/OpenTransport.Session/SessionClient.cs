using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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
    private readonly CancellationTokenSource _runCts = new();
    private readonly SemaphoreSlim _controlWrite = new(1, 1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private string? _lastToken;
    private ITimer? _refreshTimer;
    private int _refusalCount;
    private bool _forceNext;
    private TaskCompletionSource<TimeSpan>? _refreshWait;
    private Task? _loop;

    /// <summary>Builds a client for one duplex session.</summary>
    /// <param name="transport">The abstract duplex session.</param>
    /// <param name="options">The client options.</param>
    /// <param name="tokens">
    /// The token source; invoked for every <c>REFRESH</c> (OT-SES-258). <see langword="null"/> opens an anonymous
    /// session (OT-SES-226): <c>AUTHENTICATE</c> carries a null token, and the session is never refreshed.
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
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Appendix A names a callback that receives the remaining lifetime, not EventArgs."
    )]
    public event Action<TimeSpan>? AuthenticationRefreshed;

    /// <summary>Raised when the client reads a <c>PROBLEM</c> that refuses a <c>REFRESH</c>.</summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "Appendix A names a callback that receives the PROBLEM, not EventArgs."
    )]
    public event Action<Problem>? AuthenticationRefreshFailed;

    /// <summary>The remaining lifetime last read from <c>AUTHENTICATED</c> or <c>REFRESHED</c>.</summary>
    public TimeSpan? Lifetime { get; private set; }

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
    public async ValueTask HandshakeAsync(CancellationToken cancellationToken)
    {
        _transport.DatagramReceived += OnDatagram;
        _loop = Task.Run(() => AcceptPeerStreamsAsync(_runCts.Token), _runCts.Token);

        var hello = FrameBytes.Encode(
            FrameType.Hello,
            _transport.Codec,
            (codec, output) =>
                ProtocolCodec.WriteHello(codec, output, new Hello(_options.CatalogVersion))
        );
        await WriteControlAsync(hello, cancellationToken).ConfigureAwait(false);

        var token = _tokens is null
            ? null
            : await _tokens(false, cancellationToken).ConfigureAwait(false);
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
            await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var helloReason = ProtocolCodec.ReadHello(
            _transport.Codec,
            serverHello.Payload.Span,
            out var helloValue
        );
        if (helloReason != WireReason.None || helloValue is null || !helloValue.IsVersionWellFormed)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (helloValue.Major != CatalogVersion.Major(_options.CatalogVersion))
        {
            await CloseAsync(SessionCloseCode.VersionMismatch, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var authenticated = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
        if (authenticated is null || authenticated.Type != FrameType.Authenticated)
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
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
                out var lifetime
            )
        )
        {
            await CloseAsync(SessionCloseCode.ProtocolViolation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        ApplyLifetime(lifetime);
        _loop = Task.WhenAll(_loop, Task.Run(() => ControlLoopAsync(_runCts.Token), _runCts.Token));
    }

    /// <summary>
    /// Sends one <c>REFRESH</c> and waits for <c>REFRESHED</c> (appendix A <c>refreshAuthentication()</c>).
    /// </summary>
    /// <param name="cancellationToken">Cancels the refresh.</param>
    /// <returns>The new remaining lifetime.</returns>
    /// <exception cref="InvalidOperationException">The session is anonymous (OT-SES-226): it cannot be refreshed.</exception>
    public async ValueTask<TimeSpan> RefreshAuthenticationAsync(CancellationToken cancellationToken)
    {
        if (_tokens is null)
        {
            throw new InvalidOperationException(
                "An anonymous session cannot be refreshed (OT-SES-226); open a new session with a token."
            );
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var wait = new TaskCompletionSource<TimeSpan>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            _refreshWait = wait;
            await SendRefreshAsync(_tokens, cancellationToken).ConfigureAwait(false);
            using var linked = cancellationToken.Register(() =>
                wait.TrySetCanceled(cancellationToken)
            );
            return await wait.Task.ConfigureAwait(false);
        }
        finally
        {
            _refreshWait = null;
            _refreshGate.Release();
        }
    }

    /// <summary>Closes the session with <c>done</c> and stops local reads (OT-SES-240, OT-SES-241).</summary>
    /// <param name="cancellationToken">Cancels the close write.</param>
    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        await _runCts.CancelAsync().ConfigureAwait(false);
        _refreshTimer?.Dispose();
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
        var stream = await _transport.OpenStreamAsync(cancellationToken).ConfigureAwait(false);
        var bytes = FrameBytes.Encode(
            FrameType.Open,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteOpen(codec, output, open)
        );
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
        await stream
            .WriteAsync(FrameBytes.Encode(SessionFrame.End), cancellationToken)
            .ConfigureAwait(false);
        return new SessionClientChannel(
            stream,
            _transport.Codec,
            _transport.Transport,
            pushOperations
        );
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _runCts.CancelAsync().ConfigureAwait(false);
        _refreshTimer?.Dispose();
        _transport.DatagramReceived -= OnDatagram;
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

        _controlWrite.Dispose();
        _refreshGate.Dispose();
        _runCts.Dispose();
    }

    private async Task ControlLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _transport.CloseCode is null)
        {
            SessionFrame? frame;
            try
            {
                frame = await ReadControlAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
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

            try
            {
                switch (frame.Type)
                {
                    case FrameType.Refreshed:
                        HandleRefreshed(frame);
                        break;
                    case FrameType.Problem:
                        HandleRefreshProblem(frame);
                        break;
                    case FrameType.Drain:
                        break;
                    default:
                        await CloseAsync(SessionCloseCode.ProtocolViolation, CancellationToken.None)
                            .ConfigureAwait(false);
                        return;
                }
            }
            catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException)
            {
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

    private void HandleRefreshed(SessionFrame frame)
    {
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
            CloseFireAndForget(SessionCloseCode.ProtocolViolation);
            return;
        }

        _refusalCount = 0;
        _forceNext = false;
        ApplyLifetime(lifetime);
        AuthenticationRefreshed?.Invoke(lifetime);
        _refreshWait?.TrySetResult(lifetime);
    }

    private void HandleRefreshProblem(SessionFrame frame)
    {
        var reason = ProtocolCodec.ReadProblem(
            _transport.Codec,
            frame.Payload.Span,
            out var problem
        );
        if (reason != WireReason.None || problem is null || !problem.HasAllowedStatus)
        {
            CloseFireAndForget(SessionCloseCode.ProtocolViolation);
            return;
        }

        if (problem.Title == "stale-credential")
        {
            _forceNext = true;
        }

        if (problem.Title != "subject-changed")
        {
            _refusalCount++;
            if (_options.EnableAutoRefresh)
            {
                Schedule(RefreshSchedule.Backoff(_refusalCount));
            }
        }

        AuthenticationRefreshFailed?.Invoke(problem);
        _refreshWait?.TrySetException(
            new InvalidOperationException($"REFRESH refused: {problem.Title}")
        );
    }

    private void ApplyLifetime(TimeSpan lifetime)
    {
        Lifetime = lifetime;
        if (_options.EnableAutoRefresh && _tokens is not null)
        {
            Schedule(RefreshSchedule.Delay(lifetime, _options.RefreshBeforeExpiration));
        }
    }

    private void Schedule(TimeSpan delay)
    {
        _refreshTimer?.Dispose();
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        _refreshTimer = _options.TimeProvider.CreateTimer(
            static state =>
            {
                var client = (SessionClient)state!;
                _ = client.AutoRefreshAsync();
            },
            this,
            delay,
            Timeout.InfiniteTimeSpan
        );
    }

    private async Task AutoRefreshAsync()
    {
        try
        {
            await RefreshAuthenticationAsync(_runCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The client is disposing.
        }
        catch (InvalidOperationException)
        {
            // A refused refresh is reported on AuthenticationRefreshFailed.
        }
    }

    private async ValueTask SendRefreshAsync(
        AccessTokenProvider tokens,
        CancellationToken cancellationToken
    )
    {
        var token = await tokens(_forceNext, cancellationToken).ConfigureAwait(false);
        if (string.Equals(token, _lastToken, StringComparison.Ordinal))
        {
            token = await tokens(true, cancellationToken).ConfigureAwait(false);
        }

        _lastToken = token;
        var refresh = FrameBytes.Encode(
            FrameType.Refresh,
            _transport.Codec,
            (codec, output) => ProtocolCodec.WriteRefresh(codec, output, new Refresh(token))
        );
        await WriteControlAsync(refresh, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask WriteControlAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken
    )
    {
        await _controlWrite.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _transport.Control.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _controlWrite.Release();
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

    private void CloseFireAndForget(SessionCloseCode code) =>
        _ = CloseAsync(code, CancellationToken.None).AsTask();

    private ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken)
    {
        _refreshTimer?.Dispose();
        return _transport.CloseAsync(code, cancellationToken);
    }
}
