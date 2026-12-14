namespace OpenTransport.Session;

/// <summary>
/// A duplex session that can end as a lost connection (OT-SES-264): it closes its side of the transport with no session
/// close code, reports the session closed <c>going-away</c> (OT-SES-242), and ends every stream so that a call that had
/// not ended fails. A client calls it when its control stream is lost to a failure of its own transport or a write on the
/// control stream fails. It is internal: the bindings and the in-memory pair implement it, an application never calls it.
/// </summary>
internal interface ILostConnection
{
    /// <summary>
    /// Records <c>going-away</c> before it returns, so <see cref="IDuplexSession.CloseCode"/> is set at once, and ends the
    /// transport without waiting for it. It sends no session close code and never throws.
    /// </summary>
    void LoseConnection();
}
