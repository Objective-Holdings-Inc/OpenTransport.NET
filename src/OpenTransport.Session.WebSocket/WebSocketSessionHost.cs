using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using OpenTransport.Session;

namespace OpenTransport.Session.WebSocket;

/// <summary>
/// Accepts WebSocket upgrades and runs a <see cref="SessionServer"/> on each one the CONNECT checks accept.
/// Credentials travel in the <c>AUTHENTICATE</c> frame (OT-SES-013).
/// </summary>
public sealed class WebSocketSessionHost : IAsyncDisposable
{
    private readonly string _mount;
    private readonly string[] _allowedOrigins;
    private readonly SessionOptions _options;
    private readonly ICredentialValidator _validator;
    private readonly IOperationCatalog _catalog;
    private readonly IOperationHandler? _handler;
    private readonly IReadOnlyList<IRecordHub>? _recordHubs;
    private readonly Channel<WebSocketServerSession> _accepted;
    private readonly List<WebSocketServerSession> _tracked = [];
    private volatile bool _takingSessions = true;
    private int _disposed;
    private TimeProvider _silenceClock = TimeProvider.System;

    private WebSocketSessionHost(
        string mount,
        string[] allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        IOperationHandler? handler,
        IReadOnlyList<IRecordHub>? recordHubs
    )
    {
        _mount = mount;
        _allowedOrigins = allowedOrigins;
        _options = options;
        _validator = validator;
        _catalog = catalog;
        _handler = handler;
        _recordHubs = recordHubs;
        _accepted = Channel.CreateBounded<WebSocketServerSession>(
            new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            }
        );
    }

    /// <summary>Whether another session is accepted. False answers 503 (OT-SES-005).</summary>
    public bool TakingSessions
    {
        get => _takingSessions;
        set => _takingSessions = value;
    }

    /// <summary>Sessions still referenced because they have not ended.</summary>
    internal int TrackedSessions
    {
        get
        {
            lock (_tracked)
            {
                return _tracked.Count;
            }
        }
    }

    internal TimeSpan PingInterval => _options.WebSocketPingInterval;

    /// <summary>Clock for the 30 s silence close and the keep-alive ping (OT-SES-940). Tests replace it; production uses the system clock.</summary>
    internal TimeProvider SilenceClock
    {
        get => _silenceClock;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _silenceClock = value;
        }
    }

    /// <summary>Sessions the CONNECT checks accepted. The caller disposes each one.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The sessions.</returns>
    public async IAsyncEnumerable<WebSocketServerSession> AcceptAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        while (await _accepted.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_accepted.Reader.TryRead(out var session))
            {
                yield return session;
            }
        }
    }

    /// <summary>Stops accepting and disposes sessions the caller has not disposed.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _accepted.Writer.TryComplete();
        WebSocketServerSession[] tracked;
        lock (_tracked)
        {
            tracked = [.. _tracked];
            _tracked.Clear();
        }

        foreach (var session in tracked)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static WebSocketSessionHost Create(
        string mount,
        IReadOnlyList<string> allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        IOperationHandler? handler,
        IReadOnlyList<IRecordHub>? recordHubs
    )
    {
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(catalog);
        options.Validate();
        var origins = new string[allowedOrigins.Count];
        for (var i = 0; i < allowedOrigins.Count; i++)
        {
            origins[i] = allowedOrigins[i];
        }

        return new WebSocketSessionHost(
            mount,
            origins,
            options,
            validator,
            catalog,
            handler,
            recordHubs
        );
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "StartServer transfers the wire to WebSocketServerSession."
    )]
    internal async Task HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var origin = context.Request.Headers.Origin.ToString();
        var connect = new SessionConnectRequest(
            SessionTransportKind.WebSocket,
            context.Request.Path + context.Request.QueryString,
            [.. context.WebSockets.WebSocketRequestedProtocols],
            origin.Length == 0 ? null : origin,
            context.Request.Headers.Authorization.Count > 0
        );
        var response = SessionConnect.Accept(connect, _mount, _allowedOrigins, TakingSessions);
        if (!response.Accepted || response.Protocol is null || response.Codec is not { } codec)
        {
            context.Response.StatusCode = response.Status;
            return;
        }

        WebSocketWire? wire = await WebSocketWire
            .AcceptAsync(context, response.Protocol)
            .ConfigureAwait(false);

        WebSocketServerSession wrapped;
        try
        {
            wrapped = StartServer(wire, codec);
            wire = null;
        }
        catch (ArgumentException)
        {
            if (wire is not null)
            {
                await wire.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }

        try
        {
            await _accepted
                .Writer.WriteAsync(wrapped, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await wrapped.DisposeAsync().ConfigureAwait(false);
            return;
        }
        catch (ChannelClosedException)
        {
            await wrapped.DisposeAsync().ConfigureAwait(false);
            return;
        }

        // The HttpContext owns the WebSocket. Returning here disposes it; wait until the
        // caller (or this host) disposes the session so the close handshake can finish.
        await wrapped.WhenDisposed.ConfigureAwait(false);
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "WebSocketServerSession.DisposeAsync disposes the server and the duplex."
    )]
    private WebSocketServerSession StartServer(WebSocketWire wire, SessionCodecKind codec)
    {
        var duplex = WebSocketDuplex.ForServer(
            wire,
            codec,
            _options.TimeProvider,
            _options.StreamResetDisposeTimeout,
            SilenceClock,
            _options.WebSocketPingInterval
        );
        var server = new SessionServer(
            duplex,
            _options,
            _validator,
            _catalog,
            _handler,
            _recordHubs
        );
        server.UseSessionBuffer(duplex.Budget);
        server.Start();
        var wrapped = new WebSocketServerSession(server, duplex, Forget);
        lock (_tracked)
        {
            _tracked.Add(wrapped);
        }

        duplex.AttachClosed(() => Forget(wrapped));
        return wrapped;
    }

    private void Forget(WebSocketServerSession session)
    {
        lock (_tracked)
        {
            _tracked.Remove(session);
        }
    }
}

