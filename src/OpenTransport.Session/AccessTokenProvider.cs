using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// The client's token source (OT-SES-258, SignalR <c>AccessTokenProvider</c>): invoked for every <c>REFRESH</c>,
/// never to send the same token twice. After a 409 <c>stale-credential</c> the client asks with
/// <paramref name="forceRefresh"/> true.
/// </summary>
/// <param name="forceRefresh">Whether the source must mint a new token, not one from its cache.</param>
/// <param name="cancellationToken">Cancels the fetch.</param>
/// <returns>The bearer token.</returns>
public delegate ValueTask<string> AccessTokenProvider(
    bool forceRefresh,
    CancellationToken cancellationToken
);
