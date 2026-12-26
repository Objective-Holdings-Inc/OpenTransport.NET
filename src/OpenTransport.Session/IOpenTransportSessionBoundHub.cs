namespace OpenTransport.Session;

/// <summary>Implemented by generated push-capable hubs so a host composition can bind them to a session (OT-SES-600).</summary>
public interface IOpenTransportSessionBoundHub
{
    /// <summary>Binds this hub instance to the session that owns it.</summary>
    /// <param name="server">The session server that owns this hub instance.</param>
    void BindOpenTransportSession(SessionServer server);
}
