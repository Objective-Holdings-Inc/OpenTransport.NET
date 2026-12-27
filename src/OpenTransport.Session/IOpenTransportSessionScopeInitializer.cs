using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Populates and refreshes scoped DI state for a hub/session DI scope after <c>AUTHENTICATE</c>
/// (before hubs and hub validators are resolved) and after an accepted <c>REFRESH</c>.
/// </summary>
/// <remarks>
/// Runs for generated services that declare session-scoped hubs. Hubless single-endpoint services do not
/// allocate an empty session scope and instead invoke <see cref="IOpenTransportCallScopeInitializer"/> per
/// call; non-DI scope factories do not invoke DI initializers. The generated synchronous
/// <c>CreateScope</c> over an <see cref="IServiceProvider"/> throws when an implementation is
/// registered. On initial handshake, any failure fails closed with <c>internal-error</c> and
/// disposes the scope. On <c>REFRESH</c>, failures obey OT-SES-260: live streams are still
/// re-judged before the session closes <c>internal-error</c>.
/// </remarks>
public interface IOpenTransportSessionScopeInitializer
{
    /// <summary>Initializes the session DI scope right after authentication completes.</summary>
    /// <param name="services">The scoped service provider for this session.</param>
    /// <param name="context">The post-authentication session context.</param>
    /// <param name="cancellationToken">Cancels initialization when the handshake budget expires.</param>
    ValueTask InitializeAsync(
        IServiceProvider services,
        SessionScopeContext context,
        CancellationToken cancellationToken
    );

    /// <summary>Updates scoped session state after an accepted <c>REFRESH</c> (OT-SES-260).</summary>
    /// <remarks>
    /// The live streams are re-judged before this runs (OT-SES-260). The authorizer and
    /// <see cref="IRecordHub.MayRead"/> receive the refreshed <see cref="SessionPrincipal"/> directly,
    /// so they must not depend on state this method updates. See
    /// <see cref="SessionHandlerScope.OnCredentialRefreshed"/> for what waits while it runs.
    /// </remarks>
    /// <param name="services">The scoped service provider for this session.</param>
    /// <param name="context">The refreshed session context.</param>
    /// <param name="cancellationToken">Cancels refresh update when the refresh deadline expires.</param>
    ValueTask OnCredentialRefreshedAsync(
        IServiceProvider services,
        SessionScopeContext context,
        CancellationToken cancellationToken
    );
}
