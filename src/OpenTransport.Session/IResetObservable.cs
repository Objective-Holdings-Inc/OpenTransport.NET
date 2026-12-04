using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// A stream that can tell the session layer a <c>RESET</c> arrived without the handler reading
/// (OT-SES-920). WebSocket delivers reset as a multiplexed frame; WebTransport observes it on I/O.
/// </summary>
internal interface IResetObservable
{
    /// <summary>Raised when the peer resets this stream.</summary>
    [SuppressMessage(
        "Design",
        "CA1003:Use generic EventHandler",
        Justification = "The session layer takes the reset code, not EventArgs."
    )]
    event Action<StreamResetCode> ResetObserved;
}