/// <summary>Maps the session WebSocket upgrade onto an ASP.NET Core endpoint (OT-SES-001, 005, 010, 012, 013).</summary>
public static class WebSocketSessionEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps <c>/{mount}-ws</c>. The pipeline must already call <c>UseWebSockets</c>. Credentials are not read
    /// from the URL, query or headers (OT-SES-013).
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="mount">The service mount, without a leading slash.</param>
    /// <param name="allowedOrigins">Origins a browser may use. A request without Origin is not refused for it.</param>
    /// <param name="options">The session options. Validated before the route is mapped.</param>
    /// <param name="validator">The credential validator.</param>
    /// <param name="catalog">The operations of this service.</param>
    /// <param name="handler">The application handler. Omit when the caller only handshakes.</param>
    /// <param name="recordHubs">Record operations this host drives. Omit when none are registered.</param>
    /// <returns>The host. Dispose it to drop sessions the caller has not disposed.</returns>
    public static WebSocketSessionHost MapOpenTransportWebSocket(
        this IEndpointRouteBuilder endpoints,
        string mount,
        IReadOnlyList<string> allowedOrigins,
        SessionOptions options,
        ICredentialValidator validator,
        IOperationCatalog catalog,
        IOperationHandler? handler = null,
        IReadOnlyList<IRecordHub>? recordHubs = null
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var host = WebSocketSessionHost.Create(
            mount,
            allowedOrigins,
            options,
            validator,
            catalog,
            handler,
            recordHubs
        );
        endpoints.Map("/" + mount + "-ws", host.HandleAsync);
        return host;
    }
}

/// <summary>One accepted server session. Dispose closes the transport, then the <see cref="SessionServer"/>.</summary>
public sealed class WebSocketServerSession : IAsyncDisposable
{
    private readonly WebSocketDuplex _transport;
    private readonly Action<WebSocketServerSession> _forget;
    private readonly TaskCompletionSource _disposedWait = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private int _disposed;

    internal Task WhenDisposed => _disposedWait.Task;

    internal WebSocketServerSession(
        SessionServer server,
        WebSocketDuplex transport,
        Action<WebSocketServerSession> forget
    )
    {
        Server = server;
        _transport = transport;
        _forget = forget;
    }

    /// <summary>The session protocol.</summary>
    public SessionServer Server { get; }

    /// <summary>The abstract duplex session.</summary>
    public IDuplexSession Transport => _transport;

    /// <summary>The WebSocket.</summary>
    public System.Net.WebSockets.WebSocket Socket => _transport.Socket;

    internal int BufferedBytes => _transport.BufferedBytes;

    internal long AcceptedBytes => _transport.AcceptedBytes;

    /// <summary>Closes the WebSocket, then disposes the <see cref="SessionServer"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _forget(this);
        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
            await Server.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _disposedWait.TrySetResult();
        }
    }
}
