namespace OpenTransport.Session;

/// <summary>
/// A duplex stream that reports whether the peer's <c>END</c> frame has arrived (OT-SES-266, OT-SES-317).
/// </summary>
internal interface IPeerEndObservable
{
    /// <summary>True once the peer's <c>END</c> frame has arrived on this stream.</summary>
    bool PeerEndArrived { get; }
}
