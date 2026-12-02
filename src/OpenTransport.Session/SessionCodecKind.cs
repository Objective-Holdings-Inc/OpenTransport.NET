namespace OpenTransport.Session;

/// <summary>The session codec named by the protocol token (OT-SES-011).</summary>
public enum SessionCodecKind
{
    /// <summary><c>opentransport.1.msgpack</c>.</summary>
    MessagePack = 0,

    /// <summary><c>opentransport.1.json</c>.</summary>
    Json = 1,
}
