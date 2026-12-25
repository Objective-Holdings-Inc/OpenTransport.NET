using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Per-call authorizer invoked on every operation open (WebTransport and WebSocket), every REST projection call,
/// and every refresh re-judge of a long-lived stream.
/// </summary>
/// <remarks>
/// <para>Fail-closed rules:</para>
/// <list type="bullet">
/// <item>
/// Authentication always precedes authorization (OT-SES-316 before OT-SES-312): when
/// <see cref="OperationDescriptor.Roles"/> is non-<see langword="null"/> (including empty deny-all <c>[]</c>) and
/// the caller is unauthenticated or anonymous, the runtime answers 401 <c>unauthenticated</c> without calling
/// this authorizer.
/// </item>
/// <item>
/// When <see cref="OperationDescriptor.Roles"/> is <see langword="null"/>, this authorizer is still invoked with
/// <c>principal</c> set to <see langword="null"/> on anonymous calls or the caller's principal on
/// authenticated calls. <see cref="DefaultOpenTransportAuthorizer"/> returns <see langword="true"/> for those
/// operations.
/// </item>
/// <item>
/// Returning <see langword="false"/> denies the call with 403 <c>forbidden</c>. On initial open, the handler,
/// record hub, or client channel is not invoked; on the created-record version re-check <c>hub.OpenAsync</c> has
/// already run, and on a refresh re-judge the handler is already running.
/// </item>
/// <item>
/// Throwing any exception (other than cancellation caused by the call or session token) fails closed with
/// 500 <c>internal-error</c> on open, REST, and pre-open re-check calls (such as created-record version
/// re-check), and resets already-running streams <c>internal-error</c> with no <c>PROBLEM</c> frame on refresh
/// re-judge (OT-SES-259). The exception message is never sent on the wire.
/// </item>
/// <item>
/// Exceeding <see cref="SessionOptions.RejudgeDeadline"/> during a refresh re-judge or the created-record
/// version re-check fails closed by resetting the stream <c>internal-error</c> with no <c>PROBLEM</c> frame
/// (OT-SES-259).
/// </item>
/// <item>
/// A custom authorizer may allow an authenticated principal that <see cref="SessionPrincipal.HoldsAny"/> would
/// deny (including an operation whose <see cref="OperationDescriptor.Roles"/> is empty) only when it explicitly
/// returns <see langword="true"/>.
/// </item>
/// </list>
/// </remarks>
public interface IOpenTransportAuthorizer
{
    /// <summary>Decides whether <paramref name="principal"/> may invoke <paramref name="operation"/>.</summary>
    /// <param name="principal">
    /// The authenticated principal, or <see langword="null"/> only on anonymous operations where
    /// <see cref="OperationDescriptor.Roles"/> is <see langword="null"/>.
    /// </param>
    /// <param name="operation">The operation being opened, called, or re-judged.</param>
    /// <param name="cancellationToken">Cancels the authorization check.</param>
    /// <returns><see langword="true"/> to allow; <see langword="false"/> to deny with 403 <c>forbidden</c>.</returns>
    ValueTask<bool> AuthorizeAsync(
        SessionPrincipal? principal,
        OperationDescriptor operation,
        CancellationToken cancellationToken
    );
}

/// <summary>
/// The default authorizer: allows anonymous operations (<see cref="OperationDescriptor.Roles"/> is
/// <see langword="null"/>) and otherwise enforces <see cref="SessionPrincipal.HoldsAny"/> (OT-SES-312).
/// </summary>
public sealed class DefaultOpenTransportAuthorizer : IOpenTransportAuthorizer
{
    /// <summary>The single instance.</summary>
    public static DefaultOpenTransportAuthorizer Instance { get; } = new();

    private DefaultOpenTransportAuthorizer() { }

    /// <inheritdoc />
    public ValueTask<bool> AuthorizeAsync(
        SessionPrincipal? principal,
        OperationDescriptor operation,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        _ = cancellationToken;
        if (operation.Roles is not { } requiredRoles)
        {
            return new ValueTask<bool>(true);
        }

        return new ValueTask<bool>(principal is not null && principal.HoldsAny(requiredRoles));
    }
}
