namespace OpenTransport.Session;

/// <summary>
/// A stream that holds the frames its call has not read, charged to the per-session budget (OT-SES-930), and drops them
/// with their charge when its call is over. A call that ends does not read what is left, and the session does not
/// otherwise reach the stream: a frame kept for a call that is gone would be charged for as long as the session lives.
/// </summary>
internal interface IDroppableStream
{
    /// <summary>Drops the frames not read, releasing what they were charged. Frames that arrive later are refused.</summary>
    void DropUnread();
}
