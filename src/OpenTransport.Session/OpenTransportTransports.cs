using System;

namespace OpenTransport.Session;

/// <summary>
/// The transports on which an operation is served (OT-CAT-061).
/// A single <see cref="Session"/> bit represents the indivisible session pair
/// (<c>websocket</c> and <c>webtransport</c>).
/// </summary>
[Flags]
public enum OpenTransportTransports
{
    /// <summary>No transport selected.</summary>
    None = 0,

    /// <summary>Served over HTTP REST.</summary>
    Rest = 1,

    /// <summary>Served over the session pair (<c>websocket</c> and <c>webtransport</c>).</summary>
    Session = 2,

    /// <summary>Served over both REST and the session pair.</summary>
    All = Rest | Session,
}
