namespace OpenTransport.Session;

/// <summary>
/// A hub that sends server pushes through the session that owns it (OT-SES-600). The server generator implements this
/// interface on a partial hub class, so that a host in another assembly can bind the hub.
/// </summary>
public interface IOpenTransportPushHub
{
    /// <summary>Binds this hub instance to the session that owns it.</summary>
    /// <param name="server">The session that pushes of this hub are written to.</param>
    void BindOpenTransportSession(SessionServer server);
}
