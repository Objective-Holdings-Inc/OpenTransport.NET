namespace OpenTransport.Session;

/// <summary>
/// A duplex session that says how it ended (OT-SES-266). What had arrived is delivered when the peer closed the session
/// with a code other than <c>protocol-violation</c>, or the connection was lost; it is withheld when this side ended the
/// session. It is internal: the WebSocket and WebTransport bindings implement it, an application never calls it. A
/// session that does not implement it delivers nothing.
/// </summary>
internal interface IDeliveringSession
{
    /// <summary>
    /// True once the session ended in a way that delivers. It is set before <see cref="IDuplexSession.CloseCode"/> can be
    /// read and never changes afterwards.
    /// </summary>
    bool Delivers { get; }
}
