using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// A stream write whose bytes are already on the session buffer. The transport must not hold them again
/// (OT-SES-950, one cap).
/// </summary>
internal interface IPrechargedWrite
{
    /// <summary>
    /// Writes <paramref name="frame"/>. <paramref name="charged"/> bytes of it are already on the session buffer
    /// and stay there until this write returns.
    /// </summary>
    ValueTask WriteChargedAsync(
        ReadOnlyMemory<byte> frame,
        int charged,
        CancellationToken cancellationToken
    );
}
