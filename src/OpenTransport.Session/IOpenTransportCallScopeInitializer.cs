using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Populates scoped DI state for a single incoming REST request or Session single-endpoint call
/// after authentication, authorization, and rate limiting, before request validators and handler
/// constructors are resolved.
/// </summary>
/// <remarks>
/// Throwing any exception (other than cancellation caused by <c>cancellationToken</c>) fails closed
/// with 500 <c>internal-error</c> without consulting <see cref="IOpenTransportExceptionMapper"/>, and
/// is logged by the ASP.NET Core hosts (REST and WebSocket); the exception text is never sent on the
/// wire. Non-DI session scope factories do not invoke DI call scope initializers.
/// </remarks>
public interface IOpenTransportCallScopeInitializer
{
    /// <summary>Initializes the per-call DI scope for <paramref name="context"/>.</summary>
    /// <param name="services">The scoped service provider for this call.</param>
    /// <param name="context">The transport-neutral call context.</param>
    /// <param name="cancellationToken">
    /// Cancels initialization when the call is aborted (REST) or when <see cref="OperationCall.InputCancellationToken"/>
    /// cancels on a session call, where it stays live across a delivering peer close or lost connection until
    /// the hold ends (OT-SES-266).
    /// </param>
    ValueTask InitializeAsync(
        IServiceProvider services,
        CallContext context,
        CancellationToken cancellationToken
    );
}
