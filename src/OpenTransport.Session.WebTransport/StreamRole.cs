namespace OpenTransport.Session.WebTransport;

/// <summary>What a WebTransport stream is for, which decides who releases its QUIC stream (OT-SES-951).</summary>
internal enum StreamRole
{
    /// <summary>The control stream: it lives as long as the session (OT-SES-201) and is never released alone.</summary>
    Control,

    /// <summary>An operation stream the server accepted: the owner of the call releases it when the call is over.</summary>
    ServerOperation,

    /// <summary>An operation stream the client opened: it releases itself when both directions have ended.</summary>
    ClientOperation,
}
