namespace OpenTransport.Session;

/// <summary>The transport a call is running on (OT-SES-831).</summary>
public enum CallTransportKind
{
    /// <summary>WebTransport session protocol.</summary>
    WebTransport = 0,

    /// <summary>WebSocket session protocol.</summary>
    WebSocket = 1,

    /// <summary>REST projection (OT-SES-800). Unused until the REST host lands.</summary>
    Rest = 2,
}
