using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// A stream whose transport object outlives its call until it is released. A QUIC stream returns its stream credit to
/// the connection, and leaves the stream count of its session, only when it is disposed, so a stream that is never
/// released counts against the peer's stream limit for the rest of the session (OT-SES-951).
/// </summary>
internal interface IReleasableStream
{
    /// <summary>
    /// Releases the transport stream once its call is over: the peer's direction is let end, and what it still sends is
    /// dropped; a direction of ours that did not finish is aborted with <c>cancel</c>; then the transport object is
    /// disposed. A second call does nothing. The release waits on the peer for at most the dispose bound of the binding
    /// (<see cref="SessionOptions.StreamResetDisposeTimeout"/>), then aborts the stream and stops waiting: the slot in
    /// the session returns at that point, and the stream credit of the connection returns when the peer answers the
    /// abort or the connection closes.
    /// </summary>
    /// <returns>A task that completes when the release is done or its bound passed.</returns>
    ValueTask ReleaseAsync();
}
