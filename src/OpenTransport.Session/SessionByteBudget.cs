using System;

namespace OpenTransport.Session;

/// <summary>
/// One count of bytes this session has buffered, received and still queued to send (section 12, OT-SES-950).
/// </summary>
internal sealed class SessionByteBudget : ISessionBuffer
{
    private readonly int _cap;
    private readonly object _gate = new();
    private int _held;
    private long _accepted;

    internal SessionByteBudget(int cap) => _cap = cap;

    public int Held
    {
        get
        {
            lock (_gate)
            {
                return _held;
            }
        }
    }

    public bool TryHold(int bytes)
    {
        if (bytes <= 0)
        {
            return true;
        }

        lock (_gate)
        {
            if ((long)_held + bytes > _cap)
            {
                return false;
            }

            _held += bytes;
            _accepted += bytes;
            return true;
        }
    }

    internal long Accepted
    {
        get
        {
            lock (_gate)
            {
                return _accepted;
            }
        }
    }

    public void Release(int bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        lock (_gate)
        {
            // Refuse before subtracting: a count that went negative would let later holds fit past the cap.
            if (_held < bytes)
            {
                throw new InvalidOperationException(
                    "The session buffer budget was released twice."
                );
            }

            _held -= bytes;
        }
    }
}
