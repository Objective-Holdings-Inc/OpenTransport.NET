namespace OpenTransport.Session;

/// <summary>
/// The HTTP method of an operation's REST projection (OT-CAT-060).
/// <c>PUT</c> is intentionally absent: OpenTransport does not expose <c>PUT</c>.
/// </summary>
public enum OpenTransportMethod
{
    /// <summary>No REST method; used when the operation is not projected to REST.</summary>
    None = 0,

    /// <summary>HTTP <c>GET</c>; unary REST operation without a request body.</summary>
    Get = 1,

    /// <summary>HTTP <c>POST</c>; unary or streaming REST operation with a request body.</summary>
    Post = 2,

    /// <summary>HTTP <c>PATCH</c>; unary or streaming REST operation with a request body.</summary>
    Patch = 3,

    /// <summary>HTTP <c>DELETE</c>; unary REST operation without a request body.</summary>
    Delete = 4,
}
