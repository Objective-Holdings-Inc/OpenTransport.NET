using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// The handler, record hubs and optional owner of one session (OT-SES-600). A host that takes
/// <c>Func&lt;SessionHandlerScope&gt;</c> creates one scope per accepted session and disposes it when the session ends.
/// </summary>
public sealed class SessionHandlerScope : IAsyncDisposable
{
    /// <summary>Builds a scope for one session.</summary>
    /// <param name="handler">The application handler of this session. Omit when the caller only handshakes.</param>
    /// <param name="recordHubs">Record operations this session drives. Omit when none are registered.</param>
    /// <param name="owner">
    /// Disposed when the session ends. Typical values are an <c>AsyncServiceScope</c> or the hub instance itself.
    /// </param>
    /// <param name="attach">
    /// Runs after the <see cref="SessionServer"/> is constructed, so push helpers can bind the server.
    /// </param>
    public SessionHandlerScope(
        IOperationHandler? handler = null,
        IReadOnlyList<IRecordHub>? recordHubs = null,
        IAsyncDisposable? owner = null,
        Action<SessionServer>? attach = null
    )
    {
        Handler = handler;
        RecordHubs = recordHubs;
        Owner = owner;
        Attach = attach;
    }

    /// <summary>The application handler of this session.</summary>
    public IOperationHandler? Handler { get; }

    /// <summary>Record operations this session drives.</summary>
    public IReadOnlyList<IRecordHub>? RecordHubs { get; }

    /// <summary>Disposed when the session ends.</summary>
    public IAsyncDisposable? Owner { get; }

    /// <summary>Runs after the session server is constructed.</summary>
    public Action<SessionServer>? Attach { get; }

    /// <summary>
    /// Optional async callback run after an accepted <c>REFRESH</c> writes <c>REFRESHED</c> and
    /// after live streams are re-judged (OT-SES-260), allowing a session DI scope to update ambient
    /// principal state.
    /// </summary>
    /// <remarks>
    /// The re-judge does not wait for it, so <see cref="IRecordHub.MayRead"/> and the authorizer
    /// judge from the principal they are given, not from state this callback updates. New hub calls,
    /// record patches and client channels wait from the moment the refreshed principal is stored
    /// until this callback has returned. That wait covers the <c>REFRESHED</c> write, the re-judge of
    /// the live streams one after another (<see cref="SessionOptions.RejudgeDeadline"/> for each
    /// stream) and this callback; <see cref="SessionOptions.RefreshValidationDeadline"/> bounds the
    /// callback only. A callback that waits for a new call of its own session therefore times out.
    /// A call already running keeps <see cref="OperationCall"/>'s principal, which is authoritative
    /// over scoped state. A failure or timeout closes the session <c>internal-error</c>.
    /// <c>WebSocketSessionHost</c> logs it at <c>Error</c>; <c>WebTransportSessionHost</c> has no
    /// <c>ILogger</c> dependency and logs nothing.
    /// </remarks>
    public Func<
        SessionScopeContext,
        CancellationToken,
        ValueTask
    >? OnCredentialRefreshed { get; init; }

    /// <summary>Disposes <see cref="Owner"/>.</summary>
    public ValueTask DisposeAsync() => Owner is null ? default : Owner.DisposeAsync();
}
